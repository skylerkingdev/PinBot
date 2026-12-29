using Dapper;
using Npgsql;
using PinBot.Contracts;

namespace PinBot.Server;

/// <summary>
/// Table updates (docs/TABLE-UPDATES.md): which reported table files are new or carry a new version. Only real changes
/// count: a re-save, a settings or script tweak with the same version, a removed table, or a cabinet's first report
/// are silent.
/// </summary>
public static class TableUpdates
{
    public const int MaxField = 200;

    public sealed record Change(TableFile File, string Kind, string? OldVersion)
    {
        public override string ToString() =>
            $"{File.Name ?? File.Table} {Kind switch { "added" => $"added ({File.Version ?? "no version"})", "pov" => $"{(File.Pov is null ? "" : $"{File.PovMode} POV, ")}{TableSettings.Parse(File.Options, out _).Count} settings changed", "fix" => "script changed", _ => $"{OldVersion} -> {File.Version}" }}";
    }

    /// <summary>
    /// What one report contained: how many files, whether it was the cabinet's first (silent), what changed, and how many
    /// open questions were withdrawn because their table is no longer on the cabinet.
    /// </summary>
    public sealed record Recorded(int Files, bool Baseline, IReadOnlyList<Change> Changes, int Withdrawn = 0, int Completed = 0);

    /// <summary>How long after sharing a post still takes on a backglass or extras added to the same file.</summary>
    public static readonly TimeSpan CompletePostsWithin = TimeSpan.FromHours(24);

    /// <summary>
    /// Compares a cabinet's new list of table files with its previous one. A file that is gone and another that
    /// appeared for the same game (same ROM, or same table name when there is no ROM) is the same table renamed, as
    /// happens when file names carry the version: an update if its version changed, nothing if not.
    /// </summary>
    public static List<Change> Detect(IReadOnlyCollection<TableFile> previous, IReadOnlyCollection<TableFile> now, bool baseline)
    {
        if (baseline) return [];
        var changes = new List<Change>();
        foreach (var (f, old) in Pair(previous, now))
        {
            if (old is null) changes.Add(new(f, "added", null));
            else if (NewVersion(old.Version, f.Version)) changes.Add(new(f, "updated", old.Version));
            else
            {
                if (NewFix(old, f)) changes.Add(new(f, "fix", null));
                if (NewSettings(old, f) is { } changed) changes.Add(new(changed, "pov", null));
            }
        }
        return changes;
    }

    /// <summary>
    /// The script changed for the same table version, and the VPin sent the changed lines from the script it had before
    /// (it can't when it never saw that script, or the change is too large to be a fix).
    /// </summary>
    static bool NewFix(TableFile old, TableFile now) =>
        old.ScriptHash is not null && now.ScriptHash is not null && old.ScriptHash != now.ScriptHash
        && now.ScriptDiff is not null && now.ScriptBase == old.ScriptHash;

    /// <summary>
    /// The file with only the settings that changed for the same table version: its view (else null), and each option or
    /// volume level by itself. Null when nothing did. What the library set there is not the member's own change.
    /// </summary>
    static TableFile? NewSettings(TableFile old, TableFile now)
    {
        var placed = (now.Placed ?? "").Split('\n').ToHashSet(StringComparer.OrdinalIgnoreCase);
        // a VPin switching mode, or an agent that just started sending views or options, is not a change
        bool view = now.Pov is not null && now.PovMode is not null && string.Equals(old.PovMode, now.PovMode, StringComparison.Ordinal)
            && TableSettings.ViewOf(now.PovMode) is { } name && !placed.Contains(name)
            && !TableSettings.Same(name, TableSettings.FromPov(old.PovMode, old.Pov), TableSettings.FromPov(now.PovMode, now.Pov));
        var options = TableSettings.Map<string?>();
        if (old.Options is not null && now.Options is not null)
        {
            var (before, after) = (TableSettings.Parse(old.Options, out _), TableSettings.Parse(now.Options, out _));
            foreach (var s in before.Keys.Union(after.Keys, StringComparer.OrdinalIgnoreCase))
                if (!placed.Contains(s) && !TableSettings.Same(s, before.GetValueOrDefault(s), after.GetValueOrDefault(s))) options[s] = after.GetValueOrDefault(s);
        }
        return With(now, view, options);
    }

