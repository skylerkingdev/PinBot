using System.Globalization;
using PinBot.Contracts;

namespace PinBot.Agent.Library;

/// <summary>
/// How loud one table is in VPX: up to three settings in the [Player] section of the table's own .ini. The library
/// carries the curator's (docs/LIBRARY.md, Volume levels).
/// </summary>
public static class TableLevels
{
    static readonly (string Key, double Full, double Max)[] Settings =
        [("AudioSource.PinMAME.Gain", 1, 2), ("SoundVolume", 100, 100), ("MusicVolume", 100, 100)];

    static double?[] Values(LibraryLevels? l) => [l?.Rom, l?.Playfield, l?.Backglass];
    static LibraryLevels? Of(double?[] v) => v.All(x => x is null) ? null : new(v[0], v[1], v[2]);

    /// <summary>VPX writes its settings with six decimals, so equal means equal in the fourth.</summary>
    static bool Equal(double? a, double? b) => a is null || b is null ? a is null && b is null : Math.Abs(a.Value - b.Value) < 0.0001;

    /// <summary>Whether every level is one VPX can have.</summary>
    public static bool Valid(LibraryLevels levels) =>
        Values(levels).Zip(Settings).All(p => p.First is not { } v || v >= 0 && v <= p.Second.Max);

    /// <summary>The levels in a table's .ini, or null when it sets none (or there is no .ini). A value VPX can't have is no level.</summary>
    /// <exception cref="IOException">the file is there and can't be read now</exception>
    public static LibraryLevels? Read(string ini)
    {
        if (!File.Exists(ini)) return null;
        using var reader = new StreamReader(new FileStream(ini, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return Parse(reader.ReadToEnd().Split('\n'));
    }

    internal static LibraryLevels? Parse(IEnumerable<string> lines)
    {
        var found = new double?[Settings.Length];
        foreach (var (section, key, value) in Discovery.Pov.Entries(lines))
        {
            var i = section.Equals("Player", StringComparison.OrdinalIgnoreCase) ? Index(key) : -1;
            if (i < 0) continue;
            found[i] = double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= 0 && v <= Settings[i].Max ? v : null;
        }
        return Of(found);
    }

    /// <summary>The levels as the curator's list carries them: VPX's full level turns nothing down, so it is left out.</summary>
    public static LibraryLevels? ForList(LibraryLevels? levels) =>
        Of(Values(levels).Zip(Settings).Select(p => Equal(p.First, p.Second.Full) ? null : p.First).ToArray());

    static int Index(string key) => Array.FindIndex(Settings, s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What a follower's table should have. Each level by itself: it follows the curator while it is what the library
    /// placed there before (or while neither set it), and stays when the member set it.
    /// </summary>
    /// <param name="placed">what the library placed before, or found there with the curator's value</param>
    /// <returns>the settings to write (a null value: its line goes), empty when nothing changes, and what to remember as placed</returns>
    public static (IReadOnlyDictionary<string, double?> Changes, LibraryLevels? Placed) Follow(LibraryLevels? here, LibraryLevels? placed, LibraryLevels? curator)
    {
        var (now, before, want) = (Values(here), Values(placed), Values(curator));
        var changes = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < now.Length; i++)
        {
            // a full level written down is nothing to take away when the curator has none
            if (!Equal(now[i], want[i]) && !(want[i] is null && Equal(now[i], Settings[i].Full)))
            {
                if (!Equal(now[i], before[i])) continue; // the member's own: left alone, and what was placed stays remembered
                changes[Settings[i].Key] = want[i];
            }
            before[i] = want[i];
        }
        return (changes, Of(before));
    }

    /// <summary>Writes what <see cref="Follow"/> changes into a table's .ini; every other line in it stays.</summary>
    public static void Write(string ini, IReadOnlyDictionary<string, double?> changes) => Discovery.Pov.Edit(ini, lines => Replace(lines, changes));

    internal static List<string> Replace(IReadOnlyList<string> lines, IReadOnlyDictionary<string, double?> changes)
    {
        var set = changes.Where(c => c.Value is not null)
            .Select(c => $"{c.Key} = {c.Value!.Value.ToString("0.######", CultureInfo.InvariantCulture)}").ToList();
        var result = new List<string>(lines.Count + set.Count + 2);
        bool inPlayer = false, written = set.Count == 0;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                inPlayer = line[1..^1].Trim().Equals("Player", StringComparison.OrdinalIgnoreCase);
                result.Add(raw);
                if (inPlayer && !written) { result.AddRange(set); written = true; }
                continue;
            }
            var eq = line.IndexOf('=');
            if (inPlayer && eq > 0 && changes.ContainsKey(line[..eq].Trim())) continue;
            result.Add(raw);
        }
        if (!written)
        {
            if (result.Count > 0 && result[^1].Trim().Length > 0) result.Add("");
            result.Add("[Player]");
            result.AddRange(set);
        }
        return result;
    }
}
