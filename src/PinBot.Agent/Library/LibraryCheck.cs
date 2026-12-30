using PinBot.Contracts;

namespace PinBot.Agent.Library;

/// <summary>How a follower's tables compare with the library list.</summary>
/// <param name="ToGet">tables whose .vpx isn't here</param>
/// <param name="Differ">tables that are here with other content (or without one of their files)</param>
/// <param name="Same">tables that are here exactly: nothing would be downloaded</param>
public sealed record LibraryComparison(int ToGet, int Differ, int Same);

/// <summary>
/// What a follower checks itself before it uses a library list (docs/LIBRARY.md, Trust). The server is not trusted to
/// have checked any of it: a list that fails anywhere is refused whole.
/// </summary>
public static class LibraryCheck
{
    /// <summary>
    /// Why the signed list must not be used, or null. It must be signed by the curator's key, and must not be older than
    /// the newest list this VPin has seen: a lower number is refused, and so is the same number with other content.
    /// </summary>
    public static string? Refusal(SignedLibraryList signed, string publicKey, long seenNumber, string? seenSha)
    {
        if (signed.List is null || signed.Signature is null || !UpdateSigning.VerifyLibrary(signed, publicKey))
            return "the list's signature does not match the curator's key";
        if (signed.Number < seenNumber) return $"list {signed.Number} is older than list {seenNumber}, which this VPin has already seen";
        if (signed.Number == seenNumber && seenSha is not null && !signed.ListSha256.Equals(seenSha, StringComparison.OrdinalIgnoreCase))
            return $"list {signed.Number} is not the list {seenNumber} this VPin has already seen";
        return null;
    }

    static readonly string[] Devices = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    /// <summary>
    /// Why a place can't be used, or null. A place is relative to the library folder, with <c>/</c> between folders:
    /// no <c>..</c>, no drive, no root, no stream (<c>file:stream</c>), and no name Windows would change or redirect.
    /// </summary>
    public static string? PlaceProblem(string? place)
    {
        if (string.IsNullOrEmpty(place)) return "empty place";
        if (place.Length > 240) return "place too long";
        if (place.Contains('\\')) return "place uses \\";
        foreach (var part in place.Split('/'))
        {
            if (part.Length == 0) return "place is rooted or has an empty folder name";
            if (part is "." or "..") return "place leaves its folder (..)";
            if (part.Any(c => c < ' ' || ":*?\"<>|".Contains(c))) return "place has a drive, a stream or a character Windows does not allow";
            if (part[^1] is ' ' or '.' || part[0] == ' ') return "place has a name Windows would change";
            if (Devices.Contains(part.Split('.')[0].TrimEnd(), StringComparer.OrdinalIgnoreCase)) return "place names a Windows device";
            if (part.Equals(LibraryInstaller.BackupFolder, StringComparison.OrdinalIgnoreCase)) return "place is in PinBot's backups folder";
        }
        return null;
    }