    static TableFile? With(TableFile f, bool view, SortedDictionary<string, string?> options) =>
        !view && options.Count == 0 ? null : f with { Pov = view ? f.Pov : null, Options = options.Count == 0 ? null : TableSettings.Text(options) };

    /// <summary>"Key = value" lines of View… keys for the mode, as the agent sends them; anything else is dropped.</summary>
    static readonly System.Text.RegularExpressions.Regex PovLine = new(@"^View(DT|Cab|FSS)[A-Za-z0-9]{1,33} = -?[0-9.]+(e[-+]?[0-9]+)?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string? CleanPov(string? mode, string? pov)
    {
        var prefix = mode switch { "desktop" => "ViewDT", "cabinet" => "ViewCab", "fss" => "ViewFSS", _ => null };
        if (prefix is null || pov is null) return null;
        var lines = pov.Split('\n').Select(l => l.Trim()).Where(l => l.Length <= 64 && PovLine.IsMatch(l))
            .Where(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Take(64).ToList();
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>Each file now, with the file it was before: the same file name, else a file of the same game that is gone (renamed).</summary>
    static List<(TableFile Now, TableFile? Before)> Pair(IReadOnlyCollection<TableFile> previous, IReadOnlyCollection<TableFile> now)
    {
        var before = previous.ToDictionary(f => f.Table, StringComparer.OrdinalIgnoreCase);
        var nowNames = now.Select(f => f.Table).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gone = previous.Where(f => !nowNames.Contains(f.Table)).ToList();
        var pairs = new List<(TableFile, TableFile?)>();
        foreach (var f in now)
        {
            if (before.TryGetValue(f.Table, out var old)) { pairs.Add((f, old)); continue; }
            // the same table name first, then the same ROM: several tables of one game can share a ROM
            var renamedFrom = gone.FirstOrDefault(g => g.Name is not null && string.Equals(g.Name, f.Name, StringComparison.OrdinalIgnoreCase) && SameGame(g, f))
                              ?? gone.FirstOrDefault(g => SameGame(g, f));
            if (renamedFrom is not null) gone.Remove(renamedFrom);
            pairs.Add((f, renamedFrom));
        }
        return pairs;
    }

    /// <summary>A version is new only when the table states one and it differs (a table without a version can't say).</summary>
    static bool NewVersion(string? old, string? now) =>
        now is not null && !string.Equals(old?.Trim(), now.Trim(), StringComparison.OrdinalIgnoreCase);

    static bool SameGame(TableFile a, TableFile b) =>
        a.RomId is not null && b.RomId is not null
            ? string.Equals(a.RomId, b.RomId, StringComparison.OrdinalIgnoreCase)
            : a.Name is not null && string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Text from a cabinet, made safe to store: trimmed, capped, empty is null.</summary>
    static string? F(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length > MaxField ? s[..MaxField] : s;
    }

    public static TableFile Sanitize(TableFile f) => f with
    {
        Table = F(f.Table) ?? "",
        RomId = F(f.RomId) is { } rom ? Competitions.NormalizeRom(rom) : null,
        Name = F(f.Name), Version = F(f.Version), Authors = F(f.Authors),
        ScriptHash = F(f.ScriptHash) is { Length: 64 } h && h.All(char.IsAsciiHexDigit) ? h.ToLowerInvariant() : null,
        BackglassName = F(f.BackglassName), BackglassAuthor = F(f.BackglassAuthor),
        BackglassDmdType = f.BackglassDmdType is >= 0 and <= 9 ? f.BackglassDmdType : null,
        PovMode = f.PovMode is "desktop" or "cabinet" or "fss" ? f.PovMode : null,
        Pov = CleanPov(f.PovMode, f.Pov),
        ScriptBase = F(f.ScriptBase) is { Length: 64 } b && b.All(char.IsAsciiHexDigit) && f.ScriptDiff is { Length: > 0 and <= MaxDiff } d && d.StartsWith("@@ -")
            ? b.ToLowerInvariant() : null,
        Options = f.Options is { Length: <= MaxDiff } o
            ? TableSettings.Text(TableSettings.Parse(o, out _).Where(s => s.Value is not null && !TableSettings.IsView(s.Key))) : null,
        ScriptDiff = F(f.ScriptBase) is { Length: 64 } && f.ScriptDiff is { Length: > 0 and <= MaxDiff } d2 && d2.StartsWith("@@ -") ? d2 : null,
    };

    /// <summary>A fix's changed lines, at most (larger changes are a new version of the table, not a fix).</summary>
    public const int MaxDiff = 16_000;

    /// <summary>
    /// Stores the cabinet's reported files and records what changed, inside the inventory's transaction. A newer update
    /// of a table replaces one still waiting for its member's answer.
    /// </summary>
    public static async Task<Recorded> RecordAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string cabinet, IEnumerable<TableFile> reported, DateTime now)
    {
        var files = reported.Select(Sanitize).Where(f => f.Table.Length > 0)
            .GroupBy(f => f.Table, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        var baseline = await conn.ExecuteScalarAsync<DateTime?>(
            "SELECT files_reported_at_utc FROM cabinet WHERE id = @cabinet", new { cabinet }, tx) is null;
        var previous = (await conn.QueryAsync<FileRow>("SELECT * FROM table_file WHERE cabinet_id = @cabinet", new { cabinet }, tx))
            .Select(r => r.ToFile()).ToList();
        var changes = Detect(previous, files, baseline);
        // a view this VPin just installed from another member's share (or put back) is not the member's own change
        if (changes.Any(c => c.Kind is "pov" or "fix"))
        {
            var installed = (await conn.QueryAsync<(string Kind, string TableName, string? Mode, string What)>("""
                SELECT kind, table_name, mode, CASE kind WHEN 'fix' THEN COALESCE(CASE action WHEN 'undo' THEN previous ELSE target END, '') ELSE content END
                FROM setup_install WHERE cabinet_id = @cabinet AND state = 'installed' AND done_at_utc >= @since
                """, new { cabinet, since = now - TimeSpan.FromDays(30) }, tx)).ToList();
            changes.RemoveAll(c => c.Kind == "fix" && installed.Any(i => (i.Kind, i.TableName, i.What) == ("fix", c.File.Table, c.File.ScriptHash)));
            var settings = installed.Where(i => i.Kind != "fix").Select(i => (Table: i.TableName, Set: i.Kind == "settings" ? TableSettings.Parse(i.What, out _)
                : new SortedDictionary<string, string?> { [TableSettings.ViewOf(i.Mode) ?? ""] = TableSettings.FromPov(i.Mode, i.What) })).ToList();
            changes = changes.Select(c =>
            {
                if (c.Kind != "pov") return c;
                bool Installed(string? name, string? value) => name is not null
                    && settings.Any(i => i.Table == c.File.Table && i.Set.TryGetValue(name, out var v) && TableSettings.Same(name, v, value));
                var options = TableSettings.Parse(c.File.Options, out _);
                foreach (var name in options.Keys.Where(n => Installed(n, options[n])).ToList()) options.Remove(name);
                bool view = c.File.Pov is not null && !Installed(TableSettings.ViewOf(c.File.PovMode), TableSettings.FromPov(c.File.PovMode, c.File.Pov));
                return With(c.File, view, options) is { } left ? c with { File = left } : null;
            }).OfType<Change>().ToList();
        }
        // a file as the library placed it is not the member's own change: it becomes the table's known state, with no
        // question and no post (docs/LIBRARY.md). The member's own view of it is still theirs to share.
        changes.RemoveAll(c => c.Kind != "pov" && files.Any(f => f.FromLibrary && string.Equals(f.Table, c.File.Table, StringComparison.OrdinalIgnoreCase)));
        var renamed = baseline ? [] : Pair(previous, files)
            .Where(p => p.Before is { } b && !string.Equals(b.Table, p.Now.Table, StringComparison.OrdinalIgnoreCase)).ToList();

        await conn.ExecuteAsync("DELETE FROM table_file WHERE cabinet_id = @cabinet", new { cabinet }, tx);
        await conn.ExecuteAsync("""
            INSERT INTO table_file (cabinet_id, table_name, rom_id, name, version, authors, script_hash,
                                    backglass_name, backglass_author, backglass_dmd, alt_color, alt_sound, pov_mode, pov, options)
            VALUES (@cabinet, @Table, @RomId, @Name, @Version, @Authors, @ScriptHash,
                    @BackglassName, @BackglassAuthor, @BackglassDmdType, @AltColor, @AltSound, @PovMode, @Pov, @Options)
            """, files.Select(f => Params(cabinet, f)), tx);
        await conn.ExecuteAsync("UPDATE cabinet SET files_reported_at_utc = @now WHERE id = @cabinet", new { cabinet, now }, tx);

        // a renamed file keeps its open update (it follows the new name), and one declined, which Undo can open again
        foreach (var (f, b) in renamed)
            await conn.ExecuteAsync("""
                UPDATE table_update SET table_name = @to
                WHERE cabinet_id = @cabinet AND table_name = @from AND state IN ('pending', 'asked', 'approved', 'undeliverable', 'skipped')
                """, new { cabinet, from = b!.Table, to = f.Table }, tx);

        // a table taken off the cabinet before its member answered: nothing to share any more
        var open = await conn.QueryAsync<(long Id, string TableName)>("""
            SELECT id, table_name FROM table_update
            WHERE cabinet_id = @cabinet AND state IN ('pending', 'asked', 'undeliverable')
            """, new { cabinet }, tx);
        var gone = open.Where(o => !files.Any(f => string.Equals(f.Table, o.TableName, StringComparison.OrdinalIgnoreCase)))
            .Select(o => o.Id).ToArray();
        if (gone.Length > 0)
            await conn.ExecuteAsync("UPDATE table_update SET state = 'removed', decided_at_utc = @now WHERE id = ANY(@gone)", new { now, gone }, tx);

        foreach (var change in changes)
        {
            // the open update it replaces (a table read halfway through copying, or changed twice before the member
            // answered): the change is still relative to what the member last had, so "new" stays new and an update
            // keeps its first old version
            // a POV change replaces only an unanswered POV; a table change replaces both (its own POV comes with it)
            var c = change;
            var pov = c.Kind is "pov" or "fix"; // a shared setup: replaces only an unanswered one of its own kind
            var replaced = pov ? null : await conn.QueryFirstOrDefaultAsync<(string Kind, string? OldVersion)?>("""
                SELECT kind, old_version FROM table_update
                WHERE cabinet_id = @cabinet AND state IN ('pending', 'asked') AND table_name = @table AND kind NOT IN ('pov', 'fix')
                ORDER BY id LIMIT 1
                """, new { cabinet, table = c.File.Table }, tx);
            if (replaced is { } r && (r.Kind == "added" || !string.Equals(r.OldVersion?.Trim(), c.File.Version?.Trim(), StringComparison.OrdinalIgnoreCase)))
                c = c with { Kind = r.Kind, OldVersion = r.Kind == "added" ? null : r.OldVersion };
            if (c.Kind == "pov")
            {
                // settings changed before the member answered about earlier ones: one question about all of them, as they are now
                var f = files.First(f => f.Table == c.File.Table);
                var (view, options, current) = (c.File.Pov is not null, TableSettings.Parse(c.File.Options, out _), TableSettings.Parse(f.Options, out _));
                foreach (var (hadView, had) in await conn.QueryAsync<(bool, string?)>("""
                    SELECT pov IS NOT NULL, options FROM table_update
                    WHERE cabinet_id = @cabinet AND state IN ('pending', 'asked') AND table_name = @table AND kind = 'pov'
                    """, new { cabinet, table = f.Table }, tx))
                {
                    view |= hadView && f.Pov is not null;
                    foreach (var name in TableSettings.Parse(had, out _).Keys) options[name] = current.GetValueOrDefault(name);
                }
                c = c with { File = With(f, view, options)! };
            }
            await conn.ExecuteAsync("""
                UPDATE table_update SET state = 'superseded', decided_at_utc = @now
                WHERE cabinet_id = @cabinet AND state IN ('pending', 'asked') AND table_name = @table AND (NOT @pov OR kind = @kind)
                """, new { cabinet, table = c.File.Table, now, pov, kind = c.Kind }, tx);
            // one the member declined stays declined, and its message's Undo no longer finds it
            await conn.ExecuteAsync("""
                UPDATE table_update SET dm_message_id = NULL
                WHERE cabinet_id = @cabinet AND state = 'skipped' AND dm_message_id IS NOT NULL AND table_name = @table AND (NOT @pov OR kind = @kind)
                """, new { cabinet, table = c.File.Table, pov, kind = c.Kind }, tx);
            var p = Params(cabinet, c.File);
            p.Add("kind", c.Kind);
            p.Add("old", c.OldVersion);
            p.Add("now", now);
            await conn.ExecuteAsync("""
                INSERT INTO table_update (cabinet_id, table_name, kind, old_version, rom_id, name, version, authors, script_hash,
                                          backglass_name, backglass_author, backglass_dmd, alt_color, alt_sound, detected_at_utc, owner_user_id,
                                          pov_mode, pov, script_base, script_diff, options)
                SELECT @cabinet, @Table, @kind, @old, @RomId, @Name, @Version, @Authors, @ScriptHash,
                       @BackglassName, @BackglassAuthor, @BackglassDmdType, @AltColor, @AltSound, @now, paired_by, @PovMode, @Pov, @ScriptBase, @ScriptDiff, @Options
                FROM cabinet WHERE id = @cabinet
                """, p, tx);
        }
        // an update not posted yet describes the file as it is now: a backglass, colorization or alt sound copied in after
        // the table (installers copy the .vpx first) is part of the same setup. So is one that Undo can still open again
        await conn.ExecuteAsync("""
            UPDATE table_update u SET rom_id = f.rom_id, name = f.name, authors = f.authors, script_hash = f.script_hash,
                backglass_name = f.backglass_name, backglass_author = f.backglass_author, backglass_dmd = f.backglass_dmd,
                alt_color = f.alt_color, alt_sound = f.alt_sound
            FROM table_file f
            WHERE u.cabinet_id = @cabinet AND (u.state IN ('pending', 'asked', 'approved') OR u.state = 'skipped' AND u.detected_at_utc >= @undoable) AND u.kind <> 'fix' -- a fix is its own script
              AND f.cabinet_id = u.cabinet_id AND f.table_name = u.table_name AND COALESCE(f.version, '') = COALESCE(u.version, '')
            """, new { cabinet, undoable = now - Discord.TableUpdatePublisher.AnswerWithin }, tx);
        // the same for a post shared in the last day: the setup it describes was completed (edited by the publisher)
        var completed = await conn.ExecuteAsync("""
            UPDATE table_update u SET backglass_name = f.backglass_name, backglass_author = f.backglass_author,
                backglass_dmd = f.backglass_dmd, alt_color = f.alt_color, alt_sound = f.alt_sound, post_refresh = true,
                -- the backglass is matched again, unless the member picked one for this file
                vps_b2s_id = (SELECT c.b2s_id FROM table_vps_choice c
                              WHERE c.cabinet_id = u.cabinet_id AND c.table_name = u.table_name AND c.version = COALESCE(u.version, ''))
            FROM table_file f
            WHERE u.cabinet_id = @cabinet AND u.state = 'shared' AND u.kind NOT IN ('pov', 'fix') AND u.post_message_id IS NOT NULL AND u.decided_at_utc >= @since
              AND f.cabinet_id = u.cabinet_id AND f.table_name = u.table_name AND COALESCE(f.version, '') = COALESCE(u.version, '')
              AND (f.backglass_name IS DISTINCT FROM u.backglass_name OR f.backglass_author IS DISTINCT FROM u.backglass_author
                   OR f.backglass_dmd IS DISTINCT FROM u.backglass_dmd OR f.alt_color <> u.alt_color OR f.alt_sound <> u.alt_sound)
            """, new { cabinet, since = now - CompletePostsWithin }, tx);
        return new(files.Count, baseline, changes, gone.Length, completed);
    }

    static DynamicParameters Params(string cabinet, TableFile f)
    {
        var p = new DynamicParameters(f);
        p.Add("cabinet", cabinet);
        return p;
    }

    sealed record FileRow(string CabinetId, string TableName, string? RomId, string? Name, string? Version, string? Authors, string? ScriptHash,
        string? BackglassName, string? BackglassAuthor, int? BackglassDmd, bool AltColor, bool AltSound, string? PovMode, string? Pov, string? Options)
    {
        public TableFile ToFile() => new(TableName, RomId, Name, Version, Authors, ScriptHash, BackglassName, BackglassAuthor, BackglassDmd, AltColor, AltSound,
            PovMode, Pov, Options: Options);
    }
}
