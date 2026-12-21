using System.Text;

namespace PinBot.Agent.Discovery;

/// <summary>
/// PinBot's own VPX 10.9 plugin (source in plugin/, GPLv3; built into release builds of pinbot.exe): it tells PinBot
/// which table each game on the VPX wheel is and when it ends (<see cref="Sessions.VpxBridge"/>). PinBot copies it into
/// &lt;VPX 10.9 folder&gt;\plugins\pinbot of every 10.9 setup it knows, when it starts and so after each update, and keeps
/// it current; `pinbot uninstall` removes it. Only VPX 10.9 and later have plugins: nothing is written into an older VPX.
/// VPX scans its plugin folders at every table or wheel session but loads a plugin it doesn't ship with only when its
/// settings file says <c>[Plugin.PinBot] Enable = 1</c> (vpinball src/core/player.cpp: the property's default is off).
/// PinBot writes that line when the entry is missing or blank, never over a value the user set, and only while no VPX
/// runs (VPX saves its settings file when it exits). A VPX that is open may keep the library locked: it is then
/// replaced once that VPX is closed.
/// </summary>
public static class VpxPlugin
{
    public const string FolderName = "pinbot";
    public const string Section = "Plugin.PinBot";
    const string ResourcePrefix = "vpxplugin/";
    static readonly Version MinVersion = new(10, 9);

