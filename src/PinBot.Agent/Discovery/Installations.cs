using Microsoft.Win32;

namespace PinBot.Agent.Discovery;

/// <summary>Where VPX tables and PinMAME NVRAM may live on this machine. Every path here exists.</summary>
public sealed record Installations(
    IReadOnlyList<string> VpxDirs,
    IReadOnlyList<string> TableDirs,
    IReadOnlyList<string> GlobalNvramDirs,
    IReadOnlyList<string> Notes,
    IReadOnlyDictionary<string, string>? RomAliases = null,
    string? ViewMode = null,
    IReadOnlyList<VpxSetup>? SetupList = null,
    PinMameRegistration? Registration = null)
{
    /// <summary>
    /// Every VPX setup found (exe + settings file), each with the NVRAM folder it uses. A table in a setup's own table
    /// folders uses only that setup's NVRAM folder; <see cref="GlobalNvramDirs"/> stay the candidates for all other tables.
    /// </summary>
    public IReadOnlyList<VpxSetup> Setups => SetupList ?? [];

    /// <summary>Every VPX found here is older than PinBot works with: no table can take part until a newer one is found.</summary>
    public bool OnlyOldVpx => Setups.Count > 0 && Setups.All(s => s.TooOld);

    /// <summary>Every NVRAM folder any table here may use, as far as the VPX setups and the registered VPinMAME say.</summary>
    public IReadOnlyList<string> AllNvramDirs =>
        GlobalNvramDirs.Concat(Setups.Select(s => s.NvramDir).OfType<string>().Where(Directory.Exists))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The view mode VPX plays in here ("desktop", "cabinet", "fss"): which POV of each table is shared.</summary>
    /// <summary>VPMAlias.txt: script ROM name -> real ROM name (PinMAME writes NVRAM under the real name).</summary>
    public IReadOnlyDictionary<string, string> Aliases => RomAliases ?? new Dictionary<string, string>();

    public string ResolveAlias(string rom) => Aliases.TryGetValue(rom, out var real) ? real : rom;

    /// <summary>
    /// VPMAlias.txt lines are "alias,realrom" (several aliases may precede the real ROM, which is always last).
    /// </summary>
    public static Dictionary<string, string> ParseAliases(IEnumerable<string> lines)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#' or '\'') continue;
            var parts = line.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            foreach (var alias in parts[..^1]) map[alias] = parts[^1];
        }
        return map;
    }

    /// <summary>
    /// Cheap, non-recursive probing of conventional locations, the VPinMAME registry settings, VPX's own settings
    /// (its table folders, its last-used table folder) and every VPX seen running here. Nothing is set by hand.
    /// </summary>
    public static Installations Discover(IEnumerable<VpxLaunch>? launches = null)
    {
        var notes = new List<string>();
        var vpx = new List<string>();
        var tables = new List<string>();
        var nvram = new List<string>();

        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            foreach (var rel in ConventionalVpxDirs)
                AddIfVpx(Path.Combine(drive.RootDirectory.FullName, rel), vpx);

        // VPinMAME location from its COM registration; NVRAM dir from its global settings.
        var vpm = VPinMameDir();
        if (vpm != null)
        {
            notes.Add($"VPinMAME registered at {vpm}");
            var parent = Path.GetDirectoryName(vpm);
            if (parent != null) AddIfVpx(parent, vpx);
        }
        else notes.Add("VPinMAME COM registration not found (VPinMAME not installed for this user, or 32/64-bit mismatch)");

        var regNv = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Freeware\Visual PinMame\globals", "nvram_directory", null) as string;
        if (!string.IsNullOrWhiteSpace(regNv))
        {
            var full = vpm != null && !Path.IsPathRooted(regNv) ? Path.GetFullPath(Path.Combine(vpm, regNv)) : regNv;
            AddDir(full, nvram);
            notes.Add($"VPinMAME nvram_directory setting: {regNv}{(Directory.Exists(full) ? "" : " (missing)")}");
        }
        if (vpm != null) AddDir(Path.Combine(vpm, "nvram"), nvram);

        // each VPX setup's NVRAM folder (VPX 10.9 may use its own PinMAME), and its own table folders
        var registration = new PinMameRegistration(vpm, regNv,
            (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Freeware\Visual PinMame\globals", "rompath", null) as string)?.Split(';')[0].Trim());
        var setups = Discovery.VpxSetups.Discover(Dedupe(vpx), launches ?? [], registration,
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        // a VPX seen running or in a shortcut is a VPX folder like any other, wherever it is (a portable one on any drive)
        foreach (var s in setups.Where(s => s.Version is not null && !s.TooOld))
            if (Path.GetDirectoryName(s.Launch.Exe) is { } dir) AddIfVpx(dir, vpx);
        foreach (var v in Dedupe(vpx))
        {
            AddDir(Path.Combine(v, "VPinMAME", "nvram"), nvram);
            AddDir(Path.Combine(v, "PinMAME", "nvram"), nvram);
            AddDir(Path.Combine(v, "Tables"), tables);
        }
        foreach (var s in setups)
            foreach (var t in s.TableDirs)
            {
                if (Directory.Exists(t)) AddDir(t, tables);
                else notes.Add($"table folder of {s.Launch.Exe} does not exist: {t}");
            }

        var lastDir = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Visual Pinball\VP10\RecentDir", "LoadDir", null) as string
                      ?? IniValue(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VPinballX", "VPinballX.ini"), "LoadDir");
        if (!string.IsNullOrWhiteSpace(lastDir)) AddDir(lastDir.Trim(), tables);

        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var aliasFiles = (vpm is null ? Array.Empty<string>() : [Path.Combine(vpm, "VPMAlias.txt")])
            .Concat(vpx.SelectMany(v => new[] { Path.Combine(v, "VPinMAME", "VPMAlias.txt"), Path.Combine(v, "PinMAME", "VPMAlias.txt") }))
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists);
        foreach (var f in aliasFiles)
        {
            var parsed = ParseAliases(File.ReadLines(f));
            foreach (var (k, v) in parsed) aliases[k] = v;
            notes.Add($"ROM aliases: {parsed.Count} from {f}");
        }

        if (vpx.Count == 0) notes.Add("no VPX found yet: start a table in VPX 10.9 once, and PinBot finds it");
        if (tables.Count == 0) notes.Add("no table folder found yet: start a table in VPX 10.9 once, or name your table folders in VPX's own settings");
        var distinctNvram = Dedupe(nvram);
        if (distinctNvram.Count > 1) notes.Add($"{distinctNvram.Count} global NVRAM folders exist; the active one per ROM is confirmed by a game");
        var mode = Pov.FindMode(setups.Where(s => !s.TooOld).Select(s => s.IniPath).OfType<string>(), vpx);
        notes.Add($"VPX view mode: {mode ?? "unknown (no VPinballX.ini found)"}");
        return new(Dedupe(vpx), Dedupe(tables), Dedupe(nvram), notes, aliases, mode, setups, registration);
    }

    static readonly string[] ConventionalVpxDirs =
    [
        @"vPinball\VisualPinball", @"Visual Pinball", @"VisualPinball", @"vPinball",
        @"Games\Visual Pinball", @"Games\VisualPinball", @"Pinball\Visual Pinball", @"Pinball\VisualPinball",
        @"Program Files\Visual Pinball", @"Program Files (x86)\Visual Pinball",
    ];

    static void AddIfVpx(string dir, List<string> vpx)
    {
        if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "VPinball*.exe").Any()) AddDir(dir, vpx);
    }

    static string? VPinMameDir()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var hkcr = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view);
            var clsid = hkcr.OpenSubKey(@"VPinMAME.Controller\CLSID")?.GetValue(null) as string;
            if (clsid == null) continue;
            var dll = hkcr.OpenSubKey($@"CLSID\{clsid}\InprocServer32")?.GetValue(null) as string;
            if (dll != null && File.Exists(dll)) return Path.GetDirectoryName(dll);
        }
        return null;
    }

    static string? IniValue(string path, string key)
    {
        if (!File.Exists(path)) return null;
        foreach (var line in File.ReadLines(path))
        {
            var i = line.IndexOf('=');
            if (i > 0 && line[..i].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                return line[(i + 1)..].Trim();
        }
        return null;
    }

    static void AddDir(string dir, List<string> list)
    {
        if (Directory.Exists(dir)) list.Add(Path.GetFullPath(dir).TrimEnd('\\'));
    }

    static List<string> Dedupe(List<string> l) => l.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
