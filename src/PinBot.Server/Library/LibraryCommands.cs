using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Contracts;
using PinBot.Server.Discord;

namespace PinBot.Server.Library;

/// <summary>
/// The library's Discord commands (docs/LIBRARY.md): <c>/pinbot-admin library</c> for managers and
/// <c>/pinbot library</c> for members. Every answer is private, and nothing is ever posted in a channel.
/// </summary>
public static class LibraryCommands
{
    /// <summary>/pinbot-admin library [curator:&lt;VPin&gt;] [off:True]: turns Library on with that VPin as the curator's, or off.</summary>
    public static async Task<IResult> AdminAsync(NpgsqlConnection conn, Dictionary<string, JsonNode> args, bool isManager, LibraryService library)
    {
        if (!isManager) return Interactions.Reply("Only server managers can change the library.", ephemeral: true);
        var off = args.TryGetValue("off", out var o) && o["value"]!.GetValue<bool>();
        var picked = args.TryGetValue("curator", out var c) ? c["value"]!.GetValue<string>().Trim() : null;
        if (off && picked is not null) return Interactions.Reply("Pick a **curator** or **off**, not both.", ephemeral: true);
        if (off)
        {
            await library.SetCuratorAsync(conn, null);
            return Interactions.Reply("📚 The library is **off**. No VPin compares or copies anything; tables already there stay where they are.", ephemeral: true);
        }
        if (picked is not null)
        {
            var name = await conn.ExecuteScalarAsync<string?>("SELECT name FROM cabinet WHERE id = @picked AND revoked_at_utc IS NULL", new { picked });
            if (name is null) return Interactions.Reply("Pick the curator's VPin from the list as you type.", ephemeral: true);
            if (library.Current.Curator != picked) await library.SetCuratorAsync(conn, picked);
            return Interactions.Reply(
                $"📚 The library is **on**. The curator's VPin is **{Interactions.Md(name)}**: it lists its tables by itself when no table is running.\n" +
                "Members follow with `/pinbot library follow:`. For now their VPins only compare their tables with the list; nothing is copied yet.",
                ephemeral: true);
        }
        return Interactions.Reply(await StatusAsync(conn, library.Current), ephemeral: true);
    }

    /// <summary>The cabinets a manager can pick as the curator's, for the option's search list.</summary>
    public static async Task<JsonArray> CuratorChoicesAsync(NpgsqlConnection conn, string typed)
    {
        var labels = await Players.CabinetLabelsAsync(conn);
        var choices = new JsonArray();
        foreach (var (id, name) in await conn.QueryAsync<(string, string)>("SELECT id, name FROM cabinet WHERE revoked_at_utc IS NULL ORDER BY name"))
        {
            var label = labels.GetValueOrDefault(id, name);
            var shown = label.Contains(name) ? label : $"{label} {name}";
            if (typed.Length > 0 && !shown.Contains(typed, StringComparison.OrdinalIgnoreCase)) continue;
            if (choices.Count == 25) break; // Discord's limit
            choices.Add(new JsonObject { ["name"] = shown.Length <= 100 ? shown : shown[..100], ["value"] = id });
        }
        return choices;
    }

    /// <summary>The library as a whole: on or off, the curator's VPin, the current list and its key, and anything held back.</summary>
    static async Task<string> StatusAsync(NpgsqlConnection conn, LibraryState state)
    {
        if (!state.On) return "📚 The library is **off**. A server manager turns it on with `/pinbot-admin library curator:`.";
        var name = await conn.ExecuteScalarAsync<string?>("SELECT name FROM cabinet WHERE id = @id", new { id = state.Curator }) ?? "?";
        var list = await conn.QueryFirstOrDefaultAsync<(int Tables, DateTime Published)?>(
            "SELECT tables, published_at_utc FROM library_list WHERE id = 1 AND cabinet_id = @id", new { id = state.Curator });
        var sb = new StringBuilder($"📚 The library is **on**. Curator's VPin: **{Interactions.Md(name)}**.\n");
        sb.AppendLine(list is { } l && state.PublicKey is { } key
            ? $"List {state.Number}: {Count(l.Tables, "table")}, published {Interactions.Ts(DateTime.SpecifyKind(l.Published, DateTimeKind.Utc), "R")}. Curator key `{UpdateSigning.ShortKey(key)}`."
            : "No list yet: the curator's VPin publishes one when no table is running.");
        if (await Settings.GetAsync(conn, Settings.LibraryHold) is { Length: > 0 } hold)
            sb.AppendLine($"⚠️ Held back on the curator's VPin: {Interactions.Md(hold)}");
        sb.Append($"{Count(state.Followers.Count, "VPin")} follow{(state.Followers.Count == 1 ? "s" : "")} it.");
        return sb.ToString();
    }

