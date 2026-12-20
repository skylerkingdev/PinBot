using Dapper;
using Npgsql;
using PinBot.Contracts;

namespace PinBot.Server.Library;

/// <summary>What the server knows about the library without asking the database: read on every waiting request.</summary>
/// <param name="Curator">the curator's VPin, or null while Library is off</param>
/// <param name="PublicKey">the key the current list is signed with (null: none published yet)</param>
/// <param name="Number">the current list's number (0: none published yet)</param>
/// <param name="Followers">the VPins that follow, with their mode ("auto" or "manual")</param>
public sealed record LibraryState(string? Curator, string? PublicKey, long Number, IReadOnlyDictionary<string, string> Followers)
{
    public static readonly LibraryState Off = new(null, null, 0, new Dictionary<string, string>());

    public bool On => Curator is not null;

    /// <summary>"curator", "follower" or null (off, or this VPin has no part in it).</summary>
    public string? RoleOf(string cabinet) =>
        !On ? null : cabinet == Curator ? LibraryVPin.Curator : Followers.ContainsKey(cabinet) ? LibraryVPin.Follower : null;
}

public enum PublishResult { Stored, Off, NotCurator, Invalid, BadSignature, NotNewer }

/// <summary>
/// The Library (docs/LIBRARY.md), build step 1: who the curator is, the one signed list, and who follows. Registered
/// always and idle until a manager picks the curator's VPin: then it only answers its own endpoints and commands.
/// Walled off like the VPS catalog: nothing here is needed by competitions, and a failure here leaves Library off
/// without touching anything else. No table files are kept or served yet.
/// </summary>
public sealed class LibraryService(Db db, CompetitionChanges changes, ILogger<LibraryService> log) : BackgroundService
{
    /// <summary>The largest list accepted (its JSON text). A few thousand tables are well under 2 MB.</summary>
    public const int MaxListChars = 8 * 1024 * 1024;
    public const int MaxTables = 5000;

    volatile LibraryState _state = LibraryState.Off;
    bool _loaded;

    /// <summary>The state in memory. Off until the first load, and whenever no curator is set.</summary>
    public LibraryState Current => _state;

