using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Contracts;
using PinBot.Server.Discord;
using PinBot.Server.Library;

namespace PinBot.Server;

/// <summary>
/// /pinbot vpx: the member's VPX next to the curator's, and a button to update to exactly that one. The server only
/// names the build; the VPin gets it from VPX's own GitHub page, checks it, and installs it when no table is running.
/// The request travels like the other installs a member asks for (<see cref="SetupInstalls"/>), with its DM and Undo.
/// </summary>
public static class VpxUpdates
{
    public const string Kind = "vpx", Prefix = "vpx:";
    /// <summary>In place of a table's name, which these requests don't have.</summary>
    const string Name = "Visual Pinball X";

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
               EXISTS (SELECT 1 FROM setup_install w WHERE w.cabinet_id = c.id AND w.kind = 'vpx' AND w.state = 'pending' AND w.requested_at_utc >= @since) AS waiting,
               CASE WHEN last.action = 'install' AND last.content = c.vpx_build AND last.requested_by = @userId THEN last.id END AS undo, last.previous AS undo_to
        FROM cabinet c LEFT JOIN LATERAL (
            SELECT i.id, i.action, i.content, i.previous, i.requested_by FROM setup_install i
            WHERE i.cabinet_id = c.id AND i.kind = 'vpx' AND i.state = 'installed' ORDER BY i.id DESC LIMIT 1) last ON true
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
                buttons.Add(Button(2, mine.Count == 1 ? $"Undo: back to {old.Text}" : $"Undo on {v.Name}", $"{SetupInstalls.Undo}:{undo}"));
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

    /// <summary>"Update": checked again for the one who pressed it, then queued for that VPin. The answer is shown again as it is now.</summary>
    public static async Task<IResult> ButtonAsync(NpgsqlConnection conn, string id, string userId, LibraryService library, CompetitionChanges changes, DateTime now)
    {
        var said = "Nothing was started: this is how it stands now.\n";
        var (wanted, _) = await CuratorsAsync(conn, library.Current);
        // exactly the version the button named: the curator's may have changed since
        if (id.Split(':') is [_, "go", var cabinet, var build] && wanted is not null && wanted.ToString() == build
            && (await MineAsync(conn, userId, now)).FirstOrDefault(v => v.Id == cabinet) is { } v && Offer(v, wanted, library.Current))
        {
            // two presses at once: the second one finds the first one's row
            var queued = await conn.ExecuteAsync("""
                INSERT INTO setup_install (kind, action, cabinet_id, table_name, content, requested_by, requested_at_utc)
                SELECT 'vpx', 'install', c.id, @Name, @build, @userId, @now FROM (SELECT id FROM cabinet WHERE id = @cabinet FOR UPDATE) c
                WHERE NOT EXISTS (SELECT 1 FROM setup_install WHERE cabinet_id = @cabinet AND kind = 'vpx' AND state = 'pending' AND requested_at_utc >= @since)
                """, new { Name, build, userId, now, cabinet, since = now - SetupInstalls.Within });
            if (queued > 0) { changes.Notify(); said = ""; }
        }
        var (content, buttons) = await ShowAsync(conn, userId, library.Current, now, said);
        return Interactions.Update(content, buttons);
    }

    /// <summary>What the DM says once the VPin is done.</summary>
    internal static string Notice(string cabinet, bool undo, string state, string? detail, string? content, string? previous) => (undo, state) switch
    {
        (false, "installed") => $"✅ **{cabinet}** now has VPX **{VpxBuild.Parse(content)?.Text}**. Undo puts {VpxBuild.Parse(previous)?.Text ?? "the old version"} back.",
        (true, "installed") => $"↩️ **{cabinet}** has VPX **{VpxBuild.Parse(content)?.Text}** again.",
        (_, "expired") => $"⚠️ VPX was not changed: **{cabinet}** didn't pick it up within 7 days (PinBot must be running on it).",
        _ => $"⚠️ VPX was not changed on **{cabinet}**: {Interactions.Md(detail ?? "the VPin refused it")}.",
    };
}