    /// <summary>
    /// /pinbot library [follow:auto|manual|stop]: the member's VPins follow the library or stop, then how each compares
    /// with it ("3 tables to get, 2 differ from the library").
    /// </summary>
    public static async Task<IResult> MemberAsync(NpgsqlConnection conn, Dictionary<string, JsonNode> args, string userId, LibraryService library, DateTime now)
    {
        var state = library.Current;
        if (!state.On) return Interactions.Reply("📚 The library is off on this server. A server manager turns it on with `/pinbot-admin library curator:`.", ephemeral: true);
        var mine = (await conn.QueryAsync<(string Id, string Name)>(
            $"SELECT c.id, c.name FROM cabinet c WHERE c.revoked_at_utc IS NULL AND {Players.OwnerOf("c")} = @userId ORDER BY c.name", new { userId })).ToList();
        if (mine.Count == 0) return Interactions.Reply("No VPin is linked to you yet: pair yours with `/pinbot pair` first.", ephemeral: true);

        var saved = "";
        if (args.TryGetValue("follow", out var f))
        {
            var choice = f["value"]!.GetValue<string>();
            if (choice is "auto" or "manual")
            {
                var n = await library.FollowAsync(conn, userId, choice, now);
                saved = n == 0 ? "Your VPin is the curator's: it is the library, so it has nothing to follow.\n"
                    : "✅ Following. For now your VPin only compares its tables with the library; nothing is copied yet.\n";
            }
            else if (choice == "stop")
            {
                await library.UnfollowAsync(conn, userId);
                saved = "✅ No longer following. Your tables stay as they are.\n";
            }
            state = library.Current;
        }

        var follows = (await conn.QueryAsync<(string Cabinet, string Mode, long? Number, int? ToGet, int? Differ, int? Same, string? Problem)>(
                "SELECT cabinet_id, mode, reported_number, to_get, differ, same, problem FROM library_follow WHERE cabinet_id = ANY(@ids)",
                new { ids = mine.Select(m => m.Id).ToArray() })).ToDictionary(r => r.Cabinet);
        var sb = new StringBuilder(saved);
        foreach (var (id, name) in mine)
        {
            var cab = $"**{Interactions.Md(name)}**";
            if (id == state.Curator) sb.AppendLine($"{cab} is the curator's VPin: its tables are the library.");
            else if (!follows.TryGetValue(id, out var row)) sb.AppendLine($"{cab} doesn't follow the library. Follow with `/pinbot library follow:`.");
            else
            {
                var mode = row.Mode == "manual" ? "manual" : "automatic";
                var found = row.Problem is { Length: > 0 } problem ? $"⚠️ {Interactions.Md(problem)}"
                    : state.Number == 0 ? "the curator's VPin has not published a list yet"
                    : row.Number != state.Number ? "not compared with the newest list yet (it does that when no table is running)"
                    : Comparison(row.ToGet ?? 0, row.Differ ?? 0, row.Same ?? 0);
                sb.AppendLine($"{cab} follows the library ({mode}): {found}.");
            }
        }
        sb.Append(await StatusAsync(conn, state));
        return Interactions.Reply(sb.ToString(), ephemeral: true);
    }

    /// <summary>"3 tables to get, 2 differ from the library", or that everything is the same.</summary>
    internal static string Comparison(int toGet, int differ, int same)
    {
        if (toGet == 0 && differ == 0) return same == 0 ? "the library is empty" : $"up to date, all {Count(same, "table")} the same";
        var parts = new List<string>();
        if (toGet > 0) parts.Add($"{Count(toGet, "table")} to get");
        if (differ > 0) parts.Add(toGet > 0 ? $"{differ} differ from the library" : $"{Count(differ, "table")} differ{(differ == 1 ? "s" : "")} from the library");
        if (same > 0) parts.Add($"{same} already the same");
        return string.Join(", ", parts);
    }

    static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";
}
