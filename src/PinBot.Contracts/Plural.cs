namespace PinBot.Contracts;

/// <summary>"1 table", "2 tables": every count PinBot prints, in its window and in Discord.</summary>
public static class Plural
{
    public static string Of(long n, string one) => $"{n} {Noun(n, one)}";

    /// <summary>The noun alone, for a number that is written apart from it (in bold, say).</summary>
    public static string Noun(long n, string one) => n == 1 ? one : one + "s";
}
