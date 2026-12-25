using System.Globalization;
using System.Text.RegularExpressions;

namespace PinBot.Contracts;

/// <summary>The VPX of a VPin, for /pinbot setup (Visual Pinball).</summary>
/// <param name="Build">its full version as VPX itself says it (see <see cref="VpxBuild"/>), if it does</param>
/// <param name="Problem">why PinBot doesn't update this VPX, or null</param>
public sealed record VpxReport(string? Build, string? Problem);

/// <summary>
/// One exact VPX build, written the way VPX's own program does: <c>10.9.0.7482.60138bc76</c> (version, build number,
/// commit). The official release of it is tagged <c>v10.9.0-7482-60138bc76</c>.
/// </summary>
public sealed partial record VpxBuild(Version Number, string Commit)
{
    [GeneratedRegex(@"^(\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,6})\.([0-9a-f]{7,40})$")]
    private static partial Regex Pattern();

    public static VpxBuild? Parse(string? text) =>
        text is not null && Pattern().Match(text.Trim().ToLowerInvariant()) is { Success: true } m
            ? new(Version.Parse(m.Groups[1].Value), m.Groups[2].Value) : null;

    string Release => string.Create(CultureInfo.InvariantCulture, $"{Number.Major}.{Number.Minor}.{Number.Build}-{Number.Revision}-{Commit}");

    public string Tag => "v" + Release;

    /// <summary>The standard 64-bit Windows build of the release; the legacy ones have names of their own.</summary>
    public string Asset => $"VPinballX-{Release}-windows-x64-Release.zip";

    /// <summary>For people: "10.9.0 (build 7482)".</summary>
    public string Text => string.Create(CultureInfo.InvariantCulture, $"{Number.Major}.{Number.Minor}.{Number.Build} (build {Number.Revision})");

    public bool NewerThan(VpxBuild other) => Number > other.Number;

    public override string ToString() => $"{Number}.{Commit}";
}
