using PinBot.Agent.Scoring;

namespace PinBot.Agent.Sessions;

/// <summary>What a game leaves in the window and the log.</summary>
public sealed partial class SessionWatcher
{
    static void Print(Game g, RomOutcome o, List<string> problems, (string Id, bool Counts, string Text)? verdict)
    {
        Log.Out();
        Log.Out($"=== Game {g.Id}  {g.Rom}");
        Log.Out($"    saved    {g.SavedUtc:yyyy-MM-dd HH:mm:ss}Z   {g.NvPath}   ({g.VpxOpen} VPX open)");
        if (o.Diff is { } d)
        {
            foreach (var (b, a) in d.ChangedSlots)
                Log.Out($"      slot  {a.ShortLabel ?? a.Label,-14} {b?.Brief ?? "(none)"}  ->  {a.Brief}");
            if (d.NewEntries.Count == 0) Log.Out("      no new high-score entries");
        }
        foreach (var p in o.Problems.Concat(problems)) Log.Warn($"      {p}");
        if (o.Diff is not { NewEntries.Count: > 0 } diff) { Log.Out(); return; }

        bool qualified = o.Trusted && problems.Count == 0;
        foreach (var e in diff.NewEntries)
        {
            var mark = !qualified ? "NOT QUALIFIED"
                : e.Initials is null ? "VALID BUT UNATTRIBUTABLE (no initials)"
                : "QUALIFIED";
            var line = $"      NEW   {e.Initials ?? "(none)",-6} {e.Score:N0}   [{e.Label}]  rom={o.Rom}  {mark}";
            if (qualified && e.Initials != null) Log.Good(line); else Log.Warn(line);
        }
        if (verdict is { } v)
        {
            if (v.Counts && qualified) Log.Good($"      competition {v.Id}: COUNTS ({v.Text})");
            else Log.Warn($"      competition {v.Id}: does NOT count - {(v.Counts ? "this save can't be trusted" : v.Text)}");
            if (diff.NewEntries.GroupBy(e => (e.Initials, e.Score)).Any(g2 => g2.Count() > 1))
                Log.Warn("      the same score was stored more than once: this ROM may be asking for initials repeatedly");
        }
        Log.Out();
    }
}
