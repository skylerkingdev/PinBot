using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Contracts;
using PinBot.Server.Discord;

namespace PinBot.Server;

/// <summary>
/// /pinbot setup (Frame): a frame around the score display of dot matrix games, on or off for each VPin of a member. The
/// wish is kept with the VPin (cabinet.frame_*) and goes to it with its competitions; the VPin does it between games
/// and says what became of it with its tables. Who asked gets one direct message then.
/// </summary>
public static class Frames
{
    public const string Prefix = "frame:";
    const int MaxState = 200;

    sealed record VPin(string Id, string Name, bool? FrameOn, string? FrameState);

    static async Task<List<VPin>> MineAsync(NpgsqlConnection conn, string userId) => (await conn.QueryAsync<VPin>($"""
        SELECT c.id, c.name, c.frame_on, c.frame_state FROM cabinet c
        WHERE c.revoked_at_utc IS NULL AND {Players.OwnerOf("c")} = @userId ORDER BY c.name
        """, new { userId })).ToList();

    /// <summary>Each of the member's VPins in a word or two, for the first page of /pinbot setup.</summary>
    public static async Task<List<(string Name, string State)>> SummaryAsync(NpgsqlConnection conn, string userId) => (await MineAsync(conn, userId)).Select(v => (v.Name, v switch
    {
        { FrameOn: null } or { FrameState: "off" } => "off",
        { FrameState: "on" } => "on",
        { FrameState: null } => v.FrameOn == true ? "being turned on" : "being turned off",
        { FrameState: FrameReport.Own } => "has a question for you",
        _ => v.FrameOn == true ? "⚠️ not turned on" : "⚠️ not turned off",
    })).ToList();

    public static async Task<(string Content, JsonArray? Buttons)> ShowAsync(NpgsqlConnection conn, string userId)
    {
        var mine = await MineAsync(conn, userId);
        if (mine.Count == 0) return ("No VPin is linked to you yet: pair yours with `/pinbot setup` first.", null);
        var sb = new StringBuilder("A frame around the score display of games with a dot matrix, in Visual Pinball. Other games look as before.\n");
        var buttons = new List<JsonNode>();
        foreach (var v in mine)
        {
            sb.AppendLine(Line(v));
            if (v is { FrameOn: true, FrameState: FrameReport.Own })
            {
                if (buttons.Count < SetupCard.MaxButtons - 1) buttons.AddRange(Ask(v, mine.Count > 1));
                continue;
            }
            foreach (var on in new[] { true, false })
            {
                // what it already is, or is about to be, needs no button
                bool settled = v.FrameState is null or "on" or "off";
                if (buttons.Count >= SetupCard.MaxButtons || (settled && (v.FrameOn ?? false) == on && (v.FrameState is null || v.FrameState == (on ? "on" : "off")))) continue;
                var label = on ? "On" : "Off";
                buttons.Add(new JsonObject { ["type"] = 2, ["style"] = on ? 1 : 2, ["label"] = TableUpdatePublisher.Trim(mine.Count == 1 ? label : $"{label}: {v.Name}", 80),
                    ["custom_id"] = $"{Prefix}{(on ? "on" : "off")}:{v.Id}" });
            }
        }
        return (TableUpdatePublisher.Trim(sb.ToString().TrimEnd(), 2000), buttons.Count == 0 ? null : SetupCard.Rows(buttons));
    }

    /// <summary>The VPin has a frame of the member's own: PinBot's in its place, or not.</summary>
    static IEnumerable<JsonNode> Ask(VPin v, bool named) => new[] { ("replace", "Use PinBot's frame", 1), ("keep", "Keep mine", 2) }
        .Select(b => (JsonNode)new JsonObject { ["type"] = 2, ["style"] = b.Item3, ["label"] = TableUpdatePublisher.Trim(named ? $"{b.Item2}: {v.Name}" : b.Item2, 80), ["custom_id"] = $"{Prefix}{b.Item1}:{v.Id}" });

    static string Line(VPin v)
    {
        var cab = $"**{Interactions.Md(v.Name)}**";
        return v switch
        {
            { FrameOn: null } => $"{cab}: off.",
            { FrameState: null } => $"⏳ {cab}: turned {(v.FrameOn == true ? "on" : "off")} when no table is running. PinBot DMs you when it is done.",
            { FrameState: "on" } => $"✅ {cab}: on.",
            { FrameState: "off" } => $"{cab}: off.",
            { FrameState: FrameReport.Own } => $"{cab} already has a frame or score display layout of its own. Use PinBot's instead? Yours is kept, and **Off** brings it back.",
            _ => $"⚠️ {cab}: not turned {(v.FrameOn == true ? "on" : "off")}, because {Interactions.Md(v.FrameState)}.",
        };
    }

