using System.Diagnostics;
using PinBot.Contracts;

namespace PinBot.Agent.Discovery;

/// <summary>The one VPX of this PC that /pinbot setup (Visual Pinball) is about (docs/VPIN.md): its exact build, or why PinBot leaves it alone.</summary>
public sealed record VpxProgram(string Exe, VpxBuild? Build, string? Problem)
{
    /// <summary>The program of VPX's standard 64-bit build for Windows, and a file that only the legacy build (with the old editor) has.</summary>
    public const string ExeName = "VPinballX_BGFX64.exe";
    internal const string LegacyOnly = "SciLexerVP64.dll";

    public string Dir => Path.GetDirectoryName(Exe)!;

    public VpxReport Report => new(Build?.ToString(), Problem);

    /// <summary>
    /// The only VPX 10.9 or newer here. With several, PinBot can't know which one is meant, so it updates none of them.
    /// Null when there is none.
    /// </summary>
    public static VpxProgram? Find(Installations inst, Func<string, string?>? buildOf = null)
    {
        var exes = inst.Setups.Where(s => s.Version is not null && !s.TooOld).Select(s => Path.GetFullPath(s.Launch.Exe))
            .Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return exes.Count switch
        {
            0 => null,
            1 => At(exes[0], buildOf),
            _ => new(exes[0], null, "there is more than one VPX 10.9 on it, and PinBot can't tell which one to update"),
        };
    }

    internal static VpxProgram At(string exe, Func<string, string?>? buildOf = null)
    {
        var build = VpxBuild.Parse((buildOf ?? BuildOf)(exe));
        return new(exe, build,
            !Path.GetFileName(exe).Equals(ExeName, StringComparison.OrdinalIgnoreCase) || File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, LegacyOnly))
                ? "its VPX is not the standard 64-bit build, the only one PinBot updates"
            : build is null ? "its VPX doesn't say which build it is" : null);
    }

    /// <summary>VPX's own full version, e.g. <c>10.9.0.7482.60138bc76</c>: it names the one release it came from.</summary>
    internal static string? BuildOf(string exe)
    {
        try { return File.Exists(exe) ? FileVersionInfo.GetVersionInfo(exe).ProductVersion : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
