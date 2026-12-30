using System.Security.Cryptography;
using System.Text.Json;
using PinBot.Contracts;

namespace PinBot.Agent.Library;

/// <summary>A file the library placed on this VPin, or found already there with the same content (adopted).</summary>
/// <param name="Modified">the file's modification time (ticks) when it was recorded: unchanged since, without reading it</param>
/// <param name="Table">the place of the table (.vpx) it belongs to</param>
public sealed record PlacedFile(string Sha256, long Size, long Modified, string Role, string Table, bool Adopted, DateTime AtUtc);

/// <summary>A file an install replaced (its backup), removed (its backup) or added (no backup): enough to take the install back.</summary>
public sealed record UndoFile(string Dest, string? Backup);

/// <summary>
/// Every file the library placed or adopted on this VPin (library-files.json). The library only ever changes or removes
/// these, and only while they still are what it placed: anything else is the member's own.
/// </summary>
public sealed class LibraryRecords
{
    public Dictionary<string, PlacedFile> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The backup folders in use (one per drive area written to), so they can be kept small.</summary>
    public List<string> BackupDirs { get; set; } = [];
    /// <summary>Downloads under way (<c>*.pinbot-tmp</c>): removed when their table is no longer wanted.</summary>
    public List<string> Tmp { get; set; } = [];
    /// <summary>The settings (view, options, volume) the library placed, by table .ini: one that is another by now is the member's own (<see cref="Discovery.TableIni.Follow"/>). "": one the library took away.</summary>
    public Dictionary<string, SortedDictionary<string, string>> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Where the eye is for the cabinet view the library placed, by table .ini (<see cref="Discovery.TableIni.FollowEye"/>). None for a view that was placed without one.</summary>
    public Dictionary<string, SortedDictionary<string, string>> Eyes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The volume levels a PinBot from before <see cref="Settings"/> placed: read into those, never written.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, LibraryLevels>? Levels { get; set; }
    /// <summary>For the last installs the member said yes to in Discord (by the server's id): what Undo puts back.</summary>
    public Dictionary<long, List<UndoFile>> Undo { get; set; } = [];

    public static string FilePath => Path.Combine(LocalState.Dir, "library-files.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>
    /// The records, or empty ones when there are none yet. A file that is there but can't be read (the library's task
    /// is replacing it this moment) is tried again for half a second; after that this throws, and never answers
    /// "nothing is from the library" for a file it could not read.
    /// </summary>
    /// <exception cref="IOException">the file is there and could not be read</exception>
    public static LibraryRecords Load()
    {
        string text;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(FilePath)) return new();
                text = File.ReadAllText(FilePath);
                break;
            }
            catch (FileNotFoundException) { return new(); }
            catch (UnauthorizedAccessException ex) when (attempt >= 4) { throw new IOException(ex.Message, ex); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 4) { Thread.Sleep(50 * (attempt + 1)); }
        }
        try
        {
            var r = JsonSerializer.Deserialize<LibraryRecords>(text, Json) ?? new();
            r.Files = new(r.Files, StringComparer.OrdinalIgnoreCase);
            r.Settings = new((r.Settings ?? []).Select(s => KeyValuePair.Create(s.Key, new SortedDictionary<string, string>(s.Value, StringComparer.OrdinalIgnoreCase))),
                StringComparer.OrdinalIgnoreCase);
            r.Eyes = new((r.Eyes ?? []).Select(s => KeyValuePair.Create(s.Key, new SortedDictionary<string, string>(s.Value, StringComparer.OrdinalIgnoreCase))),
                StringComparer.OrdinalIgnoreCase);
            foreach (var (ini, levels) in r.Levels ?? [])
            {
                if (!r.Settings.TryGetValue(ini, out var placed)) r.Settings[ini] = placed = TableSettings.Map<string>();
                foreach (var (name, level) in TableSettings.Of(levels)) placed.TryAdd(name, level);
            }
            r.Levels = null;
            return r;
        }
        catch (JsonException) { return new(); } // written whole by rename, so this is damage: files are adopted again
    }

    public void Save()
    {
        Directory.CreateDirectory(LocalState.Dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }

    public void Set(string path, LibraryFile f, string table, bool adopted)
    {
        var info = new FileInfo(path);
        Files[path] = new PlacedFile(f.Sha256.ToLowerInvariant(), info.Length, info.LastWriteTimeUtc.Ticks, f.Role, table, adopted, DateTime.UtcNow);
    }

    /// <summary>Whether the file is still exactly what was recorded, judged by size and time alone (nothing is read).</summary>
    public bool Untouched(string path)
    {
        if (!Files.TryGetValue(path, out var rec)) return false;
        var info = new FileInfo(path);
        return info.Exists && info.Length == rec.Size && info.LastWriteTimeUtc.Ticks == rec.Modified;
    }

    /// <summary>The names of a table's settings that are as the library placed them: the server asks nothing about those either.</summary>
    public string? PlacedSettings(Discovery.TableInfo t)
    {
        if (!Settings.TryGetValue(Discovery.Pov.PathFor(t.TablePath), out var placed)) return null;
        var here = TableSettings.Parse(t.Options, out _);
        if (TableSettings.ViewOf(t.Pov?.Mode) is { } view) here[view] = TableSettings.FromPov(t.Pov!.Mode, t.Pov.Settings);
        var same = placed.Where(p => TableSettings.Same(p.Key, p.Value is "" ? null : p.Value, here.GetValueOrDefault(p.Key))).Select(p => p.Key).ToList();
        return same.Count == 0 ? null : string.Join('\n', same);
    }

    /// <summary>
    /// Whether a table is as the library placed it: its .vpx, and any backglass or script next to it. Such a file is
    /// marked in the inventory, so the server takes it as known and asks nothing about it.
    /// </summary>
    public bool FromLibrary(string vpxPath)
    {
        if (!Untouched(vpxPath)) return false;
        foreach (var ext in LibraryRoles.Extensions(LibraryRoles.Sidecar)!)
        {
            var side = Path.ChangeExtension(vpxPath, ext);
            if (File.Exists(side) && !Untouched(side)) return false;
        }
        return true;
    }
}

/// <summary>What a pass over the list found and did on this VPin.</summary>
/// <param name="Counts">after the pass: tables still to get, tables that differ, tables the same</param>
/// <param name="Waiting">tables that would be added, updated or removed, had the member said so (manual mode)</param>
/// <param name="Own">tables the member changed: never replaced without asking</param>
/// <param name="Problem">the first thing that went wrong (a full disk, a file in use); the rest was still done</param>
/// <param name="Later">something waits for later (a ROM held for a competition, a file in use): look again</param>
/// <param name="Held">why nothing was installed by itself this time (the list would replace or remove much): the member is asked first</param>
public sealed record InstallOutcome(LibraryComparison Counts, int Added, int Updated, int Removed, int Waiting, IReadOnlyList<LibraryOwn> Own,
    string? Problem, bool Later, string? Held = null);

