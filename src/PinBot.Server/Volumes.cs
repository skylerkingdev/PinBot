using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Contracts;
using PinBot.Server.Discord;

namespace PinBot.Server;

/// <summary>
/// /pinbot volume: a member's level is kept with their other choices (member_pref.volume; -1: off, NULL: never chosen)
/// and goes to their VPins for the score files made from then on. What to set once, on the tables already there, waits
/// in volume_change until the VPin says it has noted it. The VPin does the writing, when it may.
/// </summary>
public static class Volumes
{
    const int Off = -1;

    /// <param name="taken">the highest change this VPin has noted: those are done with here</param>
    public static async Task<VolumeSettings> ForCabinetAsync(NpgsqlConnection conn, string cabinet, long taken, Library.LibraryState library)
    {
        if (taken > 0) await conn.ExecuteAsync("DELETE FROM volume_change WHERE cabinet_id = @cabinet AND id <= @taken", new { cabinet, taken });
        var level = await OwnersLevelAsync(conn, cabinet);
        // an automatic follower who never chose gets the curator's level, for new tables only
        if (level is null && library is { On: true, Curator: { } curator } && library.Followers.GetValueOrDefault(cabinet) == "auto")
            level = await OwnersLevelAsync(conn, curator);
        var changes = await conn.QueryAsync<(long Id, string? Table, int Level)>(
            "SELECT id, table_name, level::int FROM volume_change WHERE cabinet_id = @cabinet ORDER BY id", new { cabinet });
        return new(level is >= 0 ? level : null, changes.Select(c => new VolumeChange(c.Id, c.Table, c.Level)).ToList());
    }

    static Task<int?> OwnersLevelAsync(NpgsqlConnection conn, string cabinet) => conn.QueryFirstOrDefaultAsync<int?>(
        $"SELECT p.volume::int FROM cabinet c JOIN member_pref p ON p.discord_user_id = {Players.OwnerOf("c")} WHERE c.id = @cabinet", new { cabinet });

    static async Task<string[]> MineAsync(NpgsqlConnection conn, string userId) => (await conn.QueryAsync<string>(
        $"SELECT c.id FROM cabinet c WHERE c.revoked_at_utc IS NULL AND {Players.OwnerOf("c")} = @userId", new { userId })).ToArray();

    /// <summary>/pinbot volume level:&lt;0-100 or off&gt; [table:&lt;name&gt;]</summary>
    public static async Task<IResult> CommandAsync(NpgsqlConnection conn, Dictionary<string, JsonNode> args, string userId, CompetitionChanges changes)
    {
        var typed = args["level"]["value"]!.GetValue<string>().Trim().TrimEnd('%').TrimEnd();
        bool off = typed.Equals("off", StringComparison.OrdinalIgnoreCase);
        int level = Off;
        if (!off && !(int.TryParse(typed, NumberStyles.None, CultureInfo.InvariantCulture, out level) && level <= 100))
            return Interactions.Reply("Give a volume from **0** to **100**, or **off**.", ephemeral: true);
        var mine = await MineAsync(conn, userId);
        if (mine.Length == 0) return Interactions.Reply("No VPin is linked to you yet: pair yours with `/pinbot pair` first.", ephemeral: true);
        const string When = "when no table is running, and after a competition the table is in";

        if (args.TryGetValue("table", out var t))
        {
            if (off) return Interactions.Reply("**off** is for all new tables. For one table, give a volume from **0** to **100**.", ephemeral: true);
            // a choice from the list carries at most 100 characters of the name
            var found = (await conn.QueryAsync<(string Cabinet, string Name, bool? Volume)>("""
                SELECT cabinet_id, table_name, volume FROM installation
                WHERE cabinet_id = ANY(@mine) AND lower(left(table_name, 100)) = lower(left(@name, 100))
                """, new { mine, name = t["value"]!.GetValue<string>().Trim() })).ToList();
            if (found.Count == 0) return Interactions.Reply("Pick one of your tables from the list.", ephemeral: true);
            var name = Interactions.Md(found[0].Name);
            var able = found.Where(f => f.Volume == true).ToList();
            if (able.Count == 0)
                return Interactions.Reply($"PinBot can't set the volume of **{name}**: it doesn't know for certain where its ROM keeps it.", ephemeral: true);
            foreach (var (cabinet, table, _) in able)
                await conn.ExecuteAsync("""
                    DELETE FROM volume_change WHERE cabinet_id = @cabinet AND table_name = @table;
                    INSERT INTO volume_change (cabinet_id, table_name, level) VALUES (@cabinet, @table, @level);
                    """, new { cabinet, table, level });
            changes.Notify();
            return Interactions.Reply($"🔊 **{name}** gets volume **{level}** {When}.", ephemeral: true);
        }

        await conn.ExecuteAsync("""
            INSERT INTO member_pref (discord_user_id, volume) VALUES (@userId, @level)
            ON CONFLICT (discord_user_id) DO UPDATE SET volume = EXCLUDED.volume
            """, new { userId, level });
        if (!off)
            await conn.ExecuteAsync("""
                DELETE FROM volume_change WHERE cabinet_id = ANY(@mine);
                INSERT INTO volume_change (cabinet_id, level) SELECT unnest(@mine), @level;
                """, new { mine, level });
        changes.Notify();
        if (off) return Interactions.Reply("🔊 New tables keep their ROM's own volume from now on. The tables you have stay as they are.", ephemeral: true);

        var sb = new StringBuilder($"🔊 Your tables get volume **{level}** {When}. New tables get it too.\n");
        foreach (var (name, known, other, unsaid) in await conn.QueryAsync<(string, int, int, int)>("""
                     SELECT c.name, count(*) FILTER (WHERE i.volume)::int, count(*) FILTER (WHERE NOT i.volume)::int,
                            count(*) FILTER (WHERE i.table_name IS NOT NULL AND i.volume IS NULL)::int
                     FROM cabinet c LEFT JOIN installation i ON i.cabinet_id = c.id WHERE c.id = ANY(@mine) GROUP BY c.id, c.name ORDER BY c.name
                     """, new { mine }))
            sb.AppendLine(unsaid > 0
                ? $"**{Interactions.Md(name)}**: once its PinBot has updated itself."
                : $"**{Interactions.Md(name)}**: {Plural.Of(known, "table")}." +
                  (other == 0 ? "" : $" {other} more {(other == 1 ? "keeps its" : "keep their")} own volume: PinBot doesn't know for certain where the ROM keeps it."));
        return Interactions.Reply(sb.ToString(), ephemeral: true);
    }

    /// <summary>The member's tables whose volume can be set, for the option's search list.</summary>
    public static async Task<JsonArray> ChoicesAsync(NpgsqlConnection conn, string userId, string typed) =>
        new((await conn.QueryAsync<string>("""
                SELECT DISTINCT left(table_name, 100) AS name FROM installation
                WHERE volume AND cabinet_id = ANY(@mine) AND strpos(lower(table_name), lower(@typed)) > 0 ORDER BY name LIMIT 25
                """, new { mine = await MineAsync(conn, userId), typed }))
            .Select(n => (JsonNode)new JsonObject { ["name"] = n, ["value"] = n }).ToArray());
}