    /// <summary>A button, for a VPin of the one who pressed it. The answer is how things stand then.</summary>
    public static async Task<(string Content, JsonArray? Buttons)> ButtonAsync(NpgsqlConnection conn, string id, string userId, CompetitionChanges changes)
    {
        // the ids follow the clock (in microseconds), so they are new to the VPin also after this database was put back
        // from a backup. A second press of the same button changes nothing. "Keep mine" is off already, with nothing to tell;
        // it and "Use PinBot's" answer a question, so they count only while it is asked.
        if (id.Split(':') is [_, ("on" or "off" or "replace" or "keep") and var what, var cabinet] && await conn.ExecuteAsync($"""
                UPDATE cabinet c SET frame_on = @on, frame_replace = @replace,
                       frame_state = CASE WHEN @keep THEN 'off' END, frame_tell = CASE WHEN @keep THEN NULL ELSE @userId END,
                       frame_id = greatest(coalesce(c.frame_id, 0) + 1, (extract(epoch FROM clock_timestamp()) * 1000000)::bigint)
                WHERE c.id = @cabinet AND c.revoked_at_utc IS NULL AND {Players.OwnerOf("c")} = @userId
                  AND NOT (c.frame_on IS NOT DISTINCT FROM @on AND c.frame_state IS NULL)
                  AND (NOT (@replace OR @keep) OR (c.frame_on AND c.frame_state = 'own'))
                """, new { on = what is "on" or "replace", replace = what == "replace", keep = what == "keep", userId, cabinet }) > 0)
            changes.Notify(); // wakes the VPin's waiting connection
        return await ShowAsync(conn, userId);
    }

    // ---------------- the VPin's side ----------------

    public static Task<FrameWish?> ForCabinetAsync(NpgsqlConnection conn, string cabinet) => conn.QueryFirstOrDefaultAsync<FrameWish?>(
        "SELECT frame_id AS id, frame_on AS \"on\", frame_replace AS replace FROM cabinet WHERE id = @cabinet AND frame_id IS NOT NULL", new { cabinet });

    /// <summary>What a VPin said became of the wish; an answer to an earlier one is not kept.</summary>
    public static async Task RecordAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string cabinet, FrameReport? frame)
    {
        if (frame is not { State.Length: > 0 }) return;
        await conn.ExecuteAsync("UPDATE cabinet SET frame_state = @state WHERE id = @cabinet AND frame_id = @Id",
            new { cabinet, frame.Id, state = frame.State.Length > MaxState ? frame.State[..MaxState] : frame.State }, tx);
    }

    /// <summary>One DM to the member who asked, once the VPin has answered.</summary>
    public static async Task NotifyAsync(NpgsqlConnection conn, IDiscordApi api, ILogger log, CancellationToken ct)
    {
        foreach (var (id, asked, who, v) in (await conn.QueryAsync<(string Id, long Asked, string Who, string Name, bool On, string State)>("""
            SELECT id, frame_id, frame_tell, name, frame_on, frame_state FROM cabinet
            WHERE frame_tell IS NOT NULL AND frame_state IS NOT NULL AND revoked_at_utc IS NULL ORDER BY id
            """)).Select(r => (r.Id, r.Asked, r.Who, new VPin(r.Id, r.Name, r.On, r.State))).ToList())
        {
            var text = v.FrameState switch
            {
                "on" => $"🖼️ **{Interactions.Md(v.Name)}** now has a frame around the score display of its dot matrix games. Turn it off again with `/pinbot setup`, under **Frame**.",
                "off" => $"**{Interactions.Md(v.Name)}** no longer has the frame around its score display.",
                _ => Line(v),
            };
            var message = new JsonObject { ["allowed_mentions"] = DiscordMessages.NoPings(), ["content"] = text };
            if (v is { FrameOn: true, FrameState: FrameReport.Own }) message["components"] = new JsonArray(new JsonObject { ["type"] = 1, ["components"] = new JsonArray([.. Ask(v, false)]) });
            if ((await api.DmAsync(log, "frame notice", who, message, ct)).Sent is false) return; // next pass
            await conn.ExecuteAsync("UPDATE cabinet SET frame_tell = NULL WHERE id = @id AND frame_id = @asked", new { id, asked });
        }
    }
}
