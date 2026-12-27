using PinBot.Contracts;

namespace PinBot.Agent.Discovery;

/// <summary>
/// The settings of a table (<see cref="TableSettings"/>) in the .ini VPX keeps next to it: read, and changed one by one
/// with every other line left as it is. A null value means not set: its line goes, and the table's own applies.
/// </summary>
public static class TableIni
{
    /// <exception cref="IOException">the file is there and can't be read now</exception>
    public static SortedDictionary<string, string> Read(string ini) => TableSettings.Read(Entries(ini));

    /// <summary>Where the eye is for the table's cabinet view (<see cref="TableSettings.EyeOf"/>).</summary>
    /// <exception cref="IOException">the file is there and can't be read now</exception>
    public static SortedDictionary<string, string> ReadEye(string ini) => TableSettings.EyeOf(Entries(ini));

    static IEnumerable<(string Section, string Key, string Value)> Entries(string ini)
    {
        if (!File.Exists(ini)) return [];
        using var reader = new StreamReader(new FileStream(ini, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return Pov.Entries(reader.ReadToEnd().Split('\n'));
    }

    /// <summary>A table's options and volume levels as the server gets them (its view goes apart, for this VPin's mode); null when the file can't be read now.</summary>
    public static string? Options(string vpxPath)
    {
        try { return TableSettings.Text(Read(Pov.PathFor(vpxPath)).Where(s => !TableSettings.IsView(s.Key))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// What a follower's table should have. Each setting by itself: it follows the curator while it is what the library
    /// placed there before (or while neither set it), and stays when the member set it.
    /// </summary>
    /// <param name="placed">what the library placed before, or found there with the curator's value; "" for one it took away</param>
    /// <returns>the settings to write, empty when nothing changes, and what to remember as placed</returns>
    public static (SortedDictionary<string, string?> Changes, SortedDictionary<string, string> Placed) Follow(
        IReadOnlyDictionary<string, string> here, IReadOnlyDictionary<string, string> placed, IReadOnlyDictionary<string, string> curator)
    {
        var (changes, remember) = (TableSettings.Map<string?>(), TableSettings.Map<string>());
        foreach (var name in here.Keys.Concat(placed.Keys).Concat(curator.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (now, before, want) = (here.GetValueOrDefault(name), placed.GetValueOrDefault(name), curator.GetValueOrDefault(name));
            bool ours = TableSettings.Same(name, now, before is "" ? null : before);
            var keep = before; // the member's own: left alone, and what was placed stays remembered
            if (TableSettings.Same(name, now, want)) keep = want ?? (before is "" ? "" : null);
            else if (want is null && TableSettings.IsFull(name, now)) keep = ours ? now : before; // a full level written down is nothing to take away
            else if (ours) (changes[name], keep) = (want, want ?? "");
            if (keep is not null) remember[name] = keep;
        }
        return (changes, remember);
    }

    /// <summary>
    /// What a follower's eye should be. It goes with the curator's cabinet view, so it is only looked at while the table
    /// here has that view; one the member moved since the library placed it stays.
    /// </summary>
    /// <param name="placed">the eye the library placed before; null: none yet (a PinBot from before this placed the view without it)</param>
    /// <param name="curator">null: the curator's view has no eye of its own</param>
    /// <returns>the eye to write, null when nothing changes (empty: it goes), and what to remember as placed</returns>
    public static (IReadOnlyDictionary<string, string>? Change, IReadOnlyDictionary<string, string>? Placed) FollowEye(
        IReadOnlyDictionary<string, string> here, IReadOnlyDictionary<string, string>? placed, IReadOnlyDictionary<string, string>? curator)
    {
        if (curator is null && placed is null) return (null, null);
        if (curator is not null && TableSettings.SameEye(here, curator)) return (null, curator);
        if (placed is not null && !TableSettings.SameEye(here, placed)) return (null, placed);
        return (curator ?? TableSettings.Map<string>(), curator);
    }

    /// <param name="eye">the eye to write along (<see cref="TableSettings.EyeChanges"/>), or null to leave it as it is</param>
    public static void Write(string ini, IReadOnlyDictionary<string, string?> changes, IReadOnlyDictionary<string, string?>? eye = null) =>
        Pov.Edit(ini, lines => Replace(lines, changes, eye));

    internal static List<string> Replace(IReadOnlyList<string> lines, IReadOnlyDictionary<string, string?> changes, IReadOnlyDictionary<string, string?>? eye = null)
    {
        // what is still to be written, by section: right under the section's header, or in a new section at the end
        var add = changes.Where(c => c.Value is not null).Select(c => TableSettings.Lines(c.Key, c.Value!))
            .GroupBy(l => l.Section, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.SelectMany(l => l.Lines).ToList(), StringComparer.OrdinalIgnoreCase);
        if (eye?.Where(e => e.Value is not null).Select(e => $"{e.Key} = {e.Value}").ToList() is { Count: > 0 } eyeLines)
            add["Player"] = [.. add.GetValueOrDefault("Player") ?? [], .. eyeLines];
        var result = new List<string>(lines.Count + changes.Count + 2);
        var section = "";
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                result.Add(raw);
                if (add.Remove(section, out var here)) result.AddRange(here);
                continue;
            }
            var eq = TableSettings.EqualsAt(line);
            if (eq > 0 && line[0] is not (';' or '#') && TableSettings.Find(section, line[..eq].Trim()) is { } s && changes.ContainsKey(s.Name)) continue;
            if (eq > 0 && eye is not null && section.Equals("Player", StringComparison.OrdinalIgnoreCase) && eye.ContainsKey(line[..eq].Trim())) continue;
            result.Add(raw);
        }
        foreach (var (name, rest) in add)
        {
            if (result.Count > 0 && result[^1].Trim().Length > 0) result.Add("");
            result.Add($"[{name}]");
            result.AddRange(rest);
        }
        return result;
    }

    /// <summary>
    /// Writes settings a member chose from someone's share into the table's .ini (a copy of the old file is kept in
    /// <paramref name="backupDir"/> first). Returns those settings before and after.
    /// </summary>
    public static (SortedDictionary<string, string?> Before, SortedDictionary<string, string?> After) Install(string vpxPath,
        IReadOnlyDictionary<string, string?> changes, string backupDir)
    {
        var ini = Pov.PathFor(vpxPath);
        SortedDictionary<string, string?> Now()
        {
            var (all, those) = (Read(ini), TableSettings.Map<string?>());
            foreach (var name in changes.Keys) those[name] = all.GetValueOrDefault(name);
            return those;
        }
        var before = Now();
        if (File.Exists(ini))
        {
            Directory.CreateDirectory(backupDir);
            File.Copy(ini, Path.Combine(backupDir, $"{Path.GetFileNameWithoutExtension(ini)}-{DateTime.UtcNow:yyyyMMddHHmmss}.ini"), overwrite: true);
        }
        else if (changes.Values.All(v => v is null)) return (before, before); // the table's own already: nothing to write
        Write(ini, changes);
        return (before, Now());
    }
}
