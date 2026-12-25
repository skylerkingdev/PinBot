using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Contracts;
using PinBot.Server.Discord;

namespace PinBot.Server.Library;

/// <summary>
/// The library's Discord commands (docs/LIBRARY.md): <c>/pinbot-admin library</c> for managers and
/// Library on <c>/pinbot setup</c> for members. Every answer is private, and nothing is ever posted in a channel.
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
            // the library's files need a folder of their own on the server: without it Library stays off
            if (library.Storage.Problem() is { } problem) return Interactions.Reply(NoFolder(problem), ephemeral: true);
            if (library.Current.Curator != picked) await library.SetCuratorAsync(conn, picked);
            return Interactions.Reply(
                $"📚 The library is **on**. The curator's VPin is **{Interactions.Md(name)}**: when no table is running it lists its tables and sends them to this server.\n" +
                "Members follow with `/pinbot setup`, under **Library**. Their VPins then get the same tables and keep them up to date.\n" +
                "This server now keeps and sends the library's table files, to its own paired VPins only. You are responsible for what it keeps and sends.",
                ephemeral: true);
        }
        return Interactions.Reply(await StatusAsync(conn, library.Current, library.StorageProblem), ephemeral: true);
    }

    /// <summary>The one-time step for a server that has no library folder yet (docs/DEPLOY-NAS.md).</summary>
    internal static string NoFolder(string problem) =>
        $"📚 The library stays **off**: {problem}.\n" +
        "The library keeps its table files in a folder of their own on the server. Servers set up before the library need one step, once: " +
        "add the `library` volume and `PinBot__Library__Dir` to `docker-compose.yml` as the guide shows (`docs/DEPLOY-NAS.md`, \"Library\"), " +
        "start the project again, then run this command again.";

    /// <summary>A button on one of the library's direct messages. Returns what the message becomes.</summary>
    public static async Task<string> ButtonAsync(NpgsqlConnection conn, string id, string userId, LibraryService library, DateTime now)
    {
        if (id == LibraryService.KeepButton) return "The library stays as it is. Put the tables back and the curator's VPin carries on by itself.";
        if (id.Split(':') is ["lib", "publish", var sha]) return await library.ConfirmAsync(conn, sha, userId);
        if (id.Split(':') is ["lib", "folder", var q, var i] && long.TryParse(q, out var question) && int.TryParse(i, out var index))
            return await library.FolderAnswerAsync(conn, question, index, userId);
        if (id.Split(':') is ["lib", "go" or "no" or "undo", var n] parts && long.TryParse(n, out var install))
            return await library.AnswerAsync(conn, parts[1], install, userId, now);
        return "This can't be answered any more.";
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
    static async Task<string> StatusAsync(NpgsqlConnection conn, LibraryState state, string? storageProblem)
    {
        if (!state.On && storageProblem is not null)
            return $"⚠️ The library is set up but **off** for now: {Interactions.Md(storageProblem)}. The server looks again every minute, and the library comes back by itself when its folder can be used.";
        if (!state.On) return "📚 The library is **off**. A server manager turns it on with `/pinbot-admin library curator:`.";
        var size = state.Files.Values.Sum() / (double)(1L << 30);
        var name = await conn.ExecuteScalarAsync<string?>("SELECT name FROM cabinet WHERE id = @id", new { id = state.Curator }) ?? "?";
        var list = await conn.QueryFirstOrDefaultAsync<(int Tables, DateTime Published)?>(
            "SELECT tables, published_at_utc FROM library_list WHERE id = 1 AND cabinet_id = @id", new { id = state.Curator });
        var sb = new StringBuilder($"📚 The library is **on**. Curator's VPin: **{Interactions.Md(name)}**.\n");
        sb.AppendLine(list is { } l && state.PublicKey is { } key
            ? $"List {state.Number}: {Count(l.Tables, "table")} ({size:0.#} GB on this server), published {Interactions.Ts(DateTime.SpecifyKind(l.Published, DateTimeKind.Utc), "R")}. Curator key `{UpdateSigning.ShortKey(key)}`."
            : "No list yet: the curator's VPin publishes one when no table is running.");
        if (await Settings.GetAsync(conn, Settings.LibraryHold) is { Length: > 0 } hold)
            sb.AppendLine($"⚠️ Held back on the curator's VPin: {Interactions.Md(hold)}");
        sb.Append($"{Count(state.Followers.Count, "VPin")} follow{(state.Followers.Count == 1 ? "s" : "")} it.");
        return sb.ToString();
    }

    /// <summary>
    /// The Library page of /pinbot setup: the member's VPins follow the library or stop when <paramref name="follow"/> says
    /// so (auto, manual, stop), then how each compares with it ("3 tables to get, 2 differ from the library").
    /// </summary>
    public static async Task<(string Content, JsonArray? Rows)> MemberAsync(NpgsqlConnection conn, string? follow, string userId, LibraryService library, DateTime now)
    {
        if (!library.Current.On) return ("📚 The library is off on this server. A server manager turns it on with `/pinbot-admin library curator:`.", null);
        var mine = await MineAsync(conn, userId);
        if (mine.Count == 0) return ("No VPin is linked to you yet: pair yours with `/pinbot setup` first.", null);

        var saved = "";
        if (follow is "auto" or "manual")
        {
            var n = await library.FollowAsync(conn, userId, follow, now);
            saved = n == 0 ? "Your VPin is the curator's: it is the library, so it has nothing to follow.\n"
                : follow == "manual"
                    ? "✅ Following. PinBot asks you in a direct message before your VPin gets, changes or removes tables. Set how loud your tables are under **Volume**.\n"
                    : "✅ Following. Your VPin gets the library's tables by itself when no table is running. A table you changed yourself is never replaced without asking.\n";
        }
        else if (follow == "stop")
        {
            await library.UnfollowAsync(conn, userId);
            saved = "✅ No longer following. Your tables stay as they are.\n";
        }
        return await ShowAsync(conn, mine, library, saved);
    }

    internal static async Task<List<(string Id, string Name)>> MineAsync(NpgsqlConnection conn, string userId) => (await conn.QueryAsync<(string Id, string Name)>(
        $"SELECT c.id, c.name FROM cabinet c WHERE c.revoked_at_utc IS NULL AND {Players.OwnerOf("c")} = @userId ORDER BY c.name", new { userId })).ToList();

    /// <summary>
    /// A table picked on the Library page of /pinbot setup, that the member had kept as their own: the VPin installs
    /// the library's version as after Install, and the page is shown again with what is left. Only the VPin's owner gets anywhere.
    /// </summary>
    public static async Task<(string Content, JsonArray? Rows)> TakeAsync(NpgsqlConnection conn, string picked, string userId, LibraryService library, DateTime now)
    {
        var mine = await MineAsync(conn, userId);
        var took = library.Current.On && picked.Split(':') is [var r, var i] && long.TryParse(r, out var row) && int.TryParse(i, out var index)
            ? await library.TakeAsync(conn, row, index, mine.Select(m => m.Id).ToArray(), now) : null;
        var said = took is null
            ? "Nothing to do for that table: your VPin has the library's version, is getting it, or the library changed since.\n"
            : $"✅ **{Interactions.Md(mine.First(m => m.Id == took.Cabinet).Name)}** installs the library's version of **{Interactions.Md(took.Name)}** " +
              "the next time no table is running.\n";
        return await ShowAsync(conn, mine, library, said);
    }

    /// <summary>The most entries Discord allows in a dropdown.</summary>
    internal const int MaxTake = 25;

    /// <summary>How each of the member's VPins compares with the library, whether they follow it, and the tables they kept as their own.</summary>
    static async Task<(string Content, JsonArray? Rows)> ShowAsync(NpgsqlConnection conn, List<(string Id, string Name)> mine, LibraryService library, string saved)
    {
        var state = library.Current;
        var kept = await library.KeptAsync(conn, mine.Select(m => m.Id).ToArray());
        var follows = (await conn.QueryAsync<(string Cabinet, string Mode, long? Number, int? ToGet, int? Differ, int? Same, string? Problem, int RomMissing, int RomKept)>(
                "SELECT cabinet_id, mode, reported_number, to_get, differ, same, problem, rom_missing, rom_kept FROM library_follow WHERE cabinet_id = ANY(@ids)",
                new { ids = mine.Select(m => m.Id).ToArray() })).ToDictionary(r => r.Cabinet);
        var sb = new StringBuilder(saved);
        foreach (var (id, name) in mine)
        {
            var cab = $"**{Interactions.Md(name)}**";
            if (id == state.Curator) sb.AppendLine($"{cab} is the curator's VPin: its tables are the library.");
            else if (!follows.TryGetValue(id, out var row)) sb.AppendLine($"{cab} doesn't follow the library.");
            else
            {
                var mode = row.Mode == "manual" ? "manual" : "automatic";
                var found = row.Problem is { Length: > 0 } problem ? $"⚠️ {Interactions.Md(problem)}"
                    : state.Number == 0 ? "the curator's VPin has not published a list yet"
                    : row.Number != state.Number ? "not up to date with the newest list yet (it works on it when no table is running)"
                    : Comparison(row.ToGet ?? 0, row.Differ ?? 0, row.Same ?? 0);
                sb.AppendLine($"{cab} follows the library ({mode}): {found}.");
                if (row.Number == state.Number && state.Number > 0) sb.Append(RomNotes(row.RomMissing, row.RomKept));
                if (kept.Count(k => k.Cabinet == id) is > 0 and var own) sb.AppendLine($"{cab} keeps your own version of {Count(own, "table")}.");
            }
        }
        if (kept.Count > 0)
            sb.AppendLine("Pick one below to get the library's version of it instead. Your version goes to the backups on your VPin; " +
                          "PinBot sends a DM with Undo when it is done." + (kept.Count > MaxTake ? $" Only the first {MaxTake} are listed." : ""));
        sb.Append(await StatusAsync(conn, state, library.StorageProblem));
        var rows = new JsonArray();
        // one choice for all of the member's VPins, except the curator's; where they differ, none is shown as picked
        var modes = mine.Where(m => m.Id != state.Curator).Select(m => follows.TryGetValue(m.Id, out var f) ? f.Mode : "stop").Distinct().ToList();
        if (modes.Count > 0)
            rows.Add(SetupCard.Select(SetupCard.Prefix + "follow", "Follow the library?",
                [("auto", "Follow, automatic"), ("manual", "Follow, ask me first"), ("stop", "Don't follow")], modes.Count == 1 ? modes[0] : null));
        // with its VPin when they are on more than one
        bool several = kept.Select(k => k.Cabinet).Distinct().Count() > 1;
        if (kept.Count > 0)
            rows.Add(SetupCard.Select(LibraryService.TakePick, "Get the library's version of…",
                kept.Take(MaxTake).Select(k => ($"{k.Row}:{k.Index}", (several ? mine.First(m => m.Id == k.Cabinet).Name + ": " : "") + k.Name))));
        return (TableUpdatePublisher.Trim(sb.ToString(), 2000), rows);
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

    /// <summary>What a follower must look at themselves: ROMs PinBot could not place, and files of their own it left.</summary>
    internal static string RomNotes(int missing, int kept) =>
        (missing > 0 ? $"- {Count(missing, "table")} came without {(missing == 1 ? "its" : "their")} ROM: PinBot is not sure where this VPin keeps ROMs. Add {(missing == 1 ? "it" : "them")} yourself if {(missing == 1 ? "it is" : "they are")} missing.\n" : "")
        + (kept > 0 ? $"- {Count(kept, "table")} keep{(kept == 1 ? "s" : "")} a ROM or colour file of your own that differs from the library's. PinBot left it as it is.\n" : "");

    static string Count(int n, string noun) => Plural.Of(n, noun);
}
