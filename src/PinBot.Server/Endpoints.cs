using Dapper;
using Npgsql;
using PinBot.Contracts;

namespace PinBot.Server;

public sealed record CreatePairingCodeResponse(string Code, DateTime ExpiresAtUtc);
public sealed record CreateCompetitionRequest(string Game, double Hours, string? Kind, string? CreatedBy, DateTime? StartsAtUtc);
public sealed record CompetitionView(long Id, string CanonicalGameId, string Title, string Kind, string CreatedBy,
    DateTime StartsAtUtc, DateTime EndsAtUtc, string Status);
public sealed record MembersRequest(IReadOnlyList<Member> Members);
public sealed record AliasesRequest(IReadOnlyDictionary<string, string> RomToGame);

public static class Endpoints
{
    const int MaxEventsPerRequest = 200;
    const int MaxWaitSeconds = 25;
    const int MaxTablesPerInventory = 5000;
    const int MaxTableName = 260, MaxRomName = 64, MaxReason = 400;

    static DateTime Now(this HttpContext ctx) => ctx.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;

    public static void MapAgentApi(this WebApplication app)
    {
        // pairing: the only unauthenticated agent call; single-use code, rate limited per address
        app.MapPost($"{ApiV1.Prefix}/pair/redeem", async (PairRedeemRequest req, HttpContext ctx, Db db) =>
        {
            if (string.IsNullOrWhiteSpace(req.Code) || req.CabinetName is not { Length: > 0 and <= 100 })
                return Results.BadRequest("code and cabinetName are required");
            var now = ctx.Now();
            await using var conn = await db.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            var codeHash = Security.Sha256(Security.NormalizeCode(req.Code));
            var claimed = await conn.ExecuteAsync(
                "UPDATE pairing_code SET used_at_utc = @now WHERE code_hash = @codeHash AND used_at_utc IS NULL AND expires_at_utc > @now",
                new { now, codeHash }, tx);
            if (claimed == 0) return Results.Problem("pairing code is invalid, expired or already used", statusCode: 403);
            var credential = Security.NewCredential();
            // A PinBot that is paired again shows the credential it has: that is this very VPin, for certain, so it
            // stays the VPin it was (its scores, its place in the library) with a new credential, and no second one
            // appears. Only for the member who paired it before (or a VPin from before pairing went through Discord).
            string? id = req.Replaces is not { Length: > 0 and <= 200 } old ? null : await conn.ExecuteScalarAsync<string?>("""
                UPDATE cabinet c SET credential_hash = @hash, name = @name, paired_at_utc = @now, last_seen_at_utc = @now,
                                     paired_by = p.created_by, paired_by_name = p.created_by_name
                FROM pairing_code p
                WHERE p.code_hash = @codeHash AND c.credential_hash = @oldHash AND c.revoked_at_utc IS NULL
                  AND (c.paired_by IS NULL OR c.paired_by IS NOT DISTINCT FROM p.created_by)
                RETURNING c.id
                """, new { name = req.CabinetName.Trim(), hash = Security.Sha256(credential), oldHash = Security.Sha256(old), now, codeHash }, tx);
            if (id is not null)
            {
                await conn.ExecuteAsync("UPDATE pairing_code SET cabinet_id = @id WHERE code_hash = @codeHash", new { id, codeHash }, tx);
                await tx.CommitAsync();
                return Results.Ok(new PairRedeemResponse(id, credential));
            }
            id = "cab-" + Guid.NewGuid().ToString("N")[..10];
            await conn.ExecuteAsync("""
                INSERT INTO cabinet (id, name, credential_hash, paired_at_utc, paired_by, paired_by_name)
                SELECT @id, @name, @hash, @now, created_by, created_by_name FROM pairing_code WHERE code_hash = @codeHash
                """, new { id, name = req.CabinetName.Trim(), hash = Security.Sha256(credential), now, codeHash }, tx);
            await conn.ExecuteAsync("UPDATE pairing_code SET cabinet_id = @id WHERE code_hash = @codeHash", new { id, codeHash }, tx);
            await tx.CommitAsync();
            return Results.Ok(new PairRedeemResponse(id, credential));
        }).RequireRateLimiting("pairing");

        var agent = app.MapGroup($"{ApiV1.Prefix}/agent").AddEndpointFilter(Security.RequireCabinet);

        // PinBot being removed from its PC says goodbye: the VPin is no longer listed, and its credential is void
        agent.MapDelete("/cabinet", async (HttpContext ctx, Db db, Discord.LeaderboardPublisher publisher) =>
        {
            await using var conn = await db.OpenAsync();
            await conn.ExecuteAsync("UPDATE cabinet SET revoked_at_utc = @now WHERE id = @id AND revoked_at_utc IS NULL", new { id = ctx.CabinetId(), now = ctx.Now() });
            publisher.Wake();
            return Results.NoContent();
        });

        agent.MapPut("/inventory", async (InventoryRequest req, HttpContext ctx, Db db, Discord.LeaderboardPublisher publisher) =>
        {
            if (req.Tables is null || req.Tables.Count > MaxTablesPerInventory) return Results.BadRequest("invalid inventory");
            var cabinet = ctx.CabinetId();
            var now = ctx.Now();
            var rows = req.Tables
                // a table's name is a file name and a ROM's a short word: anything longer is not from PinBot
                .Where(t => !string.IsNullOrWhiteSpace(t.Table) && !string.IsNullOrWhiteSpace(t.RomId) && t.Table.Length <= MaxTableName && t.RomId.Length <= MaxRomName)
                .GroupBy(t => t.Table.Trim()).Select(g => g.First())
                .Select(t => new { cabinet, table = t.Table.Trim(), rom = Competitions.NormalizeRom(t.RomId), t.Eligible,
                                   Reason = t.Reason is { Length: > MaxReason } r ? r[..MaxReason] : t.Reason, t.Volume, now })
                .ToList();
            await using var conn = await db.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await conn.ExecuteAsync("DELETE FROM installation WHERE cabinet_id = @cabinet", new { cabinet }, tx);
            var version = req.AgentVersion is { Length: > 0 and <= 40 } v ? v : null;
            // sent when PinBot starts or its tables change, never mid-game: no table is running
            await conn.ExecuteAsync("UPDATE cabinet SET agent_version = @version, playing_since = NULL WHERE id = @cabinet", new { version, cabinet }, tx);
            await conn.ExecuteAsync("""
                INSERT INTO installation (cabinet_id, table_name, rom_id, eligible, reason, volume, reported_at_utc)
                VALUES (@cabinet, @table, @rom, @Eligible, @Reason, @Volume, @now)
                """, rows, tx);
            await VpxUpdates.RecordAsync(conn, tx, cabinet, req.Vpx);
            await Frames.RecordAsync(conn, tx, cabinet, req.Frame);
            await tx.CommitAsync();
            // table files as they describe themselves (newer agents only), for table-update posts. Separate from the
            // competition inventory above, which is already saved: a problem here never costs a cabinet its competitions.
            if (req.Files is { Count: <= MaxTablesPerInventory } files)
            {
                try
                {
                    await using var filesTx = await conn.BeginTransactionAsync();
                    var recorded = await TableUpdates.RecordAsync(conn, filesTx, cabinet, files, now);
                    await filesTx.CommitAsync();
                    // visible in the server log (Container Manager): what PinBot made of each report
                    var log = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("TableUpdates");
                    if (recorded.Baseline)
                        log.LogInformation("table files of cabinet {Cabinet}: first report ({Files} tables), nothing announced", cabinet, recorded.Files);
                    else if (recorded.Changes.Count == 0)
                        log.LogInformation("table files of cabinet {Cabinet}: {Files} tables, no new table or version", cabinet, recorded.Files);
                    else
                        log.LogInformation("table files of cabinet {Cabinet}: {Changes}", cabinet, string.Join("; ", recorded.Changes));
                    if (recorded.Withdrawn > 0)
                        log.LogInformation("table files of cabinet {Cabinet}: {Count} unanswered update(s) withdrawn, their table is gone", cabinet, recorded.Withdrawn);
                    if (recorded.Completed > 0)
                        log.LogInformation("table files of cabinet {Cabinet}: {Count} shared post(s) to complete (backglass or extras added)", cabinet, recorded.Completed);
                    if (recorded.Changes.Count > 0 || recorded.Withdrawn > 0 || recorded.Completed > 0) ctx.RequestServices.GetService<Discord.TableUpdatePublisher>()?.Wake();
                }
                catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
                {
                    ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("TableUpdates")
                        .LogError(ex, "table files of cabinet {Cabinet} not recorded", cabinet);
                }
            }
            publisher.Wake(); // a newly paired cabinet gets announced
            return Results.Ok(new InventoryResponse(rows.Count, rows.Where(r => r.Eligible).Select(r => r.rom).Distinct().Count()));
        });

        // known=<version>&wait=<seconds>: hold the request until a competition starts or ends (at most 25 s), so a new
        // competition reaches every online cabinet within a second instead of at its next minute-by-minute sync
        agent.MapGet("/competitions", async (long? known, int? wait, long? volume, HttpContext ctx, Db db, ServerOptions options, CompetitionChanges changes,
            Library.LibraryService library) =>
        {
            // before the wait: a VPin that restarts meanwhile is not sent again what it has noted
            if (volume is > 0) await Volumes.NotedAsync(db, ctx.CabinetId(), volume.Value);
            if (known is { } k && wait is > 0)
                await changes.WaitAsync(k, TimeSpan.FromSeconds(Math.Min(wait.Value, MaxWaitSeconds)), ctx.RequestAborted);
            if (ctx.RequestAborted.IsCancellationRequested) return Results.Empty; // the cabinet hung up: nobody to answer
            var version = changes.Version;
            var now = ctx.Now();
            await using var conn = await db.OpenAsync();
            // the library's part comes from memory (no query): off, or a VPin with no part in it, gets 0 and no role
            var lib = library.Current;
            var role = lib.RoleOf(ctx.CabinetId());
            var (current, ended) = await Competitions.ForCabinetAsync(conn, ctx.CabinetId(), now, options.UploadGrace);
            return Results.Ok(new AgentCompetitionsResponse(now, current, version,
                AgentDownload.LatestRelease() ?? 0, await Discord.SetupInstalls.PendingCountAsync(conn, ctx.CabinetId(), now),
                role is null ? 0 : lib.Number, role, lib.NoteFor(ctx.CabinetId()),
                await Volumes.ForCabinetAsync(conn, ctx.CabinetId(), lib), ended, await Frames.ForCabinetAsync(conn, ctx.CabinetId())));
        });

        // the Library (docs/LIBRARY.md): its own addresses, 404 while it is off
        Library.LibraryEndpoints.MapLibraryApi(agent);

        // shared POVs a member chose to install on this VPin, and what the VPin did with each
        agent.MapGet("/setups", async (HttpContext ctx, Db db) =>
        {
            await using var conn = await db.OpenAsync();
            return Results.Ok(await Discord.SetupInstalls.PendingAsync(conn, ctx.CabinetId(), ctx.Now()));
        });
        agent.MapPut("/setups/{id:long}", async (long id, SetupInstallResult req, HttpContext ctx, Db db) =>
        {
            await using var conn = await db.OpenAsync();
            if (!await Discord.SetupInstalls.ReportAsync(conn, ctx.CabinetId(), id, req, ctx.Now())) return Results.NotFound();
            ctx.RequestServices.GetService<Discord.TableUpdatePublisher>()?.Wake(); // the member's DM
            return Results.NoContent();
        });

        // a table started on this cabinet, or none runs any more: shown as busy (not offline) on cards and in /pinbot status
        agent.MapPut("/activity", async (AgentActivity req, HttpContext ctx, Db db, Discord.LeaderboardPublisher publisher) =>
        {
            var now = ctx.Now();
            await using var conn = await db.OpenAsync();
            await conn.ExecuteAsync("UPDATE cabinet SET playing_since = CASE WHEN @Playing THEN COALESCE(playing_since, @now) END WHERE id = @cabinet",
                new { req.Playing, now, cabinet = ctx.CabinetId() });
            publisher.Wake();
            return Results.NoContent();
        });

        // where this cabinet stands with each competition it takes part in: shown live on the Discord card
        agent.MapPut("/competition-states", async (CompetitionStatesRequest req, HttpContext ctx, Db db, Discord.LeaderboardPublisher publisher) =>
        {
            if (req.States is null || req.States.Count > 200) return Results.BadRequest("send up to 200 states");
            var cabinet = ctx.CabinetId();
            var now = ctx.Now();
            var rows = req.States
                .Where(s => s.State is CompetitionStates.Ready or CompetitionStates.Waiting or CompetitionStates.Refused)
                .Select(s => new { s.CompetitionId, cabinet, s.State, detail = s.Detail is { Length: > 200 } d ? d[..200] : s.Detail, now }).ToList();
            await using var conn = await db.OpenAsync();
            await conn.ExecuteAsync("""
                INSERT INTO competition_cabinet (competition_id, cabinet_id, state, detail, updated_at_utc)
                SELECT @CompetitionId, @cabinet, @State, @detail, @now WHERE EXISTS (SELECT 1 FROM competition WHERE id = @CompetitionId)
                ON CONFLICT (competition_id, cabinet_id) DO UPDATE SET state = EXCLUDED.state, detail = EXCLUDED.detail, updated_at_utc = EXCLUDED.updated_at_utc
                """, rows);
            publisher.Wake();
            return Results.NoContent();
        });

        // a challenge started or ended at the VPin itself, as its owner
        agent.MapPost("/challenges", async (ChallengeRequest req, HttpContext ctx, Db db, Challenges challenges) =>
        {
            await using var conn = await db.OpenAsync();
            return Results.Ok(await challenges.StartFromAsync(conn, ctx.CabinetId(), req, ctx.Now()));
        });
        agent.MapPost("/challenges/{id:long}/end", async (long id, HttpContext ctx, Db db, ServerOptions options, Challenges challenges) =>
        {
            await using var conn = await db.OpenAsync();
            return Results.Ok(await challenges.EndFromAsync(conn, ctx.CabinetId(), id, options.UploadGrace, ctx.Now()));
        });

        agent.MapPost("/results", async (ResultsRequest req, HttpContext ctx, Db db, ServerOptions options, Discord.LeaderboardPublisher publisher) =>
        {
            if (req.Events is null || req.Events.Count > MaxEventsPerRequest) return Results.BadRequest($"send 1-{MaxEventsPerRequest} events");
            var now = ctx.Now();
            await using var conn = await db.OpenAsync();
            var outcomes = new List<ResultOutcome>(req.Events.Count);
            foreach (var ev in req.Events)
                outcomes.Add(await ResultIngest.IngestAsync(conn, ctx.CabinetId(), ev, now, options));
            if (outcomes.Any(o => o.Status is ResultStatus.Accepted or ResultStatus.Unattributed)) publisher.Wake(); // the card shows both
            return Results.Ok(new ResultsResponse(outcomes));
        });
    }

