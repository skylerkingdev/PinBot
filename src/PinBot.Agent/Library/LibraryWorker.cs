using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PinBot.Contracts;

namespace PinBot.Agent.Library;

/// <summary>
/// What this VPin remembers for the library, in a file of its own (library.json), apart from state.json: a problem here
/// never touches pairing or competitions. Written only once a VPin is the curator's or follows.
/// </summary>
public sealed class LibraryStore
{
    /// <summary>The library folder, once found or chosen (<c>pinbot scan --library DIR</c>).</summary>
    public string? Folder { get; set; }

    /// <summary>Curator's VPin: the curator key (PEM, encrypted with DPAPI for this Windows user) and its public half.</summary>
    public string? ProtectedKey { get; set; }
    public string? PublicKey { get; set; }
    /// <summary>Curator's VPin: the last list published: its number, its hash, and the places of its tables.</summary>
    public long Number { get; set; }
    public string? PublishedSha { get; set; }
    public List<string> PublishedTables { get; set; } = [];

    /// <summary>Follower: the curator's public key, taken from the server, and the newest list seen (number and hash).</summary>
    public string? CuratorKey { get; set; }
    public long SeenNumber { get; set; }
    public string? SeenSha { get; set; }

    /// <summary>
    /// Each ROM's parents, nearest first, as PinMAME last named them (<see cref="Library.RomParents"/>). Kept, so a time
    /// without an answer never takes them out of the list. The names are in lower case.
    /// </summary>
    public Dictionary<string, List<string>> RomParents { get; set; } = [];
    public IReadOnlyList<string> ParentsOf(string rom) => RomParents.GetValueOrDefault(rom.ToLowerInvariant()) ?? [];

    public static string FilePath => Path.Combine(LocalState.Dir, "library.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>The folder the file named when this was read: a save tells from it whether the folder was chosen meanwhile.</summary>
    string? _loadedFolder;

    public static LibraryStore Load()
    {
        var store = Read();
        store._loadedFolder = store.Folder;
        return store;
    }

    static LibraryStore Read()
    {
        try
        {
            if (!File.Exists(FilePath)) return new();
            // another PinBot (pinbot scan --library) may replace the file this moment: reading never stands in its way
            using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            return JsonSerializer.Deserialize<LibraryStore>(reader.ReadToEnd(), Json) ?? new();
        }
        catch (JsonException) { return new(); }
        catch (FileNotFoundException) { return new(); }
    }

    /// <summary>
    /// Saves what the running PinBot knows. A folder that was chosen on the VPin since this was read
    /// (<see cref="Choose"/>, by <c>pinbot scan --library</c> in another process) is kept: the owner's choice is never
    /// undone by a save that started before it.
    /// </summary>
    public void Save() => Locked(() =>
    {
        var onDisk = Read().Folder;
        if (!string.Equals(onDisk, _loadedFolder, StringComparison.OrdinalIgnoreCase)) Folder = onDisk;
        Write();
    });

    /// <summary>The owner's choice of the library folder: changes nothing else in the file, whatever the running PinBot saves meanwhile.</summary>
    public static void Choose(string folder) => Locked(() =>
    {
        var store = Read();
        store.Folder = folder;
        store.Write();
    });

    void Write()
    {
        Directory.CreateDirectory(LocalState.Dir);
        var tmp = $"{FilePath}.{Environment.ProcessId}-{Environment.CurrentManagedThreadId}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            for (int tries = 0; ; tries++)
            {
                try { File.Move(tmp, FilePath, overwrite: true); break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && tries < 20) { Thread.Sleep(25); } // read or replaced this moment
            }
            _loadedFolder = Folder;
        }
        finally { try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>
    /// One writer at a time, across processes (a lock file next to library.json). A lock that can't be had within two
    /// seconds is not waited for: the library must never stop PinBot.
    /// </summary>
    static void Locked(Action write)
    {
        Directory.CreateDirectory(LocalState.Dir);
        FileStream? held = null;
        for (int tries = 0; tries < 40 && held is null; tries++)
        {
            try { held = new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(50); }
        }
        try { write(); }
        finally { held?.Dispose(); }
    }

    /// <summary>The curator key of this VPin, made the first time it is needed. A key this Windows user can't read is replaced.</summary>
    public string CuratorKeyPem()
    {
        if (ProtectedKey is { } stored)
        {
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser)); }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                Log.Warn("[library] the curator key on this VPin can't be read (another Windows user, or Windows was set up again): making a new one");
            }
        }
        var (pem, pub) = UpdateSigning.NewKey();
        ProtectedKey = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(pem), null, DataProtectionScope.CurrentUser));
        PublicKey = pub;
        Number = 0;
        PublishedSha = null;
        PublishedTables = [];
        Save();
        Log.Good($"[library] this VPin is the curator's: curator key {UpdateSigning.ShortKey(pub)} created");
        return pem;
    }
}

