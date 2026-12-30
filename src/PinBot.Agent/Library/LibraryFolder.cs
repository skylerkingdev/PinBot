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

    /// <summary>The most folders a VPin offers its owner to choose from (one row of buttons in Discord).</summary>
    public const int MaxChoices = 5;

    /// <summary>
    /// The library folder: the one already chosen, else the only table folder there is (a folder inside another known
    /// table folder is not a candidate of its own). With several, PinBot picks by itself only when nothing speaks for
    /// another folder:
    /// <list type="number">
    /// <item>only one of them holds a table at all (an empty folder is nobody's collection);</item>
    /// <item>else, exactly one of them is a folder VPX itself is set to show (<c>[Frontend] TableFolders</c> in the
    /// settings file of a VPX found here): the member's own setting, not a guess from a folder's name.</item>
    /// </list>
    /// Otherwise nothing is picked: the problem says so and <see cref="FolderPick.Choices"/> are the folders the
    /// VPin's owner is asked to choose from. A pick is kept (library.json), so it never changes by itself later.
    /// </summary>
    /// <param name="vpxOwn">the table folders VPX's own settings name (each <see cref="Discovery.VpxSetup.TableDirs"/>)</param>
    public static FolderPick Pick(IReadOnlyList<string> tableDirs, string? chosen, IEnumerable<string>? vpxOwn = null)
    {
        if (!string.IsNullOrWhiteSpace(chosen)) return new(chosen, null);
        var dirs = tableDirs.Select(d => Path.GetFullPath(d).TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var outer = dirs.Where(d => !dirs.Any(o => !o.Equals(d, StringComparison.OrdinalIgnoreCase) && Discovery.VpxSetups.IsUnder(d, o))).ToList();
        if (outer.Count == 0) return new(null, "no table folder was found on this VPin");
        if (outer.Count == 1) return new(outer[0], null);

        var used = outer.Where(HasTable).ToList();
        if (used.Count == 1) return new(used[0], null, Why: "the only table folder with tables in it");
        var among = used.Count > 1 ? used : outer;
        var own = (vpxOwn ?? []).Select(d => Path.GetFullPath(d).TrimEnd('\\')).ToList();
        var named = among.Where(d => own.Any(o => o.Equals(d, StringComparison.OrdinalIgnoreCase) || Discovery.VpxSetups.IsUnder(o, d))).ToList();
        if (named.Count == 1) return new(named[0], null, Why: "the table folder VPX is set to use");
        return new(null,
            $"this VPin has {among.Count} table folders, and PinBot can't tell which one is for the library: its owner is asked in Discord " +
            "(or choose on the VPin with  pinbot scan --library \"<folder>\")",
            among.Take(MaxChoices).ToList());
    }

    /// <summary>Whether a table is anywhere in the folder, by the library's own rules. A folder that can't be read counts as used.</summary>
    static bool HasTable(string dir)
    {
        try { return !Directory.Exists(dir) || Tables(dir).Count > 0; }
        catch (IOException) { return true; }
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
    /// <param name="eyeDefaults">the eye in VPX's own settings: what a table's view uses where its .ini names none</param>
    /// <param name="parents">a ROM's parents (<see cref="RomParents"/>), nearest first: those that are here join the list with it</param>
    public static LibraryList Build(string root, HashCache cache, Func<bool> keepGoing, List<string>? skipped = null,
        Func<string, (string Rom, PinMamePlace Place)?>? pinmame = null, Dictionary<string, string>? sources = null,
        IReadOnlyDictionary<string, string>? eyeDefaults = null, Func<string, IReadOnlyList<string>>? parents = null)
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
            var family = new List<LibraryFile>();
            LibraryLevels? levels;
            IReadOnlyDictionary<string, string>? settings, eye;
            void Add(string role, string file, string? place = null, List<LibraryFile>? to = null)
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
                (to ?? files).Add(entry);
                if (sources is not null && entry.Sha256 == sha) sources.TryAdd(sha, file);
            }
            try
            {
                Add(LibraryRoles.Table, vpx);
                Add(LibraryRoles.Sidecar, Path.ChangeExtension(vpx, ".directb2s"));
                Add(LibraryRoles.Sidecar, Path.ChangeExtension(vpx, ".vbs"));
                Add(LibraryRoles.Ini, Path.ChangeExtension(vpx, ".ini"));
                Add(LibraryRoles.Display, Path.ChangeExtension(vpx, ".nix"));
                (levels, settings) = TableSettings.ForList(Discovery.TableIni.Read(Path.ChangeExtension(vpx, ".ini")));
                eye = settings?.ContainsKey(TableSettings.CabinetView) == true
                    && TableSettings.FullEye(Discovery.TableIni.ReadEye(Path.ChangeExtension(vpx, ".ini")), eyeDefaults ?? TableSettings.Map<string>()) is var full
                    && TableSettings.IsWhole(full) ? full : null;
                if (pinmame?.Invoke(vpx) is { } pm)
                {
                    var zip = Path.Combine(pm.Place.RomsDir, pm.Rom + ".zip");
                    Add(LibraryRoles.Rom, zip, Path.GetFileName(zip).ToLowerInvariant());
                    if (files.Exists(f => f.Role == LibraryRoles.Rom))
                        foreach (var parent in parents?.Invoke(pm.Rom) ?? [])
                            Add(LibraryRoles.Rom, Path.Combine(pm.Place.RomsDir, parent + ".zip"), parent.ToLowerInvariant() + ".zip", family);
                    var colour = Path.Combine(pm.Place.AltColorDir, pm.Rom);
                    if (Directory.Exists(colour))
                        foreach (var c in Directory.EnumerateFiles(colour).Order(StringComparer.OrdinalIgnoreCase))
                            if (LibraryRoles.Extensions(LibraryRoles.Color)!.Contains(Path.GetExtension(c), StringComparer.OrdinalIgnoreCase))
                                Add(LibraryRoles.Color, c, $"{pm.Rom.ToLowerInvariant()}/{Path.GetFileName(c)}");
                }
            }
            catch (FileNotFoundException) { continue; } // removed while the folder was read: not in this list
            var display = files.Find(f => f.Role == LibraryRoles.Display);
            if (display is not null) files.Remove(display);
            if (files.Count > 0 && files[0].Role == LibraryRoles.Table) tables.Add(new LibraryTable(Path.GetFileNameWithoutExtension(vpx), files, levels, settings, display, eye,
                family.Count > 0 ? family : null));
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

/// <summary>What <see cref="LibraryFolder.Pick"/> found: the folder, or why there is none.</summary>
/// <param name="Choices">when PinBot can't tell: the folders the VPin's owner chooses from</param>
/// <param name="Why">when PinBot picked among several by itself: the reason, for the log</param>
public sealed record FolderPick(string? Dir, string? Problem, IReadOnlyList<string>? Choices = null, string? Why = null)
{
    public void Deconstruct(out string? dir, out string? problem) => (dir, problem) = (Dir, Problem);
}

/// <summary>Where the PinMAME that runs a table looks for ROMs and for colour files (docs/LIBRARY.md).</summary>
/// <param name="Own">the table's own <c>pinmame</c> folder, which is not there yet: a follower makes it with the ROM</param>
public sealed record PinMamePlace(string RomsDir, string AltColorDir, bool Own = false);

public static class PinMameFolders
{
    /// <summary>
    /// The ROM and colour folders for a table at <paramref name="vpxPath"/> (which need not exist yet), or null when
    /// they are not certain: then no ROM is read or placed, never a guess. A table in a VPX setup's own table folders
    /// uses that setup's PinMAME; any other table must get the same answer from every VPX setup here. With VPX 10.9's
    /// PinMAME plugin a table's own <c>pinmame</c> folder (with <c>roms</c>) wins. The ROM folder must exist, with one
    /// exception: a setup with the plugin that has no PinMAME folder at all (<see cref="Discovery.VpxSetup.NoPinMame"/>:
    /// PinMAMEPath empty and no VPinMAME registered). Its tables can only ever run from a <c>pinmame</c> folder of
    /// their own, so that is
    /// the place (<see cref="PinMamePlace.Own"/>), and a follower makes it. A setup that has a PinMAME folder keeps
    /// using it: a new folder next to a table would take that table away from the scores and settings it has there.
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
            // nothing else this VPX could use. A relative PinMAMEPath is not that: it may well work, so it stays "not sure"
            else if (s.UsesPlugin && s.NoPinMame && Path.GetDirectoryName(vpxPath) is { } own)
                places.Add(new(Path.Combine(own, "pinmame", "roms"), Path.Combine(own, "pinmame", "altcolor"), Own: true));
            else if (s.Problem is not null || s.PinMameDir is null || s.RomsDir is null) return null;
            else places.Add(new(s.RomsDir, Path.Combine(s.PinMameDir, "altcolor")));
        }
        if (setups.Count == 0 && inst.Registration is { BaseDir: { } b, RomsDir: { } r }) places.Add(new(r, Path.Combine(b, "altcolor")));
        var distinct = places.DistinctBy(p => Path.GetFullPath(p.RomsDir).TrimEnd('\\'), StringComparer.OrdinalIgnoreCase).ToList();
        return distinct.Count == 1 && (distinct[0].Own || Directory.Exists(distinct[0].RomsDir)) ? distinct[0] : null;
    }

    /// <summary>
    /// For a library table that <see cref="For"/> has no certain place for: its own <c>pinmame</c> folder, on a VPin that
    /// keeps its ROMs that way. VPX 10.9's plugin looks there before anything else, but then also keeps the table's
    /// scores there, so this asks for proof and is null in any doubt: another library table here has such a folder; none
    /// shows a sign of running from a shared one; the table is alone in its folder, also in the list; and there is no
    /// sign that it ever ran from anywhere else. A PinMAME folder that is not known, or whose drive is not there now,
    /// can't be looked into, and one that can't be read is no answer either.
    /// </summary>
    /// <param name="known">the tables PinBot knows here</param>
    public static PinMamePlace? NextToTable(LibraryList list, LibraryTable table, string root, Discovery.Installations inst,
        IReadOnlyList<Discovery.TableInfo> known, LibraryRecords records)
    {
        static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        static LibraryFile TableOf(LibraryTable t) => t.Files.First(f => f.Role == LibraryRoles.Table);
        static string? RomOf(LibraryTable t) => t.Files.FirstOrDefault(f => f.Role == LibraryRoles.Rom)?.Place;
        try
        {
            var vpx = LibraryFolder.FileAt(root, TableOf(table).Place);
            if (RomOf(table) is null || Path.GetDirectoryName(vpx) is not { } dir) return null;
            var setups = inst.Setups.Where(s => !s.TooOld).ToList(); // PinBot has nothing to do with an older VPX
            if (setups.Count == 0 || !setups.All(s => s.UsesPlugin)) return null;
            var place = new PinMamePlace(Path.Combine(dir, "pinmame", "roms"), Path.Combine(dir, "pinmame", "altcolor"), Own: true);
            if (Directory.Exists(place.RomsDir)) return place with { Own = false }; // every VPX that counts uses it already
            // a relative PinMAMEPath may well work, and then the scores are in a folder PinBot can't look into
            if (setups.Any(s => !s.NoPinMame && s.PinMameDir is null && s.NvramDir is null)) return null;

            if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.vpx").Any(f => !Same(Path.GetFileName(f), Path.GetFileName(vpx)))) return null;
            if (File.Exists(vpx) && !known.Any(k => Same(k.TablePath, vpx))) return null; // not looked at yet

            var folders = setups.SelectMany(s => new[] { s.RomsDir, s.NvramDir, s.PinMameDir is { } p ? Path.Combine(p, "nvram") : null })
                .Concat([inst.Registration?.RomsDir, inst.Registration?.NvramDir]).OfType<string>().Concat(inst.AllNvramDirs)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (folders.Any(f => !Directory.Exists(Path.GetPathRoot(f)))) return null;
            folders.RemoveAll(f => !Directory.Exists(f));

            bool others = false;
            foreach (var other in list.Tables)
            {
                var file = LibraryFolder.FileAt(root, TableOf(other).Place);
                if (Same(file, vpx)) continue;
                if (Same(Path.GetDirectoryName(file), dir)) return null;
                if (RomOf(other) is null || !File.Exists(file)) continue;
                if (Discovery.VpxSetups.TableLocalNvram(file) is not null) others = true;
                else if (RanElsewhere(other, file)) return null; // one that came without its ROM too proves nothing
            }
            return others && !RanElsewhere(table, vpx) ? place : null;

            // any sign that a table without a pinmame folder of its own runs, or ran, from a shared PinMAME folder
            bool RanElsewhere(LibraryTable t, string file)
            {
                var zip = RomOf(t)!;
                var rom = Path.GetFileNameWithoutExtension(zip);
                // what is known of it here: at its place, at the one it had before the curator moved it, or by its ROM
                var places = records.Files.Where(r => r.Value.Role == LibraryRoles.Table && Same(r.Value.Sha256, TableOf(t).Sha256))
                    .Select(r => r.Key).Append(file).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var infos = known.Where(k => places.Contains(k.TablePath) || Same(k.Rom, rom) || k.ScriptRoms.Any(r => Same(r, rom))).ToList();
                // seen played, unless that was another table with this ROM, from the pinmame folder next to it
                if (infos.Any(k => k.RomSource == Discovery.RomSource.Observed
                        && !(k.NvPath is { } nv && Same(Path.GetDirectoryName(nv), Path.Combine(Path.GetDirectoryName(k.TablePath)!, "pinmame", "nvram"))))) return true;
                // the library had its ROM in a shared folder, which may be away for a moment
                if (records.Files.Any(r => r.Value.Role == LibraryRoles.Rom && Same(Path.GetFileName(r.Key), zip)
                        && !Same(Path.GetDirectoryName(r.Key), Path.Combine(Path.GetDirectoryName(LibraryFolder.FileAt(root, r.Value.Table))!, "pinmame", "roms")))) return true;
                var roms = infos.SelectMany(k => k.ScriptRoms.Append(k.Rom)).OfType<string>().Append(rom)
                    .SelectMany(r => new[] { r, inst.ResolveAlias(r) }).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                // "<rom>.nv", or "<rom> v2.nv" for a table that sets NVOffset (Inventory.NvFileName)
                return folders.Any(d => roms.Any(r => File.Exists(Path.Combine(d, r + ".zip")) || File.Exists(Path.Combine(d, r + ".nv"))
                                                      || Directory.EnumerateFiles(d, r + " v*.nv").Any()));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
