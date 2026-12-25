using System.Security.Cryptography;
using System.Text;
using PinBot.Agent.Discovery;
using PinBot.Contracts;

namespace PinBot.Agent.Library;

/// <summary>
/// The frame of /pinbot setup (Frame) around the score display of tables whose layout (.nix) came from the library. VPX
/// takes such a layout in place of PinBot's folder of framed ones. The library's own layout stays inside the framed file,
/// in a comment on its last line: wherever the file goes, PinBot knows it for the library's and can take the frame out.
/// </summary>
public static class LibraryFrames
{
    const string Mark = "# PinBot's frame. The layout without it: ";

    public static bool Wanted => LocalState.Load() is { Frame.On: true, FrameState: ScoreFrame.On };

    /// <summary>The SHA-256 of the layout without PinBot's frame. A framed one that was edited since counts as it is: it is the member's.</summary>
    public static string Sha256(string path)
    {
        var content = File.ReadAllBytes(path);
        return Hash(Without(content) ?? content);
    }

    /// <summary>
    /// Puts the frame into every such layout, or takes it out again. One the member changed is theirs.
    /// Returns false when something is left for the next time.
    /// </summary>
    public static bool Keep(LibraryRecords records, bool wanted, Func<bool> keepGoing)
    {
        bool changed = false, all = true;
        foreach (var (path, rec) in records.Files.Where(r => r.Value.Role == LibraryRoles.Display).ToList())
        {
            if (!keepGoing()) { all = false; break; }
            try
            {
                if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly)) continue;
                var now = File.ReadAllBytes(path);
                var theirs = Without(now) ?? now;
                if (!Hash(theirs).Equals(rec.Sha256, StringComparison.OrdinalIgnoreCase)) continue;
                var want = wanted ? With(theirs) : theirs;
                if (want.AsSpan().SequenceEqual(now)) continue;
                Write(path, want);
                changed = true;
                var info = new FileInfo(path);
                records.Files[path] = rec with { Size = info.Length, Modified = info.LastWriteTimeUtc.Ticks };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                all = false;
                Log.Warn($"[frame] {Path.GetFileName(path)}: {ex.Message}");
            }
        }
        if (!changed) return all;
        records.Save();
        Log.Info($"[frame] the tables of the library with a score display of their own: the frame is {(wanted ? "around it" : "taken away")}");
        return all;
    }

    /// <summary>For a layout that stops being the library's here, or is about to be shared: without the frame. False when it could not be written.</summary>
    public static bool TakeOut(string path)
    {
        try
        {
            if (File.Exists(path) && Without(File.ReadAllBytes(path)) is { } theirs) Write(path, theirs);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"[frame] {Path.GetFileName(path)}: {ex.Message}");
            return false;
        }
    }

    static void Write(string path, byte[] content)
    {
        var tmp = path + LibraryInstaller.TmpSuffix;
        File.WriteAllBytes(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>The layout with the frame, or as it is when it is not one dot matrix.</summary>
    static byte[] With(byte[] theirs)
    {
        if (ScoreFrame.ForTable(Encoding.UTF8.GetString(theirs)) is not { } framed) return theirs;
        if (!framed.EndsWith('\n')) framed += "\n";
        return Encoding.UTF8.GetBytes($"{framed}{Mark}{Hash(Encoding.UTF8.GetBytes(framed))} {Convert.ToBase64String(theirs)}\n");
    }

    /// <summary>The layout inside a framed one, or null when this is none, or was edited since.</summary>
    static byte[]? Without(byte[] content)
    {
        int at = content.AsSpan().LastIndexOf(Encoding.UTF8.GetBytes(Mark));
        if (at < 0 || Encoding.UTF8.GetString(content.AsSpan(at + Mark.Length)).TrimEnd().Split(' ') is not [var sha, var kept]) return null;
        if (sha != Hash(content.AsSpan(0, at))) return null;
        try { return Convert.FromBase64String(kept); }
        catch (FormatException) { return null; }
    }

    static string Hash(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
