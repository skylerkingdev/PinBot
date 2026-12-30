using System.Text;
using System.Diagnostics;
using System.Reflection;

namespace PinBot.Agent.Discovery;

/// <summary>
/// How a VPX was (or would be) started: its exe and the command-line options that choose its settings file. Two VPX
/// installs on one PC (each with its own settings file and PinMAME folder) differ only here.
/// </summary>
public sealed record VpxLaunch(string Exe, string? PrefPath = null, string? Ini = null)
{
    public bool SameAs(VpxLaunch o) => Eq(Exe, o.Exe) && Eq(PrefPath, o.PrefPath) && Eq(Ini, o.Ini);

    static bool Eq(string? a, string? b) => string.Equals(a?.TrimEnd('\\'), b?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    public override string ToString() =>
        Exe + (PrefPath is null ? "" : $" -PrefPath \"{PrefPath}\"") + (Ini is null ? "" : $" -Ini \"{Ini}\"");

    /// <summary>
    /// The launch from a VPX command line, e.g. <c>"C:\VPX\VPinballX_BGFX64.exe" -PrefPath "C:\VPX\prefs"</c>.
    /// <paramref name="exe"/> (the process's own image path) wins over the command line's first word, which may be relative.
    /// </summary>
    public static VpxLaunch? FromCommandLine(string? cmd, string? exe = null)
    {
        var args = string.IsNullOrWhiteSpace(cmd) ? [] : Sessions.SessionWatcher.SplitArgs(cmd).ToList();
        exe ??= args.Count > 0 && Path.IsPathRooted(args[0]) ? args[0] : null;
        if (exe is null) return null;
        return FromArgs(exe, args.Skip(1));
    }

    /// <summary>The launch of <paramref name="exe"/> with these arguments (VPX options are case-insensitive, "-" or "/").</summary>
    public static VpxLaunch FromArgs(string exe, IEnumerable<string> args)
    {
        string? pref = null, ini = null;
        var list = args.ToList();
        for (int i = 0; i < list.Count - 1; i++)
        {
            var a = list[i];
            if (a.Length < 2 || a[0] is not ('-' or '/')) continue;
            if (a[1..].Equals("PrefPath", StringComparison.OrdinalIgnoreCase)) pref = list[++i];
            else if (a[1..].Equals("Ini", StringComparison.OrdinalIgnoreCase)) ini = list[++i];
        }
        return new(Full(exe)!, Full(pref), Full(ini));
    }

    static string? Full(string? p) => p is null ? null : Path.IsPathRooted(p) ? Path.GetFullPath(p).TrimEnd('\\') : p;
}

/// <summary>Where the registered VPinMAME keeps its files (COM registration and HKCU\Software\Freeware\Visual PinMame\globals).</summary>
/// <param name="VpmDir">folder of the registered VPinMAME DLL</param>
/// <param name="NvramDirectory">the <c>nvram_directory</c> setting as written</param>
/// <param name="FirstRomPath">the first folder of the <c>rompath</c> setting</param>
public sealed record PinMameRegistration(string? VpmDir, string? NvramDirectory = null, string? FirstRomPath = null)
{
    /// <summary>The PinMAME folder VPX 10.9's plugin falls back to: the registered DLL's folder, else the parent of the first ROM path.</summary>
    public string? BaseDir => VpmDir ?? (FirstRomPath is { Length: > 0 } r && Path.IsPathRooted(r) ? Path.GetDirectoryName(r.TrimEnd('\\')) : null);

    /// <summary>Where the registered VPinMAME writes NVRAM: <c>nvram_directory</c> if set, else &lt;base&gt;\nvram.</summary>
    public string? NvramDir =>
        !string.IsNullOrWhiteSpace(NvramDirectory)
            ? (BaseDir != null && !Path.IsPathRooted(NvramDirectory) ? Path.GetFullPath(Path.Combine(BaseDir, NvramDirectory)) : NvramDirectory.TrimEnd('\\'))
            : BaseDir is null ? null : Path.Combine(BaseDir, "nvram");

