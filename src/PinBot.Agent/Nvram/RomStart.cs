using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PinBot.Agent.Nvram;

/// <summary>A ROM to start: its name, the roms folder it is in, and the PinMAME of the VPX that plays it.</summary>
public sealed record RomJob(string Rom, string RomDir, string PinMame)
{
    /// <summary>
    /// The files this start depends on (the ROM's own and its family's, since a revision may need its parent's zip, and
    /// PinMAME): when any of them changes, a ROM that did not start is tried again.
    /// </summary>
    public string Files()
    {
        try
        {
            return string.Join(" ", new DirectoryInfo(RomDir).EnumerateFileSystemInfos(Rom.Split('_')[0] + "*").OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Append(new FileInfo(PinMame)).Select(f => $"{f.Name}|{(f as FileInfo)?.Length}|{f.LastWriteTimeUtc.Ticks}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }
}

/// <summary>
/// One start of one ROM in VPX's own PinMAME, without VPX: no window, no sound, no keyboard, and its score file in a
/// folder of its own. Always in a process of its own ("pinbot rom-start", a command nobody types): a ROM that crashes
/// PinMAME, or never comes back, ends that process and nothing else.
/// </summary>
static class RomStart
{
    public const string Command = "rom-start";

    /// <summary>How long a ROM runs. The slowest (Sega and Stern Whitestar) have not written their settings after 11 s.</summary>
    const int RunMs = 20_000;
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    /// <summary>Starts the ROM in a process of its own. True when it ran and stopped as it should.</summary>
    public static Task<bool> InOwnProcessAsync(RomJob job, string folder, CancellationToken ct) =>
        RunAsync(new ProcessStartInfo(Environment.ProcessPath!, [Command, job.PinMame, job.Rom, job.RomDir, folder]), Limit, ct);

    /// <summary>Runs it without a window. Past the limit, or when cancelled, it is ended; this returns only once it is gone.</summary>
    internal static async Task<bool> RunAsync(ProcessStartInfo start, TimeSpan limit, CancellationToken ct)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        Process p;
        try { p = Process.Start(start)!; }
        catch (Win32Exception ex) { Log.Warn($"[roms] {ex.Message}"); return false; }
        using (p)
        using (var end = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            end.CancelAfter(limit);
            try { await p.WaitForExitAsync(end.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(); } catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { } // ended this moment
                p.WaitForExit(5000);
                ct.ThrowIfCancellationRequested();
                return false;
            }
            return p.ExitCode == 0;
        }
    }

    // ---------------- inside that process ----------------

    // every callback PinMAME makes passes whole numbers and pointers only, so on x64 one shape fits them all
    delegate nint Callback(nint a, nint b, nint c);

    public static int Run(string[] args)
    {
        if (args is not [_, var dll, var rom, var roms, var folder]) return 1;
        SetErrorMode(0x8003); // no Windows message box when PinMAME crashes or a file is missing
        // should the PinBot that started this be gone: never left running
        using var end = new Timer(_ => Process.GetCurrentProcess().Kill(), null, Limit, Timeout.InfiniteTimeSpan);
        nint pinmame = NativeLibrary.Load(dll);
        NativeLibrary.SetDllImportResolver(typeof(RomStart).Assembly, (name, _, _) => name == PinMame ? pinmame : 0);

        Callback nothing = (_, _, _) => 0;
        Callback soundStarts = (info, _, _) => Marshal.ReadInt32(info, 24); // samples per frame: how many it is to hand over
        Callback sound = (_, samples, _) => (int)samples;                   // all taken, none played
        // PinmameConfig (libpinmame.h): audio format, sample rate, folder, then the callbacks in this order
        Callback[] callbacks = [nothing, nothing, nothing, soundStarts, sound, nothing, nothing, nothing, nothing, nothing, nothing, nothing];
        nint config = Marshal.AllocHGlobal(1024);
        Marshal.Copy(new byte[1024], 0, config, 1024);
        Marshal.WriteInt32(config, 4, 44100);
        // relative, so a Windows user name PinMAME can't spell does no harm
        Environment.CurrentDirectory = folder;
        Marshal.Copy(".\\"u8.ToArray(), 0, config + 8, 2);
        for (int i = 0; i < callbacks.Length; i++) Marshal.WriteIntPtr(config, 520 + i * 8, Marshal.GetFunctionPointerForDelegate(callbacks[i]));

        PinmameSetConfig(config);
        PinmameSetPath(0, roms);
        PinmameSetCheat(1); // as VPX does
        PinmameSetHandleKeyboard(0);
        int result = PinmameRun(rom);
        if (result != 0) return 10 + result;
        Thread.Sleep(RunMs);
        PinmameStop(); // writes the score file
        Thread.Sleep(300);
        GC.KeepAlive(callbacks);
        return 0;
    }

    const string PinMame = "pinmame64.dll";
    [DllImport(PinMame)] static extern void PinmameSetConfig(nint config);
    [DllImport(PinMame, CharSet = CharSet.Ansi)] static extern int PinmameSetPath(int type, string path);
    [DllImport(PinMame, CharSet = CharSet.Ansi)] static extern int PinmameRun(string name);
    [DllImport(PinMame)] static extern void PinmameStop();
    [DllImport(PinMame)] static extern void PinmameSetCheat(int cheat);
    [DllImport(PinMame)] static extern void PinmameSetHandleKeyboard(int handle);
    [DllImport("kernel32.dll")] static extern uint SetErrorMode(uint mode);
}