    /// <summary>The plugin's files built into this pinbot.exe (name → bytes), or null in builds without it (development).</summary>
    public static IReadOnlyDictionary<string, byte[]>? Bundled()
    {
        var asm = typeof(VpxPlugin).Assembly;
        var names = asm.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)).ToList();
        if (!names.Any(n => n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))) return null;
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in names)
        {
            using var s = asm.GetManifestResourceStream(n)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            files[n[ResourcePrefix.Length..]] = ms.ToArray();
        }
        return files;
    }

    /// <summary>The plugin folder of each VPX 10.9+ setup whose exe exists (several exes of one folder share one).</summary>
    public static List<string> Targets(IEnumerable<VpxSetup> setups) => setups
        .Where(s => s.Version is { } v && v >= MinVersion && File.Exists(s.Launch.Exe))
        .Select(s => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(s.Launch.Exe))!, "plugins", FolderName))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public enum Outcome { UpToDate, Installed, Busy, Failed }

    /// <summary>
    /// Puts exactly these files in <paramref name="folder"/>; files already identical are left alone (no write). The
    /// library goes in before plugin.cfg, so VPX never finds a configuration naming a missing library.
    /// </summary>
    public static (Outcome Outcome, string? Detail) Ensure(string folder, IReadOnlyDictionary<string, byte[]> files)
    {
        var order = files.Keys.OrderBy(n => n.Equals("plugin.cfg", StringComparison.OrdinalIgnoreCase) ? 1 : 0).ToList();
        var stale = order.Where(n => !Same(Path.Combine(folder, n), files[n])).ToList();
        if (stale.Count == 0) return (Outcome.UpToDate, null);
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var n in stale)
            {
                var path = Path.Combine(folder, n);
                var tmp = path + ".pinbot-new";
                File.WriteAllBytes(tmp, files[n]);
                try { File.Move(tmp, path, overwrite: true); }
                catch { TryDelete(tmp); throw; }
            }
            return (Outcome.Installed, null);
        }
        // a VPX that is open holds its plugin library: replaced once it is closed
        catch (IOException ex) when (ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)) { return (Outcome.Busy, ex.Message); }
        catch (UnauthorizedAccessException ex) when (File.Exists(Path.Combine(folder, stale[0]))) { return (Outcome.Busy, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (Outcome.Failed, ex.Message); }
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

    /// <summary>Deletes the plugin folder PinBot put there (only its own folder). Null when gone, else why not.</summary>
    public static string? Remove(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.Message; }
    }

    /// <summary>
    /// Installs or updates the plugin in every VPX 10.9 setup; never throws. True when every folder is current (or there
    /// is nothing to do), false when one was in use or failed (try again after a VPX closes).
    /// </summary>
    public static bool EnsureAll(IEnumerable<VpxSetup> setups, IReadOnlyDictionary<string, byte[]>? files = null, Func<bool>? vpxRunning = null)
    {
        var list = setups.ToList();
        var targets = Targets(list);
        if (targets.Count == 0) return true; // no VPX 10.9 or newer here: nothing to do
        files ??= Bundled();
        if (files is null) return true; // a development build carries no plugin
        bool done = true;
        foreach (var folder in targets)
        {
            var (outcome, detail) = Ensure(folder, files);
            switch (outcome)
            {
                case Outcome.Installed: Log.Good($"[vpx] PinBot plugin installed in {folder}: VPX 10.9 tells PinBot each game it plays (from its next table or wheel)"); break;
                case Outcome.Busy: done = false; Log.Info($"[vpx] PinBot plugin in {folder} is updated once that VPX is closed"); break;
                case Outcome.Failed: done = false; Log.Warn($"[vpx] could not install the PinBot plugin in {folder}: {detail}"); break;
            }
        }
        foreach (var ini in SettingsFiles(list))
        {
            var (outcome, detail) = EnsureEnabled(ini, vpxRunning);
            switch (outcome)
            {
                case EnableOutcome.Enabled: Log.Good($"[vpx] PinBot plugin turned on in {ini} ([{Section}] Enable = 1)"); break;
                case EnableOutcome.UserSet: Log.Info($"[vpx] PinBot plugin left as set in {ini} ([{Section}] Enable = {detail})"); break;
                case EnableOutcome.VpxOpen: done = false; Log.Info($"[vpx] PinBot plugin is turned on in {ini} once VPX is closed"); break;
                case EnableOutcome.NoFile: done = false; Log.Info($"[vpx] {ini} doesn't exist yet: PinBot turns its plugin on after VPX first runs"); break;
                case EnableOutcome.Failed: done = false; Log.Warn($"[vpx] could not turn the PinBot plugin on in {ini}: {detail}"); break;
            }
        }
        return done;
    }

    /// <summary>The settings file of each VPX 10.9+ setup that gets the plugin (known for certain; shared ones once).</summary>
    public static List<string> SettingsFiles(IEnumerable<VpxSetup> setups) => setups
        .Where(s => s.Version is { } v && v >= MinVersion && File.Exists(s.Launch.Exe) && s.IniPath is not null)
        .Select(s => Path.GetFullPath(s.IniPath!))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public enum EnableOutcome { AlreadyOn, Enabled, UserSet, VpxOpen, NoFile, Failed }

    static bool AnyVpxRunning() => Native.VpxProcessIds().Count > 0;

    /// <summary>
    /// Sets [Plugin.PinBot] Enable = 1 in this VPX settings file when the entry is missing or blank. A value already
    /// there is the user's (or ours) and stays. Not while a VPX runs: VPX writes its settings back when it exits.
    /// </summary>
    public static (EnableOutcome Outcome, string? Detail) EnsureEnabled(string iniPath, Func<bool>? vpxRunning = null)
    {
        try
        {
            if (!File.Exists(iniPath)) return (EnableOutcome.NoFile, null);
            var (text, _) = ReadText(iniPath);
            var current = EnableValue(text);
            if (current is "1") return (EnableOutcome.AlreadyOn, null);
            if (!string.IsNullOrWhiteSpace(current)) return (EnableOutcome.UserSet, current);
            if ((vpxRunning ?? AnyVpxRunning)()) return (EnableOutcome.VpxOpen, null);
            Rewrite(iniPath, WithEnable);
            return (EnableOutcome.Enabled, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { return (EnableOutcome.Failed, ex.Message); }
    }

    /// <summary>
    /// Takes PinBot's [Plugin.PinBot] section out of this settings file (uninstall). Null when done or nothing to do,
    /// else why not.
    /// </summary>
    public static string? RemoveSetting(string iniPath, Func<bool>? vpxRunning = null)
    {
        try
        {
            if (!File.Exists(iniPath)) return null;
            var (text, _) = ReadText(iniPath);
            if (WithoutSection(text) is null) return null;
            if ((vpxRunning ?? AnyVpxRunning)()) return "VPX is running";
            Rewrite(iniPath, WithoutSection);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { return ex.Message; }
    }

    // ---------------- the settings file, as text: every other line is kept exactly ----------------

    /// <summary>The value of Enable in [Plugin.PinBot]: null when there is no such entry.</summary>
    internal static string? EnableValue(string text)
    {
        var lines = Lines(text, out _);
        var (header, end) = SectionRange(lines);
        if (header < 0) return null;
        for (int i = header + 1; i < end; i++)
            if (KeyValue(lines[i]) is ("Enable", var value)) return value;
        return null;
    }

    /// <summary>The text with Enable = 1 in [Plugin.PinBot] (the section added at the end when missing).</summary>
    internal static string WithEnable(string text)
    {
        var lines = Lines(text, out var nl);
        var (header, end) = SectionRange(lines);
        if (header < 0)
        {
            var add = new StringBuilder(text);
            if (text.Length > 0 && !text.EndsWith('\n')) add.Append(nl);
            if (text.Length > 0) add.Append(nl);
            add.Append('[').Append(Section).Append(']').Append(nl).Append("Enable = 1").Append(nl);
            return add.ToString();
        }
        for (int i = header + 1; i < end; i++)
            if (KeyValue(lines[i]) is ("Enable", _)) { lines[i] = "Enable = 1"; return string.Join(nl, lines); }
        lines.Insert(header + 1, "Enable = 1");
        return string.Join(nl, lines);
    }

    /// <summary>The text without the [Plugin.PinBot] section, or null when it has none.</summary>
    internal static string? WithoutSection(string text)
    {
        var lines = Lines(text, out var nl);
        var (header, end) = SectionRange(lines);
        if (header < 0) return null;
        // the trailing empty element is the file's last line break: keep it when the section was last
        if (end == lines.Count && lines[^1].Length == 0) end--;
        lines.RemoveRange(header, end - header);
        return string.Join(nl, lines);
    }

    static List<string> Lines(string text, out string nl)
    {
        nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
    }

    static (int Header, int End) SectionRange(List<string> lines)
    {
        int header = lines.FindIndex(l => l.Trim() is var t && t.StartsWith('[') && t.EndsWith(']') &&
                                          t[1..^1].Trim().Equals(Section, StringComparison.OrdinalIgnoreCase));
        if (header < 0) return (-1, -1);
        int end = lines.FindIndex(header + 1, l => l.TrimStart().StartsWith('['));
        return (header, end < 0 ? lines.Count : end);
    }

    static (string Key, string Value)? KeyValue(string line)
    {
        var t = line.Trim();
        if (t.Length == 0 || t[0] is ';' or '#') return null;
        var eq = t.IndexOf('=');
        if (eq <= 0) return null;
        var key = t[..eq].Trim();
        return (key.Equals("Enable", StringComparison.OrdinalIgnoreCase) ? "Enable" : key, t[(eq + 1)..].Trim());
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
        catch { TryDelete(tmp); throw; }
    }

    static bool Same(string path, byte[] want)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == want.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(want);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
