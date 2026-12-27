using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PinBot.Agent.Discovery;

/// <summary>
/// "Set up my controls" in the Start menu (docs/VPIN.md): a small program of its own (src/PinBot.Controls) that asks for
/// the buttons, the plunger and the nudge, and writes them into VPX's settings. PinBot only carries it, tells it where
/// VPX is and opens it when asked: nothing else of PinBot needs it, and it works without PinBot.
/// </summary>
static class ControlSetup
{
    internal const string Resource = "controls.exe";
    /// <summary>The controller library VPX itself brings. The helper reads with it, so controllers get the names VPX gives them.</summary>
    internal const string Sdl = "SDL364.dll";

    /// <summary>
    /// The VPX to set up: 10.9 (another version keeps its controls in another way) with a settings file. With several,
    /// the one whose settings were saved last, which is the one in use. Null: the helper asks where VPX is.
    /// </summary>
    internal static VpxSetup? Pick(IEnumerable<VpxSetup> setups) => setups
        .Where(s => s.Version is { Major: 10, Minor: 9 } && File.Exists(s.IniPath) && File.Exists(Path.Combine(Path.GetDirectoryName(s.Launch.Exe)!, Sdl)))
        .OrderByDescending(s => File.GetLastWriteTimeUtc(s.IniPath!)).FirstOrDefault();

    /// <summary>Puts the helper in <paramref name="dir"/>, unless this very one is there already.</summary>
    internal static string Unpack(string dir)
    {
        using var resource = typeof(ControlSetup).Assembly.GetManifestResourceStream(Resource)!;
        var bytes = new byte[resource.Length];
        resource.ReadExactly(bytes);
        var exe = Path.Combine(dir, "Set up my controls.exe");
        if (File.Exists(exe) && File.ReadAllBytes(exe).AsSpan().SequenceEqual(bytes)) return exe;
        Directory.CreateDirectory(dir);
        try { File.WriteAllBytes(exe, bytes); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && File.Exists(exe)) { } // an earlier one is open: that one then
        return exe;
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int MessageBox(nint owner, string text, string title, uint kind);

    public static int Open(IReadOnlyList<VpxSetup> setups)
    {
        try { Start(setups); }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            Log.Error($"Set up my controls could not be opened: {ex.Message}");
            MessageBox(0, $"This could not be opened. Your virus scanner may have stopped it.\n\n{ex.Message}", "Set up my controls", 0x30); // PinBot's own window is minimized here
            return 1;
        }
        return 0;
    }

    static void Start(IReadOnlyList<VpxSetup> setups)
    {
        var start = new ProcessStartInfo(Unpack(Path.Combine(LocalState.Dir, "controls"))) { UseShellExecute = false };
        if (Pick(setups) is { } vpx)
            foreach (var a in new[] { "--vpx", Path.GetDirectoryName(vpx.Launch.Exe)!, "--ini", vpx.IniPath! }) start.ArgumentList.Add(a);
        Process.Start(start)?.Dispose();
    }
}
