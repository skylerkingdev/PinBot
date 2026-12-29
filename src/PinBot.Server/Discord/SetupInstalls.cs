using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Contracts;

namespace PinBot.Server.Discord;

/// <summary>
/// Installing what a member shared on another member's VPin (docs/TABLE-UPDATES.md): "Use this POV", "Use these
/// settings" or "Use this fix" on a post checks the clicker's VPins privately, an accept queues an install, the VPin applies it when no table is
/// running (checking everything again itself) and reports back, and the member gets a DM with an Undo button.
/// </summary>
public static class SetupInstalls
{
    public const string Use = "tu:usepov", UseFix = "tu:usefix", Go = "tu:povgo", GoFix = "tu:fixgo", Undo = "tu:povundo";
    /// <summary>An install a VPin hasn't picked up in this long is dropped (the member is told).</summary>
    public static readonly TimeSpan Within = TimeSpan.FromDays(7);
    internal const int MaxDetail = 300;

    public static JsonObject UseButtonRow(long updateId, string label = "Use this POV", string kind = "pov") => new()
    {
        ["type"] = 1,
        ["components"] = new JsonArray(new JsonObject
        {
            ["type"] = 2, ["style"] = 1, ["label"] = label,
            ["custom_id"] = $"{(kind == "fix" ? UseFix : Use)}:{updateId}",
        }),
    };

    sealed record Shared(long Id, string Kind, string CabinetId, string TableName, string? Name, string? RomId, string? Version, string? PovMode,
        string? Pov, string? ScriptHash, string? ScriptBase, string? ScriptDiff, string? OwnerUserId, string? Options)
    {
        /// <summary>The shared options and volume levels (null: back to the table's own); empty for a fix or a view alone.</summary>
        public SortedDictionary<string, string?> Settings { get; } = TableSettings.Parse(Kind == "pov" ? Options : null, out _);
    }

    sealed record Candidate(string CabinetId, string CabinetName, string TableName, string? Name, string? RomId, string? Version, string? PovMode,
        string? Pov, string? ScriptHash, string? Options);

    static Task<Shared?> SharedAsync(NpgsqlConnection conn, long updateId, string kind) =>
        conn.QuerySingleOrDefaultAsync<Shared?>("""
            SELECT id, kind, cabinet_id, table_name, name, rom_id, version, pov_mode, pov, script_hash, script_base, script_diff, owner_user_id, options
            FROM table_update
            WHERE id = @updateId AND kind = @kind AND state = 'shared'
              AND (CASE kind WHEN 'pov' THEN pov IS NOT NULL OR options IS NOT NULL ELSE script_diff IS NOT NULL AND script_base IS NOT NULL AND script_hash IS NOT NULL END)
            """, new { updateId, kind });

    /// <summary>The clicker's VPins' files of the same game (same table name inside the file, or the same ROM).</summary>
    static async Task<List<Candidate>> CandidatesAsync(NpgsqlConnection conn, Shared s, string userId) =>
        (await conn.QueryAsync<Candidate>($"""
            SELECT c.id AS cabinet_id, c.name AS cabinet_name, f.table_name, f.name, f.rom_id, f.version, f.pov_mode, f.pov, f.script_hash, f.options
            FROM cabinet c JOIN table_file f ON f.cabinet_id = c.id
            WHERE c.revoked_at_utc IS NULL AND {Players.OwnerOf("c")} = @userId
              AND ((f.name IS NOT NULL AND lower(f.name) = lower(@Name)) OR (f.rom_id IS NOT NULL AND f.rom_id = @RomId))
            ORDER BY c.name, f.table_name
            """, new { userId, s.Name, s.RomId })).ToList();

    static bool SameVersion(string? a, string? b) => a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    static bool Fits(Shared s, Candidate c) => SameVersion(c.Version, s.Version) &&
        (s.Kind == "fix" ? c.ScriptHash == s.ScriptBase : s.Pov is null || c.PovMode == s.PovMode);

    static bool AlreadyHas(Shared s, Candidate c) => SameVersion(c.Version, s.Version) &&
        (s.Kind == "fix" ? c.ScriptHash == s.ScriptHash : HasView(s, c) && HasSettings(s, c));

    static bool HasView(Shared s, Candidate c) => s.Pov is null || c.PovMode == s.PovMode && TableSettings.ViewOf(s.PovMode) is { } view
        && TableSettings.Same(view, TableSettings.FromPov(s.PovMode, s.Pov), TableSettings.FromPov(c.PovMode, c.Pov));