    /// <summary>Loads the state before the server answers requests; if that fails, <see cref="ExecuteAsync"/> keeps trying.</summary>
    public override async Task StartAsync(CancellationToken ct)
    {
        await TryLoadAsync();
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!_loaded && !stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(1), stop); }
            catch (OperationCanceledException) { return; }
            await TryLoadAsync();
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

    /// <summary>Reads the state from the database into memory. Called at start and after every change made here.</summary>
    public async Task ReloadAsync(NpgsqlConnection conn)
    {
        var curator = await Settings.GetAsync(conn, Settings.LibraryCurator);
        if (string.IsNullOrEmpty(curator)) { _state = LibraryState.Off; return; }
        var list = await conn.QueryFirstOrDefaultAsync<(string PublicKey, long Number)?>(
            "SELECT public_key, number FROM library_list WHERE id = 1 AND cabinet_id = @curator", new { curator });
        var followers = (await conn.QueryAsync<(string Cabinet, string Mode)>("""
            SELECT f.cabinet_id, f.mode FROM library_follow f JOIN cabinet c ON c.id = f.cabinet_id
            WHERE c.revoked_at_utc IS NULL AND f.cabinet_id <> @curator
            """, new { curator })).ToDictionary(f => f.Cabinet, f => f.Mode);
        _state = new LibraryState(curator, list?.PublicKey, list?.Number ?? 0, followers);
    }

    /// <summary>After a change: memory follows the database, and waiting VPins hear about it within seconds.</summary>
    async Task ChangedAsync(NpgsqlConnection conn)
    {
        await ReloadAsync(conn);
        changes.Notify();
    }

    /// <summary>
    /// Turns Library on with this VPin as the curator's, or off (null). Another curator's list is dropped: it was signed
    /// with a key the new curator's VPin doesn't have. Who follows is kept.
    /// </summary>
    public async Task SetCuratorAsync(NpgsqlConnection conn, string? cabinet)
    {
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("DELETE FROM library_list WHERE cabinet_id <> @cabinet", new { cabinet = cabinet ?? "" }, tx);
        if (cabinet is not null) await conn.ExecuteAsync("DELETE FROM library_follow WHERE cabinet_id = @cabinet", new { cabinet }, tx);
        await conn.ExecuteAsync("""
            INSERT INTO setting (key, value) VALUES (@curatorKey, @curator), (@holdKey, '')
            ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value
            """, new { curatorKey = Settings.LibraryCurator, curator = cabinet ?? "", holdKey = Settings.LibraryHold }, tx);
        await tx.CommitAsync();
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
        var n = await conn.ExecuteAsync($"""
            DELETE FROM library_follow f USING cabinet c WHERE c.id = f.cabinet_id AND {Players.OwnerOf("c")} = @userId
            """, new { userId });
        await ChangedAsync(conn);
        return n;
    }

    /// <summary>
    /// Stores a new list from the curator's VPin. The signature must match the key sent with it; with the same key as
    /// the list before, the number must be higher. A new key (the curator's VPin was set up again) starts over.
    /// </summary>
    public async Task<PublishResult> PublishAsync(NpgsqlConnection conn, string cabinet, LibraryPublishRequest req, DateTime now)
    {
        var state = _state;
        if (!state.On) return PublishResult.Off;
        if (cabinet != state.Curator) return PublishResult.NotCurator;
        if (req is not { PublicKey.Length: > 0 and <= 400, List: { Number: > 0, List.Length: > 0 and <= MaxListChars, Signature.Length: > 0 and <= 400 } signed })
            return PublishResult.Invalid;
        if (LibraryList.Parse(signed.List) is not { Tables.Count: <= MaxTables } list || list.Tables.Any(t => t?.Files is null))
            return PublishResult.Invalid;
        if (!UpdateSigning.VerifyLibrary(signed, req.PublicKey)) return PublishResult.BadSignature;
        // the number check and the write are one statement, so two publishes can't both win
        var stored = await conn.ExecuteAsync("""
            INSERT INTO library_list (id, cabinet_id, public_key, number, list, signature, tables, published_at_utc)
            VALUES (1, @cabinet, @PublicKey, @Number, @List, @Signature, @tables, @now)
            ON CONFLICT (id) DO UPDATE SET cabinet_id = EXCLUDED.cabinet_id, public_key = EXCLUDED.public_key, number = EXCLUDED.number,
                list = EXCLUDED.list, signature = EXCLUDED.signature, tables = EXCLUDED.tables, published_at_utc = EXCLUDED.published_at_utc
            WHERE library_list.cabinet_id <> EXCLUDED.cabinet_id OR library_list.public_key <> EXCLUDED.public_key
               OR library_list.number < EXCLUDED.number
            """, new { cabinet, req.PublicKey, signed.Number, signed.List, signed.Signature, tables = list.Tables.Count, now });
        if (stored == 0) return PublishResult.NotNewer;
        await Settings.SetAsync(conn, Settings.LibraryHold, "");
        await ChangedAsync(conn);
        log.LogInformation("Library: list {Number} published by {Cabinet}: {Tables} tables, key {Key}",
            signed.Number, cabinet, list.Tables.Count, UpdateSigning.ShortKey(req.PublicKey));
        return PublishResult.Stored;
    }

    /// <summary>The current list for a VPin that has a part in the library; null list until one is published.</summary>
    public async Task<LibraryListResponse> ListAsync(NpgsqlConnection conn)
    {
        var row = await conn.QueryFirstOrDefaultAsync<(string PublicKey, long Number, string List, string Signature)?>(
            "SELECT public_key, number, list, signature FROM library_list WHERE id = 1 AND cabinet_id = @curator", new { curator = _state.Curator ?? "" });
        return row is { } r ? new(r.PublicKey, new SignedLibraryList(r.Number, r.List, r.Signature)) : new(null, null);
    }

    /// <summary>What a VPin found: a follower's comparison, or why the curator's VPin held a list back.</summary>
    public async Task ReportAsync(NpgsqlConnection conn, string cabinet, string role, LibraryReport r, DateTime now)
    {
        var problem = string.IsNullOrWhiteSpace(r.Problem) ? null : r.Problem.Trim() is { Length: > 300 } p ? p[..300] : r.Problem.Trim();
        if (role == LibraryVPin.Curator)
        {
            await Settings.SetAsync(conn, Settings.LibraryHold, problem ?? "");
            if (problem is not null) log.LogWarning("Library: the curator's VPin held its list back: {Problem}", problem);
            return;
        }
        await conn.ExecuteAsync("""
            UPDATE library_follow SET reported_number = @Number, to_get = @toGet, differ = @differ, same = @same, problem = @problem, reported_at_utc = @now
            WHERE cabinet_id = @cabinet
            """, new { cabinet, r.Number, toGet = Math.Max(0, r.ToGet), differ = Math.Max(0, r.Differ), same = Math.Max(0, r.Same), problem, now });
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

        library.MapPut("/list", async (LibraryPublishRequest req, HttpContext ctx, Db db, LibraryService service, TimeProvider clock) =>
        {
            if (!service.Current.On) return Results.NotFound();
            await using var conn = await db.OpenAsync();
            return await service.PublishAsync(conn, ctx.CabinetId(), req, clock.GetUtcNow().UtcDateTime) switch
            {
                PublishResult.Stored => Results.NoContent(),
                PublishResult.Off => Results.NotFound(),
                PublishResult.NotCurator => Results.StatusCode(StatusCodes.Status403Forbidden),
                PublishResult.NotNewer => Results.Conflict("a list with this number or a higher one is already published"),
                PublishResult.BadSignature => Results.BadRequest("the signature does not match the list and key"),
                _ => Results.BadRequest("not a library list"),
            };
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
}