    /// <summary>Optional operations API (pairing codes, revoking a cabinet, ROM aliases, competitions) for scripts and tests.
    /// Only mapped when PinBot:AdminToken is set; Discord is the normal way to run PinBot.</summary>
    public static void MapAdminApi(this WebApplication app)
    {
        var admin = app.MapGroup($"{ApiV1.Prefix}/admin").AddEndpointFilter(Security.RequireAdmin);

        admin.MapPost("/pairing-codes", async (HttpContext ctx, Db db, ServerOptions options) =>
        {
            await using var conn = await db.OpenAsync();
            var (code, expires) = await Pairing.CreateCodeAsync(conn, ctx.Now(), options.PairingCodeLifetime);
            return Results.Ok(new CreatePairingCodeResponse(code, expires));
        });

        admin.MapPost("/cabinets/{id}/revoke", async (string id, HttpContext ctx, Db db) =>
        {
            await using var conn = await db.OpenAsync();
            var n = await conn.ExecuteAsync("UPDATE cabinet SET revoked_at_utc = @now WHERE id = @id AND revoked_at_utc IS NULL", new { id, now = ctx.Now() });
            return n == 1 ? Results.NoContent() : Results.NotFound();
        });

        admin.MapGet("/games", async (Db db) =>
        {
            await using var conn = await db.OpenAsync();
            return Results.Ok(await Competitions.EligibleGamesAsync(conn));
        });

        admin.MapPut("/rom-aliases", async (AliasesRequest req, Db db) =>
        {
            await using var conn = await db.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await conn.ExecuteAsync("DELETE FROM rom_alias", transaction: tx);
            await conn.ExecuteAsync("INSERT INTO rom_alias (rom_id, canonical_game_id) VALUES (@rom, @game)",
                req.RomToGame.Select(kv => new { rom = Competitions.NormalizeRom(kv.Key), game = kv.Value.Trim().ToLowerInvariant() }), tx);
            await tx.CommitAsync();
            return Results.NoContent();
        });

        admin.MapPut("/members", async (MembersRequest req, HttpContext ctx, Db db) =>
        {
            await using var conn = await db.OpenAsync();
            return Results.Ok(await Players.ReplaceMembersAsync(conn, req.Members, ctx.Now()));
        });

        admin.MapGet("/competitions", async (HttpContext ctx, Db db, ServerOptions options) =>
        {
            await using var conn = await db.OpenAsync();
            var now = ctx.Now();
            return Results.Ok((await Competitions.ListAsync(conn)).Select(c => View(c, now, options)));
        });

        admin.MapPost("/competitions", async (CreateCompetitionRequest req, HttpContext ctx, Db db, ServerOptions options, CompetitionChanges changes) =>
        {
            if (string.IsNullOrWhiteSpace(req.Game) || req.Hours is <= 0 or > 24 * 31) return Results.BadRequest("game and 0 < hours <= 744 are required");
            var kind = req.Kind ?? "oneoff";
            if (kind is not ("oneoff" or "weekly")) return Results.BadRequest("kind must be oneoff or weekly");
            var now = ctx.Now();
            var starts = req.StartsAtUtc is { } s ? DateTime.SpecifyKind(s, DateTimeKind.Utc) : now;
            await using var conn = await db.OpenAsync();
            var result = await Competitions.CreateAsync(conn, req.Game, kind, req.CreatedBy ?? "admin", starts, starts.AddHours(req.Hours), now);
            if (result is CreateResult.Created) changes.Notify();
            return result switch
            {
                CreateResult.Created c => Results.Created($"{ApiV1.Prefix}/admin/competitions/{c.Competition.Id}", View(c.Competition, now, options)),
                CreateResult.Conflict c => Results.Conflict(new { error = "a competition for this game already overlaps", existing = View(c.Existing, now, options) }),
                CreateResult.NotEligible n => Results.UnprocessableEntity(new { error = n.Reason }),
                _ => throw new InvalidOperationException(),
            };
        });

        admin.MapPost("/competitions/{id:long}/end", async (long id, HttpContext ctx, Db db, ServerOptions options, CompetitionChanges changes) =>
        {
            await using var conn = await db.OpenAsync();
            var now = ctx.Now();
            var ended = await Competitions.EndEarlyAsync(conn, id, now);
            changes.Notify();
            return ended is { } c ? Results.Ok(View(c, now, options)) : Results.NotFound();
        });

        admin.MapGet("/competitions/{id:long}/leaderboard", async (long id, Db db) =>
        {
            await using var conn = await db.OpenAsync();
            return await Competitions.GetAsync(conn, id) is null ? Results.NotFound() : Results.Ok(await Competitions.LeaderboardAsync(conn, id));
        });
    }

    static CompetitionView View(CompetitionRow c, DateTime now, ServerOptions o) =>
        new(c.Id, c.CanonicalGameId, c.Title, c.Kind, c.CreatedBy, c.StartsAtUtc, c.EffectiveEndUtc, c.Status(now, o.UploadGrace));
}