/// <summary>
/// The library on a VPin (docs/LIBRARY.md). As the curator's VPin it lists the library folder, sends the server the
/// files it doesn't have, signs the list and publishes it; as a follower it checks the curator's list and makes its own
/// library folder match (<see cref="LibraryInstaller"/>).
///
/// It runs in a task of its own with its own connection, does nothing at all until the server names this VPin the
/// curator's or a follower, works only while no table runs, and keeps every failure to itself: the watch loop only
/// ever hands it values (<see cref="Notify"/>, <see cref="SetIdle"/>, <see cref="FolderChanged"/>), none of which can
/// block or throw.
/// </summary>
/// <param name="installed">the VPX setups and table folders as PinBot knows them now (a drive can come later)</param>
/// <param name="tables">the VPin's tables as PinBot knows them now (the curator's VPin reads each table's ROM from it)</param>
public sealed class LibraryWorker(HttpClient http, Func<Discovery.Installations> installed, Func<IReadOnlyList<Discovery.TableInfo>>? tables = null)
{
    /// <summary>After the folder changed, this long before it is read: the wait table updates use (a copy still in progress).</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(45);
    static readonly TimeSpan Again = TimeSpan.FromHours(1);
    static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(5);
    /// <summary>Something waits (a ROM held for a competition, a file in use): looked at again after this long.</summary>
    static readonly TimeSpan LaterAfter = TimeSpan.FromMinutes(10);
    /// <summary>A follower's library folder is away: looked for again after this long.</summary>
    public TimeSpan AwayAgain { get; init; } = LaterAfter;
    /// <summary>Files go up and come down in pieces this size: each is one short request, and a table can start between any two.</summary>
    public const int PartBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Whether a ROM's <c>.zip</c> must not be replaced now. By default: while a competition on this VPin uses that ROM,
    /// as the watch loop last said (<see cref="SetHeldRoms"/>), and every ROM until it has said so once.
    /// </summary>
    public Func<string, bool>? RomHeld { get; set; }
    /// <summary>
    /// A table file was replaced or removed (no new place), or moved. By default the change is kept for the watch
    /// loop (<see cref="TakeTableChanges"/>), which alone changes what PinBot remembers about a table.
    /// </summary>
    public Action<string, string?>? TableChanged { get; set; }

    volatile IReadOnlySet<string>? _heldRoms;
    readonly System.Collections.Concurrent.ConcurrentQueue<(string From, string? To)> _tableChanges = new();

    /// <summary>From the watch loop: the ROMs a competition on this VPin uses now (its high-score file is prepared, or about to be).</summary>
    public void SetHeldRoms(IEnumerable<string> roms) => _heldRoms = roms.ToHashSet(StringComparer.OrdinalIgnoreCase);

    public bool HasTableChanges => !_tableChanges.IsEmpty;

    /// <summary>For the watch loop: the table files the library replaced, removed or moved since it last asked.</summary>
    public List<(string From, string? To)> TakeTableChanges()
    {
        var taken = new List<(string, string?)>();
        while (_tableChanges.TryDequeue(out var change)) taken.Add(change);
        return taken;
    }

    volatile string? _role;
    volatile string? _note;
    long _number;
    volatile bool _idle;
    volatile bool _due;
    bool _away;
    long _settleUntilTicks;
    /// <summary>While a follower's pass runs, and this long after one that changed table files, a changed table file is its own doing.</summary>
    public static readonly TimeSpan OwnChanges = TimeSpan.FromSeconds(90);
    long _ownChangesUntilTicks;
    /// <summary>Until when the folder is left to settle after its last change (the earliest time: never changed).</summary>
    internal DateTime SettleUntil => new(Interlocked.Read(ref _settleUntilTicks), DateTimeKind.Utc);
    readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>
    /// From the server's answer: the library's current list number, this VPin's part in it (null: none), and a note that
    /// changes when the VPin should look again (the member's mode, an answer they gave in Discord).
    /// </summary>
    public void Notify(long number, string? role, string? note = null)
    {
        if (role == _role && number == Interlocked.Read(ref _number) && note == _note) return;
        if (role != _role) (_held, _reported) = (Unknown, null); // a new part: the server knows nothing from this VPin yet
        _role = role;
        _note = note;
        Interlocked.Exchange(ref _number, number);
        _due = role is not null;
        Wake();
    }

    /// <summary>Whether no VPX is open.</summary>
    public void SetIdle(bool idle)
    {
        if (idle == _idle) return;
        _idle = idle;
        if (idle && _due) Wake();
    }

    /// <summary>A table file appeared, changed or went: the folder is read again once it has been quiet for a while.</summary>
    public void FolderChanged()
    {
        if (_role is null) return;
        // a follower's own pass renames table files; those are not news, and need no second pass
        if (_role == LibraryVPin.Follower && DateTime.UtcNow.Ticks < Interlocked.Read(ref _ownChangesUntilTicks)) return;
        Interlocked.Exchange(ref _settleUntilTicks, (DateTime.UtcNow + Settle).Ticks);
        _due = true;
        Wake();
    }

    /// <summary>This VPin follows a library: its worker is the one that changes the library's files.</summary>
    public bool Follows => _role == LibraryVPin.Follower;

    /// <summary>The frame was turned on or off: a pass puts it around the library's own layouts, or takes it away.</summary>
    public void FrameChanged()
    {
        _due = true;
        Wake();
    }

