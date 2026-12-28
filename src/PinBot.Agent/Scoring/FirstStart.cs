namespace PinBot.Agent.Scoring;

/// <summary>
/// Gottlieb System 3 keeps its settings and high scores three times and loads its factory settings only when those copies
/// disagree. In a real machine new memory is noise, so they do. In PinMAME it is all zeros: the copies agree, and the game
/// goes on for good with every setting at 0. It takes coins, but with 0 balls per game it never starts one. Seen on
/// Wipe Out, Class of 1812, Rescue 911, Street Fighter II and Super Mario Bros (2026-12-28).
/// </summary>
public sealed partial class RomMap
{
    /// <summary>Where the three copies are: every System 3 map has its scores in one of these two layouts. Null for anything else.</summary>
    (int Start, int Size)? SettingsCopies(byte[] nv)
    {
        if (!Platform.StartsWith("gottlieb-system3", StringComparison.Ordinal)) return null;
        var table = TableOffsets.ToList();
        if (table.Count == 0) return null;
        var (start, size) = table.Min() < 0x800 ? (0x680, 0x80) : (0xD00, 0x100);
        return table.All(o => o >= start && o < start + 3 * size) && nv.Length >= start + 3 * size ? (start, size) : null;
    }

    IEnumerable<int> TableOffsets => HighScores.Where(d => d.Section == "high_scores" && d.Score != null)
        .SelectMany(d => (d.Initials?.FileOffsets ?? []).Concat(d.Score!.FileOffsets));

    /// <summary>A score file of a game that never got its factory settings: no initials and no score in any copy, so nothing of a player's.</summary>
    public bool NeverSetUp(byte[] nv) =>
        SettingsCopies(nv) is var (start, size)
        && TableOffsets.Select(o => (o - start) % size).All(k => nv[start + k] == 0 && nv[start + size + k] == 0 && nv[start + 2 * size + k] == 0);

    /// <summary>
    /// What a file the ROM just left needs before its next start, or null for nothing. One that was never set up gets
    /// copies that disagree. After that the ROM has written what it uses into all three, and what still disagrees is blanked.
    /// </summary>
    internal byte[]? ForNextStart(byte[] nv)
    {
        if (SettingsCopies(nv) is not var (start, size)) return null;
        bool blank = NeverSetUp(nv), changed = false;
        var next = (byte[])nv.Clone();
        for (int k = start; k < start + size; k++)
        {
            if (!blank && nv[k] == nv[k + size] && nv[k] == nv[k + 2 * size]) continue;
            (next[k], next[k + size], next[k + 2 * size]) = blank ? ((byte)0x11, (byte)0x22, (byte)0x33) : ((byte)0, (byte)0, (byte)0);
            changed = true;
        }
        return changed ? next : null;
    }
}