    /// <summary>Where the registered VPinMAME looks for ROMs first: the first folder of <c>rompath</c>, else &lt;base&gt;\roms.</summary>
    public string? RomsDir =>
        !string.IsNullOrWhiteSpace(FirstRomPath)
            ? (Path.IsPathRooted(FirstRomPath) ? FirstRomPath.TrimEnd('\\') : VpmDir is null ? null : Path.GetFullPath(Path.Combine(VpmDir, FirstRomPath)))
            : BaseDir is null ? null : Path.Combine(BaseDir, "roms");
}

/// <summary>
/// One way VPX runs on this PC and the NVRAM folder its tables use. VPX 10.9 (vpinball master FileLocator.cpp,
/// VPApp.cpp, plugins/pinmame/PinMAMEPlugin.cpp): the settings file is <c>-Ini FILE</c>, else
/// <c>&lt;-PrefPath DIR or %APPDATA%\VPinballX\10.9&gt;\VPinballX.ini</c> (or a VPinballX.ini next to the exe when that one is
/// missing). Its PinMAME plugin ([Plugin.PinMAME] Enable, on unless set to 0/false) takes PinMAME from the table's own
/// <c>pinmame</c> folder (if it has <c>roms</c>), else <c>PinMAMEPath</c>, else the registered VPinMAME, and writes
/// NVRAM to &lt;that&gt;\nvram (the registry's nvram_directory only in the last case). With the plugin off, VPX uses
/// the registered VPinMAME. A VPX before 10.9 is not supported: its setup only says so.
/// </summary>
/// <param name="TableDirs">the setup's own table folders ([Frontend] TableFolders): tables there use only its NVRAM folder</param>
/// <param name="Problem">why the NVRAM folder is not known for certain (then nothing is written for its tables)</param>
/// <param name="PinMameDir">the PinMAME folder this setup uses (its altcolor folder is in it), when known</param>
/// <param name="RomsDir">where that PinMAME looks for ROMs first, when known</param>
/// <param name="NoPinMame">the plugin has no PinMAME folder to fall back to at all (PinMAMEPath empty, no VPinMAME
/// registered and none of its settings left): a table of this setup can only run from a pinmame folder of its own</param>
public sealed record VpxSetup(
    VpxLaunch Launch, Version? Version, string? IniPath, bool UsesPlugin, string? NvramDir, string NvramSource,
    IReadOnlyList<string> TableDirs, string? Problem, string? PinMameDir = null, string? RomsDir = null, bool NoPinMame = false)
{
    public bool Certain => Problem is null && NvramDir is not null;

    /// <summary>The PinMAME of this VPX's own plugin (it need not be there).</summary>
    public string PluginDll => Path.Combine(Path.GetDirectoryName(Launch.Exe) ?? "", "plugins", "pinmame", "pinmame64.dll");

    /// <summary>A VPX before 10.9: PinBot reads nothing from its games and writes nothing for it.</summary>
    public bool TooOld => Version is not null && Version < VpxSetups.Needed;

    public string VersionText => Version is null ? "?" : $"{Version.Major}.{Version.Minor}.{Math.Max(0, Version.Build)}";

    /// <summary>Whether <paramref name="vpxPath"/> lies in one of this setup's own table folders.</summary>
    public bool Claims(string vpxPath) => TableDirs.Any(d => VpxSetups.IsUnder(vpxPath, d));

    /// <summary>
    /// The NVRAM folder this setup uses for that table, or null when it is not certain. With the PinMAME plugin, a table
    /// that has its own <c>pinmame</c> folder (with <c>roms</c>) runs from that folder alone: the plugin looks there
    /// first and then asks for nothing else (PinMAMEPlugin.cpp, the controller's CreateObject), so its folder is certain
    /// whatever the setup would fall back to. A <see cref="Problem"/> of a setup with the plugin is only ever about that
    /// fallback (PinMAMEPath empty and no VPinMAME registered, or a relative PinMAMEPath): it holds for tables without
    /// a pinmame folder of their own, and for no others.
    /// </summary>
    public string? NvramFor(string? vpxPath)
    {
        if (UsesPlugin && vpxPath != null && VpxSetups.TableLocalNvram(vpxPath) is { } local) return local;
        return Certain ? NvramDir : null;
    }
}

public static class VpxSetups
{
    /// <summary>The oldest VPX PinBot works with.</summary>
    public static readonly Version Needed = new(10, 9);

    /// <summary>What PinBot says wherever an older VPX is all it finds: the same words everywhere.</summary>
    public const string NeedsNewerVpx = "PinBot needs VPX 10.9 or newer. Install VPX 10.9 and start a table with it once; PinBot finds it by itself";

    /// <summary>In a setup's problem when it keeps scores with an installed VPinMAME and there is none.</summary>
    public const string NotRegistered = "VPinMAME is not registered";