    static bool HasSettings(Shared s, Candidate c)
    {
        if (s.Settings.Count == 0) return true;
        if (c.Options is null) return false; // its PinBot doesn't say
        var here = TableSettings.Parse(c.Options, out _);
        return s.Settings.All(o => TableSettings.Same(o.Key, o.Value, here.GetValueOrDefault(o.Key)));
    }

    /// <summary>Whether a VPin's table is still as this update of it says: the same version and, for a POV, settings or a fix, still with those.</summary>
    internal static async Task<bool> StillThereAsync(NpgsqlConnection conn, TableUpdateRow u)
    {
        var c = await conn.QuerySingleOrDefaultAsync<Candidate?>("""
            SELECT c.id AS cabinet_id, c.name AS cabinet_name, f.table_name, f.name, f.rom_id, f.version, f.pov_mode, f.pov, f.script_hash, f.options
            FROM cabinet c JOIN table_file f ON f.cabinet_id = c.id
            WHERE c.id = @CabinetId AND lower(f.table_name) = lower(@TableName)
            """, new { u.CabinetId, u.TableName });
        if (c is null || !string.Equals(c.Version ?? "", u.Version ?? "", StringComparison.OrdinalIgnoreCase)) return false;
        var s = new Shared(u.Id, u.Kind, u.CabinetId, u.TableName, u.Name, u.RomId, u.Version, u.PovMode, u.Pov, u.ScriptHash, u.ScriptBase, u.ScriptDiff, u.OwnerUserId, u.Options);
        return u.Kind switch { "fix" => c.ScriptHash == s.ScriptHash, "pov" => HasView(s, c) && HasSettings(s, c), _ => true };
    }

    static string Title(Shared s) => Interactions.Md(s.Name ?? s.TableName);

    static string What(Shared s) => s.Kind == "fix" ? "script fix" : What(s.Pov is not null, s.Settings.Count > 0, Mode(s.PovMode));

    /// <summary>"cabinet POV", "cabinet POV with settings" or "set of settings".</summary>
    internal static string What(bool view, bool settings, string mode) => !view ? "set of settings" : settings ? $"{mode} POV with settings" : $"{mode} POV";

    /// <summary>"Use this POV/fix": which of the clicker's VPins it fits, privately, with an install button for each.</summary>
    public static async Task<JsonObject> UseAsync(NpgsqlConnection conn, long updateId, string userId, string kind = "pov")
    {
        if (await SharedAsync(conn, updateId, kind) is not { } s) return Private($"This {(kind == "fix" ? "fix" : "POV")} is no longer available.");
        var cabinets = await conn.ExecuteScalarAsync<int>(
            $"SELECT count(*) FROM cabinet c WHERE c.revoked_at_utc IS NULL AND {Players.OwnerOf("c")} = @userId", new { userId });
        if (cabinets == 0) return Private($"No VPin is linked to you yet: pair yours with `/pinbot setup`, then PinBot can install {(kind == "fix" ? "fixes" : "POVs")} on it.");
        var candidates = await CandidatesAsync(conn, s, userId);
        var lines = new List<string>();
        var buttons = new JsonArray();
        foreach (var c in candidates)
        {
            var cab = Interactions.Md(c.CabinetName);
            if (AlreadyHas(s, c)) lines.Add($"Nothing to install: **{cab}** already has {(s.Kind == "fix" ? "this fix" : s.Settings.Count == 0 ? "this view" : "these settings")}.");
            else if (!SameVersion(c.Version, s.Version))
                lines.Add($"**{cab}** has v{Interactions.Md(c.Version ?? "?")}: this {What(s)} was made for v{Interactions.Md(s.Version ?? "?")}, and it only fits the same version.");
            else if (!Fits(s, c))
                lines.Add(s.Kind == "fix"
                    ? $"**{cab}** has a different script for this table (changed on that VPin, or another fix): a fix only installs on exactly the script it was made from."
                    : $"**{cab}** plays in {Mode(c.PovMode)} mode: this is a {What(s)}.");
            else if (buttons.Count < 5)
                buttons.Add(new JsonObject
                {
                    ["type"] = 2, ["style"] = 3,
                    ["label"] = cabinets == 1 ? "Install on your VPin" : TableUpdatePublisher.Trim($"Install on {c.CabinetName}", 80),
                    ["custom_id"] = $"{(s.Kind == "fix" ? GoFix : Go)}:{s.Id}:{c.CabinetId}",
                });
        }
        if (candidates.Count == 0) lines.Add($"None of your VPins has **{Title(s)}**.");
        var effect = s.Kind == "fix"
            ? "Installing it writes the fixed script next to the table as a `.vbs` (the `.vpx` isn't touched)"
            : s.Settings.Count == 0 ? $"Installing it replaces your {Mode(s.PovMode)} view of this table (your other settings stay)"
            : $"Installing it changes only the settings in the post{(s.Pov is null ? "" : $", and your {Mode(s.PovMode)} view of this table")} (everything else stays)";
        var text = buttons.Count > 0
            ? $"This {What(s)} for **{Title(s)}** v{Interactions.Md(s.Version ?? "?")} fits your VPin. {effect}, and you can undo it afterwards." +
              (lines.Count > 0 ? "\n" + string.Join("\n", lines) : "")
            : string.Join("\n", lines);
        var data = Private(text);
        if (buttons.Count > 0) data["components"] = new JsonArray(new JsonObject { ["type"] = 1, ["components"] = buttons });
        return data;
    }

