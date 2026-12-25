using System.Security.Cryptography;
using System.Text;
using PinBot.Agent.Discovery;
using PinBot.Contracts;

namespace PinBot.Agent.Library;

/// <summary>
/// The frame of /pinbot utils frame around the score display of tables whose layout (.nix) came from the library. VPX
/// takes such a layout in place of PinBot's folder of framed ones. The record keeps naming the library's own content, so
/// the file still counts as the library's: a new version replaces it, and what the curator placed is kept to go back to.
/// Only the library's worker may do this while the VPin follows a library, because it alone writes the records then.
/// </summary>
public static class LibraryFrames
{
    static string Originals => Path.Combine(LocalState.Dir, "frame-originals");

    public static bool Wanted => LocalState.Load() is { Frame.On: true, FrameState: ScoreFrame.On };

    /// <summary>Whether the file is what the library placed, apart from PinBot's frame.</summary>
    public static bool Same(LibraryRecords records, string path, LibraryFile f) => f.Role == LibraryRoles.Display && records.Untouched(path)
        && records.Files[path].Sha256.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>Puts the frame into every such layout, or takes it out again. One the member changed is theirs. A file that can't be written waits for the next time.</summary>
    public static void Keep(LibraryRecords records, bool wanted, Func<bool> keepGoing)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool changed = false, complete = true;
        foreach (var (path, rec) in records.Files.Where(r => r.Value.Role == LibraryRoles.Display).ToList())
        {
            if (!keepGoing()) { complete = false; break; }
            var kept = Path.Combine(Originals, rec.Sha256 + ".nix");
            try
            {
                if (!File.Exists(path) || !records.Untouched(path)) continue;
                var now = File.ReadAllBytes(path);
                byte[] theirs;
                if (Hash(now) == rec.Sha256) theirs = now;
                else if (File.Exists(kept) && File.ReadAllBytes(kept) is var k && Hash(k) == rec.Sha256) theirs = k;
                else continue;
                var want = wanted && ScoreFrame.ForTable(Encoding.UTF8.GetString(theirs)) is { } framed ? Encoding.UTF8.GetBytes(framed) : theirs;
                if (want != theirs)
                {
                    used.Add(kept);
                    if (theirs == now) { Directory.CreateDirectory(Originals); File.WriteAllBytes(kept, theirs); }
                }
                if (want.AsSpan().SequenceEqual(now)) continue;
                var tmp = path + LibraryInstaller.TmpSuffix;
                File.WriteAllBytes(tmp, want);
                var info = new FileInfo(tmp);
                // recorded before it is there: cut off in between, the file still has the library's content and is adopted again
                records.Files[path] = rec with { Size = info.Length, Modified = info.LastWriteTimeUtc.Ticks };
                records.Save();
                File.Move(tmp, path, overwrite: true);
                changed = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                used.Add(kept);
                records.Files[path] = rec;
                records.Save();
                Log.Warn($"[frame] {Path.GetFileName(path)}: {ex.Message}");
            }
        }
        if (changed) Log.Info($"[frame] the tables of the library with a score display of their own: the frame is {(wanted ? "around it" : "taken away")}");
        if (complete && Directory.Exists(Originals))
            foreach (var old in Directory.GetFiles(Originals).Where(f => !used.Contains(f)))
                try { File.Delete(old); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
