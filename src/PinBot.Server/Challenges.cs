using Dapper;
using Npgsql;
using PinBot.Contracts;
using PinBot.Server.Discord;

namespace PinBot.Server;

/// <summary>
/// Starting and ending a challenge (a one-off competition a member starts): one set of rules for Discord and for the
/// member's own VPin. The callers only put the outcome into words.
/// </summary>
public sealed class Challenges(LeaderboardPublisher publisher, CompetitionChanges changes)
{
    const int MaxRunningPerMember = 2;

    /// <param name="TooMany">not started: this many of the member's are running already (0: that is not why)</param>
    /// <param name="OnlyOne">not started yet: only one member's VPins have the game, and they were not asked about that</param>
    public sealed record Started(CreateResult? Result, long TooMany = 0, GameInfo? OnlyOne = null);

    /// <param name="game">the canonical id of a game</param>
    /// <param name="confirmed">the member knows that nobody else has the game</param>
    public async Task<Started> StartAsync(NpgsqlConnection conn, string game, int hours, string userId, string name, bool isManager, bool confirmed, DateTime now)
    {
        var running = await conn.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM competition WHERE kind = 'oneoff' AND created_by = @userId AND cancelled_at_utc IS NULL
              AND starts_at_utc <= @now AND LEAST(ends_at_utc, COALESCE(ended_early_at_utc, ends_at_utc)) > @now
            """, new { userId, now });
        if (running >= MaxRunningPerMember && !isManager) return new(null, TooMany: running); // managers are trusted; members cannot flood the channel

        if (!confirmed && (await Competitions.EligibleGamesAsync(conn, userId)).FirstOrDefault(g => g.CanonicalGameId == game) is { Cabinets: 1, Where: { } only } info
            && only != "all")
            return new(null, OnlyOne: info);

        // validated again here: someone may have started this game in the meantime
        var result = await Competitions.CreateAsync(conn, game, "oneoff", userId, now, now.AddHours(hours), now, name);
        if (result is CreateResult.Created)
        {
            publisher.Wake();
            changes.Notify(); // cabinets prepare it within seconds
        }
        return new(result);
    }

    public static bool IsStarter(CompetitionRow c, string? userId) => userId is not null && c.Kind == "oneoff" && c.CreatedBy == userId;

    /// <summary>Ends a competition now. Null: it is not running; not <c>Allowed</c>: it is neither theirs nor are they a manager.</summary>
    public async Task<(CompetitionRow Competition, bool Allowed)?> EndAsync(NpgsqlConnection conn, long id, string userId, bool isManager, TimeSpan grace, DateTime now)
    {
        var c = await Competitions.GetAsync(conn, id);
        if (c is null || c.Status(now, grace) is not ("active" or "scheduled")) return null;
        if (!isManager && c.CreatedBy != userId) return (c, false);
        c = (await Competitions.EndEarlyAsync(conn, id, now))!;
        changes.Notify();
        publisher.Wake();
        return (c, true);
    }

    // ---------------- from the member's own VPin ----------------

    static async Task<(string? UserId, string Name)> MemberAsync(NpgsqlConnection conn, string cabinet)
    {
        var (id, name) = await conn.QuerySingleAsync<(string?, string?)>($"""
            SELECT o.id, COALESCE((SELECT m.display_name FROM member_initial m WHERE m.discord_user_id = o.id LIMIT 1), c.paired_by_name,
                       (SELECT r.initials FROM result r WHERE r.discord_user_id = o.id AND r.cabinet_id = c.id ORDER BY r.received_at_utc, r.score DESC LIMIT 1))
            FROM cabinet c CROSS JOIN LATERAL (SELECT {Players.OwnerOf("c")} AS id) o WHERE c.id = @cabinet
            """, new { cabinet });
        return (id, name ?? "a member"); // shown in Discord: never the id
    }

    static readonly ChallengeAnswer Nobody = new(false, "PinBot doesn't know whose VPin this is. Pair it again with /pinbot setup in Discord.");

    /// <summary>The VPin's owner (Players.OwnerOf) starts a challenge there. Never as a manager: the VPin can't tell who is standing at it.</summary>
    public async Task<ChallengeAnswer> StartFromAsync(NpgsqlConnection conn, string cabinet, ChallengeRequest req, DateTime now)
    {
        if (!ChallengeRequest.Lengths.Contains(req.Hours)) return new(false, "A challenge can't have that length.");
        var (userId, name) = await MemberAsync(conn, cabinet);
        if (userId is null) return Nobody;
        var rom = Competitions.NormalizeRom(req.Rom ?? "");
        if (!await conn.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM installation WHERE cabinet_id = @cabinet AND rom_id = @rom AND eligible)", new { cabinet, rom }))
            return new(false, "This table can't be used for a challenge.");
        var s = await StartAsync(conn, await Competitions.CanonicalGameAsync(conn, rom), req.Hours, userId, name, isManager: false, req.Anyway, now);
        return s switch
        {
            { TooMany: > 0 } => new(false, $"You already have {s.TooMany} challenges running. End one or let it finish first."),
            { OnlyOne: { } only } => new(false, $"Only {only.Where} has {only.Title}, so nobody else can play it. Start anyway?", Ask: true),
            { Result: CreateResult.Created c } => new(true, $"Challenge started: {c.Competition.Title}."),
            { Result: CreateResult.Conflict c } => new(false, $"{c.Existing.Title} already has a competition running."),
            _ => new(false, "This table can't be used for a challenge."),
        };
    }

    public async Task<ChallengeAnswer> EndFromAsync(NpgsqlConnection conn, string cabinet, long id, TimeSpan grace, DateTime now)
    {
        var (member, name) = await MemberAsync(conn, cabinet);
        if (member is not { } userId) return Nobody;
        var ended = await EndAsync(conn, id, userId, isManager: false, grace, now);
        if (ended is ({ } over, true)) await publisher.PostEndedEarlyAsync(over, name); // in Discord, the answer to the command says it
        return ended switch
        {
            null => new(false, "This challenge is not running any more."),
            (_, false) => new(false, "Only the member who started it can end it."),
            var (c, _) => new(true, $"Challenge ended: {c.Title}. Games already finished still count."),
        };
    }
}