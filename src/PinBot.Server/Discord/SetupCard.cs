using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Server.Library;

namespace PinBot.Server.Discord;

/// <summary>
/// /pinbot setup: one private card for everything about a member's own VPins. It says how things stand and has a button
/// for each part, which turns the card into that part's page, with Back. Discord lists every command and subcommand on a
/// line of its own, so a new part is a button here and not another command.
/// </summary>
public static class SetupCard
{
    public const string Prefix = "setup:", Help = "setup:help", Pair = "setup:pair", Sharing = "setup:sharing";

    /// <summary>The most buttons a page may have: five rows of five, less the row of Back.</summary>
    internal const int MaxButtons = 20;

    internal static JsonObject Button(int style, string label, string id) =>
        new() { ["type"] = 2, ["style"] = style, ["label"] = TableUpdatePublisher.Trim(label, 80), ["custom_id"] = id };

    internal static JsonObject Row(params JsonNode[] components) => new() { ["type"] = 1, ["components"] = new JsonArray(components) };

    internal static JsonArray Rows(List<JsonNode> buttons) => new(buttons.Chunk(5).Select(five => (JsonNode)Row(five)).ToArray());

    /// <summary>A dropdown in a row of its own; the picked entry is what holds now.</summary>
    internal static JsonObject Select(string id, string placeholder, IEnumerable<(string Value, string Label)> options, string? picked = null) => Row(new JsonObject
    {
        ["type"] = 3, ["custom_id"] = id, ["placeholder"] = placeholder,
        ["options"] = new JsonArray(options.Select(o =>
        {
            var option = new JsonObject { ["label"] = TableUpdatePublisher.Trim(o.Label, 100), ["value"] = o.Value };
            if (o.Value == picked) option["default"] = true;
            return (JsonNode)option;
        }).ToArray()),
    });

    /// <summary>Whether a button was on a private answer (the card). On a direct message there is no card to go back to.</summary>
    internal static bool OnCard(JsonNode interaction) => ((interaction["message"]?["flags"]?.GetValue<int>() ?? 0) & Interactions.Ephemeral) != 0;

    /// <summary>The rows of a page, with Back under them when it is on the card.</summary>
    internal static JsonArray WithBack(JsonArray? rows, bool onCard, string to = Prefix + "home")
    {
        rows ??= [];
        if (onCard) rows.Add(Row(Button(2, "◀ Back", to)));
        return rows;
    }

    public static async Task<IResult> CommandAsync(NpgsqlConnection conn, string userId, LibraryService library, DateTime now)
    {
        var (text, rows) = await HomeAsync(conn, userId, library, now);
        return Interactions.Reply(text, ephemeral: true, components: rows);
    }

    /// <summary>A button, dropdown or form of the card. The answer is the page as it stands then.</summary>
    public static async Task<IResult> PressAsync(NpgsqlConnection conn, JsonNode interaction, string userId, LibraryService library, CompetitionChanges changes, DateTime now)
    {
        var data = interaction["data"]!;
        var id = data["custom_id"]!.GetValue<string>();
        var picked = data["values"]?[0]?.GetValue<string>();
        // a form (type 5): what was typed in each of its fields
        var typed = (data["components"] as JsonArray ?? []).Select(c => c?["component"]).OfType<JsonNode>()
            .ToDictionary(c => c["custom_id"]!.GetValue<string>(), c => c["value"]?.GetValue<string>() ?? "");
        if (id is Volumes.AllForm or Volumes.OneForm && typed.Count == 0) return await Volumes.FormAsync(conn, id, userId);

        var (text, rows) = id switch
        {
            Prefix + "home" => await HomeAsync(conn, userId, library, now),
            Prefix + "library" => await LibraryCommands.MemberAsync(conn, null, userId, library, now),
            Prefix + "follow" => await LibraryCommands.MemberAsync(conn, picked, userId, library, now),
            Prefix + "volume" => await Volumes.ShowAsync(conn, userId, library.Current),
            Volumes.Off => await Volumes.AllAsync(conn, "off", userId, library.Current, changes),
            Volumes.AllForm => await Volumes.AllAsync(conn, typed.GetValueOrDefault("level", ""), userId, library.Current, changes),
            Volumes.OneForm => await Volumes.OneAsync(conn, typed.GetValueOrDefault("level", ""), typed.GetValueOrDefault("table", ""), userId, library.Current, changes),
            _ when id.StartsWith(Volumes.Pick, StringComparison.Ordinal) => await Volumes.OneAsync(conn, id[Volumes.Pick.Length..], picked ?? "", userId, library.Current, changes),
            Prefix + "frame" => await Frames.ShowAsync(conn, userId),
            Prefix + "vpx" => await VpxUpdates.ShowAsync(conn, userId, library.Current, now),
            Sharing => await SharingAsync(conn, userId, null, null),
            Prefix + "share:table" or Prefix + "share:pov" or Prefix + "share:fix" => await SharingAsync(conn, userId, id[(Prefix.Length + 6)..], picked),
            _ => ("This can't be answered any more. Run `/pinbot setup` again.", null),
        };
        return Interactions.Update(text, id == Prefix + "home" ? rows : WithBack(rows, onCard: true));
    }

