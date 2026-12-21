using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using PinBot.Contracts;

namespace PinBot.Agent.Library;

/// <summary>Library work stopped because a table started. It continues, from where it stopped, once no table runs.</summary>
public sealed class LibraryPausedException() : Exception("a table started");

/// <summary>
/// SHA-256 of table files, remembered by size and modification time (like <see cref="Discovery.TableScriptCache"/>), so
/// the whole collection is read once and afterwards only files that changed. Reading stops as soon as a table starts;
/// what was hashed until then is kept.
/// </summary>
public sealed class HashCache(string path)
{
    sealed record Entry(long Length, long Modified, string Sha256);

    ConcurrentDictionary<string, Entry>? _entries;
    bool _dirty;

    /// <summary>How many files were read (not answered from the cache) since this cache was created.</summary>
    public int Reads { get; private set; }

    ConcurrentDictionary<string, Entry> Entries
    {
        get
        {
            if (_entries != null) return _entries;
            try
            {
                var loaded = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path)) : null;
                _entries = new(loaded ?? [], StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { _entries = new(StringComparer.OrdinalIgnoreCase); }
            return _entries;
        }
    }

    /// <summary>The file's size and lower-case hex SHA-256. Throws <see cref="LibraryPausedException"/> when <paramref name="keepGoing"/> says stop.</summary>
    public (long Size, string Sha256) Get(string file, Func<bool> keepGoing)
    {
        var info = new FileInfo(file);
        long length = info.Length, modified = info.LastWriteTimeUtc.Ticks;
        if (Entries.TryGetValue(file, out var e) && e.Length == length && e.Modified == modified) return (length, e.Sha256);
        if (!keepGoing()) throw new LibraryPausedException();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // VPX or its owner may open the file meanwhile: share everything, never lock it
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan))
        {
            var buffer = new byte[1 << 20];
            long total = 0;
            int n;
            while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                sha.AppendData(buffer, 0, n);
                total += n;
                if (!keepGoing()) throw new LibraryPausedException();
            }
            length = total;
        }
        var hex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        Reads++;
        // a file that changed while it was read is read again next time
        info.Refresh();
        if (info.Exists && info.Length == length && info.LastWriteTimeUtc.Ticks == modified)
        {
            Entries[file] = new Entry(length, modified, hex);
            _dirty = true;
        }
        return (length, hex);
    }

    /// <summary>Writes the cache if anything was added; files that no longer exist are dropped.</summary>
    public void Save()
    {
        if (!_dirty || _entries is null) return;
        try
        {
            foreach (var gone in _entries.Keys.Where(p => !File.Exists(p)).ToList()) _entries.TryRemove(gone, out _);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_entries));
            File.Move(tmp, path, overwrite: true);
            _dirty = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // only a cache: read the files next time
    }
}

/// <summary>The one folder of a VPin the library uses (docs/LIBRARY.md): which it is, and the tables in it.</summary>
public static class LibraryFolder
{
    /// <summary>A file with this name keeps its folder, and everything under it, out of the library.</summary>
    public const string NoSyncFile = "nosync";