/// <summary>
/// Makes this VPin's library folder match a checked list (docs/LIBRARY.md, Installing): adopts what is already the
/// same, moves what only changed place, downloads the rest next to its destination and swaps a table's files in
/// together, and moves what left the library to the backups. It changes only files the library placed or adopted, and
/// only while they are unchanged; a table the member changed is reported, not touched. Every step asks
/// <paramref name="keepGoing"/> first and stops (<see cref="LibraryPausedException"/>) as soon as a table starts;
/// the next pass continues from the downloads already there.
/// </summary>
/// <param name="pinmame">where the PinMAME that runs a table looks for ROM and colour files, or null when not certain</param>
/// <param name="fetch">downloads a file of the list to the given path, continuing a part that is already there</param>
public sealed class LibraryInstaller(string root, LibraryRecords records, HashCache cache, Func<bool> keepGoing,
    Func<string, PinMamePlace?> pinmame, Func<LibraryFile, string, CancellationToken, Task> fetch)
{
    public const string TmpSuffix = ".pinbot-tmp", BackupSuffix = ".pinbot-bak", BackupFolder = "library-backups";

    /// <summary>A ROM whose NVRAM is prepared for a competition on this VPin is not replaced until the competition ended.</summary>
    public Func<string, bool>? RomHeld { get; init; }
    /// <summary>The ROMs of the list that read a parent's <c>.zip</c> too, by that file's name: while one of them is held, so is its parent.</summary>
    ILookup<string, string> _children = Enumerable.Empty<string>().ToLookup(r => r);
    bool ZipHeld(string zip) => _children[zip].Append(Path.GetFileNameWithoutExtension(zip)).Any(r => RomHeld?.Invoke(r) == true);
    /// <summary>A table file was replaced or removed (new place null), or moved: what PinBot remembered about it goes with it.</summary>
    public Action<string, string?>? TableChanged { get; init; }
    /// <summary>The most a backups folder may hold. When more would not fit, installing stops and says so: nothing young is deleted to make room.</summary>
    public long MaxBackupBytes { get; init; } = 20L << 30;
    public TimeSpan KeepBackups { get; init; } = TimeSpan.FromDays(30);
    /// <summary>A backup younger than this is never deleted, whatever the size; neither is the newest one.</summary>
    public TimeSpan MinBackupAge { get; init; } = TimeSpan.FromDays(7);
    /// <summary>
    /// Set in automatic mode: a list that would replace or remove more than a fifth of the library's tables here (and
    /// more than <see cref="MuchAtLeast"/>) is not installed by itself. The pass only compares, as manual mode does,
    /// and the member is asked. The curator's VPin has its own such check, but that one forgets what it published when
    /// its PinBot folder is lost or another VPin becomes the curator's.
    /// </summary>
    public bool AskBeforeMuch { get; init; }
    public const int MuchAtLeast = 5;
    /// <summary>
    /// Whether a table of which only settings changed counts as updated: when the member said yes to it, they are told.
    /// In automatic mode it is only in the log, so nobody is sent a message about a volume.
    /// </summary>
    public bool TellSettings { get; init; }
    /// <summary>
    /// Whether a competition on this VPin uses the table: its options can set how hard it is, so they wait. Asked with
    /// its .vpx and the ROMs the list has for it: a table that just moved is not known under its new place yet.
    /// </summary>
    public Func<string, IEnumerable<string>, bool>? InCompetition { get; init; }
    bool Competing(Plan plan) => InCompetition?.Invoke(plan.Vpx,
        plan.Table.Files.Where(f => f.Role == LibraryRoles.Rom).Select(f => Path.GetFileNameWithoutExtension(f.Place))) == true;
    /// <summary>A table's own <c>pinmame</c> folder when no other place is certain (<see cref="PinMameFolders.NextToTable"/>), or null.</summary>
    public Func<LibraryTable, PinMamePlace?>? NextToTable { get; init; }
    /// <summary>Free space left on a drive after a table's files are written, at least.</summary>
    public long KeepFreeBytes { get; init; } = 512L << 20;

    readonly string _root = Path.GetFullPath(root).TrimEnd('\\');
    string? _stamp;

    /// <summary>
    /// A table the member said yes to (its place) was just installed over their own: what that changed, and which of
    /// those files were the member's own until now. Told at once and not after the pass, which can stop between two
    /// tables: what Undo puts back must be kept by then. The records are saved right after this.
    /// </summary>
    public Action<string, List<UndoFile>, IReadOnlySet<string>>? Replaced { get; init; }
    /// <summary>After a pass: the tables (their places) counted as added, and as updated.</summary>
    public HashSet<string> Added { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Updated { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>After a pass: the tables (their places) that could not be installed this time.</summary>
    public HashSet<string> Failed { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Takes an install back: the curator's files go to the backups and the member's own come back from them. The
    /// table is the member's own again. Nothing is touched when a backup is gone (they are kept for a limited time).
    /// </summary>
    public void Undo(IReadOnlyList<UndoFile> files)
    {
        // a score display layout the member changed or made since is theirs: it stays (looked at before anything is moved)
        var stays = files.Where(f => Path.GetExtension(f.Dest).Equals(".nix", StringComparison.OrdinalIgnoreCase) && File.Exists(f.Dest) && !Unchanged(f.Dest)).ToList();
        if (files.Except(stays).FirstOrDefault(f => f.Backup is not null && !File.Exists(f.Backup)) is { } gone)
            throw new IOException($"the backup of {Path.GetFileName(gone.Dest)} is no longer there");
        try
        {
            foreach (var f in files)
            {
                if (stays.Contains(f)) { records.Files.Remove(f.Dest); continue; }
                if (File.Exists(f.Dest)) Backup(f.Dest);
                records.Files.Remove(f.Dest);
                if (f.Backup is not null) File.Move(f.Backup, f.Dest);
                if (Path.GetExtension(f.Dest).Equals(".nix", StringComparison.OrdinalIgnoreCase)) LibraryFrames.TakeOut(f.Dest); // nobody looks after it from here on
                if (Path.GetExtension(f.Dest).Equals(".vpx", StringComparison.OrdinalIgnoreCase)) TableChanged?.Invoke(f.Dest, null);
            }
        }
        finally { records.Save(); }
    }

    enum Found { Missing, Same, Ours, Theirs }
    enum Kind { Same, Get, Update, Own }

    sealed class Item(LibraryFile file, string dest, bool replace)
    {
        public LibraryFile File = file;
        public string Dest = dest;
        public bool Replace = replace;
        public string Tmp => Dest + TmpSuffix;
        public string? MoveFrom, Backup;
    }

    sealed class Plan(LibraryTable table, string vpx)
    {
        public LibraryTable Table = table;
        public string Vpx = vpx;
        public Kind Kind;
        public List<Item> Place = [];
        /// <summary>Where the ROM goes when that is a pinmame folder of the table's own that this pass makes.</summary>
        public string? OwnRom;
        public List<string> Retire = [];
        /// <summary>A fix PinBot installed next to the table, which this plan moves to the backups.</summary>
        public string? Fix;
        public string Place0 => (Table.Files.FirstOrDefault(f => f.Role == LibraryRoles.Table) ?? Table.Files[0]).Place;
    }

    /// <summary>What is at a file's destination: nothing, the same content, a file of the library's that may be replaced, or the member's own.</summary>
    Found Look(string dest, LibraryFile f)
    {
        var info = new FileInfo(dest);
        if (!info.Exists) return Found.Missing;
        if (f.Role == LibraryRoles.Display) // PinBot's frame around it changes nothing about whose it is
            return LibraryFrames.Sha256(dest).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase) ? Found.Same : Unchanged(dest) ? Found.Ours : Found.Theirs;
        if (info.Length == f.Size && cache.Get(dest, keepGoing).Sha256.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) return Found.Same;
        return Unchanged(dest) ? Found.Ours : Found.Theirs;
    }

    /// <summary>Whether a recorded file still has the content the library placed (by size and time, else by reading it).</summary>
    bool Unchanged(string path)
    {
        if (!records.Files.TryGetValue(path, out var rec)) return false;
        var info = new FileInfo(path);
        if (rec.Role == LibraryRoles.Display) return info.Exists && LibraryFrames.Sha256(path).Equals(rec.Sha256, StringComparison.OrdinalIgnoreCase);
        if (!info.Exists || info.Length != rec.Size) return false;
        return info.LastWriteTimeUtc.Ticks == rec.Modified || cache.Get(path, keepGoing).Sha256 == rec.Sha256;
    }

    /// <summary>Why this list is not installed without asking, or null: how many of the library's tables here it would replace or remove.</summary>
    string? LosesMuch(LibraryList list)
    {
        var listed = list.Tables.Select(t => t.Files.First(f => f.Role == LibraryRoles.Table)).ToList();
        var shas = listed.Select(f => f.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byDest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in listed) byDest[LibraryFolder.FileAt(_root, f.Place)] = f.Sha256;
        var tables = records.Files.Where(r => r.Value.Role == LibraryRoles.Table).ToList();
        int lost = 0;
        foreach (var (path, rec) in tables)
        {
            if (!records.Untouched(path)) continue; // gone, or the member's own by now: not touched in any case
            if (byDest.TryGetValue(path, out var sha)) { if (!sha.Equals(rec.Sha256, StringComparison.OrdinalIgnoreCase)) lost++; } // replaced
            else if (!shas.Contains(rec.Sha256)) lost++; // removed (a table that only moved is not)
        }
        return lost > MuchAtLeast && lost * 5 > tables.Count ? $"{lost} of the {tables.Count} tables from the library would be replaced or removed" : null;
    }

    /// <summary>
    /// Whether the .vbs at this place is a fix PinBot installed, unchanged, over nothing or over a script the library
    /// placed. A fix installed over a script of the member's own is part of their table: that one stays theirs.
    /// </summary>
    bool OurFix(string sidecar)
    {
        if (Discovery.FixFiles.Find(sidecar) is not { } fix) return false;
        if (fix.Bottom is not { } under) return true;
        try
        {
            return records.Files.TryGetValue(sidecar, out var placed) && File.Exists(under)
                && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(under))).Equals(placed.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    static bool InFolder(string role) => role is LibraryRoles.Table or LibraryRoles.Sidecar or LibraryRoles.Ini or LibraryRoles.Display or LibraryRoles.Playlist;

    Plan PlanFor(LibraryTable t, bool forced)
    {
        var tableFile = t.Files.First(f => f.Role == LibraryRoles.Table);
        var plan = new Plan(t, LibraryFolder.FileAt(_root, tableFile.Place));
        var parts = t.Files.Where(f => f.Role is LibraryRoles.Table or LibraryRoles.Sidecar)
            .Select(f => (File: f, Dest: LibraryFolder.FileAt(_root, f.Place))).Select(p => (p.File, p.Dest, Found: Look(p.Dest, p.File))).ToList();
        // a fix PinBot installed here on the member's yes (docs/TABLE-UPDATES.md) is not a script of the member's own.
        // It stays while the library's table is the one it was made for, and leaves for the backups when that changes,
        // or when the member said yes to the library's version.
        string? fix = Path.ChangeExtension(plan.Vpx, ".vbs");
        if (!OurFix(fix)) fix = null;
        bool fixStays = false;
        if (fix is not null && parts.FindIndex(p => p.Dest.Equals(fix, StringComparison.OrdinalIgnoreCase) && p.Found == Found.Theirs) is >= 0 and var at)
        {
            // over a script of the library's: kept while the list still names the script the fix was installed over
            bool listed = records.Files.TryGetValue(fix, out var rec) && rec.Sha256.Equals(parts[at].File.Sha256, StringComparison.OrdinalIgnoreCase);
            fixStays = !forced && listed && parts.Where((_, i) => i != at).All(p => p.Found == Found.Same);
            if (fixStays) parts.RemoveAt(at);
            else parts[at] = (parts[at].File, fix, Found.Ours);
        }
        bool theirs = parts.Any(p => p.Found == Found.Theirs);
        // a backglass or script next to the table that the list doesn't name: the library's own leaves with the update;
        // a script of the member's own would run instead of the table's, so the table is theirs
        foreach (var ext in LibraryRoles.Extensions(LibraryRoles.Sidecar)!)
        {
            var side = Path.ChangeExtension(plan.Vpx, ext);
            if (parts.Any(p => p.Dest.Equals(side, StringComparison.OrdinalIgnoreCase)) || !File.Exists(side)) continue;
            if (Unchanged(side)) plan.Retire.Add(side);
            else if (side.Equals(fix, StringComparison.OrdinalIgnoreCase))
            {
                // it leaves when the table changes, or when the script of the library's it was installed over left the list
                if (!fixStays && (forced || records.Files.ContainsKey(side) || parts.Any(p => p.Found != Found.Same))) plan.Retire.Add(side);
            }
            else if (ext == ".vbs")
            {
                theirs = true;
                if (forced) plan.Retire.Add(side);
            }
        }
        if (theirs && !forced) { plan.Kind = Kind.Own; plan.Retire.Clear(); return plan; }
        // the plan ends the fix only when it moves it to the backups, replaces it, or changes the table next to a
        // script the list names as it is. A plan that places only an extra (a first .ini, a ROM) leaves it PinBot's fix.
        if (fix is not null && (plan.Retire.Contains(fix)
                                || parts.Any(p => p.Dest.Equals(fix, StringComparison.OrdinalIgnoreCase)) && parts.Any(p => p.Found != Found.Same)))
            plan.Fix = fix;
        plan.Kind = parts.All(p => p.Found == Found.Same) && plan.Retire.Count == 0 ? Kind.Same : File.Exists(plan.Vpx) ? Kind.Update : Kind.Get;
        foreach (var p in parts)
        {
            if (p.Found != Found.Same) plan.Place.Add(new Item(p.File, p.Dest, p.Found != Found.Missing));
            else if (!records.Untouched(p.Dest)) records.Set(p.Dest, p.File, tableFile.Place, adopted: !records.Files.ContainsKey(p.Dest));
        }
        // the whole .ini only when this VPin has none, and not in a competition: it holds the options too. What changes in
        // it afterwards comes setting by setting (Settings)
        if (t.Files.FirstOrDefault(f => f.Role == LibraryRoles.Ini) is { } ini && LibraryFolder.FileAt(_root, ini.Place) is var iniDest
            && !File.Exists(iniDest) && !Competing(plan))
            plan.Place.Add(new Item(ini, iniDest, false));
        // the score display's layout: one of the member's own stays, and does not make the table theirs
        if (t.Display is { } display)
        {
            var dest = LibraryFolder.FileAt(_root, display.Place);
            var found = Look(dest, display);
            if (found is Found.Missing or Found.Ours) plan.Place.Add(new Item(display, dest, found == Found.Ours));
            else if (found == Found.Same && !records.Untouched(dest)) records.Set(dest, display, tableFile.Place, adopted: !records.Files.ContainsKey(dest));
        }
        // ROM and colour files go where this VPin's PinMAME looks; never over a file the library did not place
        var shared = t.Files.Where(f => LibraryRoles.InPinMame(f.Role)).Concat(t.Parents ?? []).ToList();
        var where = shared.Count > 0 ? pinmame(plan.Vpx) : null;
        if (shared.Count > 0 && where is null && NextToTable?.Invoke(t) is { } next)
        {
            if (Competing(plan)) _later = true; // its scores stay where they are until the competition is over
            else where = next;
        }
        if (shared.Count > 0 && where is null) RomMissing++;
        bool kept = false;
        if (where is { } pm)
            foreach (var f in shared)
            {
                // a parent's .zip the member has with other content stays, and is not counted: it most likely has what the ROM needs
                bool parent = f.Role == LibraryRoles.Rom && !t.Files.Contains(f);
                var dest = f.Role == LibraryRoles.Rom ? Path.Combine(pm.RomsDir, f.Place) : Path.Combine(pm.AltColorDir, f.Place.Replace('/', '\\'));
                // like a table's place: never through a link that leads out of PinMAME's folder (or, for a pinmame folder
                // that is made here, out of the table's folder)
                var folder = f.Role == LibraryRoles.Rom ? pm.RomsDir : pm.AltColorDir;
                var linked = pm.Own && Path.GetDirectoryName(plan.Vpx) is { } tableDir
                    ? LibraryCheck.LinkProblem(tableDir, Path.GetRelativePath(tableDir, folder).Replace('\\', '/') + "/" + f.Place)
                    : LibraryCheck.LinkProblem(folder, f.Place);
                if (linked is not null) { kept |= !parent; continue; }
                // also when an interrupted pass made the folder already: its scores go there from now on
                if (f.Role == LibraryRoles.Rom && !parent && Path.GetDirectoryName(plan.Vpx) is { } own
                    && pm.RomsDir.Equals(Path.Combine(own, "pinmame", "roms"), StringComparison.OrdinalIgnoreCase)) plan.OwnRom = dest;
                switch (Look(dest, f))
                {
                    case Found.Missing: plan.Place.Add(new Item(f, dest, false)); break;
                    case Found.Same: if (!records.Untouched(dest)) records.Set(dest, f, tableFile.Place, adopted: !records.Files.ContainsKey(dest)); break;
                    case Found.Ours:
                        if (f.Role == LibraryRoles.Rom && ZipHeld(f.Place)) _later = true;
                        else plan.Place.Add(new Item(f, dest, true));
                        break;
                    case Found.Theirs: kept |= !parent; break;
                }
            }
        if (kept) RomKept++;
        return plan;
    }

    /// <summary>
    /// The curator's settings (view, options, volume) for a table that is the library's: whether they would change
    /// something here, and with <paramref name="write"/> set, that change made. Looked at again after a table's files
    /// are placed: its first .ini brings them along.
    /// </summary>
    bool Settings(Plan plan, bool write)
    {
        var ini = Path.ChangeExtension(plan.Vpx, ".ini");
        var placed = records.Settings.GetValueOrDefault(ini);
        var curator = TableSettings.Of(plan.Table);
        if (curator.Count == 0 && placed is null && !records.Untouched(ini)) return false;
        var here = Discovery.TableIni.Read(ini);
        // an .ini that is still the one the library placed: every setting in it is the library's, also a full volume
        if (records.Untouched(ini))
        {
            var gone = (placed ?? []).Where(p => p.Value is "" && !here.ContainsKey(p.Key)).ToList(); // what the library took away stays known
            placed = new(here, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, none) in gone) placed[name] = none;
        }
        placed ??= TableSettings.Map<string>();
        var (change, remember) = Discovery.TableIni.Follow(here, placed, curator);
        if (change.Keys.Where(TableSettings.IsOption).ToList() is { Count: > 0 } options && Competing(plan))
        {
            foreach (var name in options)
            {
                change.Remove(name);
                if (placed.TryGetValue(name, out var before)) remember[name] = before; else remember.Remove(name);
            }
            SettingsLater++;
            _later = true;
        }
        // the curator's cabinet view and its eye are one picture: both follow, or, once the member moved one of them, neither
        const string View = TableSettings.CabinetView;
        var eyePlaced = records.Eyes.GetValueOrDefault(ini);
        IReadOnlyDictionary<string, string>? eye = null, eyeKept = eyePlaced;
        var want = plan.Table.Eye ?? (curator.ContainsKey(View) ? null : TableSettings.Map<string>()); // null: the list says nothing about it
        var own = Discovery.TableIni.ReadEye(ini);
        var now = TableSettings.FullEye(own, EyeDefaults);
        var view = change.TryGetValue(View, out var coming) ? coming : here.GetValueOrDefault(View);
        bool curators = TableSettings.Same(View, view, curator.GetValueOrDefault(View));
        bool same = want is { Count: > 0 } && TableSettings.SameEye(now, want);
        // the curator's view is here and not the one placed before: the member took it (a post in Discord), and its eye with it
        bool taken = curators && !change.ContainsKey(View) && placed.TryGetValue(View, out var was) && !TableSettings.Same(View, was is "" ? null : was, view);
        bool moved = !same && !taken && eyePlaced is not null && !records.Untouched(ini) && !TableSettings.SameEye(now, eyePlaced);
        if (moved && change.Remove(View))
        {
            if (placed.TryGetValue(View, out var before)) remember[View] = before; else remember.Remove(View);
        }
        else if (!curators) eyeKept = null; // a view of the member's own: so is the eye
        else if (same) eyeKept = want;
        else if (!moved && want is { Count: > 0 }) (eye, eyeKept) = (want, want);
        else if (!moved && want is not null && eyePlaced is not null) (eye, eyeKept) = (own.Count > 0 ? want : null, null); // the curator's view is gone
        // no record of an eye, and one is here: it may be the member's
        if (write && eye is not null && own.Count > 0 && eyePlaced is null && !records.Untouched(ini)
            && !File.GetAttributes(ini).HasFlag(FileAttributes.ReadOnly)) Discovery.TableIni.Keep(ini, Path.Combine(LocalState.Dir, "setup-backups"));
        bool changes = change.Count > 0 || eye is not null;
        if (changes && File.Exists(ini) && File.GetAttributes(ini).HasFlag(FileAttributes.ReadOnly)) return false; // the member keeps it as it is
        if (changes && !write) return true;
        if (changes)
        {
            // an .ini that is still the one the library placed stays the library's, so it leaves with its table
            var rec = records.Untouched(ini) ? records.Files[ini] : null;
            Discovery.TableIni.Write(ini, change, eye is null ? null : TableSettings.EyeChanges(eye));
            if (rec is not null && cache.Get(ini, () => true) is var (size, sha))
                records.Files[ini] = rec with { Sha256 = sha, Size = size, Modified = File.GetLastWriteTimeUtc(ini).Ticks };
        }
        bool learned = !remember.SequenceEqual(records.Settings.GetValueOrDefault(ini) ?? []) || !(eyeKept ?? TableSettings.Map<string>()).SequenceEqual(eyePlaced ?? []);
        if (eyeKept is null) records.Eyes.Remove(ini); else records.Eyes[ini] = new(eyeKept.ToDictionary(), StringComparer.OrdinalIgnoreCase);
        if (remember.Count == 0) records.Settings.Remove(ini); else records.Settings[ini] = remember;
        // at once, also for a first .ini that brought them along: the watch loop sees the file, and must not take it for the member's own change
        if (write && (changes || learned)) records.Save();
        return changes;
    }

    bool _later;

    /// <summary>The eye in this VPin's own VPX settings (<see cref="Discovery.TableIni.EyeDefaults"/>).</summary>
    public IReadOnlyDictionary<string, string> EyeDefaults { get; init; } = TableSettings.Map<string>();

    /// <summary>After a pass: tables whose ROM could not be placed, because it is not certain where this VPin keeps ROMs.</summary>
    public int RomMissing { get; private set; }
    /// <summary>After a pass: tables whose ROM went into a <c>pinmame</c> folder of their own, made for it (<see cref="PinMamePlace.Own"/>).</summary>
    public int OwnFolders { get; private set; }
    /// <summary>After a pass: tables for which a ROM or colour file of the member's own, with other content, was left as it is.</summary>
    public int RomKept { get; private set; }

    /// <summary>After a pass, or during one: bytes downloaded in it. Files this VPin already had (adopted, moved, copied) are not counted.</summary>
    public long Downloaded { get; private set; }
    /// <summary>The time this pass spent downloading.</summary>
    public TimeSpan Fetching => _fetching.Elapsed;
    readonly System.Diagnostics.Stopwatch _fetching = new();
    /// <summary>After a pass: tables whose settings were set to the curator's.</summary>
    public int SettingsSet { get; private set; }
    /// <summary>After a pass: above 0 when settings could not be written this time (the .ini is in use, or a competition runs on the table).</summary>
    public int SettingsLater { get; private set; }
    int _placed, _toPlace;
    long _toFetch;
    /// <summary>What the pass expected to place and download, as its progress lines say it.</summary>
    internal (int Tables, long Bytes) Expected => (_toPlace, _toFetch);

    /// <summary>
    /// About how many tables this pass places and how much it downloads, for the progress lines. From names and sizes
    /// alone, with nothing hashed or changed: a table file or sidecar that is not at its place with the list's size
    /// counts, unless this VPin has that content elsewhere (it is then moved or copied). A part downloaded earlier is
    /// taken off. ROM and colour files are small and not counted.
    /// </summary>
    void Expect(LibraryList list, IReadOnlySet<string>? forced)
    {
        var have = records.Files.Values.Select(r => r.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var t in list.Tables)
        {
            // a table of the member's own (its file is there, and not as the library placed it) is not replaced by
            // itself, so it is not counted: only when the member said yes to it
            var table = t.Files.First(f => f.Role == LibraryRoles.Table);
            try
            {
                var vpx = new FileInfo(LibraryFolder.FileAt(_root, table.Place));
                if (vpx.Exists && vpx.Length != table.Size && !Unchanged(vpx.FullName) && forced?.Contains(table.Place) != true) continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            bool any = false;
            foreach (var f in t.Files.Where(f => f.Role is LibraryRoles.Table or LibraryRoles.Sidecar))
            {
                try
                {
                    var dest = new FileInfo(LibraryFolder.FileAt(_root, f.Place));
                    if (dest.Exists && dest.Length == f.Size) continue;
                    any = true;
                    if (have.Contains(f.Sha256)) continue;
                    var tmp = new FileInfo(dest.FullName + TmpSuffix);
                    _toFetch += f.Size - (tmp.Exists && tmp.Length <= f.Size ? tmp.Length : 0);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { any = true; }
            }
            if (any) _toPlace++;
        }
    }

    /// <summary>
    /// One pass. With <paramref name="install"/> false (manual mode) nothing is written except what the member said yes
    /// to: <paramref name="forced"/> names tables (their places) to install whole, also over the member's own files.
    /// </summary>
    public async Task<InstallOutcome> RunAsync(LibraryList list, bool install, IReadOnlySet<string>? forced = null, CancellationToken ct = default)
    {
        _later = false;
        (RomMissing, RomKept, OwnFolders, SettingsSet, SettingsLater) = (0, 0, 0, 0, 0);
        _backupBytes.Clear();
        _children = list.Tables.SelectMany(t => (t.Parents ?? []).SelectMany(p => t.Files.Where(f => f.Role == LibraryRoles.Rom), (p, f) => (Parent: p.Place, Rom: Path.GetFileNameWithoutExtension(f.Place))))
            .ToLookup(c => c.Parent, c => c.Rom, StringComparer.OrdinalIgnoreCase);
        string? problem = null;
        string? held = install && AskBeforeMuch ? LosesMuch(list) : null;
        if (held is not null) install = false;
        (Downloaded, _placed, _toPlace, _toFetch) = (0, 0, 0, 0);
        _fetching.Reset();
        if (install) Expect(list, forced);
        int added = 0, updated = 0, removed = 0, waiting = 0;
        var own = new List<LibraryOwn>();
        var wanted = list.AllFiles().Where(f => InFolder(f.Role)).Select(f => LibraryFolder.FileAt(_root, f.Place))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tmpKept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int toGet = 0, differ = 0, same = 0;
        try
        {
            foreach (var t in list.Tables)
            {
                if (!keepGoing()) throw new LibraryPausedException();
                bool force = forced?.Contains(t.Files.First(f => f.Role == LibraryRoles.Table).Place) == true;
                var plan = PlanFor(t, force);
                foreach (var i in plan.Place) tmpKept.Add(i.Tmp);
                if (plan.Kind == Kind.Own)
                {
                    differ++;
                    own.Add(new LibraryOwn(plan.Place0, t.Name, t.Files.First(f => f.Role == LibraryRoles.Table).Sha256));
                    continue;
                }
                bool files = plan.Place.Count > 0 || plan.Retire.Count > 0, settings;
                bool display = plan.Place.Any(i => i.File.Role == LibraryRoles.Display);
                try { settings = Settings(plan, write: false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { settings = false; _later = true; } // its .ini is in use
                if (!files && !settings) { same++; continue; }
                if (!install && !force)
                {
                    if (plan.Kind == Kind.Same && !settings && !display) same++; // only an extra (a ROM, a first .ini) is missing
                    else { waiting++; if (plan.Kind == Kind.Get) toGet++; else differ++; }
                    continue;
                }
                try
                {
                    long before = Downloaded;
                    bool moved = files && await PlaceAsync(plan, wanted, used, ct, asked: force);
                    if (moved) display = false; // it moved with its table
                    // a table's first .ini may have brought them along already: then this only remembers them
                    try
                    {
                        bool wrote = Settings(plan, write: true);
                        if (moved) settings = wrote; // its .ini moved with it, settings and all
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { settings = false; SettingsLater++; _later = true; } // the table is in place, its .ini is in use
                    if (settings) SettingsSet++;
                    // a table's own files were placed (not only a ROM or a first .ini that was missing): one line for it
                    if (plan.Kind != Kind.Same)
                        Log.Info("[library] " + LibraryProgress.Line(++_placed, _toPlace, t.Name, moved, Downloaded - before, Downloaded, _toFetch, _fetching.Elapsed));
                    if (plan.Kind == Kind.Get && !moved) { added++; Added.Add(plan.Place0); }
                    else if (plan.Kind == Kind.Update || (settings || display) && TellSettings) { updated++; Updated.Add(plan.Place0); }
                    same++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or HttpRequestException)
                {
                    // this table waits (a full disk, a file in use, a download that did not match); the others go on
                    Failed.Add(plan.Place0);
                    problem ??= $"{t.Name}: {ex.Message}";
                    _later = true;
                    if (plan.Kind == Kind.Get) toGet++; else if (plan.Kind == Kind.Update) differ++; else same++;
                }
            }

            // playlist files belong to no table: placed where the curator has them, replaced only while they are still
            // what the library placed; one the member has there with other content is theirs and stays
            foreach (var f in install ? list.Files ?? [] : [])
            {
                if (!keepGoing()) throw new LibraryPausedException();
                var dest = LibraryFolder.FileAt(_root, f.Place);
                var plan = new Plan(new LibraryTable(f.Place, [f]), dest);
                try
                {
                    var found = Look(dest, f);
                    if (found == Found.Same && !records.Untouched(dest)) records.Set(dest, f, f.Place, adopted: !records.Files.ContainsKey(dest));
                    if (found is Found.Same or Found.Theirs) continue;
                    plan.Place.Add(new Item(f, dest, found == Found.Ours));
                    tmpKept.Add(plan.Place[0].Tmp);
                    await PlaceAsync(plan, wanted, used, ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or HttpRequestException)
                {
                    problem ??= $"{f.Place}: {ex.Message}";
                    _later = true;
                }
            }

            // what left the library: the library's own files go to the backups; ROM and colour files always stay
            // decided per table: when its .vpx is the member's own by now (changed, or put there by them), all of that
            // table's files stay, also a backglass or script the library placed
            foreach (var table in records.Files.Where(r => InFolder(r.Value.Role) && !wanted.Contains(r.Key) && !used.Contains(r.Key)).ToList()
                         .GroupBy(r => r.Value.Table, StringComparer.OrdinalIgnoreCase))
            {
                bool theirs = TableIsTheirs(table.Key);
                foreach (var (path, rec) in table)
                {
                    if (theirs || !File.Exists(path) || !Unchanged(path)) // the member's own now: left alone, but for PinBot's frame
                    {
                        if (rec.Role == LibraryRoles.Display && !LibraryFrames.TakeOut(path)) _later = true;
                        else records.Files.Remove(path);
                        continue;
                    }
                    if (!install) { if (rec.Role == LibraryRoles.Table) waiting++; continue; }
                    try
                    {
                        Backup(path);
                        records.Files.Remove(path);
                        if (rec.Role == LibraryRoles.Table)
                        {
                            removed++;
                            TableChanged?.Invoke(path, null);
                            Log.Info($"[library] removed: {Path.GetFileNameWithoutExtension(path)} (to the backups)");
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problem ??= $"{Path.GetFileName(path)}: {ex.Message}"; _later = true; }
                }
            }

            // the settings of a table that is neither listed nor the library's any more: there is nothing left to follow
            foreach (var ini in records.Settings.Keys.ToList())
                if (Path.ChangeExtension(ini, ".vpx") is var vpx && !wanted.Contains(vpx) && !records.Files.ContainsKey(vpx)) records.Settings.Remove(ini);
            foreach (var ini in records.Eyes.Keys.Where(i => !records.Settings.ContainsKey(i)).ToList()) records.Eyes.Remove(ini);

            // downloads of tables that are no longer wanted
            foreach (var tmp in records.Tmp.Where(t => !tmpKept.Contains(t)).ToList())
            {
                try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                records.Tmp.Remove(tmp);
            }
            Prune();
        }
        finally { records.Save(); }
        return new InstallOutcome(new LibraryComparison(toGet, differ, same), added, updated, removed, waiting, own, problem, _later, held);
    }

    /// <summary>Whether the .vpx at this place of the library is the member's own by now: then the files beside it stay with it.</summary>
    bool TableIsTheirs(string place) => LibraryFolder.FileAt(_root, place) is var vpx && File.Exists(vpx) && !Unchanged(vpx);

    /// <summary>Gets a table's files ready next to their destinations, then swaps them in together. Returns whether the table only moved.</summary>
    async Task<bool> PlaceAsync(Plan plan, HashSet<string> wanted, HashSet<string> used, CancellationToken ct, bool asked = false)
    {
        // a file this VPin already has under another name is moved (its old place left the library) or copied, never
        // downloaded. One beside a table that is the member's own by now is copied: it stays with that table
        long toWrite = 0;
        foreach (var item in plan.Place)
        {
            var local = records.Files.Where(r => r.Value.Role != LibraryRoles.Display && r.Value.Sha256.Equals(item.File.Sha256, StringComparison.OrdinalIgnoreCase)
                    && !r.Key.Equals(item.Dest, StringComparison.OrdinalIgnoreCase) && !used.Contains(r.Key) && Unchanged(r.Key))
                .Select(r => r.Key).OrderBy(wanted.Contains).FirstOrDefault();
            if (local is not null && !wanted.Contains(local) && SameDrive(local, item.Dest) && InFolder(item.File.Role) && !TableIsTheirs(records.Files[local].Table))
            {
                item.MoveFrom = local;
                used.Add(local);
                continue;
            }
            var tmp = new FileInfo(item.Tmp);
            toWrite += item.File.Size - (tmp.Exists && tmp.Length <= item.File.Size ? tmp.Length : 0);
        }
        // a table that only moves takes this VPin's own .ini along: the curator's is not placed instead of it
        if (plan.Place.FirstOrDefault(i => i.File.Role == LibraryRoles.Table)?.MoveFrom is { } oldPlace && File.Exists(Path.ChangeExtension(oldPlace, ".ini")))
            plan.Place.RemoveAll(i => i.File.Role == LibraryRoles.Ini);
        // and so does a display layout of the member's own
        if (plan.Place.FirstOrDefault(i => i.File.Role == LibraryRoles.Table)?.MoveFrom is { } movedFrom
            && Path.ChangeExtension(movedFrom, ".nix") is var theirNix && File.Exists(theirNix) && !Unchanged(theirNix))
            plan.Place.RemoveAll(i => i.File.Role == LibraryRoles.Display);
        foreach (var drive in plan.Place.Where(i => i.MoveFrom is null).Select(i => Path.GetPathRoot(i.Dest)!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            long free;
            try { free = new DriveInfo(drive).AvailableFreeSpace; }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { continue; }
            if (free - toWrite < KeepFreeBytes) throw new IOException($"not enough free space on {drive} ({free >> 20} MB free, {toWrite >> 20} MB needed)");
        }
        // what this table replaces must fit in the backups, or nothing of it is fetched or changed
        NeedRoom(plan.Place.Select(i => i.Dest).Concat(plan.Retire));
        foreach (var item in plan.Place.Where(i => i.MoveFrom is null))
        {
            if (!keepGoing()) throw new LibraryPausedException();
            Directory.CreateDirectory(Path.GetDirectoryName(item.Dest)!);
            if (!records.Tmp.Contains(item.Tmp, StringComparer.OrdinalIgnoreCase)) { records.Tmp.Add(item.Tmp); records.Save(); }
            var tmp = new FileInfo(item.Tmp);
            if (!tmp.Exists || tmp.Length != item.File.Size)
            {
                var local = records.Files.Where(r => r.Value.Role != LibraryRoles.Display && r.Value.Sha256.Equals(item.File.Sha256, StringComparison.OrdinalIgnoreCase) && Unchanged(r.Key))
                    .Select(r => r.Key).FirstOrDefault();
                if (local is not null) File.Copy(local, item.Tmp, overwrite: true);
                else
                {
                    // what a download adds to its part is counted, also when it is stopped half way
                    long had = tmp.Exists && tmp.Length <= item.File.Size ? tmp.Length : 0;
                    _fetching.Start();
                    try { await fetch(item.File, item.Tmp, ct); }
                    finally
                    {
                        _fetching.Stop();
                        tmp.Refresh();
                        if (tmp.Exists && tmp.Length > had) Downloaded += tmp.Length - had;
                    }
                }
            }
            if (!Hash(item.Tmp).Equals(item.File.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(item.Tmp);
                throw new InvalidDataException($"{item.File.Place} did not arrive as the list names it; it is fetched again");
            }
        }
        if (!keepGoing()) throw new LibraryPausedException();

        // the fix is looked at once more: a script the member edited while the files came down is theirs, not moved
        if (plan.Fix is { } fix && File.Exists(fix) && !OurFix(fix))
            throw new InvalidDataException($"the script next to {Path.GetFileName(plan.Vpx)} changed while its update was fetched: it is looked at again");

        // the member's own files among what is about to be replaced (not the library's, nor a fix PinBot installed)
        var theirs = !asked ? [] : plan.Place.Select(i => i.Dest).Concat(plan.Retire)
            .Where(p => File.Exists(p) && !Unchanged(p) && !OurFix(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // everything is here and checked: the swap is renames on the same drive
        var done = new List<Item>();
        var retired = new List<(string Path, string Backup)>();
        try
        {
            foreach (var item in plan.Place)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(item.Dest)!);
                if (File.Exists(item.Dest)) item.Backup = Backup(item.Dest);
                done.Add(item);
                File.Move(item.MoveFrom ?? item.Tmp, item.Dest);
            }
            foreach (var path in plan.Retire) retired.Add((path, Backup(path)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // one file could not be swapped (in use?): the table goes back to how it was, whole
            foreach (var (path, backup) in retired) TryMove(backup, path);
            foreach (var item in Enumerable.Reverse(done))
            {
                TryMove(item.Dest, item.MoveFrom ?? item.Tmp); // the new file, if it got there (the old one is in the backups by now)
                if (item.Backup is not null) TryMove(item.Backup, item.Dest);
            }
            throw;
        }
        // the swap is done and can't be taken back from here. A fix whose table just changed is no longer PinBot's to
        // undo or to move aside, also when the list names that very script as the table's own. Before the watcher
        // hears of the new table, so it never looks at the fix's record again.
        if (plan.Fix is { } gone) Discovery.FixFiles.Forget(gone);
        var tablePlace = plan.Place0;
        bool movedOnly = false;
        foreach (var item in plan.Place)
        {
            records.Set(item.Dest, item.File, tablePlace, adopted: false);
            records.Tmp.RemoveAll(t => t.Equals(item.Tmp, StringComparison.OrdinalIgnoreCase));
            if (item.MoveFrom is not null) records.Files.Remove(item.MoveFrom);
            if (item.File.Role != LibraryRoles.Table) continue;
            if (item.MoveFrom is { } from)
            {
                movedOnly = true;
                // this VPin's own view of the table moves with it
                var (oldIni, newIni) = (Path.ChangeExtension(from, ".ini"), Path.ChangeExtension(item.Dest, ".ini"));
                if (File.Exists(oldIni) && !File.Exists(newIni))
                {
                    var rec = records.Untouched(oldIni) ? records.Files[oldIni] : null;
                    TryMove(oldIni, newIni);
                    records.Files.Remove(oldIni);
                    if (rec is not null && File.Exists(newIni)) records.Files[newIni] = rec with { Table = tablePlace };
                }
                var (oldNix, newNix) = (Path.ChangeExtension(from, ".nix"), Path.ChangeExtension(item.Dest, ".nix"));
                if (File.Exists(oldNix) && !File.Exists(newNix) && !Unchanged(oldNix)) TryMove(oldNix, newNix);
                if (records.Settings.Remove(oldIni, out var settings)) records.Settings[newIni] = settings;
                if (records.Eyes.Remove(oldIni, out var eye)) records.Eyes[newIni] = eye;
                TableChanged?.Invoke(from, item.Dest);
            }
            else if (item.Replace) TableChanged?.Invoke(item.Dest, null);
        }
        // the table got a pinmame folder of its own: that is where its scores go from now on, so it is read again
        if (plan.OwnRom is { } rom && plan.Place.Any(i => i.Dest == rom && !i.Replace))
        {
            OwnFolders++;
            TableChanged?.Invoke(plan.Vpx, null);
        }
        foreach (var (path, _) in retired) records.Files.Remove(path);
        // a fix that left with its table is no longer PinBot's to undo or to move aside
        foreach (var path in retired.Select(r => r.Path).Concat(plan.Place.Where(i => i.Backup is not null).Select(i => i.Dest)))
            if (path.EndsWith(".vbs", StringComparison.OrdinalIgnoreCase)) Discovery.FixFiles.Forget(path);
        // the member said yes to this one: what it changed is kept, so they can take it back
        if (asked)
            Replaced?.Invoke(plan.Place0, plan.Place.Where(i => i.File.Role is LibraryRoles.Table or LibraryRoles.Sidecar or LibraryRoles.Display).Select(i => new UndoFile(i.Dest, i.Backup))
                .Concat(retired.Select(r => new UndoFile(r.Path, r.Backup))).ToList(), theirs);
        records.Save();
        return movedOnly;
    }

    static void TryMove(string from, string to)
    {
        try { if (File.Exists(from) && !File.Exists(to)) File.Move(from, to); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn($"[library] could not put {to} back: {ex.Message} (it is at {from})"); }
    }

    static bool SameDrive(string a, string b) => string.Equals(Path.GetPathRoot(a), Path.GetPathRoot(b), StringComparison.OrdinalIgnoreCase);

    string Hash(string file)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        var buffer = new byte[1 << 20];
        int n;
        while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            sha.AppendData(buffer, 0, n);
            if (!keepGoing()) throw new LibraryPausedException();
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    // ---------------- backups ----------------

    /// <summary>
    /// Moves a file into the backups on its own drive: under the library folder for a table's files, next to it for
    /// PinMAME's. The copy gets another ending, so nothing takes it for a table or a ROM. Returns where it is.
    /// </summary>
    string Backup(string path)
    {
        bool inRoot = Discovery.VpxSetups.IsUnder(path, _root);
        var backups = BackupsFor(path);
        Reserve(backups, new FileInfo(path).Length, keep: true);
        _stamp ??= DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        var target = Path.Combine(backups, _stamp, (inRoot ? Path.GetRelativePath(_root, path) : Path.GetFileName(path)) + BackupSuffix);
        for (int n = 2; File.Exists(target); n++) target = Path.Combine(backups, _stamp + "-" + n, (inRoot ? Path.GetRelativePath(_root, path) : Path.GetFileName(path)) + BackupSuffix);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(path, target);
        if (!records.BackupDirs.Contains(backups, StringComparer.OrdinalIgnoreCase)) records.BackupDirs.Add(backups);
        return target;
    }

    string BackupsFor(string path) =>
        Path.Combine(Discovery.VpxSetups.IsUnder(path, _root) ? _root : Path.GetDirectoryName(path)!, BackupFolder);

    /// <summary>What each backups folder holds, as of this pass (with what the pass added).</summary>
    readonly Dictionary<string, long> _backupBytes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Throws when the files there now would not all fit in their backups: asked before anything of a table is fetched or changed.</summary>
    void NeedRoom(IEnumerable<string> paths)
    {
        foreach (var dir in paths.Where(File.Exists).GroupBy(BackupsFor, StringComparer.OrdinalIgnoreCase))
            Reserve(dir.Key, dir.Sum(p => new FileInfo(p).Length), keep: false);
    }

    /// <summary>
    /// Makes sure <paramref name="bytes"/> more fit in a backups folder. Old backups go to make room, but never the
    /// newest and never one younger than <see cref="MinBackupAge"/>: when it still does not fit, this throws, and
    /// what was to be replaced or removed stays where it is. A folder that is empty takes anything.
    /// </summary>
    void Reserve(string backups, long bytes, bool keep)
    {
        if (!_backupBytes.TryGetValue(backups, out var used)) used = _backupBytes[backups] = Prune(backups, 0);
        if (used > 0 && used + bytes > MaxBackupBytes) used = _backupBytes[backups] = Prune(backups, bytes);
        if (used > 0 && used + bytes > MaxBackupBytes)
            throw new IOException($"the backups in {backups} are full ({used >> 20} MB of {MaxBackupBytes >> 20} MB), so nothing more is replaced or removed. " +
                                  $"A backup is kept at least {MinBackupAge.Days} days: delete older ones there yourself to go on sooner");
        if (keep) _backupBytes[backups] = used + bytes;
    }

    void Prune()
    {
        foreach (var backups in records.BackupDirs.ToList())
        {
            if (!Directory.Exists(backups)) records.BackupDirs.Remove(backups);
            else Prune(backups, 0);
        }
    }

    /// <summary>
    /// Deletes backups older than <see cref="KeepBackups"/>, and the oldest ones while the folder with
    /// <paramref name="more"/> bytes added would be over its size. The newest backup always stays, and so does every
    /// one younger than <see cref="MinBackupAge"/>: a backup made a minute ago is the member's only copy. Returns what
    /// the folder holds afterwards.
    /// </summary>
    long Prune(string backups, long more)
    {
        try
        {
            if (!Directory.Exists(backups)) return 0;
            var sets = new DirectoryInfo(backups).GetDirectories().Where(d => d.Name.Length >= 15 && d.Name[8] == '-' && d.Name[..8].All(char.IsAsciiDigit))
                .OrderBy(d => d.Name, StringComparer.Ordinal).ToList();
            var sizes = sets.ToDictionary(d => d.FullName, d => d.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length));
            long total = sizes.Values.Sum();
            foreach (var set in sets.SkipLast(1))
            {
                if (!DateTime.TryParseExact(set.Name[..15], "yyyyMMdd-HHmmss", null,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var at)) continue;
                var age = DateTime.UtcNow - at;
                if (age < MinBackupAge || (age <= KeepBackups && total + more <= MaxBackupBytes)) continue;
                try { set.Delete(recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; } // tried again at the next pass
                total -= sizes[set.FullName];
            }
            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return long.MaxValue / 4; } // can't tell: nothing more goes in
    }
}