    /// <summary>"Install on …": checked again, then queued for that VPin (which is told at once). Returns the reply text.</summary>
    public static async Task<string> GoAsync(NpgsqlConnection conn, CompetitionChanges changes, long updateId, string cabinetId, string userId, DateTime now,
        string kind = "pov")
    {
        if (await SharedAsync(conn, updateId, kind) is not { } s) return "This is no longer available.";
        var target = (await CandidatesAsync(conn, s, userId)).FirstOrDefault(c => c.CabinetId == cabinetId && Fits(s, c) && !AlreadyHas(s, c));
        if (target is null) return "This doesn't fit that VPin any more (a different version, script or view mode, or the table is gone).";
        var queued = await conn.ExecuteScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM setup_install WHERE cabinet_id = @cabinetId AND table_name = @TableName AND state = 'pending')
            """, new { cabinetId, target.TableName });
        if (queued) return $"Something is already waiting to be installed on that table on **{Interactions.Md(target.CabinetName)}**: try again once it's done.";
        await conn.ExecuteAsync("""
            INSERT INTO setup_install (kind, action, update_id, cabinet_id, table_name, mode, content, base, target, requested_by, requested_at_utc)
            VALUES (@Kind, 'install', @Id, @cabinetId, @TableName, @mode, @content, @scriptBase, @scriptTarget, @userId, @now)
            """, new { Kind = s.Settings.Count > 0 ? "settings" : s.Kind, s.Id, cabinetId, target.TableName, mode = s.Pov is not null ? s.PovMode : null,
                       content = s.Kind == "fix" ? s.ScriptDiff : s.Settings.Count > 0 ? Content(s) : s.Pov,
                       scriptBase = s.Kind == "fix" ? s.ScriptBase : null, scriptTarget = s.Kind == "fix" ? s.ScriptHash : null, userId, now });
        changes.Notify(); // wakes the VPin's waiting connection
        return $"⏳ Queued for **{Interactions.Md(target.CabinetName)}**: it's installed the next time no table is running there, and PinBot DMs you when it's done.";
    }

    static string Content(Shared s)
    {
        var all = new SortedDictionary<string, string?>(s.Settings, StringComparer.OrdinalIgnoreCase);
        if (s.Pov is not null && TableSettings.ViewOf(s.PovMode) is { } view) all[view] = TableSettings.FromPov(s.PovMode, s.Pov);
        return TableSettings.Text(all);
    }

    /// <summary>"Undo" on an install's DM: queues taking it back on the VPin. Returns the reply text.</summary>
    public static async Task<string> UndoAsync(NpgsqlConnection conn, CompetitionChanges changes, long installId, string userId, DateTime now)
    {
        var row = await conn.QuerySingleOrDefaultAsync<(long Id, string Kind, string CabinetId, string TableName, string? Mode, string? Previous, long? UpdateId,
            string? Target)?>("""
            SELECT id, kind, cabinet_id, table_name, mode, previous, update_id, target FROM setup_install
            WHERE id = @installId AND requested_by = @userId AND action = 'install' AND state = 'installed'
              AND NOT EXISTS (SELECT 1 FROM setup_install u WHERE u.undo_of = @installId AND u.state IN ('pending', 'installed'))
            """, new { installId, userId });
        if (row is not { } r) return "There is nothing to undo here any more.";
        await conn.ExecuteAsync("""
            INSERT INTO setup_install (kind, action, undo_of, update_id, cabinet_id, table_name, mode, content, target, requested_by, requested_at_utc)
            VALUES (@Kind, 'undo', @Id, @UpdateId, @CabinetId, @TableName, @Mode, @content, @Target, @userId, @now)
            """, new { r.Kind, r.Id, r.UpdateId, r.CabinetId, r.TableName, r.Mode, content = r.Kind == "fix" ? "" : r.Previous ?? "", r.Target, userId, now });
        changes.Notify();
        return r.Kind == "fix"
            ? "⏳ Taking the fix back: done the next time no table is running on that VPin, and PinBot DMs you."
            : $"⏳ Putting your own {(r.Kind == "pov" ? "view" : "settings")} back: done the next time no table is running on that VPin, and PinBot DMs you.";
    }

    // ---------------- the VPin's side ----------------

    public static async Task<int> PendingCountAsync(NpgsqlConnection conn, string cabinet, DateTime now) =>
        await conn.ExecuteScalarAsync<int>("""
            SELECT (SELECT count(*) FROM setup_install WHERE cabinet_id = @cabinet AND state = 'pending' AND requested_at_utc >= @since)
                 + (SELECT count(*) FROM vpx_update WHERE cabinet_id = @cabinet AND state = 'pending' AND requested_at_utc >= @since)
            """, new { cabinet, since = now - Within });

    public static async Task<List<SetupInstall>> PendingAsync(NpgsqlConnection conn, string cabinet, DateTime now) =>
        (await conn.QueryAsync<SetupInstall>("""
            SELECT id, kind, table_name AS "table", mode, content, base, target, undo_of FROM setup_install
            WHERE cabinet_id = @cabinet AND state = 'pending' AND requested_at_utc >= @since ORDER BY id
            """, new { cabinet, since = now - Within })).Concat(await VpxUpdates.PendingAsync(conn, cabinet, now)).ToList();

    static string? Hash(string? h) => h is { Length: 64 } && h.All(char.IsAsciiHexDigit) ? h.ToLowerInvariant() : null;

    /// <summary>
    /// What the VPin did. What it installed also becomes the table's known view or script at once, so the VPin's next
    /// table list doesn't look like the member's own change (no "share your POV/fix?" for something they installed).
    /// </summary>
    public static async Task<bool> ReportAsync(NpgsqlConnection conn, string cabinet, long id, SetupInstallResult result, DateTime now)
    {
        if (result.State is not ("installed" or "refused")) return false;
        await using var tx = await conn.BeginTransactionAsync();
        var row = await conn.QuerySingleOrDefaultAsync<(string Kind, string TableName, string? Mode)?>("""
            SELECT kind, table_name, mode FROM setup_install WHERE id = @id AND cabinet_id = @cabinet AND state = 'pending' FOR UPDATE
            """, new { id, cabinet }, tx);
        if (row is not { } r) return await VpxUpdates.ReportAsync(conn, tx, cabinet, id, result, now);
        var detail = result.Detail is { } d ? (d.Length > MaxDetail ? d[..MaxDetail] : d) : null;
        var previous = r.Kind switch
        {
            "pov" => TableUpdates.CleanPov(r.Mode, result.Previous),
            "settings" => TableSettings.Text(TableSettings.Parse(result.Previous, out _)),
            _ => Hash(result.Previous),
        };
        await conn.ExecuteAsync("""
            UPDATE setup_install SET state = @State, detail = @detail, previous = @previous, done_at_utc = @now WHERE id = @id
            """, new { result.State, detail, previous, now, id }, tx);
        if (result.State == "installed" && r.Kind == "pov")
            await conn.ExecuteAsync("""
                UPDATE table_file SET pov = @pov WHERE cabinet_id = @cabinet AND table_name = @TableName AND pov_mode = @Mode
                """, new { pov = TableUpdates.CleanPov(r.Mode, result.Now), cabinet, r.TableName, r.Mode }, tx);
        if (result.State == "installed" && r.Kind == "settings")
        {
            var now2 = TableSettings.Parse(result.Now, out _);
            if (TableSettings.ViewOf(r.Mode) is { } view && now2.Remove(view, out var pov))
                await conn.ExecuteAsync("""
                    UPDATE table_file SET pov = @pov WHERE cabinet_id = @cabinet AND table_name = @TableName AND pov_mode = @Mode
                    """, new { pov = TableSettings.ToPov(view, pov), cabinet, r.TableName, r.Mode }, tx);
            var known = await conn.ExecuteScalarAsync<string?>("SELECT options FROM table_file WHERE cabinet_id = @cabinet AND table_name = @TableName",
                new { cabinet, r.TableName }, tx);
            if (known is not null)
            {
                var options = TableSettings.Parse(known, out _);
                foreach (var (name, value) in now2) options[name] = value;
                await conn.ExecuteAsync("UPDATE table_file SET options = @options WHERE cabinet_id = @cabinet AND table_name = @TableName",
                    new { options = TableSettings.Text(options.Where(o => o.Value is not null)), cabinet, r.TableName }, tx);
            }
        }
        if (result.State == "installed" && r.Kind == "fix" && Hash(result.Now) is { } script)
            await conn.ExecuteAsync("""
                UPDATE table_file SET script_hash = @script WHERE cabinet_id = @cabinet AND table_name = @TableName
                """, new { script, cabinet, r.TableName }, tx);
        await tx.CommitAsync();
        return true;
    }

    // ---------------- telling the member ----------------

    sealed record Done(long Id, string Kind, string Action, string State, string? Detail, string RequestedBy, string CabinetName, string? Title,
        string? Version, string? Mode, string? Sharer);

    /// <summary>DMs each member whose install finished, failed or expired (once), with Undo after an install.</summary>
    public static async Task NotifyAsync(NpgsqlConnection conn, IDiscordApi api, ILogger log, DateTime now, CancellationToken ct)
    {
        await conn.ExecuteAsync("""
            UPDATE setup_install SET state = 'expired', done_at_utc = @now WHERE state = 'pending' AND requested_at_utc < @since
            """, new { now, since = now - Within });
        var done = (await conn.QueryAsync<Done>("""
            SELECT i.id, i.kind, i.action, i.state, i.detail, i.requested_by, c.name AS cabinet_name, COALESCE(u.name, i.table_name) AS title,
                   u.version, i.mode, u.owner_user_id AS sharer
            FROM setup_install i JOIN cabinet c ON c.id = i.cabinet_id LEFT JOIN table_update u ON u.id = i.update_id
            WHERE i.state IN ('installed', 'refused', 'expired') AND i.notified_at_utc IS NULL ORDER BY i.id
            """)).ToList();
        foreach (var d in done)
        {
            var cab = Interactions.Md(d.CabinetName);
            var title = Interactions.Md(d.Title ?? "the table");
            var whose = d.Sharer is { } sh && sh.All(char.IsAsciiDigit) ? $"<@{sh}>'s" : "the shared";
            var what = d.Kind == "fix" ? "script fix" : d.Kind == "pov" ? $"{Mode(d.Mode)} POV" : d.Mode is null ? "settings" : $"{Mode(d.Mode)} POV and settings";
            var own = d.Kind == "settings" ? "settings" : "view";
            var message = new JsonObject { ["allowed_mentions"] = DiscordMessages.NoPings() };
            message["content"] = (d.Action, d.State) switch
            {
                ("install", "installed") => $"✅ Installed {whose} {what} for **{title}**{(d.Version is { } v ? $" v{Interactions.Md(v)}" : "")} on **{cab}**. " +
                                            (d.Kind == "fix" ? "Undo takes it back." : $"Undo puts your own {own} back."),
                ("undo", "installed") => d.Kind == "fix" ? $"↩️ **{title}** runs its own script again on **{cab}**." : $"↩️ Your own {own} of **{title}** {(own == "view" ? "is" : "are")} back on **{cab}**.",
                (_, "expired") => $"⚠️ Not done: **{cab}** didn't pick it up within 7 days (PinBot must be running on it).",
                _ => $"⚠️ Not done on **{cab}**: {Interactions.Md(d.Detail ?? "the VPin refused it")}",
            };
            if (d is { Action: "install", State: "installed" })
                message["components"] = new JsonArray(new JsonObject
                {
                    ["type"] = 1,
                    ["components"] = new JsonArray(new JsonObject { ["type"] = 2, ["style"] = 2, ["label"] = "Undo", ["custom_id"] = $"{Undo}:{d.Id}" }),
                });
            if ((await api.DmAsync(log, "setup install notice", d.RequestedBy, message, ct)).Sent is false) return; // next pass
            await conn.ExecuteAsync("UPDATE setup_install SET notified_at_utc = @now WHERE id = @Id", new { now, d.Id });
        }
    }

    static string Mode(string? mode) => mode switch { "cabinet" => "cabinet", "fss" => "FSS", "desktop" => "desktop", _ => "unknown" };

    static JsonObject Private(string content) => new()
    {
        ["content"] = content,
        ["flags"] = 64, // only the clicker sees it
        ["allowed_mentions"] = DiscordMessages.NoPings(),
    };
}
