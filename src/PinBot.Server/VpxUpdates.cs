using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Contracts;
using PinBot.Server.Discord;
using PinBot.Server.Library;

namespace PinBot.Server;

/// <summary>
/// /pinbot utils vpx: the member's VPX next to the curator's, and a button to update to exactly that one. The server only
/// names the build; the VPin gets it from VPX's own GitHub page, checks it, and installs it when no table is running.
/// The request travels to the VPin like the other installs a member asks for (<see cref="SetupInstalls"/>).
/// </summary>
public static class VpxUpdates
{
    public const string Prefix = "vpx:";

    /// <summary>What a VPin said about its VPX, kept with it. A build that isn't one is not kept.</summary>
    public static Task RecordAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string cabinet, VpxReport? vpx) => conn.ExecuteAsync(
        "UPDATE cabinet SET vpx_build = @build, vpx_problem = @problem WHERE id = @cabinet",
        new { cabinet, build = VpxBuild.Parse(vpx?.Build)?.ToString(), problem = vpx?.Problem is { Length: > 200 } p ? p[..200] : vpx?.Problem }, tx);

    sealed record VPin(string Id, string Name, string? VpxBuild, string? VpxProblem, bool Waiting, long? Undo, string? UndoTo)
    {
        public VpxBuild? Build => Contracts.VpxBuild.Parse(VpxBuild);
    }

    static async Task<List<VPin>> MineAsync(NpgsqlConnection conn, string userId, DateTime now) => (await conn.QueryAsync<VPin>($"""
        SELECT c.id, c.name, c.vpx_build, c.vpx_problem,
               EXISTS (SELECT 1 FROM vpx_update w WHERE w.cabinet_id = c.id AND w.state = 'pending' AND w.requested_at_utc >= @since) AS waiting,
               CASE WHEN last.undo_of IS NULL AND last.content = c.vpx_build THEN last.id END AS undo, last.previous AS undo_to
        FROM cabinet c LEFT JOIN LATERAL (
            SELECT i.id, i.undo_of, i.content, i.previous FROM vpx_update i
            WHERE i.cabinet_id = c.id AND i.state = 'installed' ORDER BY i.id DESC LIMIT 1) last ON true
        WHERE c.revoked_at_utc IS NULL AND {Players.OwnerOf("c")} = @userId ORDER BY c.name
        """, new { userId, since = now - SetupInstalls.Within })).ToList();

    public static async Task<IResult> CommandAsync(NpgsqlConnection conn, string userId, LibraryService library, DateTime now)
    {
        var (content, buttons) = await ShowAsync(conn, userId, library.Current, now, "");
        return Interactions.Reply(content, ephemeral: true, components: buttons);
    }

    /// <summary>The curator's VPX, or why it can't be the one to update to.</summary>
    static async Task<(VpxBuild? Build, string Text)> CuratorsAsync(NpgsqlConnection conn, LibraryState library)
    {
        if (library is not { On: true, Curator: { } curator })
            return (null, "There is no version to update to: that is the VPX of the library's curator, and the library is off on this server.");
        var (name, build, problem) = await conn.QueryFirstOrDefaultAsync<(string?, string?, string?)>("SELECT name, vpx_build, vpx_problem FROM cabinet WHERE id = @curator", new { curator });
        if (problem is null && VpxBuild.Parse(build) is { } b) return (b, $"The curator's VPin (**{Interactions.Md(name ?? "?")}**) runs VPX **{b.Text}**.");
        return (null, "There is no version to update to: the curator's VPin " + (problem is null ? "has not said which VPX it runs yet." : $"can't be the example: {Interactions.Md(problem)}."));
    }

    static async Task<(string Content, JsonArray? Buttons)> ShowAsync(NpgsqlConnection conn, string userId, LibraryState library, DateTime now, string said)
    {
        var mine = await MineAsync(conn, userId, now);
        if (mine.Count == 0) return ("No VPin is linked to you yet: pair yours with `/pinbot pair` first.", null);
        var (wanted, curators) = await CuratorsAsync(conn, library);
        var sb = new StringBuilder(said).AppendLine(curators);
        var buttons = new List<JsonNode>();
        bool any = false;
        foreach (var v in mine)
        {
            var cab = $"**{Interactions.Md(v.Name)}**";
            sb.AppendLine(
                v.Waiting ? $"⏳ {cab}: a change of VPX is on its way. It is made when no table is running, and PinBot DMs you when it is done."
                : v.VpxProblem is { } problem ? $"{cab}: PinBot doesn't update it, because {Interactions.Md(problem)}."
                : v.Build is not { } build ? $"{cab}: its PinBot hasn't said which VPX it has. It does once it has updated itself and found VPX."
                : library.On && v.Id == library.Curator ? $"{cab} is the curator's VPin."
                : wanted is null ? $"{cab} has VPX **{build.Text}**."
                : wanted.NewerThan(build) ? $"{cab} has VPX **{build.Text}**: it can be updated."
                : build.NewerThan(wanted) ? $"{cab} has VPX **{build.Text}**, newer than the curator's: nothing to do."
                : $"✅ {cab} has the same VPX.");
            if (v.Waiting || buttons.Count > 20) continue;
            if (Offer(v, wanted, library))
            {
                any = true;
                buttons.Add(Button(1, mine.Count == 1 ? $"Update to {wanted!.Text}" : $"Update {v.Name}", $"{Prefix}go:{v.Id}:{wanted}"));
            }
            if (v.Undo is { } undo && VpxBuild.Parse(v.UndoTo) is { } old)
                buttons.Add(Button(2, mine.Count == 1 ? $"Undo: back to {old.Text}" : $"Undo on {v.Name}", $"{Prefix}undo:{v.Id}:{undo}"));
        }
        if (any)
            sb.AppendLine("**Update** gets that version from VPX's own GitHub page (about 125 MB) and installs it when no table is running. " +
                          "Your tables, settings and scores are not touched, and Undo puts your old version back.");
        return (TableUpdatePublisher.Trim(sb.ToString().TrimEnd(), 2000), buttons.Count == 0 ? null
            : new JsonArray(buttons.Chunk(5).Select(five => (JsonNode)new JsonObject { ["type"] = 1, ["components"] = new JsonArray(five) }).ToArray()));
    }

    static bool Offer(VPin v, VpxBuild? wanted, LibraryState library) =>
        wanted is not null && !v.Waiting && v.VpxProblem is null && v.Id != library.Curator && v.Build is { } build && wanted.NewerThan(build);

    static JsonObject Button(int style, string label, string id) =>
        new() { ["type"] = 2, ["style"] = style, ["label"] = TableUpdatePublisher.Trim(label, 80), ["custom_id"] = id };

    /// <summary>
    /// "Update" or "Undo": checked again for the one who pressed it (whose VPin it is now), then queued for that VPin.
    /// The answer is how things stand then.
    /// </summary>
    public static async Task<IResult> ButtonAsync(NpgsqlConnection conn, string id, string userId, LibraryService library, CompetitionChanges changes, DateTime now)
    {
        var said = "Nothing was started: this is how it stands now.\n";
        await using (var tx = await conn.BeginTransactionAsync())
        {
            // one after the other: a second press sees what the first one queued
            if (id.Split(':') is [_, var what, var cabinet, var arg]
                && await conn.ExecuteScalarAsync<string?>("SELECT id FROM cabinet WHERE id = @cabinet FOR UPDATE", new { cabinet }, tx) is not null
                && (await MineAsync(conn, userId, now)).FirstOrDefault(v => v.Id == cabinet) is { Waiting: false } v)
            {
                var (wanted, _) = await CuratorsAsync(conn, library.Current);
                // exactly the version the button named: the curator's may have changed since
                (string? Content, long? UndoOf) ask = what switch
                {
                    "go" when wanted?.ToString() == arg && Offer(v, wanted, library.Current) => (arg, null),
                    "undo" when v.Undo is { } undo && undo.ToString(CultureInfo.InvariantCulture) == arg => (v.UndoTo, undo),
                    _ => default,
                };
                if (ask.Content is { } content)
                {
                    await conn.ExecuteAsync("INSERT INTO vpx_update (undo_of, cabinet_id, content, requested_by, requested_at_utc) VALUES (@UndoOf, @cabinet, @content, @userId, @now)",
                        new { ask.UndoOf, cabinet, content, userId, now }, tx);
                    said = "";
                }
            }
            await tx.CommitAsync();
        }
        if (said == "") changes.Notify(); // wakes the VPin's waiting connection
        var (text, buttons) = await ShowAsync(conn, userId, library.Current, now, said);
        return Interactions.Update(text, buttons);
    }

    // ---------------- the VPin's side ----------------

    /// <summary>They go to the VPin with the shared setups it is to install, as a kind of their own.</summary>
    public static Task<IEnumerable<SetupInstall>> PendingAsync(NpgsqlConnection conn, string cabinet, DateTime now) => conn.QueryAsync<SetupInstall>("""
        SELECT id, 'vpx' AS kind, 'Visual Pinball X' AS "table", NULL::text AS mode, content, NULL::text AS base, NULL::text AS target, undo_of FROM vpx_update
        WHERE cabinet_id = @cabinet AND state = 'pending' AND requested_at_utc >= @since ORDER BY id
        """, new { cabinet, since = now - SetupInstalls.Within });

    public static async Task<bool> ReportAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string cabinet, long id, SetupInstallResult result, DateTime now)
    {
        var detail = result.Detail is { Length: > SetupInstalls.MaxDetail } d ? d[..SetupInstalls.MaxDetail] : result.Detail;
        if (await conn.ExecuteAsync("""
            UPDATE vpx_update SET state = @State, detail = @detail, previous = @previous, done_at_utc = @now
            WHERE id = @id AND cabinet_id = @cabinet AND state = 'pending'
            """, new { result.State, detail, previous = VpxBuild.Parse(result.Previous)?.ToString(), now, id, cabinet }, tx) == 0) return false;
        if (result.State == "installed") await RecordAsync(conn, tx, cabinet, new(result.Now, null));
        await tx.CommitAsync();
        return true;
    }

    // ---------------- telling the member ----------------

    sealed record Done(long Id, string CabinetId, long? UndoOf, string State, string? Detail, string RequestedBy, string CabinetName, string Content, string? Previous);

    /// <summary>One DM to the member who asked, once it is done, refused or expired; with Undo after an update.</summary>
    public static async Task NotifyAsync(NpgsqlConnection conn, IDiscordApi api, ILogger log, DateTime now, CancellationToken ct)
    {
        await conn.ExecuteAsync("UPDATE vpx_update SET state = 'expired', done_at_utc = @now WHERE state = 'pending' AND requested_at_utc < @since",
            new { now, since = now - SetupInstalls.Within });
        foreach (var d in (await conn.QueryAsync<Done>("""
            SELECT i.id, i.cabinet_id, i.undo_of, i.state, i.detail, i.requested_by, c.name AS cabinet_name, i.content, i.previous
            FROM vpx_update i JOIN cabinet c ON c.id = i.cabinet_id WHERE i.state <> 'pending' AND i.notified_at_utc IS NULL ORDER BY i.id
            """)).ToList())
        {
            var cab = $"**{Interactions.Md(d.CabinetName)}**";
            var not = d.UndoOf is null ? "VPX was not updated" : "The old VPX was not put back";
            string? Text(string? build) => VpxBuild.Parse(build)?.Text;
            var message = new JsonObject
            {
                ["allowed_mentions"] = DiscordMessages.NoPings(),
                ["content"] = d.State switch
                {
                    "installed" when d.UndoOf is null => $"✅ {cab} now has VPX **{Text(d.Content)}**. Undo puts {Text(d.Previous) ?? "the old version"} back.",
                    "installed" => $"↩️ {cab} has VPX **{Text(d.Content)}** again.",
                    "expired" => $"⚠️ {not}: {cab} didn't pick it up within 7 days (PinBot must be running on it).",
                    _ => $"⚠️ {not} on {cab}: {Interactions.Md(d.Detail ?? "the VPin refused it")}.",
                },
            };
            if (d is { UndoOf: null, State: "installed" })
                message["components"] = new JsonArray(new JsonObject { ["type"] = 1, ["components"] = new JsonArray(Button(2, "Undo", $"{Prefix}undo:{d.CabinetId}:{d.Id}")) });
            if ((await api.DmAsync(log, "VPX update notice", d.RequestedBy, message, ct)).Sent is false) return; // next pass
            await conn.ExecuteAsync("UPDATE vpx_update SET notified_at_utc = @now WHERE id = @Id", new { now, d.Id });
        }
    }
}