    /// <summary>Works out a launch's settings file and NVRAM folder. Reads only that settings file.</summary>
    public static VpxSetup Resolve(VpxLaunch launch, Version? version, PinMameRegistration reg, string appData)
    {
        // VPinMAME is not registered, and what its leftover settings point at is not there: no place at all
        var registeredNvram = reg.VpmDir is null && reg.NvramDir is { } left && !Directory.Exists(left) ? null : reg.NvramDir;
        VpxSetup Registered(Version? v, string? ini, IReadOnlyList<string> tables, string why) =>
            new(launch, v, ini, false, registeredNvram, $"registered VPinMAME ({why})", tables, registeredNvram is null ? NotRegistered + " for this user" : null,
                reg.BaseDir, reg.RomsDir);

        if (version is null) return new(launch, null, null, false, null, "", [], $"cannot read the version of {launch.Exe}");
        if (version < Needed) return new(launch, version, null, false, null, "", [], $"this VPX is too old: {NeedsNewerVpx}");

        var (iniPath, iniProblem) = SettingsFile(launch, version, appData);
        if (iniPath is null) return new(launch, version, null, false, null, "", [], iniProblem);
        var ini = IniFile.Read(iniPath);
        if (ini is null) return new(launch, version, iniPath, false, null, "", [], $"cannot read {iniPath}");

        var tables = (ini.Get("Frontend", "TableFolders") ?? "")
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathRooted).Select(d => Path.GetFullPath(d).TrimEnd('\\')).ToList();
        if (!PluginEnabled(ini.Get("Plugin.PinMAME", "Enable"))) return Registered(version, iniPath, tables, "PinMAME plugin disabled");

        var path = ini.Get("Plugin.PinMAME", "PinMAMEPath");
        if (string.IsNullOrWhiteSpace(path))
            return new(launch, version, iniPath, true, registeredNvram, "PinMAME plugin; PinMAMEPath empty: registered VPinMAME", tables,
                registeredNvram is null ? "PinMAMEPath is empty and " + NotRegistered : null, reg.BaseDir, reg.RomsDir,
                NoPinMame: registeredNvram is null && reg.BaseDir is null);
        if (!Path.IsPathRooted(path))
            return new(launch, version, iniPath, true, null, "", tables, $"PinMAMEPath '{path}' is relative: its folder depends on how VPX was started");
        var pinmame = Path.GetFullPath(path).TrimEnd('\\');
        return new(launch, version, iniPath, true, Path.Combine(pinmame, "nvram"), "PinMAME plugin, PinMAMEPath", tables, null, pinmame, Path.Combine(pinmame, "roms"));
    }

    /// <summary>The settings file VPX 10.9+ reads for this launch, or why it can't be told.</summary>
    internal static (string? Path, string? Problem) SettingsFile(VpxLaunch launch, Version version, string appData)
    {
        if (launch.Ini is { } ini)
            return Path.IsPathRooted(ini) ? (ini, null) : (null, $"-Ini '{ini}' is relative: its file depends on how VPX was started");
        string pref;
        if (launch.PrefPath is { } p)
        {
            if (!Path.IsPathRooted(p)) return (null, $"-PrefPath '{p}' is relative: its folder depends on how VPX was started");
            pref = p;
        }
        else pref = Path.Combine(appData, "VPinballX", $"{version.Major}.{version.Minor}");
        var prefIni = Path.Combine(pref, "VPinballX.ini");
        var exeIni = Path.Combine(Path.GetDirectoryName(launch.Exe) ?? "", "VPinballX.ini");
        // VPX uses a VPinballX.ini next to the exe only while the preferences folder has none (it creates that one otherwise)
        return (!File.Exists(prefIni) && File.Exists(exeIni) ? exeIni : prefIni, null);
    }

