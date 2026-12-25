using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Contracts;
using PinBot.Server.Discord;

namespace PinBot.Server.Library;

/// <summary>What the server knows about the library without asking the database: read on every waiting request.</summary>
/// <param name="Curator">the curator's VPin, or null while Library is off</param>
/// <param name="PublicKey">the key the current list is signed with (null: none published yet)</param>
/// <param name="Number">the current list's number (0: none published yet)</param>
/// <param name="Followers">the VPins that follow, with their mode ("auto" or "manual")</param>
/// <param name="Files">the files of the current list (SHA-256 and size): the only ones served</param>
/// <param name="Confirmed">the hash of a held-back list the curator said to publish anyway</param>
/// <param name="Answers">goes up when a member answers a library question in Discord, so their VPin looks again</param>
/// <param name="FolderAnswers">the VPins whose owner chose their library folder in Discord (and the question's number), until the VPin has taken it</param>
public sealed record LibraryState(string? Curator, string? PublicKey, long Number, IReadOnlyDictionary<string, string> Followers,
    IReadOnlyDictionary<string, long> Files, string? Confirmed = null, long Answers = 0, IReadOnlyDictionary<string, long>? FolderAnswers = null)
{
    public static readonly LibraryState Off = new(null, null, 0, new Dictionary<string, string>(), new Dictionary<string, long>());

    public bool On => Curator is not null;

    /// <summary>"curator", "follower" or null (off, or this VPin has no part in it).</summary>
    public string? RoleOf(string cabinet) =>
        !On ? null : cabinet == Curator ? LibraryVPin.Curator : Followers.ContainsKey(cabinet) ? LibraryVPin.Follower : null;

    /// <summary>What a VPin's waiting request carries besides the number: when it changes, the VPin looks at the library again.</summary>
    public string? NoteFor(string cabinet)
    {
        var folder = FolderAnswers is not null && FolderAnswers.TryGetValue(cabinet, out var question) ? $"folder:{question}" : null;
        return RoleOf(cabinet) switch
        {
            LibraryVPin.Curator => Confirmed ?? folder,
            LibraryVPin.Follower => $"{Followers[cabinet]}:{Answers}{(folder is null ? "" : ":" + folder)}",
            _ => null,
        };
    }
}

public enum PublishResult { Stored, Off, NotCurator, Invalid, BadSignature, NotNewer, TooLarge, NoSpace, FilesMissing }