    static async Task<(string Text, JsonArray? Rows)> HomeAsync(NpgsqlConnection conn, string userId, LibraryService library, DateTime now)
    {
        var mine = await LibraryCommands.MineAsync(conn, userId);
        if (mine.Count == 0) // what they shared from a VPin they no longer have can still be corrected
            return ("No VPin is linked to you yet. **Pair your VPin** gives you pinbot.exe and a line to paste into it.",
                [Row(Button(1, "Pair your VPin", Pair), Button(2, "Sharing", Sharing), Button(2, "Help", Help))]);
        var state = library.Current;
        var sb = new StringBuilder($"**Your {(mine.Count == 1 ? $"VPin, {Interactions.Md(mine[0].Name)}" : "VPins")}**\n");
        sb.AppendLine($"📚 Library: {(state.On ? Each(mine.Select(m => (m.Name, m.Id == state.Curator ? "the curator's VPin"
            : state.Followers.GetValueOrDefault(m.Id) switch { null => "not following", "manual" => "following, asks you first", _ => "following, automatic" }))) : "off on this server")}");
        sb.AppendLine($"🔊 Volume: {await Volumes.SummaryAsync(conn, userId)}");
        sb.AppendLine($"🖼️ Score display frame: {Each(await Frames.SummaryAsync(conn, userId))}");
        sb.AppendLine($"🎱 Visual Pinball: {Each(await VpxUpdates.SummaryAsync(conn, userId, state, now))}");
        var (tables, povs, fixes) = await PrefsAsync(conn, userId);
        sb.AppendLine($"📤 Sharing: tables {Short(tables)}, POVs {Short(povs)}, fixes {Short(fixes)}");
        var buttons = new List<JsonNode>();
        if (state.On) buttons.Add(Button(1, "Library", Prefix + "library"));
        buttons.AddRange([Button(1, "Volume", Prefix + "volume"), Button(1, "Frame", Prefix + "frame"),
            Button(1, "Visual Pinball", Prefix + "vpx"), Button(1, "Sharing", Sharing), Button(2, "Pair another VPin", Pair), Button(2, "Help", Help)]);
        return (TableUpdatePublisher.Trim(sb.ToString().TrimEnd(), 2000), Rows(buttons));

        static string Short(string pref) => pref == "ask" ? "ask first" : pref;
    }

    /// <summary>"on" when it is the same everywhere; otherwise each VPin with its own: "Den: on · Garage: off".</summary>
    static string Each(IEnumerable<(string Name, string State)> all)
    {
        var list = all.ToList();
        return list.Select(v => v.State).Distinct().Count() == 1 ? list[0].State
            : string.Join(" · ", list.Select(v => $"{Interactions.Md(v.Name)}: {v.State}"));
    }

    static async Task<(string Tables, string Povs, string Fixes)> PrefsAsync(NpgsqlConnection conn, string userId)
    {
        var row = await conn.QueryFirstOrDefaultAsync<(string? Tables, string? Povs, string? Fixes)>(
            "SELECT share_updates, share_povs, share_fixes FROM member_pref WHERE discord_user_id = @userId", new { userId });
        return (row.Tables ?? "ask", row.Povs ?? "ask", row.Fixes ?? "ask");
    }

    /// <summary>
    /// Whether the tables, POVs and script fixes a member changes are shared. Ask (the default) sends a DM with each
    /// change; always shares without asking; never neither asks nor shares. Below that, what became of recent changes.
    /// </summary>
    static async Task<(string Text, JsonArray? Rows)> SharingAsync(NpgsqlConnection conn, string userId, string? cls, string? pref)
    {
        if (cls is not null && pref is "ask" or "always" or "never") await TableUpdatePublisher.SetPrefAsync(conn, userId, pref!, cls!);
        var (tables, povs, fixes) = await PrefsAsync(conn, userId);
        var channel = await Settings.GetAsync(conn, Settings.UpdatesChannel);
        var setups = await Settings.GetAsync(conn, Settings.SetupsChannel) ?? channel;
        var where = channel is null ? "Table updates are off on this server until a manager picks a channel with `/pinbot-admin channels updates:`."
            : $"Tables go to <#{channel}>.";
        if (setups is not null) where += $" POVs, table settings and script fixes go to <#{setups}>.";
        var text = "📤 **Sharing** what you change on your VPin: the tables you install or update, their views (POVs), options and volume, and their scripts. " +
                   $"With **ask**, PinBot sends you a DM first.\n{where}\n" + await TableUpdatePublisher.RecentAsync(conn, userId);
        var rows = new JsonArray(Choice("table", "Tables", tables), Choice("pov", "POVs and table settings", povs), Choice("fix", "Script fixes", fixes));
        if (await TableUpdatePublisher.FixMenuAsync(conn, userId) is { } fix) rows.Add(fix);
        return (TableUpdatePublisher.Trim(text, 2000), rows);

        static JsonNode Choice(string cls, string what, string now) => Select($"{Prefix}share:{cls}", what,
            [("ask", $"{what}: ask me each time"), ("always", $"{what}: always share"), ("never", $"{what}: never share, don't ask")], now);
    }
}
