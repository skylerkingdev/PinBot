using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PinBot.Contracts;

namespace PinBot.Agent.Discovery;

/// <summary>
/// /pinbot setup (Frame): a frame around the score display of dot matrix games in VPX 10.9 (docs/VPIN.md). VPX's Nixie
/// plugin looks for a layout beside the table, then in its LayoutFolder setting, then among its own; the first place
/// that has any for the screen counts, alone. So PinBot keeps a folder of its own with everything VPX brings, the dot
/// matrix layouts with the frame drawn around them, and names that folder in the setting. VPX's own files stay as they
/// are, and a layout folder the VPin has already gives way only when its owner says so. A table of the library that brings
/// a layout of its own gets the frame there (<see cref="Library.LibraryFrames"/>); one the member put beside a table stays.
/// </summary>
public static partial class ScoreFrame
{
    public const string On = "on", Off = "off";
    public const string PictureName = "dmd-frame.png";
    const string Section = "Plugin.Nixie", Key = "LayoutFolder";

    // the picture's size, and the window in it
    const int Width = 1366, Height = 768;
    const double Left = 54, Top = 185, WindowWidth = 1258, WindowHeight = 398;

    public static string Folder => Path.Combine(LocalState.Dir, "frame");

    static bool IsOurs(string? folder) => folder is { Length: > 0 } && Path.IsPathRooted(folder)
        && Path.GetFullPath(folder).TrimEnd('\\').Equals(Path.GetFullPath(Folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    static List<VpxSetup> WithSettings(IEnumerable<VpxSetup> setups) =>
        [.. setups.Where(s => s.Version is not null && !s.TooOld && s.IniPath is { } ini && File.Exists(ini)).DistinctBy(s => s.IniPath, StringComparer.OrdinalIgnoreCase)];

    static bool Named(VpxSetup s) => IsOurs(IniFile.Read(s.IniPath!)?.Get(Section, Key));

    /// <summary>
    /// Turns the frame on or off when <paramref name="asked"/>, else keeps one that is on up to date (VPX may have been
    /// updated since; taken out of VPX's settings by hand, it stays off). Returns how it is now:
    /// <see cref="On"/>, <see cref="Off"/>, or why it can't be on. A layout folder of the member's own gives way only to
    /// <paramref name="replace"/>, and only in VPX's settings: turned off, VPX uses it again. Null while a VPX runs: it writes its settings when it closes.
    /// </summary>
    public static string? Apply(bool wanted, bool asked, IReadOnlyList<VpxSetup> setups, Func<bool> noVpx, bool replace = false)
    {
        var here = WithSettings(setups);
        if (!noVpx()) return null;
        if (!wanted)
        {
            var theirs = LocalState.Load().FrameBefore;
            foreach (var s in here.Where(Named)) IniFile.Change(s.IniPath!, text => WithFolder(text, theirs.GetValueOrDefault(s.IniPath!, "")));
            if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
            return Off;
        }
        if (!asked && here.TrueForAll(s => IniFile.Read(s.IniPath!) is not null and var ini && !IsOurs(ini.Get(Section, Key)))) return here.Count == 0 ? On : Off; // none: its drive is away
        if (here.Count == 0) return "PinBot found no VPX 10.9 that has been started once";
        foreach (var s in asked ? here : [])
            if (Problem(IniFile.Read(s.IniPath!), replace) is { } problem) return problem;
        var layouts = LayoutsOf(here[0]);
        if (!Directory.Exists(layouts)) return "its VPX has no score display layouts to put a frame around";
        Fill(layouts);
        if (!noVpx()) return null;
        if (!asked) return On;
        var others = here.Where(s => !Named(s)).ToList();
        // what was there is written down first: turned off, it comes back
        var before = others.ToDictionary(o => o.IniPath!, o => (IniFile.Read(o.IniPath!) ?? throw new IOException("PinBot can't read VPX's settings")).Get(Section, Key) ?? "");
        LocalState.Update(s => { foreach (var (path, folder) in before) s.FrameBefore[path] = folder; });
        foreach (var s in others) IniFile.Change(s.IniPath!, text => WithFolder(text, Folder));
        return On;
    }

    internal static string? Problem(IniFile? ini, bool replace = false)
    {
        if (ini is null) return "PinBot can't read VPX's settings";
        if (!VpxSetups.PluginEnabled(ini.Get(Section, "Enable"))) return "VPX's score display plugin (Nixie) is turned off";
        // the frame is never stretched: on a wide, low screen it would only make the scores small
        double Size(string name) => double.TryParse(ini.Get("ScoreView", name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
        var (w, h) = (Size("ScoreViewWidth"), Size("ScoreViewHeight"));
        if (w > 0 && h > 0 && w / h > 2.2) return "its score display screen is too wide for the frame";
        // last: only what the member can say yes to is asked
        return !replace && ini.Get(Section, Key) is { Length: > 0 } folder && !IsOurs(folder) ? FrameReport.Own : null;
    }

    static string LayoutsOf(VpxSetup s) => Path.Combine(Path.GetDirectoryName(s.Launch.Exe)!, "plugins", "nixie", "layouts");

    // ---------------- PinBot's layout folder ----------------

    /// <summary>VPX's own layouts with the frame around the dot matrix ones, and the pictures they name. Writes only what differs.</summary>
    static void Fill(string layouts)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { [PictureName] = Picture() };
        foreach (var nix in Directory.GetFiles(layouts, "*.nix"))
        {
            var text = File.ReadAllText(nix);
            files[Path.GetFileName(nix)] = Encoding.UTF8.GetBytes(Framed(text) ?? text);
            foreach (var name in PicturesIn(text))
                if (File.Exists(Path.Combine(layouts, name))) files[name] = File.ReadAllBytes(Path.Combine(layouts, name));
        }
        Directory.CreateDirectory(Folder);
        foreach (var old in Directory.GetFiles(Folder).Where(f => !files.ContainsKey(Path.GetFileName(f)))) File.Delete(old);
        foreach (var (name, content) in files) Put(Path.Combine(Folder, name), content);
    }

    static byte[] Picture()
    {
        using var s = typeof(ScoreFrame).Assembly.GetManifestResourceStream(PictureName)!;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    static void Put(string path, byte[] content)
    {
        if (File.Exists(path) && new FileInfo(path).Length == content.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(content)) return;
        var tmp = path + ".pinbot-new";
        File.WriteAllBytes(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }

    [GeneratedRegex(@"^\s*Image:\s*(?:\./)?([^/\\:\r\n]+\.(?:png|webp|jpe?g))\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex ImageLine();

    /// <summary>The pictures a layout names that lie beside it.</summary>
    internal static List<string> PicturesIn(string layout) => [.. ImageLine().Matches(layout).Select(m => m.Groups[1].Value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)];

    [GeneratedRegex(@"^([ \t]*)Width:[^\r\n]*", RegexOptions.Multiline)]
    private static partial Regex WidthLine();
    [GeneratedRegex(@"^([ \t]*)Height:[^\r\n]*", RegexOptions.Multiline)]
    private static partial Regex HeightLine();
    [GeneratedRegex(@"^([ \t]*)- DMD:[ \t]*$", RegexOptions.Multiline)]
    private static partial Regex DmdLine();
    [GeneratedRegex(@"^([ \t]*)Rect:[^\r\n]*", RegexOptions.Multiline)]
    private static partial Regex RectLine();
    [GeneratedRegex(@"^[ \t]*Size:\s*\[\s*(\d+)\s*,\s*(\d+)\s*\]", RegexOptions.Multiline)]
    private static partial Regex SizeLine();
    /// <summary>A picture with everything that belongs to it (the lines further in than it).</summary>
    [GeneratedRegex(@"^([ \t]*)- Picture:[ \t]*\n(?:\1[ \t]+[^\n]*\n)*", RegexOptions.Multiline)]
    private static partial Regex PictureBlock();
    [GeneratedRegex(@"^([ \t]*Image:[ \t]*)(\S[^\n]*?)[ \t]*$", RegexOptions.Multiline)]
    private static partial Regex AnyImage();

    /// <summary>
    /// The layout a table of the library brings, with PinBot's frame in place of whatever pictures it had around its
    /// display; null when it is not one dot matrix alone. It lies beside its table, so it names the pictures by their
    /// full path.
    /// </summary>
    public static string? ForTable(string layout)
    {
        if (Framed(PictureBlock().Replace(layout.Replace("\r\n", "\n"), "")) is not { } framed) return null;
        return AnyImage().Replace(framed, m =>
        {
            var here = Path.Combine(Folder, m.Groups[2].Value.Split('/', '\\')[^1]);
            return File.Exists(here) ? m.Groups[1].Value + here.Replace('\\', '/') : m.Value;
        });
    }

    /// <summary>A layout of one dot matrix display alone, with the frame around it; null for any other.</summary>
    internal static string? Framed(string layout)
    {
        var text = layout.Replace("\r\n", "\n");
        if (WidthLine().Count(text) != 1 || HeightLine().Count(text) != 1 || DmdLine().Count(text) != 1 || RectLine().Matches(text) is not [var place]
            || SizeLine().Matches(text) is not [var size] || text.Contains("- SegDisplay:", StringComparison.Ordinal) || text.Contains("- Screen:", StringComparison.Ordinal)
            || text.Contains("- Picture:", StringComparison.Ordinal)) return null;
        var (w, h) = (int.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(size.Groups[2].Value, CultureInfo.InvariantCulture));
        if (w == 0 || h == 0) return null;
        // across the whole window; as high as the window when the dots stay close to round, else at their own height
        var own = WindowWidth * h / w;
        var high = own * 1.3 >= WindowHeight ? WindowHeight : own;
        var rect = string.Create(CultureInfo.InvariantCulture, $"Rect: [{Left:0.##},{Top + (WindowHeight - high) / 2:0.##},{WindowWidth:0.##},{high:0.##}]");
        var inner = place.Groups[1].Value; // as far in as the display's own lines, in tabs or spaces as they are
        text = WidthLine().Replace(text, $"${{1}}Width: {Width}");
        text = HeightLine().Replace(text, $"${{1}}Height: {Height}");
        text = RectLine().Replace(text, "${1}" + rect);
        return DmdLine().Replace(text, m =>
            $"{m.Groups[1].Value}- Picture:\n{inner}Rect: [0,0,{Width},{Height}]\n{inner}Image: ./{PictureName}\n{m.Value}");
    }
    // ---------------- the setting ----------------

    /// <summary>The settings text with this layout folder; every other line is kept exactly.</summary>
    internal static string WithFolder(string text, string folder)
    {
        var nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var line = $"{Key} = {folder}";
        int header = lines.FindIndex(l => l.Trim() is var t && t.StartsWith('[') && t.EndsWith(']') && t[1..^1].Trim().Equals(Section, StringComparison.OrdinalIgnoreCase));
        if (header < 0)
        {
            if (lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            lines.AddRange(["", $"[{Section}]", line, ""]);
            return string.Join(nl, lines);
        }
        int end = lines.FindIndex(header + 1, l => l.TrimStart().StartsWith('['));
        if (end < 0) end = lines.Count;
        bool Names(string l) => l.IndexOf('=') is var eq and > 0 && l[..eq].Trim().Equals(Key, StringComparison.OrdinalIgnoreCase);
        // in its own place; VPX reads the last one when a name is there twice, so none but this may stay
        int at = lines.FindIndex(header + 1, end - header - 1, Names);
        for (int i = end - 1; i > header; i--) if (Names(lines[i])) lines.RemoveAt(i);
        lines.Insert(at < 0 ? header + 1 : at, line);
        return string.Join(nl, lines);
    }
}