    /// <summary>
    /// The library folder: the one already chosen, else the only table folder there is (a folder inside another known
    /// table folder is not a candidate of its own). With none or several, nothing is picked and the problem says so.
    /// </summary>
    public static (string? Dir, string? Problem) Pick(IReadOnlyList<string> tableDirs, string? chosen)
    {
        if (!string.IsNullOrWhiteSpace(chosen)) return (chosen, null);
        var dirs = tableDirs.Select(d => Path.GetFullPath(d).TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var outer = dirs.Where(d => !dirs.Any(o => !o.Equals(d, StringComparison.OrdinalIgnoreCase) && Discovery.VpxSetups.IsUnder(d, o))).ToList();
        return outer.Count switch
        {
            1 => (outer[0], null),
            0 => (null, "no table folder was found on this VPin"),
            _ => (null, $"this VPin has {outer.Count} table folders: choose the library's on the VPin with  pinbot scan --library \"<folder>\""),
        };
    }

    /// <summary>
    /// Every table (.vpx) under <paramref name="root"/>, except in a folder whose name starts with <c>_</c> or that holds
    /// a file named <c>nosync</c>: that folder and everything under it stay out. Folders that are links are not entered.
    /// </summary>
    public static List<string> Tables(string root) => Files(root, "*.vpx");

    /// <summary>Every playlist file under <paramref name="root"/>, by the same rules as <see cref="Tables"/>.</summary>
    public static List<string> Playlists(string root) =>
        Files(root, "*" + LibraryRoles.PlaylistSuffix).Where(f => f.EndsWith(LibraryRoles.PlaylistSuffix, StringComparison.OrdinalIgnoreCase)).ToList();

    static List<string> Files(string root, string pattern)
    {
        var found = new List<string>();
        void Walk(string dir, int depth)
        {
            if (depth > 0 && (Path.GetFileName(dir).StartsWith('_') || File.Exists(Path.Combine(dir, NoSyncFile))
                              || Path.GetFileName(dir).Equals(LibraryInstaller.BackupFolder, StringComparison.OrdinalIgnoreCase))) return;
            try
            {
                found.AddRange(Directory.EnumerateFiles(dir, pattern));
                if (depth >= MaxDepth) return;
                foreach (var sub in Directory.EnumerateDirectories(dir))
                    if (!File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint)) Walk(sub, depth + 1);
            }
            catch (UnauthorizedAccessException) { } // a folder Windows keeps closed is not part of the library
        }
        Walk(Path.GetFullPath(root).TrimEnd('\\'), 0);
        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }

    const int MaxDepth = 8;

