// license:GPLv3+
//
// PinBot bridge: a Visual Pinball X 10.9 plugin that tells PinBot what this VPX is doing.
//
// VPX 10.9's built-in frontend (the wheel) is one VPX process that plays many tables. From the outside PinBot can only
// see the process, so it can't tell when a game starts or ends, or which table it is. This plugin writes one small
// file per VPX process, replaced at every change:
//
//   <PINBOT_HOME or %LOCALAPPDATA%\PinBot>\bridge\vpx-<pid>.json
//   { "version": 1, "pid": 1234, "processStartUtc": "...", "seq": 133...,
//     "state": "wheel" | "table" | "ending", "table": "C:\\Tables\\AFM.vpx" | null,
//     "prefPath": "...", "appPath": "...", "atUtc": "..." }
//
// "table": a table session started (its path); "wheel": the frontend session started, so any table before it has
// fully closed (PinMAME saved its NVRAM); "ending": the session is shutting down. "seq" (UTC FILETIME ticks) only
// grows, since VPX unloads plugins after every session and nothing survives between them.
//
// It never reads or writes anything else, and writes nothing when PinBot isn't installed (no PinBot folder).
// The file is written to a temp file and renamed over the old one, so PinBot never reads half of it.

#include "plugins/MsgPlugin.h"
#include "plugins/VPXPlugin.h"
#include "plugins/LoggingPlugin.h"

#include <windows.h>
#include <shlobj.h>

#include <cstdio>
#include <string>

namespace PinBotBridge
{

static const MsgPluginAPI* msgApi = nullptr;
static VPXPluginAPI* vpxApi = nullptr;
static LoggingPluginAPI* logApi = nullptr;
static uint32_t endpointId = 0;
static unsigned int getVpxApiMsgId = 0, getLogApiMsgId = 0, onGameStartMsgId = 0, onGameEndMsgId = 0, onPrepareFrameMsgId = 0;

static bool s_started = false;    // this session's start was written (by OnGameStart, or at its first frame)
static std::string s_table;       // this session's table (UTF-8), empty for the wheel

static void Log(unsigned int level, const std::string& msg)
{
   if (logApi != nullptr)
      logApi->Log("PinBot", "", 0, level, msg.c_str());
}

static std::string Utf8(const std::wstring& w)
{
   if (w.empty())
      return {};
   const int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
   std::string s(n, '\0');
   WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), s.data(), n, nullptr, nullptr);
   return s;
}

// VPX's paths are native narrow (the process's ANSI code page on Windows)
static std::string NativeToUtf8(const char* s)
{
   if (s == nullptr || *s == '\0')
      return {};
   const int n = MultiByteToWideChar(CP_ACP, 0, s, -1, nullptr, 0);
   if (n <= 1)
      return {};
   std::wstring w(n, L'\0');
   MultiByteToWideChar(CP_ACP, 0, s, -1, w.data(), n);
   w.resize(n - 1);
   return Utf8(w);
}

static std::string JsonString(const std::string& s)
{
   std::string out = "\"";
   for (const char c : s)
   {
      switch (c)
      {
      case '"': out += "\\\""; break;
      case '\\': out += "\\\\"; break;
      case '\n': out += "\\n"; break;
      case '\r': out += "\\r"; break;
      case '\t': out += "\\t"; break;
      default:
         if (static_cast<unsigned char>(c) < 0x20)
         {
            char buf[8];
            std::snprintf(buf, sizeof(buf), "\\u%04x", c);
            out += buf;
         }
         else
            out += c;
      }
   }
   return out + "\"";
}

static uint64_t Ticks(const FILETIME& ft) { return (static_cast<uint64_t>(ft.dwHighDateTime) << 32) | ft.dwLowDateTime; }

static std::string IsoUtc(const FILETIME& ft)
{
   SYSTEMTIME st {};
   FileTimeToSystemTime(&ft, &st);
   char buf[40];
   std::snprintf(buf, sizeof(buf), "%04u-%02u-%02uT%02u:%02u:%02u.%03uZ", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
   return buf;
}

// <PINBOT_HOME or %LOCALAPPDATA%\PinBot>\bridge, or empty when PinBot isn't installed for this user
static std::wstring BridgeDir()
{
   std::wstring home;
   wchar_t env[MAX_PATH * 2] {};
   const DWORD n = GetEnvironmentVariableW(L"PINBOT_HOME", env, static_cast<DWORD>(std::size(env)));
   if (n > 0 && n < std::size(env))
      home = env;
   else
   {
      PWSTR local = nullptr;
      if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local)))
         home = std::wstring(local) + L"\\PinBot";
      CoTaskMemFree(local);
   }
   const DWORD attrs = home.empty() ? INVALID_FILE_ATTRIBUTES : GetFileAttributesW(home.c_str());
   if (attrs == INVALID_FILE_ATTRIBUTES || !(attrs & FILE_ATTRIBUTE_DIRECTORY))
      return {};
   const std::wstring dir = home + L"\\bridge";
   CreateDirectoryW(dir.c_str(), nullptr);
   return dir;
}