/// <summary>
/// The Library (docs/LIBRARY.md): who the curator is, the one signed list, its files, and who follows. Registered always
/// and idle until a manager picks the curator's VPin: then it only answers its own endpoints and commands, and sends its
/// own direct messages. Walled off like the VPS catalog: nothing here is needed by competitions, and a failure here
/// leaves Library off without touching anything else.
/// </summary>
public sealed class LibraryService(Db db, CompetitionChanges changes, LibraryStorage storage, IDiscordApi api, DiscordOptions discord,
    TimeProvider clock, ILogger<LibraryService> log) : BackgroundService
{
    /// <summary>A question nobody answered is closed after this long.</summary>
    public static readonly TimeSpan AskFor = TimeSpan.FromDays(14);
    /// <summary>The largest list accepted (its JSON text). A few thousand tables are well under 2 MB.</summary>
    public const int MaxListChars = 8 * 1024 * 1024;
    public const int MaxTables = 5000;
    /// <summary>The most questions kept for one VPin, answered ones included.</summary>
    public const int MaxInstallRows = 100;

    volatile LibraryState _state = LibraryState.Off;
    bool _loaded;
    readonly SemaphoreSlim _wake = new(0);

    /// <summary>The state in memory. Off until the first load, and whenever no curator is set or no folder is there.</summary>
    public LibraryState Current => _state;

    public LibraryStorage Storage => storage;

    /// <summary>A direct message is due (a question, an answer, a summary): the notice pass runs now.</summary>
    public void Wake() { if (_wake.CurrentCount == 0) _wake.Release(); }

    /// <summary>Loads the state before the server answers requests; if that fails, <see cref="ExecuteAsync"/> keeps trying.</summary>
    public override async Task StartAsync(CancellationToken ct)
    {
        await TryLoadAsync();
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                // off: nothing to do until something wakes it; on: its own messages, at most every minute
                await _wake.WaitAsync(_loaded && !_state.On && _storageProblem is null ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(1), stop);
            }
            catch (OperationCanceledException) { return; }
            if (!_loaded) { await TryLoadAsync(); continue; }
            // the folder could not be used a moment ago (a disk that was busy, a volume not there yet): looked at again
            // every minute, so the library comes back by itself
            if (_storageProblem is not null) { await RecoverAsync(); continue; }
            if (!_state.On || !discord.Enabled || !discord.RunBackground) continue;
            try { await NotifyOnceAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // never fatal, and never anyone else's problem: tried again at the next pass
                log.LogWarning("Library notices not sent: {Message}", ex.Message);
            }
        }
    }

    async Task TryLoadAsync()
    {
        try
        {
            await using var conn = await db.OpenAsync();
            await ReloadAsync(conn);
            _loaded = true;
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            // never fatal: Library stays off, the rest of PinBot runs
            log.LogWarning("Library state not loaded ({Message}); Library stays off until it is", ex.Message);
        }
    }

    volatile string? _storageProblem;

    /// <summary>Why the library is off although a curator is set: its folder can't be used now. Null otherwise.</summary>
    public string? StorageProblem => _storageProblem;

    /// <summary>Looks at the folder again after a problem with it. When it is usable, the library is on again and the VPins hear of it.</summary>
    public async Task RecoverAsync()
    {
        if (_storageProblem is null) return;
        try
        {
            await using var conn = await db.OpenAsync();
            await ReloadAsync(conn);
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or TimeoutException) { return; } // again in a minute
        if (_storageProblem is not null) return;
        log.LogInformation("Library: its folder can be used again; the library is back on");
        changes.Notify();
    }

    long _answers;

    /// <summary>Reads the state from the database into memory. Called at start and after every change made here.</summary>
    public async Task ReloadAsync(NpgsqlConnection conn)
    {
        var curator = await Settings.GetAsync(conn, Settings.LibraryCurator);
        if (string.IsNullOrEmpty(curator)) { (_state, _storageProblem) = (LibraryState.Off, null); return; }
        if (storage.Problem() is { } problem)
        {
            // a curator is set but the folder can't be used (the volume was taken out, or one write failed): off, shown
            // on /pinbot-admin library, and looked at again every minute by ExecuteAsync
            if (_storageProblem != problem) log.LogWarning("Library is set up but off for now: {Problem}", problem);
            bool isNew = _storageProblem is null;
            (_state, _storageProblem) = (LibraryState.Off, problem);
            if (isNew) Wake(); // the loop that waited for nothing now looks every minute
            return;
        }
        _storageProblem = null;
        var list = await conn.QueryFirstOrDefaultAsync<(string PublicKey, long Number, string List)?>(
            "SELECT public_key, number, list FROM library_list WHERE id = 1 AND cabinet_id = @curator", new { curator });
        var followers = (await conn.QueryAsync<(string Cabinet, string Mode)>("""
            SELECT f.cabinet_id, f.mode FROM library_follow f JOIN cabinet c ON c.id = f.cabinet_id
            WHERE c.revoked_at_utc IS NULL AND f.cabinet_id <> @curator
            """, new { curator })).ToDictionary(f => f.Cabinet, f => f.Mode);
        var files = list is { } l && LibraryList.Parse(l.List) is { } parsed ? FilesOf(parsed) ?? [] : [];
        var confirmed = await Settings.GetAsync(conn, Settings.LibraryConfirmed);
        var folders = (await conn.QueryAsync<(string Cabinet, long Id)>("SELECT cabinet_id, id FROM library_folder WHERE state = 'answered'"))
            .ToDictionary(f => f.Cabinet, f => f.Id);
        _state = new LibraryState(curator, list?.PublicKey, list?.Number ?? 0, followers, files,
            string.IsNullOrEmpty(confirmed) ? null : confirmed, Interlocked.Read(ref _answers), folders);
    }

    /// <summary>After a change: memory follows the database, and waiting VPins hear about it within seconds.</summary>
    async Task ChangedAsync(NpgsqlConnection conn)
    {
        await ReloadAsync(conn);
        changes.Notify();
        Wake();
    }

    /// <summary>A member answered in Discord: every follower's waiting request carries a new note, so its VPin looks again.</summary>
    public async Task AnsweredAsync(NpgsqlConnection conn)
    {
        Interlocked.Increment(ref _answers);
        await ChangedAsync(conn);
    }

    /// <summary>Each distinct file of a list with its size, or null when the list names a file wrongly.</summary>
    static Dictionary<string, long>? FilesOf(LibraryList list)
    {
        var files = new Dictionary<string, long>();
        foreach (var f in list.Tables.SelectMany(t => t?.Files is null ? [] : t.AllFiles()).Concat(list.Files ?? []))
        {
            if (f is null || !LibraryStorage.IsHash(f.Sha256) || f.Size is < 0 or > LibraryStorage.MaxFileBytes) return null;
            if (files.TryGetValue(f.Sha256, out var size) && size != f.Size) return null;
            files[f.Sha256] = f.Size;
        }
        return files;
    }

    /// <summary>
    /// Turns Library on with this VPin as the curator's, or off (null). Another curator's list is dropped with its
    /// files: it was signed with a key the new curator's VPin doesn't have. Who follows is kept.
    /// </summary>
    public async Task SetCuratorAsync(NpgsqlConnection conn, string? cabinet)
    {
        await using var tx = await conn.BeginTransactionAsync();
        var dropped = await conn.ExecuteAsync("DELETE FROM library_list WHERE cabinet_id <> @cabinet", new { cabinet = cabinet ?? "" }, tx);
        if (cabinet is not null) await conn.ExecuteAsync("DELETE FROM library_follow WHERE cabinet_id = @cabinet", new { cabinet }, tx);
        // what members were asked belongs to the list that is gone
        if (dropped > 0 || cabinet is null) await conn.ExecuteAsync("DELETE FROM library_install", transaction: tx);
        if (cabinet is null) await conn.ExecuteAsync("DELETE FROM library_folder", transaction: tx);
        await conn.ExecuteAsync("""
            INSERT INTO setting (key, value) VALUES (@curatorKey, @curator), (@holdKey, ''), (@holdShaKey, ''), (@askedKey, ''), (@confirmedKey, '')
            ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value
            """, new
        {
            curatorKey = Settings.LibraryCurator, curator = cabinet ?? "", holdKey = Settings.LibraryHold, holdShaKey = Settings.LibraryHoldSha,
            askedKey = Settings.LibraryHoldAsked, confirmedKey = Settings.LibraryConfirmed,
        }, tx);
        await tx.CommitAsync();
        _plan = null;
        if (dropped > 0 || cabinet is null) Tidy(new HashSet<string>());
        await ChangedAsync(conn);
    }

    /// <summary>The member's VPins (except the curator's) follow the library. Returns how many do now.</summary>
    public async Task<int> FollowAsync(NpgsqlConnection conn, string userId, string mode, DateTime now)
    {
        var n = await conn.ExecuteAsync($"""
            INSERT INTO library_follow (cabinet_id, mode, followed_by, followed_at_utc)
            SELECT c.id, @mode, @userId, @now FROM cabinet c
            WHERE c.revoked_at_utc IS NULL AND {Players.OwnerOf("c")} = @userId AND c.id <> @curator
            ON CONFLICT (cabinet_id) DO UPDATE SET mode = EXCLUDED.mode
            """, new { mode, userId, now, curator = _state.Curator ?? "" });
        await ChangedAsync(conn);
        return n;
    }

    public async Task<int> UnfollowAsync(NpgsqlConnection conn, string userId)
    {
        await conn.ExecuteAsync($"""
            DELETE FROM library_install i USING cabinet c WHERE c.id = i.cabinet_id AND {Players.OwnerOf("c")} = @userId
            """, new { userId });
        var n = await conn.ExecuteAsync($"""
            DELETE FROM library_follow f USING cabinet c WHERE c.id = f.cabinet_id AND {Players.OwnerOf("c")} = @userId
            """, new { userId });
        await ChangedAsync(conn);
        return n;
    }

    // ---------------- the curator's VPin: files, then the list ----------------

    sealed record Plan(string Cabinet, string ListSha, Dictionary<string, long> Files);

    /// <summary>The list the curator's VPin is uploading files for. Only files it names are taken.</summary>
    volatile Plan? _plan;

    /// <summary>Checks a list the way publishing does, without storing it. Returns its files.</summary>
    async Task<(PublishResult Result, Dictionary<string, long>? Files)> CheckAsync(NpgsqlConnection conn, string cabinet, LibraryPublishRequest req)
    {
        var state = _state;
        if (!state.On) return (PublishResult.Off, null);
        if (cabinet != state.Curator) return (PublishResult.NotCurator, null);
        if (req is not { PublicKey.Length: > 0 and <= 400, List: { Number: > 0, List.Length: > 0 and <= MaxListChars, Signature.Length: > 0 and <= 400 } signed })
            return (PublishResult.Invalid, null);
        if (LibraryList.Parse(signed.List) is not { Tables.Count: <= MaxTables } list || list.Tables.Any(t => t?.Files is null) || list.Files?.Count > MaxTables)
            return (PublishResult.Invalid, null);
        if (FilesOf(list) is not { } files) return (PublishResult.Invalid, null);
        if (!UpdateSigning.VerifyLibrary(signed, req.PublicKey)) return (PublishResult.BadSignature, null);
        var newer = await conn.ExecuteScalarAsync<bool>("""
            SELECT NOT EXISTS (SELECT 1 FROM library_list WHERE id = 1 AND cabinet_id = @cabinet AND public_key = @PublicKey AND number >= @Number)
            """, new { cabinet, req.PublicKey, signed.Number });
        return (newer ? PublishResult.Stored : PublishResult.NotNewer, files);
    }

    /// <summary>
    /// The curator's VPin says which list it is about to publish. The server checks it, and that its files fit (the size
    /// limit, and free space left on the disk), and answers with the files it still needs and how much of each it has.
    /// </summary>
    public async Task<(PublishResult Result, LibraryUploadPlan? Plan, string? Why)> PlanAsync(NpgsqlConnection conn, string cabinet, LibraryPublishRequest req)
    {
        var (result, files) = await CheckAsync(conn, cabinet, req);
        if (result != PublishResult.Stored || files is null) return (result, null, null);
        // parts of a list that was begun and never published can't be finished by this one
        storage.DropPartsExcept(files.Keys);
        // an empty file has nothing to send: it is made here (and still only kept if its hash is the empty file's)
        foreach (var empty in files.Where(f => f.Value == 0 && storage.PathOf(f.Key, 0) is null))
            await storage.AppendAsync(empty.Key, 0, 0, Stream.Null, CancellationToken.None);
        var needs = files.Select(f => new LibraryNeed(f.Key, f.Value, storage.Have(f.Key, f.Value))).Where(n => n.Have < n.Size).ToList();
        var missing = needs.Sum(n => n.Size - n.Have);
        // the limit counts what is really in the folder while the new list is sent: the files of the list before stay
        // until this one is published, and parts count too
        var used = storage.UsedBytes();
        if (used + missing > storage.Options.MaxBytes)
            return (PublishResult.TooLarge, null,
                $"the library would take {Gb(used + missing)} on the server while the new list is sent ({Gb(used)} is there now, the files of the list before included), " +
                $"and its limit is {Gb(storage.Options.MaxBytes)}: the list was not published");
        if (missing > 0)
        {
            if (storage.FreeBytes() is not { } free)
                return (PublishResult.NoSpace, null, "the server can't tell how much room its library disk has left, so it takes nothing more: the list was not published");
            if (free - missing < storage.Options.MinFreeBytes)
                return (PublishResult.NoSpace, null,
                    $"the server's library disk has {Gb(free)} free, and {Gb(missing)} more would leave less than the {Gb(storage.Options.MinFreeBytes)} it keeps free: the list was not published");
        }
        _plan = new Plan(cabinet, req.List.ListSha256, files);
        return (PublishResult.Stored, new LibraryUploadPlan(needs), null);
    }

    static string Gb(long bytes) => $"{bytes / (double)(1L << 30):0.#} GB";

    /// <summary>A part of a file of the list being uploaded. Anything the list doesn't name is refused.</summary>
    public async Task<(int Status, LibraryPartResult? Result, string? Why)> PartAsync(string cabinet, string sha, long offset, Stream body, CancellationToken ct)
    {
        var state = _state;
        if (!state.On) return (StatusCodes.Status404NotFound, null, null);
        if (cabinet != state.Curator) return (StatusCodes.Status403Forbidden, null, null);
        if (_plan is not { } plan || plan.Cabinet != cabinet || !plan.Files.TryGetValue(sha, out var size))
            return (StatusCodes.Status409Conflict, null, "this file is not part of the list being uploaded");
        var (have, _, refused) = await storage.AppendAsync(sha, size, offset, body, ct);
        return refused is null ? (StatusCodes.Status200OK, new LibraryPartResult(have), null) : (StatusCodes.Status409Conflict, new LibraryPartResult(have), refused);
    }

    /// <summary>
    /// Stores a new list from the curator's VPin, once every file it names is here. The signature must match the key
    /// sent with it; with the same key as the list before, the number must be higher. A new key (the curator's VPin was
    /// set up again) starts over. Files the new list doesn't name are removed.
    /// </summary>
    public async Task<PublishResult> PublishAsync(NpgsqlConnection conn, string cabinet, LibraryPublishRequest req, DateTime now)
    {
        var (result, files) = await CheckAsync(conn, cabinet, req);
        if (result != PublishResult.Stored || files is null) return result;
        if (files.Any(f => storage.PathOf(f.Key, f.Value) is null)) return PublishResult.FilesMissing;
        var signed = req.List;
        var tables = LibraryList.Parse(signed.List)!.Tables.Count;
        var keyBefore = _state.PublicKey;
        // the number check and the write are one statement, so two publishes can't both win
        var stored = await conn.ExecuteAsync("""
            INSERT INTO library_list (id, cabinet_id, public_key, number, list, signature, tables, published_at_utc)
            VALUES (1, @cabinet, @PublicKey, @Number, @List, @Signature, @tables, @now)
            ON CONFLICT (id) DO UPDATE SET cabinet_id = EXCLUDED.cabinet_id, public_key = EXCLUDED.public_key, number = EXCLUDED.number,
                list = EXCLUDED.list, signature = EXCLUDED.signature, tables = EXCLUDED.tables, published_at_utc = EXCLUDED.published_at_utc
            WHERE library_list.cabinet_id <> EXCLUDED.cabinet_id OR library_list.public_key <> EXCLUDED.public_key
               OR library_list.number < EXCLUDED.number
            """, new { cabinet, req.PublicKey, signed.Number, signed.List, signed.Signature, tables, now });
        if (stored == 0) return PublishResult.NotNewer;
        await conn.ExecuteAsync("""
            INSERT INTO setting (key, value) VALUES (@hold, ''), (@holdSha, ''), (@asked, ''), (@confirmed, '')
            ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value
            """, new { hold = Settings.LibraryHold, holdSha = Settings.LibraryHoldSha, asked = Settings.LibraryHoldAsked, confirmed = Settings.LibraryConfirmed });
        // followers took the old key from this server: each member is told that it changed
        if (keyBefore is not null && keyBefore != req.PublicKey)
            await conn.ExecuteAsync("UPDATE library_follow SET key_notice = @key", new { key = UpdateSigning.ShortKey(req.PublicKey) });
        await conn.ExecuteAsync("DELETE FROM library_folder WHERE cabinet_id = @cabinet", new { cabinet }); // it has its folder
        _plan = null;
        await ChangedAsync(conn);
        Tidy(files.Keys.ToHashSet());
        Wake();
        log.LogInformation("Library: list {Number} published by {Cabinet}: {Tables} tables, {Files} files, key {Key}",
            signed.Number, cabinet, tables, files.Count, UpdateSigning.ShortKey(req.PublicKey));
        return PublishResult.Stored;
    }

    /// <summary>Only the current list's files stay on the server. A file that can't be removed now goes with the next list.</summary>
    void Tidy(IReadOnlySet<string> keep)
    {
        try { storage.KeepOnly(keep); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogWarning("Library: old files not removed: {Message}", ex.Message); }
    }

    /// <summary>The current list for a VPin that has a part in the library; null list until one is published.</summary>
    public async Task<LibraryListResponse> ListAsync(NpgsqlConnection conn)
    {
        var row = await conn.QueryFirstOrDefaultAsync<(string PublicKey, long Number, string List, string Signature)?>(
            "SELECT public_key, number, list, signature FROM library_list WHERE id = 1 AND cabinet_id = @curator", new { curator = _state.Curator ?? "" });
        return row is { } r ? new(r.PublicKey, new SignedLibraryList(r.Number, r.List, r.Signature)) : new(null, null);
    }

    static string? Short(string? text, int max = 300) => string.IsNullOrWhiteSpace(text) ? null : text.Trim() is { } t && t.Length > max ? t[..max] : text.Trim();

    /// <summary>What a VPin found or did: a follower's comparison and what it installed, or why the curator's VPin held a list back.</summary>
    public async Task ReportAsync(NpgsqlConnection conn, string cabinet, string role, LibraryReport r, DateTime now)
    {
        var problem = Short(r.Problem);
        await FolderQuestionAsync(conn, cabinet, problem is null ? null : r.Folders, now);
        if (role == LibraryVPin.Curator)
        {
            // a held list the curator can confirm names its hash; anything else (a full disk, no folder) is only shown
            var sha = problem is not null && LibraryStorage.IsHash(r.Confirm) ? r.Confirm! : "";
            await conn.ExecuteAsync("""
                INSERT INTO setting (key, value) VALUES (@hold, @problem), (@holdSha, @sha)
                ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value
                """, new { hold = Settings.LibraryHold, problem = problem ?? "", holdSha = Settings.LibraryHoldSha, sha });
            if (problem is not null) log.LogWarning("Library: the curator's VPin held its list back: {Problem}", problem);
            if (sha.Length > 0) Wake();
            return;
        }
        var own = (problem is null ? r.Own ?? [] : []).Where(o => o is { Place.Length: > 0 and <= 400, Name.Length: <= 200 } && LibraryStorage.IsHash(o.Sha256))
            .Take(MaxTables).Select(o => new OwnTable(o.Place, o.Name, o.Sha256)).ToList();
        await conn.ExecuteAsync("""
            UPDATE library_follow SET reported_number = @Number, to_get = @toGet, differ = @differ, same = @same, problem = @problem, reported_at_utc = @now,
                added = added + @added, updated = updated + @updated, removed = removed + @removed, rom_missing = @romMissing, rom_kept = @romKept,
                own = @own::jsonb
            WHERE cabinet_id = @cabinet
            """, new
        {
            own = System.Text.Json.JsonSerializer.Serialize(own, Web),
            romMissing = Math.Clamp(r.RomMissing, 0, MaxTables), romKept = Math.Clamp(r.RomKept, 0, MaxTables),
            cabinet, r.Number, toGet = Math.Max(0, r.ToGet), differ = Math.Max(0, r.Differ), same = Math.Max(0, r.Same), problem, now,
            added = Math.Clamp(r.Added, 0, MaxTables), updated = Math.Clamp(r.Updated, 0, MaxTables), removed = Math.Clamp(r.Removed, 0, MaxTables),
        });
        if (r.Added > 0 || r.Updated > 0 || r.Removed > 0) Wake();
        if (problem is null) await OfferAsync(conn, cabinet, r, own, now);
    }

    // ---------------- which folder is the library's on a VPin with several ----------------

    /// <summary>The most folders a VPin's owner is given to choose from: one row of buttons.</summary>
    public const int MaxFolders = 5;
    public const string FolderButton = "lib:folder";

    static List<string> Folders(string json) => System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? [];

    /// <summary>
    /// From a VPin's report: it has several table folders and can't tell which is the library's, so its owner is asked
    /// once per set of folders. A report without them means the VPin has its folder: the question is gone.
    /// </summary>
    async Task FolderQuestionAsync(NpgsqlConnection conn, string cabinet, IReadOnlyList<string>? reported, DateTime now)
    {
        var folders = (reported ?? []).Where(f => f is { Length: > 0 and <= 260 } && !f.Contains('\n')).Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxFolders).ToList();
        if (folders.Count < 2)
        {
            if (await conn.ExecuteAsync("DELETE FROM library_folder WHERE cabinet_id = @cabinet", new { cabinet }) > 0) await ReloadAsync(conn);
            return;
        }
        var json = System.Text.Json.JsonSerializer.Serialize(folders);
        // other folders than asked about before: that question, and its answer, are void (its buttons name a row that is gone)
        var gone = await conn.ExecuteAsync("DELETE FROM library_folder WHERE cabinet_id = @cabinet AND folders <> @json::jsonb", new { cabinet, json });
        var added = await conn.ExecuteAsync("""
            INSERT INTO library_folder (cabinet_id, folders, state, created_at_utc) VALUES (@cabinet, @json::jsonb, 'new', @now)
            ON CONFLICT (cabinet_id) DO NOTHING
            """, new { cabinet, json, now });
        if (gone > 0) await ReloadAsync(conn);
        if (added > 0) Wake();
    }

    /// <summary>The folder this VPin's owner chose, or null while they have not.</summary>
    public async Task<string?> FolderChoiceAsync(NpgsqlConnection conn, string cabinet) =>
        await conn.ExecuteScalarAsync<string?>("SELECT chosen FROM library_folder WHERE cabinet_id = @cabinet AND state = 'answered'", new { cabinet });

    /// <summary>A folder's button on the question. Only the VPin's owner decides, and only among the folders the VPin named.</summary>
    public async Task<string> FolderAnswerAsync(NpgsqlConnection conn, long id, int index, string userId)
    {
        var row = await conn.QueryFirstOrDefaultAsync<(string Name, string? Owner, string Folders)?>(
            "SELECT c.name, c.paired_by, q.folders::text FROM library_folder q JOIN cabinet c ON c.id = q.cabinet_id WHERE q.id = @id", new { id });
        if (row is not { } r || r.Owner != userId || Folders(r.Folders) is not { } folders || index < 0 || index >= folders.Count)
            return "This can't be answered any more.";
        var n = await conn.ExecuteAsync("UPDATE library_folder SET state = 'answered', chosen = @folder WHERE id = @id AND state IN ('new', 'asked')",
            new { id, folder = folders[index] });
        if (n == 0) return "This was already answered.";
        await ChangedAsync(conn); // the VPin's waiting request carries a new note: it looks within seconds
        return $"✅ **{Interactions.Md(r.Name)}** uses {Code(folders[index])} for the library. It starts the next time no table is running.";
    }

    static string Code(string text) => $"`{text.Replace('`', '\'')}`";

    /// <summary>A folder as a button's label (80 characters at most): its end is what tells folders apart.</summary>
    internal static string FolderLabel(string folder) => folder.Length <= 80 ? folder : "…" + folder[^79..];

    /// <summary>Asks each VPin's owner which of its table folders is the library's, once.</summary>
    async Task<bool> FolderNoticesAsync(NpgsqlConnection conn, LibraryState state, CancellationToken ct)
    {
        // Only the member who paired the VPin is asked. For a VPin paired before pairing went through Discord, the owner
        // is a guess from its scores: good enough to tell someone what happened, not to show a PC's folders to or to
        // let choose. Nobody is asked then; the VPin's own window says how to choose there (pinbot scan --library).
        var rows = (await conn.QueryAsync<(long Id, string Cabinet, string Name, string? Owner, string Folders)>("""
            SELECT q.id, q.cabinet_id, c.name, c.paired_by, q.folders::text
            FROM library_folder q JOIN cabinet c ON c.id = q.cabinet_id WHERE q.state = 'new' ORDER BY q.id
            """)).ToList();
        foreach (var r in rows)
        {
            var folders = Folders(r.Folders);
            var what = r.Cabinet == state.Curator
                ? "The tables in it become the library."
                : "The library's tables are put there; tables you already have in it stay.";
            var message = new JsonObject
            {
                ["content"] = $"📚 **{Interactions.Md(r.Name)}** has {folders.Count} table folders, and PinBot can't tell which one is for the library. Which one is it? {what}\n" +
                              string.Join("\n", folders.Select((f, i) => $"{i + 1}. {Code(f)}")),
                ["components"] = Buttons(folders.Select((f, i) => (FolderLabel(f), 2, $"{FolderButton}:{r.Id}:{i}")).ToArray()),
            };
            if (r.Owner is not null && await DmAsync(r.Owner, message, ct) is false) return false;
            await conn.ExecuteAsync("UPDATE library_folder SET state = 'asked' WHERE id = @Id AND state = 'new'", new { r.Id });
        }
        return true;
    }

    // ---------------- what a member is asked first ----------------

    sealed record OwnTable(string Place, string Name, string Sha);

    static readonly System.Text.Json.JsonSerializerOptions Web = new(System.Text.Json.JsonSerializerDefaults.Web);

    static List<OwnTable> Tables(string json) => System.Text.Json.JsonSerializer.Deserialize<List<OwnTable>>(json, Web) ?? [];

    /// <summary>
    /// From a follower's report: tables the member changed themselves, of which the library has another version, are
    /// offered once per version; in manual mode the changes of a new list are offered once per list.
    /// </summary>
    async Task OfferAsync(NpgsqlConnection conn, string cabinet, LibraryReport r, List<OwnTable> own, DateTime now)
    {
        if (own.Count > 0)
        {
            var asked = (await conn.QueryAsync<string>("SELECT tables::text FROM library_install WHERE cabinet_id = @cabinet AND kind = 'own'", new { cabinet }))
                .SelectMany(Tables).Select(t => (t.Place.ToLowerInvariant(), t.Sha)).ToHashSet();
            var fresh = own.Where(o => !asked.Contains((o.Place.ToLowerInvariant(), o.Sha))).ToList();
            if (fresh.Count > 0)
            {
                await conn.ExecuteAsync("""
                    INSERT INTO library_install (cabinet_id, kind, tables, state, created_at_utc) VALUES (@cabinet, 'own', @tables::jsonb, 'new', @now)
                    """, new { cabinet, tables = System.Text.Json.JsonSerializer.Serialize(fresh, Web), now });
                Wake();
            }
        }
        // only a few rows per VPin are ever kept: the newest hundred questions, whatever a VPin reports
        await conn.ExecuteAsync("""
            DELETE FROM library_install WHERE cabinet_id = @cabinet
              AND id NOT IN (SELECT id FROM library_install WHERE cabinet_id = @cabinet ORDER BY id DESC LIMIT @keep)
            """, new { cabinet, keep = MaxInstallRows });
        // manual mode, or an automatic VPin that will not replace or remove much without a yes
        if (r.Waiting > 0)
        {
            // a newer list replaces a question about an older one
            await conn.ExecuteAsync("""
                UPDATE library_install SET state = 'expired', decided_at_utc = @now
                WHERE cabinet_id = @cabinet AND kind = 'changes' AND number < @Number AND state IN ('new', 'asked', 'pending')
                """, new { cabinet, r.Number, now });
            var added = await conn.ExecuteAsync("""
                INSERT INTO library_install (cabinet_id, kind, number, waiting, state, created_at_utc)
                SELECT @cabinet, 'changes', @Number, @waiting, 'new', @now
                WHERE NOT EXISTS (SELECT 1 FROM library_install WHERE cabinet_id = @cabinet AND kind = 'changes' AND number = @Number)
                """, new { cabinet, r.Number, waiting = Math.Clamp(r.Waiting, 0, MaxTables), now });
            if (added > 0) Wake();
        }
    }

    /// <summary>What a follower's VPin is to do now: what its member said yes to and it has not answered yet.</summary>
    public async Task<LibraryInstallsResponse> InstallsAsync(NpgsqlConnection conn, string cabinet)
    {
        var rows = await conn.QueryAsync<(long Id, string Kind, string Tables, long Number, string State)>("""
            SELECT id, kind, tables::text, number, state FROM library_install WHERE cabinet_id = @cabinet AND state IN ('pending', 'undo') ORDER BY id
            """, new { cabinet });
        return new(rows.Select(r => new LibraryInstall(r.Id,
            r.State == "undo" ? LibraryInstallModes.Undo : r.Kind == "own" ? LibraryInstallModes.Own : LibraryInstallModes.Changes,
            Tables(r.Tables).Select(t => t.Place).ToList(), r.Number)).ToList());
    }

    /// <summary>The VPin's answer: done, or why not. Its member is told once.</summary>
    public async Task<bool> InstalledAsync(NpgsqlConnection conn, string cabinet, long id, LibraryInstallResult result, DateTime now)
    {
        var detail = Short(result.Message);
        var n = await conn.ExecuteAsync("""
            UPDATE library_install SET detail = @detail, told = false, decided_at_utc = @now,
                state = CASE WHEN state = 'undo' THEN (CASE WHEN @Ok THEN 'undone' ELSE 'failed' END)
                             WHEN @Ok THEN 'installed' WHEN @stale THEN 'expired' ELSE 'failed' END
            WHERE id = @id AND cabinet_id = @cabinet AND state IN ('pending', 'undo')
            """, new { id, cabinet, detail, now, result.Ok, stale = detail == "stale" });
        if (n > 0) Wake();
        return n > 0;
    }

    public const string GoButton = "lib:go", NoButton = "lib:no", UndoButton = "lib:undo";

    /// <summary>Install, Not now or Undo on one of the library's questions. Returns what the message becomes.</summary>
    public async Task<string> AnswerAsync(NpgsqlConnection conn, string action, long id, string userId, DateTime now)
    {
        var row = await conn.QueryFirstOrDefaultAsync<(string Cabinet, string? Owner)?>(
            $"SELECT i.cabinet_id, {Players.OwnerOf("c")} FROM library_install i JOIN cabinet c ON c.id = i.cabinet_id WHERE i.id = @id", new { id });
        if (row is not { } r || r.Owner != userId) return "This can't be answered any more.";
        if (!_state.Followers.ContainsKey(r.Cabinet)) return "Your VPin doesn't follow the library any more.";
        var (from, to, kinds) = action switch
        {
            "go" => ("asked", "pending", new[] { "own", "changes" }),
            "no" => ("asked", "declined", new[] { "own", "changes" }),
            _ => ("installed", "undo", new[] { "own" }),
        };
        var kind = await conn.ExecuteScalarAsync<string?>("""
            UPDATE library_install SET state = @to, decided_at_utc = @now, told = false WHERE id = @id AND state = @from AND kind = ANY(@kinds)
            RETURNING kind
            """, new { id, from, to, kinds, now });
        if (kind is null) return "This was already answered.";
        if (action == "no")
            return "Left as it is. `/pinbot setup`, under **Library**, shows how your VPin compares with the library" +
                   (kind == "own" ? ", and lets you take the library's version later." : ".");
        await AnsweredAsync(conn); // the VPin's waiting request carries a new note: it looks within seconds
        return action == "go"
            ? "✅ Your VPin installs it the next time no table is running."
            : "↩️ Your VPin puts your own version back the next time no table is running.";
    }

    /// <summary>A table its member kept as their own when the library asked, and can still take: the question and its place in it.</summary>
    public sealed record Kept(string Cabinet, long Row, int Index, string Name);

    public const string TakePick = "lib:take";

    /// <summary>
    /// Of these VPins' own tables, the ones whose newest question is closed (Not now, no answer, undone, or it could
    /// not be done) and that the VPin's last report, about the current list, still names as the member's own against
    /// that same version of the library's. So a table that was taken by hand, changed again or left the list is not in it.
    /// A table that was installed counts too, once a report from after that install names it as the member's own
    /// again: they changed it once more. (The VPin answers an install before it reports, so the report that follows
    /// an install is always the later of the two.)
    /// </summary>
    public async Task<List<Kept>> KeptAsync(NpgsqlConnection conn, string[] cabinets, System.Data.IDbTransaction? tx = null)
    {
        var own = (await conn.QueryAsync<(string Cabinet, string Own, DateTime At)>("""
            SELECT cabinet_id, own::text, reported_at_utc FROM library_follow
            WHERE cabinet_id = ANY(@cabinets) AND own IS NOT NULL AND problem IS NULL AND reported_number = @Number
            """, new { cabinets, _state.Number }, tx))
            .ToDictionary(f => f.Cabinet, f => (f.At, Tables: Tables(f.Own).Select(t => (t.Place.ToLowerInvariant(), t.Sha)).ToHashSet()));
        var newest = new Dictionary<(string Cabinet, string Place), (long Row, int Index, OwnTable Table, string State, DateTime? Decided)>();
        foreach (var (id, cabinet, json, state, decided) in await conn.QueryAsync<(long, string, string, string, DateTime?)>("""
            SELECT id, cabinet_id, tables::text, state, decided_at_utc FROM library_install WHERE kind = 'own' AND cabinet_id = ANY(@cabinets) ORDER BY id
            """, new { cabinets }, tx))
        {
            var tables = Tables(json);
            for (int i = 0; i < tables.Count; i++) newest[(cabinet, tables[i].Place.ToLowerInvariant())] = (id, i, tables[i], state, decided);
        }
        return newest.Where(n => own.TryGetValue(n.Key.Cabinet, out var still) && still.Tables.Contains((n.Key.Place, n.Value.Table.Sha))
                                 && (n.Value.State is "declined" or "expired" or "undone" or "failed" || n.Value.State == "installed" && still.At > n.Value.Decided))
            .OrderBy(n => n.Value.Row).ThenBy(n => n.Value.Index)
            .Select(n => new Kept(n.Key.Cabinet, n.Value.Row, n.Value.Index, n.Value.Table.Name)).ToList();
    }

    /// <summary>
    /// A table picked on the Library page of /pinbot setup: that one table goes to the VPin as after Install, as a question
    /// of its own, so the answer and Undo are about it alone. Null when there is nothing to take any more.
    /// </summary>
    public async Task<Kept?> TakeAsync(NpgsqlConnection conn, long row, int index, string[] cabinets, DateTime now)
    {
        await using var tx = await conn.BeginTransactionAsync();
        // one press at a time for these VPins: a second press finds what the first one asked for
        await conn.ExecuteAsync("SELECT 1 FROM library_follow WHERE cabinet_id = ANY(@cabinets) FOR UPDATE", new { cabinets }, tx);
        var kept = (await KeptAsync(conn, cabinets, tx)).FirstOrDefault(k => k.Row == row && k.Index == index);
        if (kept is null) return null;
        await conn.ExecuteAsync("""
            INSERT INTO library_install (cabinet_id, kind, tables, state, created_at_utc, decided_at_utc)
            SELECT cabinet_id, 'own', jsonb_build_array(tables -> @index), 'pending', @now, @now FROM library_install WHERE id = @row
            """, new { row, index, now }, tx);
        await tx.CommitAsync();
        await AnsweredAsync(conn); // the VPin's waiting request carries a new note: it looks within seconds
        return kept;
    }

    static JsonArray Buttons(params (string Label, int Style, string Id)[] buttons) => new(new JsonObject
    {
        ["type"] = 1,
        ["components"] = new JsonArray(buttons.Select(b => (JsonNode)new JsonObject { ["type"] = 2, ["style"] = b.Style, ["label"] = b.Label, ["custom_id"] = b.Id }).ToArray()),
    });

    /// <summary>"**Attack from Mars**" or "3 tables: **A**, **B**, **C**" (at most ten named).</summary>
    static string Named(List<OwnTable> tables) => tables.Count == 1
        ? $"**{Interactions.Md(tables[0].Name)}**"
        : $"{tables.Count} tables: " + string.Join(", ", tables.Take(10).Select(t => $"**{Interactions.Md(t.Name)}**")) + (tables.Count > 10 ? $" and {tables.Count - 10} more" : "");

    /// <summary>Asks what is new, tells what was done, and closes questions nobody answered.</summary>
    async Task<bool> InstallNoticesAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await conn.ExecuteAsync("UPDATE library_install SET state = 'expired', decided_at_utc = @now WHERE state = 'asked' AND created_at_utc < @old",
            new { now, old = now - AskFor });
        var rows = (await conn.QueryAsync<(long Id, string Name, string? Owner, string Kind, string Tables, int Waiting, string State, string? Detail)>($"""
            SELECT i.id, c.name, {Players.OwnerOf("c")}, i.kind, i.tables::text, i.waiting, i.state, i.detail
            FROM library_install i JOIN cabinet c ON c.id = i.cabinet_id
            WHERE i.state = 'new' OR (NOT i.told AND i.state IN ('installed', 'failed', 'undone'))
            ORDER BY i.id
            """)).ToList();
        foreach (var r in rows)
        {
            var cab = $"**{Interactions.Md(r.Name)}**";
            var tables = Tables(r.Tables);
            JsonObject? message = (r.State, r.Kind) switch
            {
                ("new", "own") => new JsonObject
                {
                    ["content"] = $"📚 {cab}: the library has another version of {Named(tables)}. You changed {(tables.Count == 1 ? "this table" : "these tables")} yourself, " +
                                  $"so PinBot left {(tables.Count == 1 ? "it" : "them")} alone. Install the curator's version? Yours goes to the backups on your VPin, and you can undo it.",
                    ["components"] = Buttons(("Install", 1, $"{GoButton}:{r.Id}"), ("Not now", 2, $"{NoButton}:{r.Id}")),
                },
                ("new", _) => new JsonObject
                {
                    ["content"] = $"📚 {cab}: the library changed. {Plural.Of(r.Waiting, "table")} would be added, updated or removed on your VPin " +
                                  "(removed tables go to its backups). Install now?",
                    ["components"] = Buttons(("Install", 1, $"{GoButton}:{r.Id}"), ("Not now", 2, $"{NoButton}:{r.Id}")),
                },
                ("installed", "own") => new JsonObject
                {
                    ["content"] = $"📚 {cab}: installed the curator's version of {Named(tables)}.",
                    ["components"] = Buttons(("Undo", 2, $"{UndoButton}:{r.Id}")),
                },
                ("failed", _) => new JsonObject { ["content"] = $"📚 {cab}: that could not be done: {Interactions.Md(r.Detail ?? "no reason given")}. Nothing was changed." },
                ("undone", _) => new JsonObject { ["content"] = $"📚 {cab}: your own version of {Named(tables)} is back." },
                _ => null, // manual changes that were installed: the "added 2 tables, updated 1" message says it
            };
            if (message is not null && r.Owner is not null && await DmAsync(r.Owner, message, ct) is false) return false;
            await conn.ExecuteAsync("""
                UPDATE library_install SET told = true, state = CASE WHEN state = 'new' THEN 'asked' ELSE state END WHERE id = @Id
                """, new { r.Id });
        }
        return true;
    }

    // ---------------- the library's own direct messages ----------------

    public const string ConfirmButton = "lib:publish", KeepButton = "lib:keep";

    /// <summary>
    /// Sends what is due, each once: the question to the curator when a list was held back, a follower's "added 2
    /// tables, updated 1", and the note that the curator's key changed. A member who can't be reached is not asked again.
    /// </summary>
    public async Task NotifyOnceAsync(CancellationToken ct)
    {
        var state = _state;
        if (!state.On) return;
        await using var conn = await db.OpenAsync();

        // a list that lost much: the curator decides
        var holdSha = await Settings.GetAsync(conn, Settings.LibraryHoldSha);
        if (!string.IsNullOrEmpty(holdSha) && holdSha != await Settings.GetAsync(conn, Settings.LibraryHoldAsked))
        {
            var hold = await Settings.GetAsync(conn, Settings.LibraryHold) ?? "";
            var owner = await conn.ExecuteScalarAsync<string?>($"SELECT {Players.OwnerOf("c")} FROM cabinet c WHERE c.id = @id", new { id = state.Curator });
            if (owner is not null && await DmAsync(owner, new JsonObject
                {
                    ["content"] = $"⚠️ **The library was not updated.** {Interactions.Md(hold)}\n" +
                                  "If a drive is unplugged or a folder was moved by mistake, put it back and nothing else is needed. " +
                                  "If you meant the change, publish the new list. Tables you took out are then removed from every follower's VPin (into its backups). " +
                                  "Tables you only moved are moved there too, with no new download.",
                    ["components"] = new JsonArray(new JsonObject
                    {
                        ["type"] = 1,
                        ["components"] = new JsonArray(
                            new JsonObject { ["type"] = 2, ["style"] = 4, ["label"] = "Publish the new list", ["custom_id"] = $"{ConfirmButton}:{holdSha[..16]}" },
                            new JsonObject { ["type"] = 2, ["style"] = 2, ["label"] = "Keep the library as it is", ["custom_id"] = KeepButton }),
                    }),
                }, ct) is not false)
                await Settings.SetAsync(conn, Settings.LibraryHoldAsked, holdSha);
        }

        if (!await FolderNoticesAsync(conn, state, ct)) return;
        if (!await InstallNoticesAsync(conn, ct)) return;

        // what each follower's VPin did, and a changed curator key
        var rows = (await conn.QueryAsync<(string Cabinet, string Name, string? Owner, int Added, int Updated, int Removed, string? KeyNotice)>($"""
            SELECT f.cabinet_id, c.name, {Players.OwnerOf("c")}, f.added, f.updated, f.removed, f.key_notice
            FROM library_follow f JOIN cabinet c ON c.id = f.cabinet_id
            WHERE f.added + f.updated + f.removed > 0 OR f.key_notice IS NOT NULL
            """)).ToList();
        foreach (var r in rows)
        {
            var cab = Interactions.Md(r.Name);
            if (r.KeyNotice is { } key)
            {
                if (r.Owner is not null && await DmAsync(r.Owner, new JsonObject
                    {
                        ["content"] = $"📚 The library's curator key changed to `{key}`: the curator's VPin was set up again, or a manager picked another one. " +
                                      $"**{cab}** follows the new key by itself. If nobody in your community did this, stop following with `/pinbot setup`, under **Library**, and ask.",
                    }, ct) is false) return;
                await conn.ExecuteAsync("UPDATE library_follow SET key_notice = NULL WHERE cabinet_id = @Cabinet AND key_notice = @key", new { r.Cabinet, key });
            }
            if (r.Added + r.Updated + r.Removed > 0)
            {
                if (r.Owner is not null && await DmAsync(r.Owner, new JsonObject { ["content"] = $"📚 **{cab}**: {Did(r.Added, r.Updated, r.Removed)} from the library." }, ct) is false)
                    return;
                await conn.ExecuteAsync("""
                    UPDATE library_follow SET added = added - @Added, updated = updated - @Updated, removed = removed - @Removed WHERE cabinet_id = @Cabinet
                    """, new { r.Cabinet, r.Added, r.Updated, r.Removed });
            }
        }
    }

    /// <summary>"added 2 tables, updated 1, removed 1".</summary>
    internal static string Did(int added, int updated, int removed)
    {
        var parts = new List<string>();
        if (added > 0) parts.Add($"added {Plural.Of(added, "table")}");
        if (updated > 0) parts.Add($"updated {updated}");
        if (removed > 0) parts.Add($"removed {removed}");
        return string.Join(", ", parts);
    }

    /// <summary>True: sent. Null: this member can't be sent messages (not tried again). False: Discord can't be reached now (tried again later).</summary>
    internal async Task<bool?> DmAsync(string userId, JsonObject message, CancellationToken ct)
    {
        message["allowed_mentions"] = DiscordMessages.NoPings();
        return (await api.DmAsync(log, "Library notice", userId, message, ct)).Sent;
    }

    /// <summary>"Publish the new list" on the curator's question: their VPin publishes exactly the list it held back.</summary>
    public async Task<string> ConfirmAsync(NpgsqlConnection conn, string shaStart, string userId)
    {
        var state = _state;
        if (!state.On) return "The library is off.";
        var owner = await conn.ExecuteScalarAsync<string?>($"SELECT {Players.OwnerOf("c")} FROM cabinet c WHERE c.id = @id", new { id = state.Curator });
        if (owner != userId) return "Only the curator can decide this.";
        var held = await Settings.GetAsync(conn, Settings.LibraryHoldSha);
        // the button names the first 16 characters of the held list's hash: nothing shorter confirms anything
        if (string.IsNullOrEmpty(held) || shaStart.Length != 16 || !held.StartsWith(shaStart, StringComparison.Ordinal))
            return "Nothing to publish here any more: the library folder changed again since this question.";
        await Settings.SetAsync(conn, Settings.LibraryConfirmed, held);
        await ChangedAsync(conn);
        return "✅ The curator's VPin publishes the new list the next time no table is running on it.";
    }
}