    /// <summary>Where a file is under the library folder, as the list writes it: relative, with <c>/</c> between folders.</summary>
    public static string PlaceOf(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');

    /// <summary>The file a place names under <paramref name="root"/>. Only for places that passed <see cref="LibraryCheck.PlaceProblem"/>.</summary>
    public static string FileAt(string root, string place) => Path.Combine(root, place.Replace('/', '\\'));

    /// <summary>
    /// The library list of <paramref name="root"/>: each table with the files next to it that share its name (backglass,
    /// script, settings), their sizes and hashes. A table whose name can't be used on every VPin is left out and named in
    /// <paramref name="skipped"/>.
    /// </summary>
    /// <param name="pinmame">a table's ROM name and the PinMAME folders it uses, when both are certain: its ROM and colour files join the list</param>
    /// <param name="sources">filled with where each listed file is on this VPin, by SHA-256 (for uploading it)</param>
    public static LibraryList Build(string root, HashCache cache, Func<bool> keepGoing, List<string>? skipped = null,
        Func<string, (string Rom, PinMamePlace Place)?>? pinmame = null, Dictionary<string, string>? sources = null)
    {
        root = Path.GetFullPath(root).TrimEnd('\\');
        var tables = new List<LibraryTable>();
        var shared = new Dictionary<string, LibraryFile>(StringComparer.OrdinalIgnoreCase); // PinMAME's files, which tables share
        foreach (var vpx in Tables(root))
        {
            if (LibraryCheck.PlaceProblem(PlaceOf(root, vpx)) is { } why)
            {
                skipped?.Add($"{vpx}: {why}");
                continue;
            }
            var files = new List<LibraryFile>();
            void Add(string role, string file, string? place = null)
            {
                if (!File.Exists(file)) return;
                place ??= PlaceOf(root, file);
                if (place != PlaceOf(root, file) && LibraryCheck.PlaceProblem(place) is not null) return; // a name not every VPin can use
                var (size, sha) = cache.Get(file, keepGoing);
                var entry = new LibraryFile(role, place, size, sha);
                if (LibraryRoles.InPinMame(role))
                {
                    // two tables with the same ROM share its files; if two PinMAME folders disagree, the first one listed wins
                    if (shared.TryGetValue(role + "|" + place, out var first)) entry = first;
                    else shared[role + "|" + place] = entry;
                }
                files.Add(entry);
                if (sources is not null && entry.Sha256 == sha) sources.TryAdd(sha, file);
            }
            try
            {
                Add(LibraryRoles.Table, vpx);
                Add(LibraryRoles.Sidecar, Path.ChangeExtension(vpx, ".directb2s"));
                Add(LibraryRoles.Sidecar, Path.ChangeExtension(vpx, ".vbs"));
                Add(LibraryRoles.Ini, Path.ChangeExtension(vpx, ".ini"));
                if (pinmame?.Invoke(vpx) is { } pm)
                {
                    var zip = Path.Combine(pm.Place.RomsDir, pm.Rom + ".zip");
                    Add(LibraryRoles.Rom, zip, Path.GetFileName(zip).ToLowerInvariant());
                    var colour = Path.Combine(pm.Place.AltColorDir, pm.Rom);
                    if (Directory.Exists(colour))
                        foreach (var c in Directory.EnumerateFiles(colour).Order(StringComparer.OrdinalIgnoreCase))
                            if (LibraryRoles.Extensions(LibraryRoles.Color)!.Contains(Path.GetExtension(c), StringComparer.OrdinalIgnoreCase))
                                Add(LibraryRoles.Color, c, $"{pm.Rom.ToLowerInvariant()}/{Path.GetFileName(c)}");
                }
            }
            catch (FileNotFoundException) { continue; } // removed while the folder was read: not in this list
            if (files.Count > 0 && files[0].Role == LibraryRoles.Table) tables.Add(new LibraryTable(Path.GetFileNameWithoutExtension(vpx), files));
        }
        // playlist files belong to no table; PinBot never reads what is in them
        var loose = new List<LibraryFile>();
        foreach (var file in Playlists(root))
        {
            var place = PlaceOf(root, file);
            if (LibraryCheck.PlaceProblem(place) is { } why)
            {
                skipped?.Add($"{file}: {why}");
                continue;
            }
            try
            {
                var (size, sha) = cache.Get(file, keepGoing);
                loose.Add(new LibraryFile(LibraryRoles.Playlist, place, size, sha));
                sources?.TryAdd(sha, file);
            }
            catch (FileNotFoundException) { } // removed while the folder was read
        }
        return new LibraryList(tables, loose.Count > 0 ? loose : null);
    }
}

/// <summary>Where the PinMAME that runs a table looks for ROMs and for colour files (docs/LIBRARY.md).</summary>
public sealed record PinMamePlace(string RomsDir, string AltColorDir);

public static class PinMameFolders
{
    /// <summary>
    /// The ROM and colour folders for a table at <paramref name="vpxPath"/> (which need not exist yet), or null when
    /// they are not certain: then no ROM is read or placed, never a guess. A table in a VPX setup's own table folders
    /// uses that setup's PinMAME; any other table must get the same answer from every VPX setup here. With VPX 10.9's
    /// PinMAME plugin a table's own <c>pinmame</c> folder (with <c>roms</c>) wins. The ROM folder must exist: PinBot
    /// never creates a PinMAME folder.
    /// </summary>
    public static PinMamePlace? For(string vpxPath, Discovery.Installations inst)
    {
        var setups = inst.Setups.Where(s => s.Claims(vpxPath)).ToList();
        if (setups.Count == 0) setups = inst.Setups.ToList();
        var places = new List<PinMamePlace>();
        foreach (var s in setups)
        {
            if (s.UsesPlugin && Path.GetDirectoryName(vpxPath) is { } dir && Directory.Exists(Path.Combine(dir, "pinmame", "roms")))
                places.Add(new(Path.Combine(dir, "pinmame", "roms"), Path.Combine(dir, "pinmame", "altcolor")));
            else if (s.Problem is not null || s.PinMameDir is null || s.RomsDir is null) return null;
            else places.Add(new(s.RomsDir, Path.Combine(s.PinMameDir, "altcolor")));
        }
        if (setups.Count == 0 && inst.Registration is { BaseDir: { } b, RomsDir: { } r }) places.Add(new(r, Path.Combine(b, "altcolor")));
        var distinct = places.DistinctBy(p => Path.GetFullPath(p.RomsDir).TrimEnd('\\'), StringComparer.OrdinalIgnoreCase).ToList();
        return distinct.Count == 1 && Directory.Exists(distinct[0].RomsDir) ? distinct[0] : null;
    }
}