    /// <summary>[Plugin.PinMAME] Enable as VPX reads it: an integer (0 = off), true/false, anything else (or empty) = the default, on.</summary>
    internal static bool PluginEnabled(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v)) return true;
        if (int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var i)) return i != 0;
        if (v.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (v.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>A table's own PinMAME (&lt;table folder&gt;\pinmame with a roms folder): its NVRAM folder, which VPX 10.9's plugin prefers.</summary>
    public static string? TableLocalNvram(string vpxPath)
    {
        var dir = Path.GetDirectoryName(vpxPath);
        if (dir is null || !Directory.Exists(Path.Combine(dir, "pinmame", "roms"))) return null;
        return Path.Combine(dir, "pinmame", "nvram");
    }

    public static Version? ExeVersion(string exe)
    {
        try
        {
            if (!File.Exists(exe)) return null;
            var v = FileVersionInfo.GetVersionInfo(exe);
            return v.FileMajorPart == 0 ? null : new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool IsUnder(string path, string dir)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Every VPX setup in evidence: launches seen running (remembered), VPX shortcuts (Startup, Start menu, desktop), and
    /// each VPinballX*.exe in the known VPX folders started plainly. Several exes sharing one setup are listed once each.
    /// </summary>
    public static List<VpxSetup> Discover(IEnumerable<string> vpxDirs, IEnumerable<VpxLaunch> remembered, PinMameRegistration reg, string appData)
    {
        var launches = new List<VpxLaunch>();
        void Add(VpxLaunch l) { if (!launches.Any(x => x.SameAs(l))) launches.Add(l); }
        foreach (var l in StillInUse(remembered.ToList(), l => ExeVersion(l.Exe), appData)) Add(l);
        foreach (var l in ShortcutLaunches()) Add(l);
        foreach (var dir in vpxDirs)
        {
            IEnumerable<string> exes;
            try { exes = Directory.EnumerateFiles(dir, "VPinballX*.exe").OrderBy(e => e, StringComparer.OrdinalIgnoreCase).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var exe in exes) Add(new VpxLaunch(Path.GetFullPath(exe)));
        }
        return launches.Where(l => File.Exists(l.Exe)).Select(l => Resolve(l, ExeVersion(l.Exe), reg, appData)).ToList();
    }

    /// <summary>
    /// The launches seen running that still count. One whose settings file is gone, while the same VPX exe has also
    /// been seen running with a settings file that is there, is a setup nobody uses any more (its preferences folder
    /// was removed, and VPX runs without it): it is left out, so nothing waits for a file that will never exist.
    /// Worked out from the files as they are now each time, so a setup whose file comes back counts again.
    /// </summary>
    internal static List<VpxLaunch> StillInUse(IReadOnlyList<VpxLaunch> seen, Func<VpxLaunch, Version?> version, string appData)
    {
        bool HasSettings(VpxLaunch l) => version(l) is { } v && v >= Needed && SettingsFile(l, v, appData).Path is { } ini && File.Exists(ini);
        var has = seen.Select(HasSettings).ToList();
        return seen.Where((l, i) => has[i] || !seen.Where((o, k) => k != i && has[k] && string.Equals(o.Exe, l.Exe, StringComparison.OrdinalIgnoreCase)).Any()).ToList();
    }

    /// <summary>VPX launches in Windows shortcuts: a frontend set up to start VPX with its own settings shows up here.</summary>
    static List<VpxLaunch> ShortcutLaunches()
    {
        var found = new List<VpxLaunch>();
        var folders = new[]
        {
            Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup, Environment.SpecialFolder.Programs,
            Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory,
        }.Select(Environment.GetFolderPath).Where(d => d.Length > 0 && Directory.Exists(d)).Distinct(StringComparer.OrdinalIgnoreCase);
        object? shell = null;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null) return found;
            shell = Activator.CreateInstance(type);
            foreach (var folder in folders)
                foreach (var lnk in Directory.EnumerateFiles(folder, "*.lnk", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true }))
                {
                    try
                    {
                        var link = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [lnk])!;
                        var target = link.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, link, null) as string;
                        var args = link.GetType().InvokeMember("Arguments", BindingFlags.GetProperty, null, link, null) as string;
                        System.Runtime.InteropServices.Marshal.ReleaseComObject(link);
                        if (target is null || !Path.GetFileName(target).StartsWith("VPinballX", StringComparison.OrdinalIgnoreCase)
                            || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                        found.Add(VpxLaunch.FromArgs(target, Sessions.SessionWatcher.SplitArgs(args ?? "")));
                    }
                    catch (Exception ex) when (ex is TargetInvocationException or System.Runtime.InteropServices.COMException or ArgumentException) { }
                }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException or TargetInvocationException) { }
        finally { if (shell != null) System.Runtime.InteropServices.Marshal.ReleaseComObject(shell); }
        return found;
    }
}

/// <summary>A VPinballX.ini read the way VPX reads it: [Section] then "Key = value", names case-insensitive.</summary>
public sealed class IniFile
{
    readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public string? Get(string section, string key) => _values.GetValueOrDefault(section + "\n" + key);

    /// <summary>The file, or an empty one when it doesn't exist yet (VPX then uses its defaults); null when it can't be read.</summary>
    public static IniFile? Read(string path)
    {
        var ini = new IniFile();
        try
        {
            if (!File.Exists(path)) return ini;
            // VPX may be saving it this moment: share everything, and never lock it
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, detectEncodingFromByteOrderMarks: true);
            ini.Parse(reader);
            return ini;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static IniFile Parse(string text)
    {
        var ini = new IniFile();
        ini.Parse(new StringReader(text));
        return ini;
    }

    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The file as UTF-8 text (a file that isn't valid UTF-8 is left alone: DecoderFallbackException).</summary>
    internal static (string Text, bool Bom) ReadText(string path)
    {
        byte[] bytes;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var ms = new MemoryStream()) { fs.CopyTo(ms); bytes = ms.ToArray(); }
        bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        return (StrictUtf8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)), bom);
    }

    /// <summary>Writes the changed text in full next to the file, then swaps it in: never a half-written settings file.</summary>
    internal static void Change(string path, Func<string, string?> change)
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

    void Parse(TextReader reader)
    {
        string section = "";
        for (var raw = reader.ReadLine(); raw != null; raw = reader.ReadLine())
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line[0] == '[' && line.EndsWith(']')) { section = line[1..^1].Trim(); continue; }
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            _values[section + "\n" + line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
    }
}
