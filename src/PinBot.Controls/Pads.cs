// Set up my controls: the controllers, read with the SDL library VPX itself brings, so they get the names VPX gives them.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace PinBot.Controls
{
    static class Sdl
    {
        const string Dll = "SDL364";
        const CallingConvention C = CallingConvention.Cdecl;
        [StructLayout(LayoutKind.Sequential)] public struct Guid16 { public ulong A, B; }

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr LoadLibrary(string path);
        [DllImport(Dll, CallingConvention = C)] public static extern void SDL_SetMainReady();
        [DllImport(Dll, CallingConvention = C)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_SetHint(string name, string value);
        [DllImport(Dll, CallingConvention = C)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_Init(uint flags);
        [DllImport(Dll, CallingConvention = C)] public static extern void SDL_Quit();
        [DllImport(Dll, CallingConvention = C)] public static extern void SDL_free(IntPtr p);
        [DllImport(Dll, CallingConvention = C)] public static extern void SDL_PumpEvents();
        [DllImport(Dll, CallingConvention = C)] public static extern void SDL_UpdateJoysticks();
        [DllImport(Dll, CallingConvention = C)] public static extern IntPtr SDL_GetJoysticks(out int count);
        [DllImport(Dll, CallingConvention = C)] public static extern IntPtr SDL_OpenJoystick(uint id);
        [DllImport(Dll, CallingConvention = C)] public static extern void SDL_CloseJoystick(IntPtr joy);
        [DllImport(Dll, CallingConvention = C)] public static extern IntPtr SDL_GetJoystickName(IntPtr joy);
        [DllImport(Dll, CallingConvention = C)] public static extern Guid16 SDL_GetJoystickGUID(IntPtr joy);
        [DllImport(Dll, CallingConvention = C)] public static extern int SDL_GetNumJoystickAxes(IntPtr joy);
        [DllImport(Dll, CallingConvention = C)] public static extern int SDL_GetNumJoystickButtons(IntPtr joy);
        [DllImport(Dll, CallingConvention = C)] public static extern int SDL_GetNumJoystickHats(IntPtr joy);
        [DllImport(Dll, CallingConvention = C)] public static extern short SDL_GetJoystickAxis(IntPtr joy, int axis);
        [DllImport(Dll, CallingConvention = C)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_GetJoystickButton(IntPtr joy, int button);
        [DllImport(Dll, CallingConvention = C)] public static extern byte SDL_GetJoystickHat(IntPtr joy, int hat);
        [DllImport(Dll, CallingConvention = C)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SDL_IsGamepad(uint id);
        public const uint Joystick = 0x200, Gamepad = 0x2000;

        public static string Hex(Guid16 g)
        {
            return string.Concat(BitConverter.GetBytes(g.A).Concat(BitConverter.GetBytes(g.B)).Select(b => b.ToString("x2")));
        }
    }

    public sealed class Pad
    {
        public string Id, Name;
        public bool IsGamepad, IsPinscape;
        public int Axes, Buttons, Hats, FirstAxis; // FirstAxis: where its axes start in a sample
        internal uint SdlId;
        internal IntPtr Handle;
        internal HashSet<int> Down = new HashSet<int>();
        internal HashSet<int> AxisDown = new HashSet<int>(); // axis * 2, + 1 for the negative side
    }

    public sealed class PadPress
    {
        public string Mapping, Label;
        public bool Down;
    }

    /// <summary>Watches every controller on a thread of its own, fast enough to catch a nudge.</summary>
    public sealed class Pads : IDisposable
    {
        readonly Thread _thread;
        readonly ManualResetEvent _ready = new ManualResetEvent(false);
        volatile bool _stop, _reopen;
        readonly object _lock = new object();
        List<Pad> _pads = new List<Pad>();
        float[] _now = new float[0];
        List<float[]> _record;

        public string Error { get; private set; }
        public readonly ConcurrentQueue<PadPress> Presses = new ConcurrentQueue<PadPress>();
        public event Action Changed; // a controller came or went (on the watching thread)

        public Pads(string vpxDir)
        {
            if (Sdl.LoadLibrary(Path.Combine(vpxDir, VpxPlaces.Sdl)) == IntPtr.Zero) { Error = "VPX's controller file could not be loaded."; return; }
            _thread = new Thread(Run) { IsBackground = true, Name = "controllers" };
            _thread.Start();
            _ready.WaitOne(8000);
        }

        /// <summary>For the tests: controllers that are not there.</summary>
        internal Pads(List<Pad> pretend) { _pads = pretend; _now = new float[pretend.Sum(p => p.Axes)]; }
        internal void Feed(float[] now) { lock (_lock) { _now = now; if (_record != null) _record.Add(now); } }

        public List<Pad> List { get { lock (_lock) return _pads.ToList(); } }
        public float[] Now { get { lock (_lock) return (float[])_now.Clone(); } }
        public void StartRecording() { lock (_lock) _record = new List<float[]>(); }
        public List<float[]> Recorded { get { lock (_lock) return _record == null ? new List<float[]>() : _record.ToList(); } }
        public void StopRecording() { lock (_lock) _record = null; }

        /// <summary>Opens every controller anew: Windows reads a calibration only then.</summary>
        public void Reopen() { _reopen = true; }

        public Pad PadOf(int index, out int axis)
        {
            var p = List.First(x => index >= x.FirstAxis && index < x.FirstAxis + x.Axes);
            axis = index - p.FirstAxis;
            return p;
        }

        void Run()
        {
            try
            {
                Sdl.SDL_SetMainReady();
                Sdl.SDL_SetHint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1");
                if (!Sdl.SDL_Init(Sdl.Joystick | Sdl.Gamepad)) { Error = "The controllers could not be read."; return; }
                uint[] known = null;
                int tick = 0;
                while (!_stop)
                {
                    Sdl.SDL_PumpEvents();
                    Sdl.SDL_UpdateJoysticks();
                    bool again = _reopen;
                    if (tick++ % 100 == 0 || again)
                    {
                        if (again) _reopen = false;
                        var ids = Ids();
                        if (again || known == null || !ids.SequenceEqual(known)) { Open(ids); known = ids; _ready.Set(); var c = Changed; if (c != null) c(); }
                    }
                    Read();
                    Thread.Sleep(2);
                }
                foreach (var p in _pads) Sdl.SDL_CloseJoystick(p.Handle);
                Sdl.SDL_Quit();
            }
            catch (Exception ex) { Error = "The controllers could not be read: " + ex.Message; }
            finally { _ready.Set(); }
        }

        static uint[] Ids()
        {
            int n;
            var p = Sdl.SDL_GetJoysticks(out n);
            var ids = new uint[p == IntPtr.Zero ? 0 : n];
            for (int i = 0; i < ids.Length; i++) ids[i] = (uint)Marshal.ReadInt32(p, i * 4);
            if (p != IntPtr.Zero) Sdl.SDL_free(p);
            return ids;
        }

        void Open(uint[] ids)
        {
            foreach (var p in _pads) Sdl.SDL_CloseJoystick(p.Handle);
            var pads = new List<Pad>();
            int first = 0;
            foreach (var id in ids)
            {
                var joy = Sdl.SDL_OpenJoystick(id);
                if (joy == IntPtr.Zero) continue;
                var guid = Sdl.Hex(Sdl.SDL_GetJoystickGUID(joy));
                var name = Marshal.PtrToStringAnsi(Sdl.SDL_GetJoystickName(joy)) ?? "Controller";
                // the same name as VPX's SDLInputHandler makes: equal controllers are numbered in SDL's order
                var pad = new Pad
                {
                    Id = "SDLJoy_" + guid + "_" + (pads.Count(p => p.Id.StartsWith("SDLJoy_" + guid)) + 1), Name = name, SdlId = id, Handle = joy,
                    IsGamepad = Sdl.SDL_IsGamepad(id), Axes = Math.Max(0, Sdl.SDL_GetNumJoystickAxes(joy)), FirstAxis = first,
                    Buttons = Math.Max(0, Sdl.SDL_GetNumJoystickButtons(joy)), Hats = Math.Max(0, Sdl.SDL_GetNumJoystickHats(joy)),
                };
                pad.IsPinscape = name.StartsWith("mjrnet Pinscape Controller") && pad.Axes >= 6;
                first += pad.Axes;
                pads.Add(pad);
            }
            lock (_lock) { _pads = pads; _now = new float[first]; if (_record != null) _record = new List<float[]>(); }
        }

        void Read()
        {
            var now = new float[_now.Length];
            foreach (var p in _pads)
            {
                for (int a = 0; a < p.Axes; a++)
                {
                    float v = now[p.FirstAxis + a] = Sdl.SDL_GetJoystickAxis(p.Handle, a) / 32768f;
                    // a trigger or a stick of a gamepad can be a button; other boards' axes are plungers and nudge sensors
                    if (!p.IsGamepad) continue;
                    AxisButton(p, a, false, v > 0.5f, v > 0.4f);
                    AxisButton(p, a, true, v < -0.5f && _started.Contains(p.Id + a), v < -0.4f);
                    if (v > -0.4f) _started.Add(p.Id + a); // a trigger rests at -1: only one that was elsewhere before counts
                }
                for (int b = 0; b < p.Buttons; b++) Button(p, b, Sdl.SDL_GetJoystickButton(p.Handle, b), "button " + (b + 1));
                for (int h = 0; h < p.Hats; h++)
                {
                    int v = Sdl.SDL_GetJoystickHat(p.Handle, h);
                    Button(p, 0x100 + h * 4, (v & 8) != 0, "pad left");
                    Button(p, 0x101 + h * 4, (v & 2) != 0, "pad right");
                    Button(p, 0x102 + h * 4, (v & 1) != 0, "pad up");
                    Button(p, 0x103 + h * 4, (v & 4) != 0, "pad down");
                }
            }
            lock (_lock) { _now = now; if (_record != null && _record.Count < 20000) _record.Add(now); }
        }

        readonly HashSet<string> _started = new HashSet<string>();

        void Button(Pad p, int id, bool down, string label)
        {
            if (down == p.Down.Contains(id)) return;
            if (down) p.Down.Add(id); else p.Down.Remove(id);
            Presses.Enqueue(new PadPress { Mapping = p.Id + ";" + id, Label = p.Name + ", " + label, Down = down });
        }

        void AxisButton(Pad p, int axis, bool negative, bool press, bool hold)
        {
            int id = axis * 2 + (negative ? 1 : 0);
            bool was = p.AxisDown.Contains(id);
            if (was ? hold : !press) return;
            if (was) p.AxisDown.Remove(id); else p.AxisDown.Add(id);
            Presses.Enqueue(new PadPress
            {
                Mapping = p.Id + ";" + (512 + axis) + (negative ? ";x;-0.500000" : ";o;0.500000"),
                Label = p.Name + ", stick or trigger " + (axis + 1), Down = !was,
            });
        }

        public void Dispose() { _stop = true; if (_thread != null) _thread.Join(2000); }
    }

    /// <summary>
    /// A calibration made in Windows' own "Set up USB game controllers" (joy.cpl). It takes the middle of the range for the resting place,
    /// also for a plunger, which rests at an end: that then reads -1 at rest and 0 when pulled halfway. Windows keeps none unless someone made one.
    /// </summary>
    public static class WindowsCalibration
    {
        const string Root = @"System\CurrentControlSet\Control\MediaProperties\PrivateProperties\DirectInput\";

        /// <summary>The board's key, from the vendor and product in the name SDL gives it; null for another kind of name.</summary>
        public static string KeyOf(string padId)
        {
            var m = Regex.Match(padId ?? "", "^SDLJoy_[0-9a-f]{8}([0-9a-f]{2})([0-9a-f]{2})0000([0-9a-f]{2})([0-9a-f]{2})0000", RegexOptions.IgnoreCase);
            return m.Success ? (Root + "VID_" + m.Groups[2].Value + m.Groups[1].Value + "&PID_" + m.Groups[4].Value + m.Groups[3].Value) + @"\Calibration" : null;
        }

        /// <summary>The keys with calibrated axes; the rest of what Windows keeps there only numbers the controllers.</summary>
        static List<string> Axes(string padId)
        {
            var found = new List<string>();
            var key = KeyOf(padId);
            if (key == null) return found;
            using (var k = Registry.CurrentUser.OpenSubKey(key))
                foreach (var one in k == null ? new string[0] : k.GetSubKeyNames())
                    using (var axes = k.OpenSubKey(one + @"\Type\Axes"))
                        if (axes != null && axes.SubKeyCount > 0) found.Add(key + "\\" + one + @"\Type\Axes");
            return found;
        }

        public static bool Exists(string padId) { return Axes(padId).Count > 0; }

        /// <summary>Clears it, after a copy that a double click puts back.</summary>
        public static void Clear(string padId, string copy)
        {
            var reg = Path.Combine(Environment.SystemDirectory, "reg.exe");
            using (var p = Process.Start(new ProcessStartInfo(reg, "export \"HKCU\\" + KeyOf(padId) + "\" \"" + copy + "\" /y") { UseShellExecute = false, CreateNoWindow = true }))
                if (!p.WaitForExit(10000) || p.ExitCode != 0 || !File.Exists(copy)) throw new IOException("Windows did not make a copy of it first.");
            foreach (var axes in Axes(padId)) Registry.CurrentUser.DeleteSubKeyTree(axes);
        }
    }
}
