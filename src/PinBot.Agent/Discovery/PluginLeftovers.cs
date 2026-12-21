using System.Text;

namespace PinBot.Agent.Discovery;

/// <summary>
/// What PinBot's former VPX plugin left on a VPin, and taking it away. Until December 2026 PinBot put a small plugin
/// of its own into VPX 10.9 (&lt;VPX folder&gt;\plugins\pinbot), turned it on in VPX's settings file
/// (<c>[Plugin.PinBot]</c>), and read what it wrote from a folder of its own (bridge). Since then a game ends when
/// its score file is saved, and nothing of PinBot's is in VPX.
///
/// TO BE DELETED, with its two callers (SessionWatcher.RemovePluginLeftovers and Commands.Uninstall): see
/// docs/DEVELOPMENT.md, "Code with an end date". The running PinBot does this once per VPin: it only starts when the
/// bridge folder is there, and that folder is removed last.
/// </summary>
public static class PluginLeftovers
{
    public const string Section = "Plugin.PinBot";

    static string BridgeDir => Path.Combine(LocalState.Dir, "bridge");

    /// <summary>A PinBot that used the plugin ran here (it made this folder), and not everything it left is gone yet.</summary>
    public static bool MayBeHere => Directory.Exists(BridgeDir);

    /// <summary>
    /// Removes, each once and with one log line: the plugin folder of every VPX found here (only a folder that is
    /// PinBot's own: its plugin.cfg says so), the whole <c>[Plugin.PinBot]</c> section of every VPX settings file found
    /// (PinBot wrote that section and nobody else has one of that name, so it goes whatever its Enable says; nothing
    /// outside it is touched), and in PinBot's own folder the bridge folder and sessions.jsonl. Only while no VPX is
    /// open: VPX holds its plugins and writes its settings file when it closes. A settings file that can't be changed
    /// (read-only, not UTF-8) is tried once and left, with one log line: the section does nothing without the plugin.
    /// True when nothing is left to do.
    /// </summary>
    public static bool Remove(IEnumerable<VpxSetup> setups, Func<bool> noVpx, string? appData = null)
    {
        if (!noVpx()) return false;
        bool done = true;
        var (folders, settings) = Places(setups.ToList(), appData ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        foreach (var folder in folders.Where(Directory.Exists))
        {
            if (!IsOurs(folder)) { Log.Info($"[cleanup] {folder} is not PinBot's plugin: left as it is"); continue; }
            try
            {
                Directory.Delete(folder, recursive: true);
                Log.Info($"[cleanup] removed PinBot's former VPX plugin: {folder}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                done = false;
                if (Told.Add(folder))
                    Log.Warn($"[cleanup] PinBot's former VPX plugin could not be removed from {folder} ({ex.Message}): tried again later, or delete that folder yourself");
            }
        }
        foreach (var ini in settings.Where(File.Exists))
        {
            try
            {
                // most settings files never had the section: those are not read as text at all (one may not be UTF-8)
                if (!Mentions(ini) || WithoutSection(ReadText(ini).Text) is null) continue;
                if (!noVpx()) { done = false; continue; }
                Rewrite(ini, WithoutSection);
                Log.Info($"[cleanup] removed [{Section}] from {ini}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                // tried once and left as it is (read-only, not UTF-8, held by something): the cleanup still finishes
                if (Told.Add(ini))
                    Log.Warn($"[cleanup] [{Section}] could not be removed from {ini} ({ex.Message}): left there. It does nothing without the plugin");
            }
        }
        try
        {
            var sessions = Path.Combine(LocalState.Dir, "sessions.jsonl");
            if (File.Exists(sessions)) { File.Delete(sessions); Log.Info($"[cleanup] removed {sessions} (no longer written)"); }
            if (done && Directory.Exists(BridgeDir)) { Directory.Delete(BridgeDir, recursive: true); Log.Info($"[cleanup] removed {BridgeDir}"); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { done = false; }
        return done;
    }

    /// <summary>
    /// Where the plugin may be: every VPX setup PinBot knows (the ones it installed into came from the same list), the
    /// settings files VPX keeps by default, and whatever VPX's own log says it ran with (its folder and settings file).
    /// </summary>
    internal static (List<string> PluginFolders, List<string> SettingsFiles) Places(IReadOnlyList<VpxSetup> setups, string appData)
    {
        var vpxDirs = setups.Select(s => Path.GetDirectoryName(s.Launch.Exe)).OfType<string>().ToList();
        var settings = setups.Select(s => s.IniPath).OfType<string>().ToList();
        var prefs = Path.Combine(appData, "VPinballX");
        try
        {
            if (Directory.Exists(prefs))
                foreach (var dir in Directory.GetDirectories(prefs)) settings.Add(Path.Combine(dir, "VPinballX.ini"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        foreach (var log in settings.Select(Path.GetDirectoryName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Select(d => Path.Combine(d, "vpinball.log")).ToList())
            foreach (var line in Tail(log))
            {
                // "... Application path: C:\VPX\"  and  "... Settings file was loaded from C:\...\VPinballX.ini" (a table's own is quoted)
                if (After(line, "Application path: ") is { } app) vpxDirs.Add(app);
                else if (After(line, "Settings file was loaded from ") is { } ini && !ini.StartsWith('\'')) settings.Add(ini);
            }
        settings.AddRange(vpxDirs.Select(d => Path.Combine(d, "VPinballX.ini")));
        static List<string> Full(IEnumerable<string> paths) => paths.Where(Path.IsPathRooted)
            .Select(p => { try { return Path.GetFullPath(p).TrimEnd('\\'); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; } })
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return (Full(vpxDirs).Select(d => Path.Combine(d, "plugins", "pinbot")).ToList(), Full(settings));
    }

    static string? After(string line, string marker) =>
        line.IndexOf(marker, StringComparison.Ordinal) is var i and >= 0 ? line[(i + marker.Length)..].Trim() : null;

    /// <summary>The last megabyte of a text file, by line; nothing when it can't be read.</summary>
    static IEnumerable<string> Tail(string path)
    {
        try
        {
            if (!File.Exists(path)) return [];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(-Math.Min(fs.Length, 1024 * 1024), SeekOrigin.End);
            using var reader = new StreamReader(fs);
            return reader.ReadToEnd().Split('\n');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Whether this folder holds PinBot's plugin (its plugin.cfg says id = "PinBot"), so it may be deleted.</summary>
    public static bool IsOurs(string folder)
    {
        try
        {
            var cfg = Path.Combine(folder, "plugin.cfg");
            return File.Exists(cfg) && IniFile.Parse(File.ReadAllText(cfg)).Get("configuration", "id")?.Trim('"', ' ') is "PinBot";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // ---------------- the settings file, as text: every other line is kept exactly ----------------

    /// <summary>The text without the [Plugin.PinBot] section, or null when it has none.</summary>
    internal static string? WithoutSection(string text)
    {
        string nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        int header = lines.FindIndex(l => l.Trim() is var t && t.StartsWith('[') && t.EndsWith(']') &&
                                          t[1..^1].Trim().Equals(Section, StringComparison.OrdinalIgnoreCase));
        if (header < 0) return null;
        int end = lines.FindIndex(header + 1, l => l.TrimStart().StartsWith('['));
        if (end < 0) end = lines.Count;
        // the trailing empty element is the file's last line break: keep it when the section was last
        if (end == lines.Count && lines[^1].Length == 0) end--;
        lines.RemoveRange(header, end - header);
        return string.Join(nl, lines);
    }

    /// <summary>Places a warning was already written about, so a place that keeps failing is named once.</summary>
    static readonly HashSet<string> Told = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the file's bytes hold the section's name at all, in any letter case.</summary>
    static bool Mentions(string path)
    {
        byte[] bytes;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var ms = new MemoryStream()) { fs.CopyTo(ms); bytes = ms.ToArray(); }
        for (int i = 0; i + Section.Length <= bytes.Length; i++)
        {
            int k = 0;
            while (k < Section.Length && (bytes[i + k] | 0x20) == (Section[k] | 0x20) && (char.IsAsciiLetter(Section[k]) || bytes[i + k] == Section[k])) k++;
            if (k == Section.Length) return true;
        }
        return false;
    }

    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The file as UTF-8 text (a file that isn't valid UTF-8 is left alone: DecoderFallbackException).</summary>
    static (string Text, bool Bom) ReadText(string path)
    {
        byte[] bytes;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var ms = new MemoryStream()) { fs.CopyTo(ms); bytes = ms.ToArray(); }
        bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        return (StrictUtf8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)), bom);
    }

    /// <summary>Writes the changed text in full next to the file, then swaps it in: never a half-written settings file.</summary>
    static void Rewrite(string path, Func<string, string?> change)
    {
        var (text, bom) = ReadText(path);
        if (change(text) is not { } changed || changed == text) return;
        var tmp = path + ".pinbot-new";
        var body = StrictUtf8.GetBytes(changed);
        File.WriteAllBytes(tmp, bom ? [0xEF, 0xBB, 0xBF, .. body] : body);
        try { File.Move(tmp, path, overwrite: true); }
        catch
        {
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
