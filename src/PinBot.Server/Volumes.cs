using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Contracts;
using PinBot.Server.Discord;

namespace PinBot.Server;

/// <summary>
/// /pinbot setup (Volume): a member's level is kept with their other choices (member_pref.volume; -1: off, NULL: never chosen)
/// and goes to their VPins for the score files made from then on. What to set once, on the tables already there, waits
/// in volume_change until the VPin says it has noted it. The VPin does the writing, when it may.
/// </summary>
public static class Volumes
{
    const int NoLevel = -1;
    /// <summary>What the Volume page of /pinbot setup sends: its two forms, its button, and the dropdown after a name that fits several tables.</summary>
    public const string AllForm = "setup:volume:all", OneForm = "setup:volume:one", Off = "setup:volume:off", Pick = "setup:volume:pick:";

    /// <summary>The VPin has noted the changes up to this one: they are done with here.</summary>
    public static async Task NotedAsync(Db db, string cabinet, long taken)
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("DELETE FROM volume_change WHERE cabinet_id = @cabinet AND id <= @taken", new { cabinet, taken });
    }

    public static async Task<VolumeSettings> ForCabinetAsync(NpgsqlConnection conn, string cabinet, Library.LibraryState library)
    {
        var level = await OwnersLevelAsync(conn, cabinet);
        // an automatic follower who never chose gets the curator's level, for new tables only
        if (level is null && library is { On: true, Curator: { } curator } && library.Followers.GetValueOrDefault(cabinet) == "auto")
            level = await OwnersLevelAsync(conn, curator);
        var changes = await conn.QueryAsync<(long Id, string? Table, int Level)>(
            "SELECT id, table_name, level::int FROM volume_change WHERE cabinet_id = @cabinet ORDER BY id", new { cabinet });
        return new(level is >= 0 ? level : null, changes.Select(c => new VolumeChange(c.Id, c.Table, c.Level >= 0 ? c.Level : null)).ToList());
    }

    static Task<int?> OwnersLevelAsync(NpgsqlConnection conn, string cabinet) => conn.QueryFirstOrDefaultAsync<int?>(
        $"SELECT p.volume::int FROM cabinet c JOIN member_pref p ON p.discord_user_id = {Players.OwnerOf("c")} WHERE c.id = @cabinet", new { cabinet });

    static async Task<string[]> MineAsync(NpgsqlConnection conn, string userId) => (await conn.QueryAsync<string>(
        $"SELECT c.id FROM cabinet c WHERE c.revoked_at_utc IS NULL AND {Players.OwnerOf("c")} = @userId", new { userId })).ToArray();

    // ---------------- the Volume page of /pinbot setup ----------------

    static Task<int?> LevelAsync(NpgsqlConnection conn, string userId) =>
        conn.QueryFirstOrDefaultAsync<int?>("SELECT volume::int FROM member_pref WHERE discord_user_id = @userId", new { userId });

    /// <summary>The member's level in a word or two, for the first page.</summary>
    public static async Task<string> SummaryAsync(NpgsqlConnection conn, string userId) =>
        await LevelAsync(conn, userId) switch { null => "not set", NoLevel => "each table's own", var level => $"{level}" };

    public static async Task<(string Text, JsonArray? Rows)> ShowAsync(NpgsqlConnection conn, string userId, Library.LibraryState library, string said = "")
    {
        var mine = await MineAsync(conn, userId);
        if (mine.Length == 0) return ("No VPin is linked to you yet: pair yours with `/pinbot setup` first.", null);
        var level = await LevelAsync(conn, userId);
        var text = said != "" ? said : level switch
        {
            NoLevel => "🔊 New tables keep their ROM's own volume.",
            { } l => $"🔊 New tables get volume **{l}**.",
            // as ForCabinetAsync has it
            null when library.On && mine.Any(m => library.Followers.GetValueOrDefault(m) == "auto") => "🔊 You haven't set a volume: new tables get the volume of the library's curator, if they set one.",
            null => "🔊 You haven't set a volume: tables keep their ROM's own.",
        };
        // the last one also cancels what still waits, so it is there whatever the level
        return (text, [SetupCard.Row(SetupCard.Button(1, "All tables…", AllForm), SetupCard.Button(1, "One table…", OneForm), SetupCard.Button(2, "Leave new tables alone", Off))]);
    }

    /// <summary>"All tables…" and "One table…": what to type, in a form (interaction response type 9).</summary>
    public static async Task<IResult> FormAsync(NpgsqlConnection conn, string id, string userId)
    {
        static JsonObject Field(string id, string label, string description, int max, string? value = null)
        {
            var input = new JsonObject { ["type"] = 4, ["custom_id"] = id, ["style"] = 1, ["min_length"] = 1, ["max_length"] = max };
            if (value is not null) input["value"] = value;
            return new() { ["type"] = 18, ["label"] = label, ["description"] = description, ["component"] = input };
        }
        var level = await LevelAsync(conn, userId);
        var fields = new JsonArray();
        if (id == OneForm) fields.Add(Field("table", "Table", "Part of its name is enough", 100));
        fields.Add(Field("level", "Volume", "From 0 to 100", 4, id == AllForm && level is >= 0 ? $"{level}" : null));
        return Interactions.Json(new JsonObject
        {
            ["type"] = 9,
            ["data"] = new JsonObject { ["custom_id"] = id, ["title"] = id == OneForm ? "Volume of one table" : "Volume of all your tables", ["components"] = fields },
        });
    }

    const string When = "when no table is running, and after a competition the table is in";

    static int? Level(string typed) =>
        int.TryParse(typed.Trim().TrimEnd('%').TrimEnd(), NumberStyles.None, CultureInfo.InvariantCulture, out var level) && level <= 100 ? level : null;

    /// <summary>A level for the tables there are and new ones, or "off": new ones keep their ROM's own.</summary>
    public static async Task<(string Text, JsonArray? Rows)> AllAsync(NpgsqlConnection conn, string typed, string userId, Library.LibraryState library, CompetitionChanges changes)
    {
        bool off = typed.Trim().Equals("off", StringComparison.OrdinalIgnoreCase);
        if ((off ? NoLevel : Level(typed)) is not { } level) return await ShowAsync(conn, userId, library, "Give a volume from **0** to **100**.");
        var mine = await MineAsync(conn, userId);
        if (mine.Length == 0) return await ShowAsync(conn, userId, library);
        await conn.ExecuteAsync("""
            INSERT INTO member_pref (discord_user_id, volume) VALUES (@userId, @level)
            ON CONFLICT (discord_user_id) DO UPDATE SET volume = EXCLUDED.volume
            """, new { userId, level });
        // in place of everything that still waits, here and on the VPin; off (-1) only cancels it
        await conn.ExecuteAsync("""
            DELETE FROM volume_change WHERE cabinet_id = ANY(@mine);
            INSERT INTO volume_change (cabinet_id, level) SELECT unnest(@mine), @level;
            """, new { mine, level });
        changes.Notify();
        if (off) return await ShowAsync(conn, userId, library, "🔊 New tables keep their ROM's own volume from now on. The tables you have stay as they are, also those still waiting for a volume.");

        var sb = new StringBuilder($"🔊 Your tables get volume **{level}** {When}. So do new tables, when PinBot prepares them.\n");
        foreach (var (name, known, other, unsaid) in await conn.QueryAsync<(string, int, int, int)>("""
                     SELECT c.name, count(*) FILTER (WHERE i.volume)::int, count(*) FILTER (WHERE NOT i.volume)::int,
                            count(*) FILTER (WHERE i.table_name IS NOT NULL AND i.volume IS NULL)::int
                     FROM cabinet c LEFT JOIN installation i ON i.cabinet_id = c.id WHERE c.id = ANY(@mine) GROUP BY c.id, c.name ORDER BY c.name
                     """, new { mine }))
            sb.AppendLine(unsaid > 0
                ? $"**{Interactions.Md(name)}**: once its PinBot has updated itself."
                : $"**{Interactions.Md(name)}**: {Plural.Of(known, "table")}." +
                  (other == 0 ? "" : $" {other} more {(other == 1 ? "keeps its" : "keep their")} own volume: PinBot doesn't know for certain where the ROM keeps it."));
        return await ShowAsync(conn, userId, library, TableUpdatePublisher.Trim(sb.ToString().TrimEnd(), 2000));
    }

    /// <summary>A level for one table, once. A part of a name that fits several tables is answered with a dropdown of them.</summary>
    public static async Task<(string Text, JsonArray? Rows)> OneAsync(NpgsqlConnection conn, string typedLevel, string typedTable, string userId, Library.LibraryState library, CompetitionChanges changes)
    {
        if (Level(typedLevel) is not { } level) return await ShowAsync(conn, userId, library, "Give a volume from **0** to **100**.");
        var mine = await MineAsync(conn, userId);
        if (mine.Length == 0) return await ShowAsync(conn, userId, library);
        var typed = typedTable.Trim();
        // Discord takes at most 100 characters of a name. Not said yet whether it can be set: that VPin's PinBot decides once it has updated
        var fits = (await conn.QueryAsync<(string Name, bool Able)>("""
            SELECT min(left(table_name, 100)), bool_or(volume IS DISTINCT FROM false) FROM installation
            WHERE cabinet_id = ANY(@mine) AND strpos(lower(left(table_name, 100)), lower(@typed)) > 0 GROUP BY lower(rtrim(left(table_name, 100))) ORDER BY 1
            """, new { mine, typed })).ToList();
        if (fits.Where(f => f.Name.TrimEnd().Equals(typed, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } exact) fits = exact;
        if (fits.Count == 0) return await ShowAsync(conn, userId, library, $"None of your tables has **{Interactions.Md(typed)}** in its name.");
        var able = fits.Where(f => f.Able).ToList();
        const string Cannot = "it doesn't know for certain where the ROM keeps it";
        if (able.Count == 0)
            return await ShowAsync(conn, userId, library, fits.Count == 1 ? $"PinBot can't set the volume of **{Interactions.Md(fits[0].Name)}**: {Cannot}."
                : $"PinBot can't set the volume of any of your {fits.Count} tables with **{Interactions.Md(typed)}** in their name: {Cannot}.");
        // also when only one of them can be set: it may not be the one that was meant
        if (fits.Count > 1)
            return ($"Which table gets volume **{level}**?" +
                    (able.Count > 25 ? $" These are the first 25 of {able.Count}: go back and type more of its name if it isn't here." : "") +
                    (able.Count == fits.Count ? "" : $" {Plural.Of(fits.Count - able.Count, "more table")} with that in the name can't be set: PinBot doesn't know for certain where the ROM keeps its volume."),
                [SetupCard.Select($"{Pick}{level}", "Pick the table", able.Take(25).Select(f => (f.Name, f.Name)))]);

        var found = (await conn.QueryAsync<(string Cabinet, string VPin, string Name, bool? Volume)>("""
            SELECT c.id, c.name, i.table_name, i.volume FROM installation i JOIN cabinet c ON c.id = i.cabinet_id
            WHERE c.id = ANY(@mine) AND i.volume IS DISTINCT FROM false AND lower(rtrim(left(i.table_name, 100))) = lower(rtrim(@name)) ORDER BY c.name
            """, new { mine, name = able[0].Name })).ToList();
        foreach (var (cabinet, _, table, _) in found)
            await conn.ExecuteAsync("""
                DELETE FROM volume_change WHERE cabinet_id = @cabinet AND table_name = @table;
                INSERT INTO volume_change (cabinet_id, table_name, level) VALUES (@cabinet, @table, @level);
                """, new { cabinet, table, level });
        changes.Notify();
        var later = found.Where(f => f.Volume is null).Select(f => $"**{Interactions.Md(f.VPin)}**").Distinct().ToList();
        return await ShowAsync(conn, userId, library, $"🔊 **{Interactions.Md(able[0].Name)}** gets volume **{level}** {When}." +
            (later.Count == 0 ? "" : $" On {string.Join(", ", later)}: once its PinBot has updated itself."));
    }
}