    void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { } // a pass is already due
    }

    DateTime _checkedVpx;
    bool _vpxStarted;

    /// <summary>
    /// Asked between files and every megabyte: no VPX may have opened. The watch loop says so within seconds; a new
    /// VPX process is also looked for here, every two seconds while library work is under way.
    /// </summary>
    bool KeepGoing(CancellationToken ct)
    {
        if (!_idle || ct.IsCancellationRequested) return false;
        if (DateTime.UtcNow - _checkedVpx > TimeSpan.FromSeconds(2))
        {
            _checkedVpx = DateTime.UtcNow;
            _vpxStarted = Native.VpxProcessIds().Count > 0;
        }
        return !_vpxStarted;
    }

    /// <summary>
    /// How often library.json is looked at while nothing is due: a folder chosen on this VPin by another PinBot
    /// (<c>pinbot scan --library</c>) is acted on after at most this long.
    /// </summary>
    public TimeSpan StoreLook { get; init; } = TimeSpan.FromSeconds(30);
    DateTime _storeSeen;
    string? _folderSeen;

    /// <summary>Whether library.json names another library folder than the last pass knew.</summary>
    bool FolderChosenElsewhere()
    {
        try
        {
            var written = File.GetLastWriteTimeUtc(LibraryStore.FilePath);
            if (written == _storeSeen) return false;
            _storeSeen = written;
            var folder = LibraryStore.Load().Folder;
            if (string.Equals(folder, _folderSeen, StringComparison.OrdinalIgnoreCase)) return false;
            _folderSeen = folder;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; } // being written: looked at again
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var notBefore = DateTime.MinValue;
        var lookAgain = DateTime.MaxValue; // the curator's VPin, and one whose folder is away: when it is next read by itself
        string? lastFailure = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var settle = new DateTime(Interlocked.Read(ref _settleUntilTicks), DateTimeKind.Utc);
                var start = settle > notBefore ? settle : notBefore;
                // nothing to do without a part in the library; otherwise a pass when due, idle and settled; the curator's
                // VPin also looks at its folder every hour, and a follower for one that is away (a drive, a share)
                // with nothing due, only library.json is looked at now and then (a folder chosen with pinbot scan); a
                // follower otherwise works only when something changed
                bool nothingDue = _role is not null && !_due;
                var wait = _role is null ? Timeout.InfiniteTimeSpan
                    : nothingDue ? StoreLook
                    : !_idle || _vpxStarted ? TimeSpan.FromSeconds(30)
                    : start > DateTime.UtcNow ? start - DateTime.UtcNow : TimeSpan.Zero;
                if (wait != TimeSpan.Zero)
                {
                    var signalled = await _wake.WaitAsync(wait, ct);
                    if (nothingDue && !signalled && _role is not null)
                    {
                        if (FolderChosenElsewhere())
                        {
                            Log.Info("[library] the library folder was chosen on this VPin: looking again");
                            _due = true;
                        }
                        else if ((_role == LibraryVPin.Curator || _away) && DateTime.UtcNow >= lookAgain) _due = true;
                    }
                    _vpxStarted = false;
                    continue; // decide again with what is true now
                }
                if (_role is not { } role) continue;
                _due = _away = false;
                _folderSeen = LibraryStore.Load().Folder; // what this pass works with: only another choice is news
                try
                {
                    bool later = role == LibraryVPin.Curator ? await CuratorPassAsync(ct) : await FollowerPassAsync(ct);
                    lookAgain = DateTime.UtcNow + (_away ? AwayAgain : Again);
                    lastFailure = null;
                    notBefore = DateTime.MinValue;
                    if (later)
                    {
                        _due = true;
                        notBefore = DateTime.UtcNow + LaterAfter;
                    }
                }
                catch (LibraryPausedException)
                {
                    _due = true; // a table started: continue after it, from the hashes and parts already there
                    Log.Info("[library] paused: a table started");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // anything at all (the server, the network, a locked file, a full disk): the library waits and tries again;
                // nothing else in PinBot hears of it
                _due = true;
                notBefore = DateTime.UtcNow + RetryAfterFailure;
                if (lastFailure != ex.Message) Log.Warn($"[library] {ex.GetType().Name}: {ex.Message}; trying again in 5 minutes");
                lastFailure = ex.Message;
            }
        }
    }

    static string CachePath => Path.Combine(LocalState.Dir, "library-cache.json");

    // ---------------- curator ----------------

    /// <summary>What the server was last told is held back: a reason, null (nothing), or not told anything yet.</summary>
    volatile string? _held = Unknown;
    const string Unknown = "\0";

    /// <summary>A table's ROM name and PinMAME folders, when PinBot is certain of both: then its ROM and colour files are listed.</summary>
    (string Rom, PinMamePlace Place)? PinMameOf(string vpx, IReadOnlyList<Discovery.TableInfo> known)
    {
        var info = known.FirstOrDefault(t => t.TablePath.Equals(vpx, StringComparison.OrdinalIgnoreCase));
        if (info?.Rom is not { Length: > 0 } rom || info.RomSource is not (Discovery.RomSource.Observed or Discovery.RomSource.Script)) return null;
        return PinMameFolders.For(vpx, installed()) is { } place ? (rom, place) : null;
    }

    /// <summary>The ROMs this VPin's PinMAME was asked about since PinBot started, also those it does not know.</summary>
    readonly HashSet<string> _asked = [];

    /// <summary>In place of PinMAME (tests): gets ROM names, gives each one's parents, or null for no answer.</summary>
    internal Func<IReadOnlyCollection<string>, CancellationToken, Task<Dictionary<string, IReadOnlyList<string>>?>>? AskParents { get; set; }

    /// <summary>
    /// Asks this VPin's PinMAME for the parents of these ROMs, once for each while PinBot runs, and keeps them in
    /// <paramref name="store"/>. Without an answer what was known before stays, and the next pass asks again.
    /// </summary>
    async Task LearnParentsAsync(LibraryStore store, IEnumerable<string> roms, CancellationToken ct)
    {
        var ask = roms.Select(r => r.ToLowerInvariant()).Distinct().Where(r => !_asked.Contains(r)).ToList();
        if (ask.Count == 0) return;
        var pinmame = installed().Setups.Where(s => !s.TooOld).Select(s => s.PluginDll).FirstOrDefault(File.Exists);
        if (AskParents is null && pinmame is null) return;
        if (await (AskParents?.Invoke(ask, ct) ?? RomParents.InOwnProcessAsync(pinmame!, ask, ct)) is not { } said) return;
        bool learned = false;
        foreach (var (rom, parents) in said)
        {
            if (store.RomParents.TryGetValue(rom, out var had) && had.SequenceEqual(parents)) continue;
            store.RomParents[rom] = [.. parents];
            learned = true;
        }
        if (learned) store.Save();
        _asked.UnionWith(ask); // only now: what could not be saved is asked again
    }

    /// <summary>
    /// The library folder of this VPin (<see cref="LibraryFolder.Pick"/>). When PinBot can't tell which of several it
    /// is, the VPin's owner is asked in Discord: their answer comes from the server, and counts only when it is one of
    /// the folders this VPin itself named, so a server can never point the library at a folder of its choosing.
    /// </summary>
    async Task<FolderPick> PickAsync(LibraryStore store, CancellationToken ct)
    {
        _folderSeen = store.Folder;
        var inst = installed();
        var pick = LibraryFolder.Pick(inst.TableDirs, store.Folder, inst.Setups.SelectMany(s => s.TableDirs));
        if (pick.Dir is not null || pick.Choices is not { Count: > 1 } choices) return pick;
        using var r = await http.GetAsync("api/v1/agent/library/folder", ct);
        if (!r.IsSuccessStatusCode) return pick; // off, no part in it, or a server from before this
        var answer = (await r.Content.ReadFromJsonAsync<LibraryFolderAnswer>(cancellationToken: ct))?.Folder?.Trim().TrimEnd('\\');
        return choices.FirstOrDefault(c => c.Equals(answer, StringComparison.OrdinalIgnoreCase)) is { } chosen
            ? new(chosen, null, Why: "chosen by this VPin's owner in Discord")
            : pick;
    }

    /// <summary>A folder found for the first time is kept, so the library's folder never changes by itself.</summary>
    void Keep(LibraryStore store, FolderPick pick)
    {
        if (store.Folder is not null || pick.Dir is null) return;
        store.Folder = _folderSeen = pick.Dir;
        store.Save();
        Log.Info($"[library] library folder: {pick.Dir}{(pick.Why is null ? "" : $" ({pick.Why})")}");
    }

    /// <summary>
    /// Lists the library folder, sends the server the files it lacks, and publishes the list when it changed. Nothing is
    /// published when the folder can't be reached or more than a fifth of the tables are gone (an unplugged drive must
    /// never empty the library): that is reported, and the curator is asked in Discord whether to publish anyway.
    /// </summary>
    /// <returns>whether to look again later by itself</returns>
    internal async Task<bool> CuratorPassAsync(CancellationToken ct)
    {
        var store = LibraryStore.Load();
        var pick = await PickAsync(store, ct);
        if (pick.Dir is not { } dir) { await HoldAsync(pick.Problem!, null, ct, pick.Choices); return false; }
        if (!Directory.Exists(dir))
        {
            await HoldAsync($"the library folder {dir} can't be reached: nothing was published", null, ct);
            return false;
        }
        Keep(store, pick);
        var pem = store.CuratorKeyPem();

        var cache = new HashCache(CachePath);
        var skipped = new List<string>();
        var sources = new Dictionary<string, string>();
        var known = tables?.Invoke() ?? [];
        // this VPin followed a library before, with the frame on: shared is only what the curator then made
        if (!Directory.EnumerateFiles(dir, "*.nix", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList().TrueForAll(LibraryFrames.TakeOut)) return true;
        await LearnParentsAsync(store, known.Select(t => t.Rom).OfType<string>(), ct);
        LibraryList list;
        try
        {
            list = LibraryFolder.Build(dir, cache, () => KeepGoing(ct), skipped, vpx => PinMameOf(vpx, known), sources, Discovery.TableIni.EyeDefaults(installed()),
                store.ParentsOf);
        }
        finally { cache.Save(); }
        foreach (var s in skipped) Log.Warn($"[library] left out: {s}");

        var json = list.ToJson();
        var sha = UpdateSigning.Sha256Hex(json);
        var onServer = Interlocked.Read(ref _number);
        if (sha == store.PublishedSha && onServer == store.Number)
        {
            if (_held is not null) await HoldAsync(null, null, ct); // the folder is as published again
            return false;
        }
        var places = list.Tables.Select(t => t.Files[0].Place).ToList();
        // the curator's "publish anyway" in Discord names exactly this list
        if (LostMuch(store.PublishedTables, places) is { } lost && _note != sha)
        {
            await HoldAsync(lost, sha, ct);
            return false;
        }

        var number = Math.Max(store.Number, onServer) + 1;
        var request = new LibraryPublishRequest(store.PublicKey!, UpdateSigning.SignLibrary(pem, number, json));
        if (!await UploadAsync(request, sources, ct)) return false;
        using var r = await http.PutAsJsonAsync("api/v1/agent/library/list", request, ct);
        if (r.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) return false; // Library was turned off, or another VPin is the curator's now
        r.EnsureSuccessStatusCode();
        store.Number = number;
        store.PublishedSha = sha;
        store.PublishedTables = places;
        store.Save();
        Interlocked.Exchange(ref _number, number);
        _held = null; // the server clears it with a published list
        Log.Good($"[library] list {number} published: {Plural.Of(list.Tables.Count, "table")} (curator key {UpdateSigning.ShortKey(store.PublicKey!)}; {Plural.Of(cache.Reads, "file")} read)");
        return false;
    }

    /// <summary>
    /// Sends the server every file of the list it doesn't have yet, in parts, each from where the server's copy stops
    /// (so an upload a game interrupted continues). False: not uploaded, and not to be published (off, or no room).
    /// </summary>
    async Task<bool> UploadAsync(LibraryPublishRequest request, Dictionary<string, string> sources, CancellationToken ct)
    {
        using var asked = await http.PostAsJsonAsync("api/v1/agent/library/upload", request, ct);
        if (asked.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) return false;
        if (asked.StatusCode == HttpStatusCode.InsufficientStorage)
        {
            var why = (await asked.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct)).TryGetProperty("why", out var w) ? w.GetString() : null;
            await HoldAsync(why ?? "the server has no room for the library: the list was not published", null, ct);
            return false;
        }
        asked.EnsureSuccessStatusCode();
        var plan = await asked.Content.ReadFromJsonAsync<LibraryUploadPlan>(cancellationToken: ct) ?? throw new InvalidDataException("empty upload plan");
        long sent = 0;
        var buffer = new byte[PartBytes];
        foreach (var need in plan.Files)
        {
            if (!sources.TryGetValue(need.Sha256, out var path)) throw new InvalidDataException("the server asked for a file that is not in the list");
            // VPX or the curator may open the file meanwhile: share everything, never lock it
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length != need.Size) throw new IOException($"{Path.GetFileName(path)} changed while the library was being sent; it is listed again");
            long have = need.Have;
            for (int refused = 0; have < need.Size;)
            {
                if (!KeepGoing(ct)) throw new LibraryPausedException();
                fs.Position = have;
                int n = await fs.ReadAtLeastAsync(buffer, (int)Math.Min(PartBytes, need.Size - have), throwOnEndOfStream: false, ct);
                if (n == 0) throw new IOException($"{Path.GetFileName(path)} changed while the library was being sent; it is listed again");
                using var part = new ByteArrayContent(buffer, 0, n);
                using var put = await http.PutAsync($"api/v1/agent/library/upload/{need.Sha256}?offset={have}", part, ct);
                if (put.StatusCode == HttpStatusCode.Conflict && ++refused <= 3
                    && await put.Content.ReadFromJsonAsync<LibraryPartResult>(cancellationToken: ct) is { } where)
                {
                    have = where.Have; // the server's copy stops elsewhere (an earlier try), or did not match and starts again
                    continue;
                }
                put.EnsureSuccessStatusCode();
                have = (await put.Content.ReadFromJsonAsync<LibraryPartResult>(cancellationToken: ct))?.Have ?? throw new InvalidDataException("empty upload answer");
                sent += n;
            }
        }
        if (plan.Files.Count > 0) Log.Info($"[library] sent {Plural.Of(plan.Files.Count, "file")} to the server ({sent >> 20} MB)");
        return true;
    }

    /// <summary>
    /// Why a new list must not be published by itself, or null: more than a fifth of the tables of the list before
    /// are not at their place in it. The curator is asked either way; the words tell a move from a removal. A table
    /// whose file name is in the new list at a place the list before did not have counts as moved: followers' VPins
    /// move such a table too when the file is the same, and download nothing.
    /// </summary>
    internal static string? LostMuch(IReadOnlyCollection<string> published, IReadOnlyCollection<string> now)
    {
        if (published.Count == 0) return null;
        static string Name(string place) => place[(place.LastIndexOfAny(['/', '\\']) + 1)..];
        var gone = published.Except(now, StringComparer.OrdinalIgnoreCase).ToList();
        if (gone.Count * 5 <= published.Count) return null;
        // each new place stands for one moved table at most
        var fresh = now.Except(published, StringComparer.OrdinalIgnoreCase).GroupBy(Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        int moved = 0;
        foreach (var name in gone.Select(Name))
            if (fresh.TryGetValue(name, out var left) && left > 0) { fresh[name] = left - 1; moved++; }
        int removed = gone.Count - moved;
        return removed == 0
            ? $"{moved} of {published.Count} tables are in a new place in the library folder (moved, none taken out): the list was not published"
            : moved == 0
                ? $"{removed} of {published.Count} tables would be removed from everyone: the list was not published"
                : $"{removed} of {published.Count} tables would be removed from everyone, and {moved} are in a new place: the list was not published";
    }

    /// <summary>
    /// Logs why a list is held back and tells the server (shown by /pinbot setup (Library)); null takes it back. With
    /// <paramref name="confirm"/> (the held list's hash) the curator is asked in Discord whether to publish it anyway.
    /// </summary>
    /// <param name="folders">the table folders the VPin's owner is asked to choose the library's from</param>
    async Task HoldAsync(string? why, string? confirm, CancellationToken ct, IReadOnlyList<string>? folders = null)
    {
        var key = why is null ? null : $"{why}|{confirm}|{(folders is null ? "" : string.Join('|', folders))}";
        if (key == _held) return;
        if (why is not null) Log.Warn($"[library] {why}");
        await ReportAsync(new LibraryReport(Interlocked.Read(ref _number), Problem: why, Confirm: confirm, Folders: folders), ct);
        _held = key;
    }

    // ---------------- follower ----------------

    volatile string? _reported;

    /// <summary>Automatic unless the member chose to be asked first (the note starts with the mode).</summary>
    bool Manual => _note?.StartsWith("manual", StringComparison.Ordinal) == true;

    /// <summary>
    /// Fetches the curator's list, checks it (signature, number, places), and makes this VPin's library folder match it:
    /// what is already the same is adopted, the rest is downloaded and swapped in, what left the library goes to the
    /// backups. In manual mode it only compares. Reports what it found and did.
    /// </summary>
    /// <returns>whether to look again later by itself</returns>
    internal async Task<bool> FollowerPassAsync(CancellationToken ct)
    {
        // taken away first: its picture is gone already, and nothing further on is needed for it
        bool again = !LibraryFrames.Wanted && !LibraryFrames.Keep(LibraryRecords.Load(), wanted: false, () => KeepGoing(ct));
        if (Interlocked.Read(ref _number) == 0) return again; // the curator's VPin has not published a list yet
        var store = LibraryStore.Load();
        var pick = await PickAsync(store, ct);
        if (pick.Dir is { } found && !Directory.Exists(found)) pick = new(null, $"the library folder {found} can't be reached");
        if (pick.Dir is not { } dir)
        {
            _away = pick.Choices is null; // with folders to choose from, it is the owner's answer that is waited for
            if (JsonSerializer.Serialize(new LibraryReport(Interlocked.Read(ref _number), Problem: pick.Problem, Folders: pick.Choices)) != _reported)
                Log.Warn($"[library] {pick.Problem}");
            await ReportOnceAsync(new LibraryReport(Interlocked.Read(ref _number), Problem: pick.Problem, Folders: pick.Choices), ct);
            return again;
        }
        Keep(store, pick);

        using var resp = await http.GetAsync("api/v1/agent/library/list", ct);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) return again; // off, or no longer following
        resp.EnsureSuccessStatusCode();
        var answer = await resp.Content.ReadFromJsonAsync<LibraryListResponse>(cancellationToken: ct);
        if (answer is not { PublicKey: { Length: > 0 } key, List: { } signed }) return again;

        // the curator's key comes from the server: on the first follow, and when the curator's VPin has a new one
        if (store.CuratorKey != key)
        {
            if (store.CuratorKey is null) Log.Info($"[library] following the library: curator key {UpdateSigning.ShortKey(key)}");
            else Log.Warn($"[library] the curator's key changed: {UpdateSigning.ShortKey(store.CuratorKey)} -> {UpdateSigning.ShortKey(key)}");
            store.CuratorKey = key;
            store.SeenNumber = 0;
            store.SeenSha = null;
            store.Save();
        }

        var refusal = LibraryCheck.Refusal(signed, key, store.SeenNumber, store.SeenSha);
        var list = refusal is null ? LibraryList.Parse(signed.List) : null;
        refusal ??= LibraryCheck.ListProblem(list);
        refusal ??= LibraryCheck.LinksProblem(list!, dir);
        if (refusal is not null)
        {
            Log.Warn($"[library] list {signed.Number} refused: {refusal}");
            await ReportOnceAsync(new LibraryReport(signed.Number, Problem: $"list {signed.Number} refused: {refusal}"), ct);
            return again;
        }
        if (store.SeenNumber != signed.Number || store.SeenSha != signed.ListSha256)
        {
            store.SeenNumber = signed.Number;
            store.SeenSha = signed.ListSha256;
            store.Save();
        }

        // what the member said yes to in Discord: the curator's version of tables they changed, a list's changes
        // (manual mode), or taking an install back
        var offers = await InstallsAsync(ct);
        var cache = new HashCache(CachePath);
        var records = LibraryRecords.Load();
        await LearnParentsAsync(store, _heldRoms ?? new HashSet<string>(), ct); // a ROM in a competition need not be in the list
        InstallOutcome did;
        LibraryInstaller installer;
        var own = offers.Where(o => o.Mode == LibraryInstallModes.Own).ToList();
        var changes = offers.Where(o => o.Mode == LibraryInstallModes.Changes).ToList();
        bool saidYes = changes.Any(o => o.Number == signed.Number);
        var answered = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // tables whose question was answered in this pass
        Interlocked.Exchange(ref _ownChangesUntilTicks, DateTime.MaxValue.Ticks);
        try
        {
            var inst = installed();
            installer = new LibraryInstaller(dir, records, cache, () => KeepGoing(ct), vpx => PinMameFolders.For(vpx, inst),
                (file, tmp, c) => FetchAsync(file, tmp, c))
            {
                AskBeforeMuch = !Manual && !saidYes, // automatic, but never much at once without the member's yes
                TellSettings = saidYes,
                EyeDefaults = Discovery.TableIni.EyeDefaults(inst),
                NextToTable = t => PinMameFolders.NextToTable(list!, t, dir, inst, tables?.Invoke() ?? [], records),
                InCompetition = (vpx, roms) => tables?.Invoke().FirstOrDefault(t => t.TablePath.Equals(vpx, StringComparison.OrdinalIgnoreCase)) is { } known
                    ? known.Rom is { } rom && (RomHeld?.Invoke(rom) ?? _heldRoms?.Contains(rom) != false)
                    : roms.Any(r => _heldRoms?.Contains(r) == true),
                RomHeld = RomHeld ?? (rom => _heldRoms is not { } held || held.Contains(rom)
                    // one PinMAME was not asked about yet, or gave no answer for: any ROM could be its parent
                    || held.Any(h => !_asked.Contains(h.ToLowerInvariant()) || store.ParentsOf(h).Contains(rom, StringComparer.OrdinalIgnoreCase))),
                TableChanged = TableChanged ?? ((from, to) => _tableChanges.Enqueue((from, to))),
                Replaced = (place, files, theirs) =>
                {
                    foreach (var o in own.Where(o => o.Places.Contains(place, StringComparer.OrdinalIgnoreCase)))
                    {
                        // a question about several tables can take more than one pass: each adds to what is kept. A
                        // newer list can replace a table again meanwhile: the member's own file stays the one to put back
                        var kept = records.Undo.TryGetValue(o.Id, out var before) ? before : records.Undo[o.Id] = [];
                        kept.RemoveAll(k => theirs.Contains(k.Dest));
                        kept.AddRange(files.Where(f => !kept.Any(k => k.Dest.Equals(f.Dest, StringComparison.OrdinalIgnoreCase))).ToList());
                    }
                    // the last hundred can be undone, as many as the server keeps questions for a VPin. Only the record of
                    // which files to put back: how long the backups themselves are kept is not decided here
                    foreach (var old in records.Undo.Keys.Order().SkipLast(100).ToList()) records.Undo.Remove(old);
                },
            };
            foreach (var undo in offers.Where(o => o.Mode == LibraryInstallModes.Undo))
            {
                string? failed = null;
                try
                {
                    if (!records.Undo.TryGetValue(undo.Id, out var files) || files.Count == 0) failed = "nothing is kept to undo this";
                    else
                    {
                        installer.Undo(files);
                        records.Undo.Remove(undo.Id);
                        records.Save();
                        Log.Good($"[library] undone: the member's own version is back ({Plural.Of(files.Count, "file")})");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = ex.Message; }
                await AnswerAsync(undo.Id, failed is null, failed, ct);
            }

            bool install = !Manual || saidYes;
            did = await installer.RunAsync(list!, install, own.SelectMany(o => o.Places).ToHashSet(StringComparer.OrdinalIgnoreCase), ct);
            again |= !LibraryFrames.Keep(records, LibraryFrames.Wanted, () => KeepGoing(ct));
            if (did.Held is not null) Log.Warn($"[library] list {signed.Number}: {did.Held}: nothing is installed until the member says so in Discord");

            var listed = list!.Tables.Select(t => t.Files.First(f => f.Role == LibraryRoles.Table).Place).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var o in own)
            {
                // the tables it was about left the library since the question: nothing was installed, and it must not say so
                var still = o.Places.Where(listed.Contains).ToList();
                if (still.Count == 0) { await AnswerAsync(o.Id, false, "stale", ct); continue; }
                // still the member's own, or it could not be placed: it stays asked for, and is tried again
                if (still.Any(p => installer.Failed.Contains(p) || did.Own.Any(t => t.Place.Equals(p, StringComparison.OrdinalIgnoreCase)))) { again = true; continue; }
                answered.UnionWith(still);
                await AnswerAsync(o.Id, true, null, ct);
            }
            foreach (var o in changes)
            {
                if (o.Number != signed.Number) await AnswerAsync(o.Id, false, "stale", ct); // a newer list: its own question follows
                else if (did.Problem is null && installer.SettingsLater == 0) await AnswerAsync(o.Id, true, null, ct);
                else again = true;
            }
        }
        finally
        {
            cache.Save();
            // the watcher's news of this pass's own renames arrives late: it is let through again after a while
            Interlocked.Exchange(ref _ownChangesUntilTicks, (DateTime.UtcNow + OwnChanges).Ticks);
        }

        var counts = did.Counts;
        if (did.Added + did.Updated + did.Removed > 0)
            Log.Good($"[library] list {signed.Number}: added {Plural.Of(did.Added, "table")}, updated {did.Updated}, removed {did.Removed} (to the backups)" +
                     (installer.Downloaded == 0 ? "" : $"; downloaded {LibraryProgress.Size(installer.Downloaded)}" +
                         (LibraryProgress.Speed(installer.Downloaded, installer.Fetching) is { } speed ? $" at {LibraryProgress.Size((long)speed)}/s" : "")));
        if (installer.SettingsSet > 0) Log.Info($"[library] settings (view, options, volume) set to the curator's for {Plural.Of(installer.SettingsSet, "table")}");
        if (installer.OwnFolders > 0)
            Log.Info($"[library] {installer.OwnFolders} {(installer.OwnFolders == 1 ? "table has its ROM" : "tables have their ROMs")} in a pinmame folder next to the table: " +
                     "that is where VPX looks first");
        if (did.Problem is not null) Log.Warn($"[library] {did.Problem}");
        // the server tells the member what is reported as added, updated and removed; the answer to a question told its tables already
        var report = new LibraryReport(signed.Number, counts.ToGet, counts.Differ, counts.Same, did.Problem,
            Added: did.Added - installer.Added.Count(answered.Contains), Updated: did.Updated - installer.Updated.Count(answered.Contains),
            Removed: did.Removed, Own: did.Own.Count > 0 ? did.Own : null, Waiting: did.Waiting, RomMissing: installer.RomMissing, RomKept: installer.RomKept);
        if (JsonSerializer.Serialize(report) != _reported)
            Log.Info($"[library] list {signed.Number}: {Plural.Of(counts.ToGet, "table")} to get, {counts.Differ} differ, {counts.Same} the same");
        await ReportOnceAsync(report, ct);
        return did.Later || again;
    }

    async Task<IReadOnlyList<LibraryInstall>> InstallsAsync(CancellationToken ct)
    {
        using var r = await http.GetAsync("api/v1/agent/library/installs", ct);
        if (r.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) return []; // off, not following, or a server from before this
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<LibraryInstallsResponse>(cancellationToken: ct))?.Installs ?? [];
    }

    async Task AnswerAsync(long id, bool ok, string? message, CancellationToken ct)
    {
        using var r = await http.PutAsJsonAsync($"api/v1/agent/library/installs/{id}", new LibraryInstallResult(ok, message), ct);
        if (r.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) return; // answered already, or no part in it any more
        r.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Downloads a file of the list to <paramref name="tmp"/> in pieces, continuing a part that is already there. A
    /// table that starts stops it between two pieces; the part stays for the next pass.
    /// </summary>
    async Task FetchAsync(LibraryFile file, string tmp, CancellationToken ct)
    {
        long have = File.Exists(tmp) ? new FileInfo(tmp).Length : 0;
        if (have > file.Size) { File.Delete(tmp); have = 0; }
        // not FileMode.Append: a stream opened that way refuses to be cut shorter than it was, which a restart needs
        await using var fs = new FileStream(tmp, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        fs.Seek(0, SeekOrigin.End);
        var buffer = new byte[1 << 16];
        while (have < file.Size)
        {
            if (!KeepGoing(ct)) throw new LibraryPausedException();
            using var req = new HttpRequestMessage(HttpMethod.Get, $"api/v1/agent/library/file/{file.Sha256}");
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, Math.Min(file.Size, have + PartBytes) - 1);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound) throw new HttpRequestException("the server no longer has this file (a newer list was published)");
            resp.EnsureSuccessStatusCode();
            if (resp.StatusCode != HttpStatusCode.PartialContent && have > 0)
            {
                fs.SetLength(0); // the whole file came instead of the piece asked for: start it again
                fs.Seek(0, SeekOrigin.Begin);
                have = 0;
            }
            var before = have;
            await using var body = await resp.Content.ReadAsStreamAsync(ct);
            int n;
            while ((n = await body.ReadAsync(buffer, ct)) > 0)
            {
                if (have + n > file.Size) throw new InvalidDataException($"{file.Place} is larger than the list says");
                await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                have += n;
            }
            if (have == before) throw new HttpRequestException("the server sent nothing");
        }
    }

    async Task ReportOnceAsync(LibraryReport report, CancellationToken ct)
    {
        var text = JsonSerializer.Serialize(report);
        if (text == _reported) return;
        await ReportAsync(report, ct);
        // what was done is told once: the same counts without it are what the server knows from now on
        _reported = JsonSerializer.Serialize(report with { Added = 0, Updated = 0, Removed = 0 });
    }

    async Task ReportAsync(LibraryReport report, CancellationToken ct)
    {
        using var r = await http.PutAsJsonAsync("api/v1/agent/library/report", report, ct);
        if (r.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) return; // off, or no part in it any more
        r.EnsureSuccessStatusCode();
    }
}