    /// <summary>
    /// Why the list can't be used, or null: every table has exactly one .vpx; every file a known role, an extension that
    /// role allows, a usable place next to its table, a size and a SHA-256; and no place is named twice.
    /// </summary>
    public static string? ListProblem(LibraryList? list)
    {
        if (list?.Tables is null) return "not a library list";
        var places = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pinmame = new Dictionary<string, LibraryFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in list.Tables)
        {
            if (t?.Files is null || string.IsNullOrWhiteSpace(t.Name)) return "a table without a name or files";
            if (t.Files.Count(f => f?.Role == LibraryRoles.Table) != 1) return $"{t.Name}: not exactly one table file";
            if (t.Files.Count(f => f?.Role == LibraryRoles.Rom) > 1) return $"{t.Name}: more than one ROM";
            if (t.Parents is { } parents && (parents.Count > RomParents.Most || parents.Any(f => f?.Role != LibraryRoles.Rom))) return $"{t.Name}: something else than its ROM's parents is listed as one";
            if (!TableSettings.Valid(t)) return $"{t.Name}: a setting that isn't a table's, or a value VPX can't have";
            var table = t.Files.First(f => f.Role == LibraryRoles.Table).Place;
            foreach (var f in t.AllFiles())
            {
                if (f is null) return $"{t.Name}: an empty file entry";
                if (f.Role == LibraryRoles.Display != ReferenceEquals(f, t.Display)) return $"{t.Name}: '{f.Role}' is not listed where it belongs";
                if (PlaceProblem(f.Place) is { } why) return $"{t.Name}: {why}";
                if (LibraryRoles.Extensions(f.Role ?? "") is not { } allowed) return $"{t.Name}: unknown kind of file '{f.Role}'";
                var ext = Path.GetExtension(f.Place);
                if (!allowed.Contains(ext, StringComparer.OrdinalIgnoreCase)) return $"{t.Name}: a {f.Role} can't be a '{ext}' file";
                if (f.Size < 0 || f.Sha256 is not { Length: 64 } || !f.Sha256.All(Uri.IsHexDigit)) return $"{t.Name}: {f.Place} has no valid size or hash";
                if (LibraryRoles.InPinMame(f.Role))
                {
                    // PinMAME's files: a ROM is only a file name, a colour file is <rom>/<file>; tables with the same ROM share them
                    if (f.Place.Split('/').Length != (f.Role == LibraryRoles.Rom ? 1 : 2)) return $"{t.Name}: {f.Place} is not a place for a {f.Role} file";
                    var key = f.Role + "|" + f.Place;
                    if (pinmame.TryGetValue(key, out var other) && !(other.Size == f.Size && other.Sha256.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)))
                        return $"{f.Place} is listed twice with different content";
                    pinmame[key] = f;
                    continue;
                }
                if (table is null || !Path.ChangeExtension(f.Place, null).Equals(Path.ChangeExtension(table, null), StringComparison.OrdinalIgnoreCase))
                    return $"{t.Name}: {f.Place} is not next to its table";
                if (!places.Add(f.Place)) return $"{f.Place} is listed twice";
            }
        }
        // files that belong to no table: playlists, anywhere under the library folder
        foreach (var f in list.Files ?? [])
        {
            if (f is null) return "an empty file entry";
            if (PlaceProblem(f.Place) is { } why) return $"{f.Place}: {why}";
            if (f.Role != LibraryRoles.Playlist) return $"unknown kind of file '{f.Role}'";
            if (!f.Place.EndsWith(LibraryRoles.PlaylistSuffix, StringComparison.OrdinalIgnoreCase)) return $"a playlist can't be '{f.Place}'";
            if (f.Size < 0 || f.Sha256 is not { Length: 64 } || !f.Sha256.All(Uri.IsHexDigit)) return $"{f.Place} has no valid size or hash";
            if (!places.Add(f.Place)) return $"{f.Place} is listed twice";
        }
        return null;
    }

    /// <summary>
    /// Why a place can't be used under this library folder, or null: no folder on the way to it may be a link (junction
    /// or symbolic link) that leads out of the library folder.
    /// </summary>
    public static string? LinkProblem(string root, string place)
    {
        root = Path.GetFullPath(root).TrimEnd('\\');
        var dir = root;
        var parts = place.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            dir = Path.Combine(dir, parts[i]);
            FileSystemInfo info = i == parts.Length - 1 ? new FileInfo(dir) : new DirectoryInfo(dir);
            if (!info.Exists) return null; // nothing there yet: nothing to lead out
            if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            string? target;
            try { target = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName; }
            catch (IOException) { target = null; }
            if (target is null || !(Discovery.VpxSetups.IsUnder(target, root) || Path.GetFullPath(target).TrimEnd('\\').Equals(root, StringComparison.OrdinalIgnoreCase)))
                return $"{place} goes through a link out of the library folder";
        }
        return null;
    }

    /// <summary>The first place of the list that a link would lead out of the library folder, or null.</summary>
    public static string? LinksProblem(LibraryList list, string root) =>
        list.AllFiles().Where(f => !LibraryRoles.InPinMame(f.Role)).Select(f => LinkProblem(root, f.Place)).FirstOrDefault(p => p is not null);

    /// <summary>
    /// Compares a checked list with the tables under <paramref name="root"/>. Reads only: nothing is written to the
    /// folder. A table counts as the same when its .vpx and the files next to it are here with the same content; its
    /// .ini is not compared (VPX writes it, and a follower keeps its own).
    /// </summary>
    /// <returns>the counts, or why the list was refused</returns>
    public static (LibraryComparison? Counts, string? Problem) Compare(LibraryList list, string root, HashCache cache, Func<bool> keepGoing)
    {
        root = Path.GetFullPath(root).TrimEnd('\\');
        if (LinksProblem(list, root) is { } why) return (null, why);

        int toGet = 0, differ = 0, same = 0;
        foreach (var t in list.Tables)
        {
            bool Here(LibraryFile f)
            {
                var file = new FileInfo(LibraryFolder.FileAt(root, f.Place));
                if (!file.Exists || file.Length != f.Size) return false; // another size: other content, without reading it
                try { return cache.Get(file.FullName, keepGoing).Sha256.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase); }
                catch (FileNotFoundException) { return false; }
            }
            var table = t.Files.First(f => f.Role == LibraryRoles.Table);
            if (!File.Exists(LibraryFolder.FileAt(root, table.Place))) toGet++;
            else if (t.Files.Where(f => f.Role is LibraryRoles.Table or LibraryRoles.Sidecar).All(Here)) same++;
            else differ++;
        }
        return (new LibraryComparison(toGet, differ, same), null);
    }
}
