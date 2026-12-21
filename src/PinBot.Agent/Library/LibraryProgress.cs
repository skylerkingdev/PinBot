using System.Globalization;

namespace PinBot.Agent.Library;

/// <summary>
/// The lines a library pass writes as it goes: which table of how many, what was downloaded, how fast, and about how
/// long the rest takes. Figures of this pass only; nothing is stored.
/// </summary>
public static class LibraryProgress
{
    /// <summary>The time left is said only after this much downloading: before that the speed is a guess.</summary>
    public static readonly TimeSpan LeftAfter = TimeSpan.FromMinutes(3);

    /// <summary>
    /// "12 of 154: Attack from Mars (Bally 1995), 214 MB · 3.1 of 38 GB · 4.2 MB/s · about 2 h left". The download
    /// figures are left out when the pass downloads nothing; the totals are estimates from before the pass and never
    /// shown smaller than what was done.
    /// </summary>
    /// <param name="table">bytes downloaded for this table (a table that only moved, or was copied from files already here: 0)</param>
    /// <param name="done">bytes downloaded in this pass so far</param>
    /// <param name="total">bytes this pass expected to download</param>
    /// <param name="fetching">time spent downloading in this pass</param>
    public static string Line(int n, int of, string name, bool moved, long table, long done, long total, TimeSpan fetching)
    {
        var s = $"{n} of {Math.Max(n, of)}: {name}";
        if (moved) s += ", moved";
        else if (table > 0) s += $", {Size(table)}";
        total = Math.Max(total, done);
        if (total <= 0) return s;
        s += $" · {Of(done, total)}";
        if (Speed(done, fetching) is not { } perSecond) return s;
        s += $" · {Size((long)perSecond)}/s";
        if (fetching >= LeftAfter && total > done) s += $" · {Left(TimeSpan.FromSeconds((total - done) / perSecond))}";
        return s;
    }

    /// <summary>Bytes a second over the whole pass; null before a second of downloading.</summary>
    public static double? Speed(long done, TimeSpan fetching) =>
        done > 0 && fetching.TotalSeconds >= 1 ? done / fetching.TotalSeconds : null;

    static readonly (long Bytes, string Name)[] Units = [(1L << 30, "GB"), (1L << 20, "MB"), (1L << 10, "KB")];

    static (long Bytes, string Name) Unit(long bytes) => Units.FirstOrDefault(u => bytes >= u.Bytes) is { Bytes: > 0 } u ? u : Units[^1];

    /// <summary>One decimal under ten, none from there on: "3.1", "38".</summary>
    static string Number(long bytes, long unit)
    {
        double v = (double)bytes / unit;
        return v.ToString(v < 9.95 ? "0.#" : "0", CultureInfo.InvariantCulture);
    }

    /// <summary>"214 MB", "3.1 GB".</summary>
    public static string Size(long bytes)
    {
        var u = Unit(bytes);
        return $"{Number(bytes, u.Bytes)} {u.Name}";
    }

    /// <summary>"3.1 of 38 GB": both in the total's unit.</summary>
    static string Of(long done, long total)
    {
        var u = Unit(total);
        return $"{Number(done, u.Bytes)} of {Number(total, u.Bytes)} {u.Name}";
    }

    static string Left(TimeSpan left) =>
        left.TotalMinutes >= 90 ? $"about {Math.Round(left.TotalHours):0} h left"
        : left.TotalMinutes >= 1 ? $"about {Math.Round(left.TotalMinutes):0} min left"
        : "under a minute left";
}