/// <summary>
/// The library's own addresses under /api/v1/agent/library (the VPin's credential, like every agent call). They answer
/// 404 while Library is off, and 403 to a VPin that neither follows nor is the curator's.
/// </summary>
public static class LibraryEndpoints
{
    public static void MapLibraryApi(this RouteGroupBuilder agent)
    {
        var library = agent.MapGroup("/library");

        library.MapGet("/list", async (HttpContext ctx, Db db, LibraryService service) =>
        {
            if (!service.Current.On) return Results.NotFound();
            if (service.Current.RoleOf(ctx.CabinetId()) is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            await using var conn = await db.OpenAsync();
            return Results.Ok(await service.ListAsync(conn));
        });

        // the curator's VPin: which files of this list does the server still need?
        library.MapPost("/upload", async (LibraryPublishRequest req, HttpContext ctx, Db db, LibraryService service) =>
        {
            if (!service.Current.On) return Results.NotFound();
            await using var conn = await db.OpenAsync();
            var (result, plan, why) = await service.PlanAsync(conn, ctx.CabinetId(), req);
            return result == PublishResult.Stored ? Results.Ok(plan) : Refusal(result, why);
        });

        // one part of one file, at the place where the server's copy stops (it answers with that place when it differs)
        library.MapPut("/upload/{sha}", async (string sha, long offset, HttpContext ctx, LibraryService service) =>
        {
            if (!service.Current.On) return Results.NotFound();
            if (ctx.Request.ContentLength is > LibraryStorage.MaxPartBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            var (status, result, why) = await service.PartAsync(ctx.CabinetId(), sha, offset, ctx.Request.Body, ctx.RequestAborted);
            if (why is not null) ctx.Response.Headers["X-PinBot-Why"] = why;
            return result is null ? Results.StatusCode(status) : Results.Json(result, statusCode: status);
        });

        library.MapPut("/list", async (LibraryPublishRequest req, HttpContext ctx, Db db, LibraryService service, TimeProvider clock) =>
        {
            if (!service.Current.On) return Results.NotFound();
            await using var conn = await db.OpenAsync();
            var result = await service.PublishAsync(conn, ctx.CabinetId(), req, clock.GetUtcNow().UtcDateTime);
            return result == PublishResult.Stored ? Results.NoContent() : Refusal(result, null);
        });

        // a file of the current list, whole or from where a download stopped (Range)
        library.MapGet("/file/{sha}", (string sha, HttpContext ctx, LibraryService service) =>
        {
            var state = service.Current;
            if (!state.On) return Results.NotFound();
            if (state.RoleOf(ctx.CabinetId()) is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!state.Files.TryGetValue(sha, out var size) || service.Storage.PathOf(sha, size) is not { } path) return Results.NotFound();
            return Results.File(path, "application/octet-stream", enableRangeProcessing: true);
        });

        // a VPin with several table folders: the one its owner chose in Discord for the library, if they have
        library.MapGet("/folder", async (HttpContext ctx, Db db, LibraryService service) =>
        {
            if (!service.Current.On) return Results.NotFound();
            if (service.Current.RoleOf(ctx.CabinetId()) is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            await using var conn = await db.OpenAsync();
            return Results.Ok(new LibraryFolderAnswer(await service.FolderChoiceAsync(conn, ctx.CabinetId())));
        });

        // what this follower's member said yes to in Discord, and the VPin's answer when it is done
        library.MapGet("/installs", async (HttpContext ctx, Db db, LibraryService service) =>
        {
            if (!service.Current.On) return Results.NotFound();
            if (service.Current.RoleOf(ctx.CabinetId()) != LibraryVPin.Follower) return Results.StatusCode(StatusCodes.Status403Forbidden);
            await using var conn = await db.OpenAsync();
            return Results.Ok(await service.InstallsAsync(conn, ctx.CabinetId()));
        });

        library.MapPut("/installs/{id:long}", async (long id, LibraryInstallResult req, HttpContext ctx, Db db, LibraryService service, TimeProvider clock) =>
        {
            if (!service.Current.On) return Results.NotFound();
            if (service.Current.RoleOf(ctx.CabinetId()) != LibraryVPin.Follower) return Results.StatusCode(StatusCodes.Status403Forbidden);
            await using var conn = await db.OpenAsync();
            return await service.InstalledAsync(conn, ctx.CabinetId(), id, req, clock.GetUtcNow().UtcDateTime) ? Results.NoContent() : Results.NotFound();
        });

        library.MapPut("/report", async (LibraryReport req, HttpContext ctx, Db db, LibraryService service, TimeProvider clock) =>
        {
            if (!service.Current.On) return Results.NotFound();
            if (service.Current.RoleOf(ctx.CabinetId()) is not { } role) return Results.StatusCode(StatusCodes.Status403Forbidden);
            await using var conn = await db.OpenAsync();
            await service.ReportAsync(conn, ctx.CabinetId(), role, req, clock.GetUtcNow().UtcDateTime);
            return Results.NoContent();
        });
    }

    static IResult Refusal(PublishResult result, string? why) => result switch
    {
        PublishResult.Off => Results.NotFound(),
        PublishResult.NotCurator => Results.StatusCode(StatusCodes.Status403Forbidden),
        PublishResult.NotNewer => Results.Conflict("a list with this number or a higher one is already published"),
        PublishResult.FilesMissing => Results.Conflict("the server does not have every file of this list yet"),
        PublishResult.BadSignature => Results.BadRequest("the signature does not match the list and key"),
        // the curator's VPin shows the reason on /pinbot setup (Library)
        PublishResult.TooLarge or PublishResult.NoSpace => Results.Json(new { why }, statusCode: StatusCodes.Status507InsufficientStorage),
        _ => Results.BadRequest("not a library list"),
    };
}
