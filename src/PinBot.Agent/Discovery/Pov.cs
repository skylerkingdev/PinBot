using System.Globalization;
using PinBot.Contracts;

namespace PinBot.Agent.Discovery;

/// <summary>
/// A table's view (POV) for this VPin's view mode: "desktop", "cabinet" or "fss", and its view keys as text (null when
/// the table has no view saved: the mode is still sent, so the first view saved is noticed as a change).
/// </summary>
public sealed record PovInfo(string Mode, string? Settings);

/// <summary>
/// VPX keeps a table's view in the table's own .ini (next to the .vpx), section [TableOverride], one set of View…
/// keys per view mode. Only view keys with numbers are read here; the file's other settings: <see cref="TableIni"/>.
/// Shared on table-update posts (docs/TABLE-UPDATES.md); never used for scoring.
/// </summary>
public static class Pov
{
    public const int MaxKeys = 64;

    static readonly Dictionary<string, string> Prefixes = new() { ["desktop"] = "ViewDT", ["cabinet"] = "ViewCab", ["fss"] = "ViewFSS" };

    /// <summary>VPX looks for a table's settings in the .ini named like the table: "Table.vpx" -> "Table.ini".</summary>
    public static string PathFor(string vpxPath) => Path.ChangeExtension(vpxPath, ".ini");

    /// <summary>The view mode this VPin plays in, from VPinballX.ini ([Player] BGSet: 0 desktop, 1 cabinet, 2 FSS); null if unknown.</summary>
    /// <remarks>The settings files of the VPX setups found come first (in their order: a VPX seen running before the others).</remarks>
    public static string? FindMode(IEnumerable<string> settingsFiles, IEnumerable<string> vpxDirs)
    {
        var candidates = settingsFiles
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VPinballX", "VPinballX.ini"))
            .Concat(vpxDirs.Select(d => Path.Combine(d, "VPinballX.ini")));
        foreach (var ini in candidates.Where(File.Exists))
        {
            try { return ModeFrom(File.ReadLines(ini)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    internal static string? ModeFrom(IEnumerable<string> lines)
    {
        string? found = null;
        foreach (var (section, key, value) in Entries(lines))
            if (section.Equals("Player", StringComparison.OrdinalIgnoreCase) && key.Equals("BGSet", StringComparison.OrdinalIgnoreCase))
                found = value.Trim() switch { "0" => "desktop", "1" => "cabinet", "2" => "fss", _ => null };
        return found ?? "desktop"; // VPX's default when the setting was never changed
    }

    /// <summary>The table's view for <paramref name="mode"/> (settings null: no .ini or no view keys); null when the mode is unknown.</summary>
    public static PovInfo? Read(string vpxPath, string? mode)
    {
        if (mode is null) return null;
        var ini = PathFor(vpxPath);
        if (!File.Exists(ini)) return new(mode, null);
        try { return new(mode, Parse(File.ReadLines(ini), mode)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } // unreadable now: not "no view"
    }

    /// <summary>"Key = value" lines, sorted, for the mode's View… keys under [TableOverride] whose value is a number.</summary>
    internal static string? Parse(IEnumerable<string> lines, string mode)
    {
        if (!Prefixes.TryGetValue(mode, out var prefix)) return null;
        var keys = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (section, key, value) in Entries(lines))
        {
            if (!section.Equals("TableOverride", StringComparison.OrdinalIgnoreCase)) continue;
            if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || key.Length > 40 || !key.All(char.IsAsciiLetterOrDigit)) continue;
            var v = value.Trim();
            if (v.Length > 24 || !double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) continue;
            keys[key] = v;
        }
        return keys.Count == 0 ? null : string.Join("\n", keys.Take(MaxKeys).Select(k => $"{k.Key} = {k.Value}"));
    }

    /// <summary>
    /// Writes a shared view into the table's .ini (a copy of the old file is kept in PinBot's folder first). Returns
    /// the table's view before and after, or throws <see cref="InvalidDataException"/> with the reason it refused.
    /// </summary>
    public static (string? Previous, string? Now) Install(string vpxPath, string mode, string content, string backupDir)
    {
        var view = TableSettings.FromPov(mode, content);
        if (TableSettings.ViewOf(mode) is not { } name || view is null && content.Trim().Length > 0)
            throw new InvalidDataException("the shared view isn't a plain list of view settings");
        // the mode's whole view: a shared POV holds only what differed from the table's own, so leftovers would change it
        var (before, after) = TableIni.Install(vpxPath, new Dictionary<string, string?> { [name] = view }, backupDir);
        return (TableSettings.ToPov(name, before[name]), TableSettings.ToPov(name, after[name]));
    }

    /// <summary>Rewrites a table's .ini (or makes it), keeping its line breaks and byte order mark; swapped in whole.</summary>
    internal static void Edit(string ini, Func<IReadOnlyList<string>, List<string>> change)
    {
        string[] lines = [];
        var bom = false;
        var newline = "\r\n";
        if (File.Exists(ini))
        {
            var bytes = File.ReadAllBytes(ini);
            bom = bytes is [0xEF, 0xBB, 0xBF, ..];
            // byte for byte: only plain keys are looked at, and whatever else is in the file (a comment in any encoding) stays
            var text = System.Text.Encoding.Latin1.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
            if (!text.Contains("\r\n") && text.Contains('\n')) newline = "\n";
            lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
            if (lines is [.., ""]) lines = lines[..^1]; // the final line break
        }
        var output = string.Join(newline, change(lines)) + newline;
        var tmp = ini + ".pinbot-tmp";
        byte[] mark = bom ? [0xEF, 0xBB, 0xBF] : [];
        File.WriteAllBytes(tmp, [.. mark, .. System.Text.Encoding.Latin1.GetBytes(output)]);
        File.Move(tmp, ini, overwrite: true);
    }

    internal static IEnumerable<(string Section, string Key, string Value)> Entries(IEnumerable<string> lines)
    {
        var section = "";
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line[0] == '[' && line.EndsWith(']')) { section = line[1..^1].Trim(); continue; }
            var i = TableSettings.EqualsAt(line);
            if (i > 0) yield return (section, line[..i].Trim(), line[(i + 1)..]);
        }
    }
}