static void WriteState(const char* state)
{
   static bool s_reportedMissing = false;
   const std::wstring dir = BridgeDir();
   if (dir.empty())
   {
      if (!s_reportedMissing)
         Log(LPI_LVL_INFO, "PinBot is not installed for this Windows user: nothing to report");
      s_reportedMissing = true;
      return;
   }

   FILETIME now {}, created {}, exited {}, kernel {}, user {};
   GetSystemTimePreciseAsFileTime(&now);
   GetProcessTimes(GetCurrentProcess(), &created, &exited, &kernel, &user);
   VPXInfo info {};
   if (vpxApi != nullptr)
      vpxApi->GetVpxInfo(&info);

   const DWORD pid = GetCurrentProcessId();
   std::string json = "{\n";
   json += "  \"version\": 1,\n";
   json += "  \"pid\": " + std::to_string(pid) + ",\n";
   json += "  \"processStartUtc\": \"" + IsoUtc(created) + "\",\n";
   json += "  \"seq\": " + std::to_string(Ticks(now)) + ",\n";
   json += std::string("  \"state\": \"") + state + "\",\n";
   json += "  \"table\": " + (s_table.empty() ? std::string("null") : JsonString(s_table)) + ",\n";
   json += "  \"prefPath\": " + JsonString(NativeToUtf8(info.prefPath)) + ",\n";
   json += "  \"appPath\": " + JsonString(NativeToUtf8(info.path)) + ",\n";
   json += "  \"atUtc\": \"" + IsoUtc(now) + "\"\n";
   json += "}\n";

   const std::wstring path = dir + L"\\vpx-" + std::to_wstring(pid) + L".json";
   const std::wstring tmp = path + L".tmp";
   HANDLE f = CreateFileW(tmp.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
   if (f == INVALID_HANDLE_VALUE)
   {
      Log(LPI_LVL_ERROR, "cannot write the state for PinBot (" + std::to_string(GetLastError()) + ")");
      return;
   }
   DWORD written = 0;
   const bool ok = WriteFile(f, json.data(), static_cast<DWORD>(json.size()), &written, nullptr) && written == json.size();
   CloseHandle(f);
   if (!ok || !MoveFileExW(tmp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING))
   {
      Log(LPI_LVL_ERROR, "cannot write the state for PinBot (" + std::to_string(GetLastError()) + ")");
      DeleteFileW(tmp.c_str());
      return;
   }
   Log(LPI_LVL_INFO, std::string("state for PinBot: ") + state + (s_table.empty() ? "" : " " + s_table));
}

// The wheel is a play session on a synthetic table with no file
static void Started()
{
   if (s_started || vpxApi == nullptr)
      return;
   s_started = true;
   VPXTableInfo info {};
   vpxApi->GetTableInfo(&info);
   s_table = NativeToUtf8(info.path);
   WriteState(s_table.empty() ? "wheel" : "table");
}

static void MSGPIAPI OnGameStart(const unsigned int, void*, void*) { Started(); }

// Should this load come after the session's OnGameStart, its first frame still reports it
static void MSGPIAPI OnPrepareFrame(const unsigned int, void*, void*)
{
   if (!s_started)
      Started();
}

static void MSGPIAPI OnGameEnd(const unsigned int, void*, void*)
{
   if (s_started)
      WriteState("ending");
}

}

using namespace PinBotBridge;

MSGPI_EXPORT void MSGPIAPI PinBotPluginLoad(const uint32_t sessionId, const MsgPluginAPI* api)
{
   msgApi = api;
   endpointId = sessionId;
   s_started = false;
   s_table.clear();
   msgApi->BroadcastMsg(endpointId, getVpxApiMsgId = msgApi->GetMsgID(VPXPI_NAMESPACE, VPXPI_MSG_GET_API), &vpxApi);
   msgApi->BroadcastMsg(endpointId, getLogApiMsgId = msgApi->GetMsgID(LOGPI_NAMESPACE, LOGPI_MSG_GET_API), &logApi);
   msgApi->SubscribeMsg(endpointId, onGameStartMsgId = msgApi->GetMsgID(VPXPI_NAMESPACE, VPXPI_EVT_ON_GAME_START), OnGameStart, nullptr);
   msgApi->SubscribeMsg(endpointId, onGameEndMsgId = msgApi->GetMsgID(VPXPI_NAMESPACE, VPXPI_EVT_ON_GAME_END), OnGameEnd, nullptr);
   msgApi->SubscribeMsg(endpointId, onPrepareFrameMsgId = msgApi->GetMsgID(VPXPI_NAMESPACE, VPXPI_EVT_ON_PREPARE_FRAME), OnPrepareFrame, nullptr);
}

MSGPI_EXPORT void MSGPIAPI PinBotPluginUnload()
{
   msgApi->UnsubscribeMsg(onGameStartMsgId, OnGameStart, nullptr);
   msgApi->UnsubscribeMsg(onGameEndMsgId, OnGameEnd, nullptr);
   msgApi->UnsubscribeMsg(onPrepareFrameMsgId, OnPrepareFrame, nullptr);
   msgApi->ReleaseMsgID(onGameStartMsgId);
   msgApi->ReleaseMsgID(onGameEndMsgId);
   msgApi->ReleaseMsgID(onPrepareFrameMsgId);
   msgApi->ReleaseMsgID(getVpxApiMsgId);
   msgApi->ReleaseMsgID(getLogApiMsgId);
   logApi = nullptr;
   vpxApi = nullptr;
   msgApi = nullptr;
}
