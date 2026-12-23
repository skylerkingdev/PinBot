using System.Globalization;
using PinBot.Contracts;

namespace PinBot.Agent.Library;

/// <summary>
/// How loud one table is in VPX: up to three settings in the [Player] section of the table's own .ini. The library
/// carries the curator's (docs/LIBRARY.md, Volume levels). VPX's full level means the same as no setting.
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
    public static LibraryLevels? Read(string ini) => File.Exists(ini) ? Parse(File.ReadLines(ini)) : null;

    internal static LibraryLevels? Parse(IEnumerable<string> lines)
    {
        var found = new double?[Settings.Length];
        foreach (var (section, key, value) in Discovery.Pov.Entries(lines))
        {
            var i = section.Equals("Player", StringComparison.OrdinalIgnoreCase) ? Index(key) : -1;
            if (i < 0) continue;
            found[i] = double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                && v >= 0 && v <= Settings[i].Max && !Equal(v, Settings[i].Full) ? v : null;
        }
        return Of(found);
    }

    static int Index(string key) => Array.FindIndex(Settings, s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What a follower's table should have. Each level by itself: it follows the curator while it is what the library
    /// placed there before (or while neither set it), and stays when the member set it.
    /// </summary>
    /// <param name="placed">what the library placed before, or found there with the curator's value</param>
    /// <returns>the levels to write, whether that changes anything, and what to remember as placed</returns>
    public static (LibraryLevels? Now, bool Changes, LibraryLevels? Placed) Follow(LibraryLevels? here, LibraryLevels? placed, LibraryLevels? curator)
    {
        var (now, before, want) = (Values(here), Values(placed), Values(curator));
        bool changes = false;
        for (int i = 0; i < now.Length; i++)
        {
            if (!Equal(now[i], want[i]))
            {
                if (!Equal(now[i], before[i])) continue; // the member's own: left alone, and what was placed stays remembered
                now[i] = want[i];
                changes = true;
            }
            before[i] = want[i];
        }
        return (Of(now), changes, Of(before));
    }

    /// <summary>Writes the levels into a table's .ini; nothing else in it changes. A level that is null leaves no line.</summary>
    public static void Write(string ini, LibraryLevels? levels) => Discovery.Pov.Edit(ini, lines => Replace(lines, levels));

    internal static List<string> Replace(IReadOnlyList<string> lines, LibraryLevels? levels)
    {
        var set = Values(levels).Zip(Settings).Where(p => p.First is not null)
            .Select(p => $"{p.Second.Key} = {p.First!.Value.ToString("0.######", CultureInfo.InvariantCulture)}").ToList();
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
            if (inPlayer && eq > 0 && Index(line[..eq].Trim()) >= 0) continue;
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