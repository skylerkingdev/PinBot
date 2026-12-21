using System.Text.Json;
using System.Text.Json.Serialization;
using PinBot.Agent.Scoring;

namespace PinBot.Agent.Nvram;

public enum CompState
{
    Preparing,       // journaled intent; live file untouched
    BackedUp,        // verified read-only backup exists; live file is still the original
    Ready,           // live file is the competition file (kept for the whole competition)
    PendingRestore,  // competition over; waiting for an idle moment
    Restoring,       // journaled intent to put the backup back
    Restored,        // live file verified byte-for-byte equal to the backup (terminal)
    Abandoned,       // stopped before the live file was touched; may be retried (terminal)
    Refused,         // this ROM cannot get a verified competition file (terminal)
    NeedsRecovery,   // something unexpected; both copies kept; manual check (terminal for automation)
    Kept,            // its table is no longer on this PC; the original is kept in PinBot's folder (terminal; taken up again if the file is found)
}

/// <summary>One competition's ownership of one actual NVRAM file. Persisted as entry.json next to the backup.</summary>
public sealed class JournalEntry
{
    public string CompetitionId { get; set; } = "";
    public string Rom { get; set; } = "";
    public string NvPath { get; set; } = "";
    public CompState State { get; set; }
    public string? OriginalSha256 { get; set; }
    public long OriginalLength { get; set; }
    public string? CompetitionSha256 { get; set; }
    public List<long> Ladder { get; set; } = [];
    public DateTime? ReadyAtUtc { get; set; }
    public string? Problem { get; set; }
    public List<string> History { get; set; } = [];
    /// <summary>The state this entry had when its file could no longer be found: it goes on from there once the file is found.</summary>
    public CompState? LostFrom { get; set; }
    /// <summary>Other score files of this ROM that were on this PC while this entry's file was in its place: never this entry's file, moved.</summary>
    public List<string> Others { get; set; } = [];
    /// <summary>Where the player's own scores were put for them to find, once the table was gone (<see cref="CompState.Kept"/>).</summary>
    public string? KeptCopy { get; set; }
    /// <summary>Copies of this entry's competition file found elsewhere (the table's folder was copied): they get the original too.</summary>
    public List<string> Copies { get; set; } = [];

    [JsonIgnore] public string Dir { get; set; } = "";
    [JsonIgnore] public bool Lost => LostFrom is not null && State is CompState.NeedsRecovery or CompState.Kept;
    [JsonIgnore] public bool Finished => State is CompState.Restored or CompState.Abandoned or CompState.Refused or CompState.Kept;
    [JsonIgnore] public bool Blocking => !Finished; // includes NeedsRecovery: never prepare that path again automatically
    [JsonIgnore] public string BackupPath => Path.Combine(Dir, "original.nv");
}

/// <summary>Thrown by fault-injection hooks in tests to simulate the process dying at a precise step.</summary>
public sealed class SimulatedCrash(string point) : Exception($"simulated crash at {point}");

/// <summary>
/// Owns the competition NVRAM lifecycle: verified backup, atomic swap to a ladder-seeded competition file,
/// retention for the whole competition, idle-only byte-for-byte restoration, and journal-driven crash recovery.
///
/// Safety rules: the journal is written before the live file changes; the live file is only ever replaced by an
/// atomic rename of a verified temp file in the same folder, so it is always either the original or the competition
/// file; nothing touches a live file while an emulator may be using it (mayTouch: no running table plays that ROM,
/// checked again just before the rename); a backup is never overwritten or deleted;
/// anything unexpected stops automation for that file (NeedsRecovery) with every copy kept.
/// </summary>
public sealed class NvramCoordinator(string root, MemoryMaps maps, Func<string, bool> mayTouch, Func<DateTime> utcNow)
{
    public Action<string>? FaultInjection { get; init; }

    /// <summary>Called with the path each time a live NVRAM file was replaced (swapped in or restored).</summary>
    public Action<string>? Replaced { get; set; }

    /// <summary>
    /// Why a competition's file must not be prepared now (the NVRAM folder its table's VPX uses can't be confirmed to be
    /// that file's folder), or null to go ahead. Asked just before the player's file would be backed up and replaced;
    /// restoring a file already prepared never waits on it (the original goes back where it came from).
    /// </summary>
    public Func<LocalCompetition, string?>? TargetCheck { get; set; }

    readonly HashSet<string> _reportedTargets = [];

    const string TempSuffix = ".pinbot-tmp";
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public string Root => root;

    readonly HashSet<string> _reportedUnreadable = [];

    // ---------------- journal ----------------

    public List<JournalEntry> LoadEntries() => LoadAll().Entries;

    public (List<JournalEntry> Entries, List<string> Unreadable) LoadAll()
    {
        var entries = new List<JournalEntry>();
        var unreadable = new List<string>();
        if (!Directory.Exists(root)) return (entries, unreadable);
        foreach (var dir in Directory.GetDirectories(root).OrderBy(Directory.GetCreationTimeUtc).ThenBy(d => d, StringComparer.Ordinal))
        {
            var file = Path.Combine(dir, "entry.json");
            try
            {
                var e = JsonSerializer.Deserialize<JournalEntry>(File.ReadAllText(file), Json)
                        ?? throw new JsonException("empty journal");
                e.Dir = dir;
                entries.Add(e);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                unreadable.Add($"{dir}: {ex.Message}");
            }
        }
        return (entries, unreadable);
    }

    void Save(JournalEntry e)
    {
        Directory.CreateDirectory(e.Dir);
        WriteDurable(Path.Combine(e.Dir, "entry.json"), JsonSerializer.SerializeToUtf8Bytes(e, Json), atomic: true);
    }

    void Transition(JournalEntry e, CompState to, string note)
    {
        e.History.Add($"{utcNow():O} {e.State} -> {to}: {note}");
        e.State = to;
        if (to is CompState.NeedsRecovery or CompState.Refused) e.Problem = note;
        if (to == CompState.Ready) e.ReadyAtUtc = utcNow();
        Save(e);
        var line = $"[nvram] {e.CompetitionId} {e.Rom}: {to} - {note}";
        if (to is CompState.NeedsRecovery) Log.Error(line);
        else if (to is CompState.Refused or CompState.Abandoned) Log.Warn(line);
        else Log.Info(line);
    }

    void Fault(string point) => FaultInjection?.Invoke(point);

    // ---------------- main loop ----------------

    /// <summary>
    /// One reconciliation pass: recover interrupted steps, then prepare active competitions, keep running ones,
    /// and restore ended ones. File changes only happen while the emulator is idle.
    /// </summary>
    public void Tick(IReadOnlyList<LocalCompetition> competitions) => Exclusive(() => TickLocked(competitions));

    /// <summary>Reconciles interrupted steps (see RecoverLocked). Skipped if another PinBot process is busy.</summary>
    public void Recover() => Exclusive(RecoverLocked);

    /// <summary>
    /// Only one PinBot process at a time may work on this journal (e.g. watch plus uninstall):
    /// a busy lock skips the pass instead of waiting, and the next tick retries.
    /// </summary>
    void Exclusive(Action work)
    {
        using var mutex = new Mutex(false, @"Local\PinBot.nvram." +HighScoreReader.Sha256(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(root).ToLowerInvariant()))[..16]);
        bool owned;
        try { owned = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned) return;
        try { work(); }
        finally { mutex.ReleaseMutex(); }
    }

    void TickLocked(IReadOnlyList<LocalCompetition> competitions)
    {
        FollowMoved(LoadEntries(), competitions);
        RecoverLocked();
        var now = utcNow();
        var entries = LoadEntries();

        foreach (var e in entries.Where(e => e.State is CompState.BackedUp or CompState.Ready or CompState.PendingRestore))
        {
            // its competition, also when that is still mapped to where the table was before it moved (no word from the
            // server since): a file that was followed is not taken to be without a competition, and restored early
            var comp = competitions.FirstOrDefault(c => c.Id == e.CompetitionId && SamePath(c.NvPath, e.NvPath))
                       ?? competitions.FirstOrDefault(c => c.Id == e.CompetitionId && SameRom(c.Rom, e.Rom) && !File.Exists(c.NvPath));
            bool over = comp is null || now >= comp.EffectiveEndUtc;
            RememberOthers(e, entries, competitions);
            if (e.State == CompState.Ready && over) Transition(e, CompState.PendingRestore, "competition ended");
            if (e.State == CompState.BackedUp && over)
            {
                // never swapped (Recover has already promoted a completed swap to Ready): the live file is the player's own
                if (Classify(e) == LiveKind.Original) Transition(e, CompState.Restored, "competition ended before the swap; live file is the player's own");
                else Transition(e, CompState.NeedsRecovery, "competition ended before the swap but the live file cannot be identified");
                continue;
            }
            if (!mayTouch(e.NvPath)) continue;
            if (e.State == CompState.BackedUp) Swap(e, image: null);
            else if (e.State == CompState.PendingRestore) Restore(e);
        }

        foreach (var e in entries.Where(e => e.State == CompState.Restored && e.Copies.Count > 0)) RestoreCopies(e, entries);

        foreach (var comp in competitions.Where(c => c.IsActive(now)))
        {
            var mine = entries.Where(e => e.CompetitionId == comp.Id && SamePath(e.NvPath, comp.NvPath)).ToList();
            if (mine.Any(e => e.Blocking || e.State == CompState.Refused)) continue;
            if (entries.Any(e => e.Blocking && e.CompetitionId != comp.Id && SamePath(e.NvPath, comp.NvPath)))
                continue; // an earlier competition still owns this file: wait until it is restored
            // a competition (this one or an earlier one) still holds a file of this ROM whose folder is no longer
            // where it was: this file may be that one, moved with its table, with competition scores in it. It is
            // never backed up as a second "original": FollowMoved takes it over and restores it, or says why not.
            if (entries.FirstOrDefault(e => e.Blocking && SameRom(e.Rom, comp.Rom) && !SamePath(e.NvPath, comp.NvPath) && Gone(e)) is { } elsewhere)
            {
                if (_reportedTargets.Add($"{comp.Id}|{comp.NvPath}|moved"))
                    Log.Warn($"[nvram] {comp.Id} {comp.Rom}: not prepared at {comp.NvPath} - competition {elsewhere.CompetitionId}'s score file for this ROM is no longer at {elsewhere.NvPath} and must be settled first");
                continue;
            }
            // never the "original" of a new entry: a file that is, or can't be told from, the competition file of an
            // entry that was never restored (a copy of the table's folder, or a table that turned up again)
            if (HeldElsewhere(entries, comp) is { } held)
            {
                if (_reportedTargets.Add($"{comp.Id}|{comp.NvPath}|{held}")) Log.Warn($"[nvram] {comp.Id} {comp.Rom}: not prepared at {comp.NvPath} - {held}");
                continue;
            }
            if (!mayTouch(comp.NvPath)) continue;
            if (TargetCheck?.Invoke(comp) is { } refused)
            {
                // not a journal state: the next pass asks again (e.g. once the settings are fixed and PinBot restarted)
                if (_reportedTargets.Add($"{comp.Id}|{comp.NvPath}|{refused}")) Log.Warn($"[nvram] {comp.Id} {comp.Rom}: not prepared - {refused}");
                continue;
            }
            Prepare(comp);
        }
    }

    /// <summary>
    /// A table that moved while its competition file was in place (its folder renamed, or moved with its own pinmame
    /// folder): the entry goes with the file, so the player's own scores go back beside the table where it now is.
    /// Only when the entry's file is gone from a drive that is there, this competition is now mapped to another file
    /// of the same ROM that no entry holds, and that file is recognisably this entry's. A file that is there but
    /// can't be recognised stops automation for the entry (every copy kept); it is never taken as a new original.
    /// </summary>
    void FollowMoved(List<JournalEntry> entries, IReadOnlyList<LocalCompetition> competitions)
    {
        var now = utcNow();
        foreach (var e in entries)
        {
            // also an entry given up on earlier (NeedsRecovery or Kept because its file could not be found): what PinBot
            // knows about the tables may have been out of date then, so it is looked for again at every pass, for good
            if (!e.Lost && e.State is not (CompState.BackedUp or CompState.Ready or CompState.PendingRestore or CompState.Restoring)) continue;
            var was = e.Lost ? e.LostFrom!.Value : e.State;
            if (File.Exists(e.NvPath))
            {
                if (e.Lost && IsFileOf(e, e.NvPath, was)) Resume(e, was, $"its score file is back at {e.NvPath}");
                continue;
            }
            if (Path.GetPathRoot(Path.GetFullPath(e.NvPath)) is not { Length: > 0 } drive || !Directory.Exists(drive)) continue;
            // where this ROM's score files are now: where its competition is mapped, and where the tables are (which
            // still says it once the competition has ended and is no longer listed). Never a file that was there
            // beside this one while this one was in its place.
            var known = WhereNow?.Invoke(e.Rom);
            var free = competitions.Where(c => c.Id == e.CompetitionId && SameRom(c.Rom, e.Rom)).Select(c => c.NvPath).Concat(known ?? [])
                .Where(p => !SamePath(p, e.NvPath) && File.Exists(p) && !entries.Any(x => x.Blocking && SamePath(x.NvPath, p)))
                .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(p => !e.Others.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();
            string from = e.NvPath;
            var fits = free.Where(p => IsFileOf(e, p, was)).ToList();
            if (fits.Count == 1)
            {
                e.NvPath = fits[0];
                e.History.Add($"{now:O} moved with its table: {from} -> {e.NvPath}");
                if (e.Lost) Resume(e, was, $"its score file was found at {e.NvPath}"); else Save(e);
                Log.Info($"[nvram] {e.CompetitionId} {e.Rom}: the score file moved with its table, from {from} to {e.NvPath}; your own scores go back there");
                continue;
            }
            if (e.State == CompState.Kept) continue;
            bool over = !competitions.Any(c => c.Id == e.CompetitionId && now < c.EffectiveEndUtc);
            string table = competitions.FirstOrDefault(c => c.Id == e.CompetitionId)?.Table is { Length: > 0 } t ? $"{t} ({e.Rom})" : e.Rom;
            if (e.Lost)
            {
                // not found while its competition ran; that is over now: closed, so nothing else waits on it
                if (over) Keep(e, table, from);
                continue;
            }
            // only the file is gone, its folder is still there (the player deleted it to reset the scores): nothing
            // moved, and the player's own scores go back there when the competition ends
            if (!Gone(e)) continue;
            if (free.Count > 0)
            {
                e.LostFrom = e.State;
                Transition(e, CompState.NeedsRecovery, $"the score file of {table} is no longer at {from}, and the file at {string.Join(" or ", free)} is not certainly " +
                                                       $"the one PinBot prepared, so nothing was changed. Your own high scores from before are kept in {e.BackupPath}");
            }
            // Nothing says where it went. While its competition runs it waits (the table may yet be found, or come
            // back). Once that has ended and the tables here are known, the table is gone from this PC.
            else if (known is not null && over) Keep(e, table, from);
        }
    }

    /// <summary>Where the player's own scores are put, by name, when their table is gone from this PC.</summary>
    public string KeptDir => Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + "-kept";

    /// <summary>
    /// The table is gone and its competition is over: the entry is closed. The player's own scores are copied, under a
    /// name that says what they are, to a folder of PinBot's own (the verified backup in the journal stays as well).
    /// Nothing waits on the entry any more; should its file turn up, it is taken up again and restored.
    /// </summary>
    void Keep(JournalEntry e, string table, string from)
    {
        var backup = File.Exists(e.BackupPath) ? File.ReadAllBytes(e.BackupPath) : null;
        if (backup is null || HighScoreReader.Sha256(backup) != e.OriginalSha256)
        {
            e.LostFrom = null;
            Transition(e, CompState.NeedsRecovery, $"the score file of {table} is no longer at {from}, and the backup is missing or its checksum does not match the journal");
            return;
        }
        Directory.CreateDirectory(KeptDir);
        string name = $"{Sanitize(e.Rom)} - your scores before competition {Sanitize(e.CompetitionId)}";
        string copy = Path.Combine(KeptDir, name + ".nv");
        for (int i = 2; File.Exists(copy) && LiveSha(copy) != e.OriginalSha256; i++) copy = Path.Combine(KeptDir, $"{name} ({i}).nv");
        if (!File.Exists(copy)) WriteDurable(copy, backup, atomic: true);
        e.LostFrom ??= e.State;
        e.KeptCopy = copy;
        e.Problem = null;
        Transition(e, CompState.Kept, $"{table} is no longer on this PC (its score file was at {from}), so your own high scores from before the competition " +
                                      $"were not put back. They are kept in {copy}. If the table comes back, PinBot puts them back by itself");
    }

    /// <summary>An entry whose file was lost goes on from the state it had, now that the file is found.</summary>
    void Resume(JournalEntry e, CompState was, string note)
    {
        var readyAt = e.ReadyAtUtc;
        e.LostFrom = null;
        e.Problem = null;
        Transition(e, was, note);
        if (readyAt != e.ReadyAtUtc) { e.ReadyAtUtc = readyAt; Save(e); }
    }

    /// <summary>
    /// Notes the other score files of this ROM that are on this PC while this entry's file is in its place: whatever
    /// happens to this entry's file later, those are not it. Written only when one is new.
    /// </summary>
    void RememberOthers(JournalEntry e, List<JournalEntry> entries, IReadOnlyList<LocalCompetition> competitions)
    {
        if (!File.Exists(e.NvPath)) return;
        var seen = competitions.Where(c => SameRom(c.Rom, e.Rom)).Select(c => c.NvPath)
            .Concat(entries.Where(x => SameRom(x.Rom, e.Rom)).Select(x => x.NvPath)).Concat(WhereNow?.Invoke(e.Rom) ?? [])
            .Where(p => !SamePath(p, e.NvPath) && File.Exists(p)).Select(Path.GetFullPath)
            .Where(p => !e.Others.Contains(p, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (seen.Count == 0) return;
        e.Others.AddRange(seen);
        Save(e);
    }

    /// <summary>
    /// Why the competition's file must not be backed up as a player's own: it is the competition file of an entry of
    /// this ROM that was never restored (a copy of that table's folder), or, where that entry's own file is gone, a
    /// file that was not there before and can't be told from it. Null when it is neither.
    /// </summary>
    string? HeldElsewhere(List<JournalEntry> entries, LocalCompetition comp)
    {
        string? sha = null;
        foreach (var e in entries.Where(e => (e.Blocking || e.State == CompState.Kept) && e.CompetitionSha256 is not null && e.ReadyAtUtc is not null
                                             && SameRom(e.Rom, comp.Rom) && (e.State == CompState.Kept || !SamePath(e.NvPath, comp.NvPath))))
        {
            sha ??= LiveSha(comp.NvPath);
            if (sha is null) return null; // no file, or busy: nothing is prepared now anyway
            if (sha == e.OriginalSha256) continue;
            string kept = e.KeptCopy ?? e.BackupPath;
            switch (ClassifyAt(e, comp.NvPath))
            {
                case LiveKind.Competition:
                    // a copy of that table, made while its competition file was in place: it gets the player's own
                    // scores too when that competition is over (RestoreCopies)
                    if (e.Blocking && File.Exists(e.NvPath) && !e.Copies.Contains(Path.GetFullPath(comp.NvPath), StringComparer.OrdinalIgnoreCase))
                    {
                        e.Copies.Add(Path.GetFullPath(comp.NvPath));
                        Save(e);
                    }
                    return $"this file holds the scores of competition {e.CompetitionId} (prepared at {e.NvPath}), not a player's own. The scores from before that competition are kept in {kept}";
                case LiveKind.Unknown when (e.State == CompState.Kept || !File.Exists(e.NvPath)) && !e.Others.Contains(Path.GetFullPath(comp.NvPath), StringComparer.OrdinalIgnoreCase):
                    return $"this file can't be told from the one of competition {e.CompetitionId}, which was at {e.NvPath} and is gone from there. " +
                           $"The scores from before that competition are kept in {kept}: copy that file over this one and the table takes part again";
            }
        }
        return null;
    }

    /// <summary>
    /// The entry's own file has its original back. A copy of its competition file (the table's folder was copied while
    /// the competition ran) gets the same original, as long as it still is that competition file; its last state is
    /// kept in the journal folder. A copy that changed into something else, or is gone, is left alone.
    /// </summary>
    void RestoreCopies(JournalEntry e, List<JournalEntry> entries)
    {
        var backup = File.Exists(e.BackupPath) ? File.ReadAllBytes(e.BackupPath) : null;
        if (backup is null || HighScoreReader.Sha256(backup) != e.OriginalSha256) { e.Copies.Clear(); Save(e); return; }
        foreach (var copy in e.Copies.ToList())
        {
            if (File.Exists(copy) && Path.GetDirectoryName(copy) is { } dir && Directory.Exists(dir))
            {
                if (!mayTouch(copy)) continue; // its table runs: later
                var (live, status, _) = HighScoreReader.ReadShared(copy);
                if (status == ExtractStatus.FileLocked) continue;
                if (live is not null && !entries.Any(x => x.Blocking && SamePath(x.NvPath, copy)) && ClassifyAt(e, copy) == LiveKind.Competition)
                {
                    WriteDurable(Path.Combine(e.Dir, $"competition-final-copy-{HighScoreReader.Sha256(live)[..8]}.nv"), live, atomic: true);
                    var tmp = copy + TempSuffix;
                    WriteDurable(tmp, backup, atomic: false);
                    if (!mayTouch(copy)) { File.Delete(tmp); continue; }
                    File.Move(tmp, copy, overwrite: true);
                    Replaced?.Invoke(copy);
                    e.History.Add($"{utcNow():O} a copy of the competition file at {copy} got the original too");
                    Log.Info($"[nvram] {e.CompetitionId} {e.Rom}: {copy} was a copy of the competition file; your own scores were put there too");
                }
            }
            e.Copies.Remove(copy);
            Save(e);
        }
    }

    LiveKind ClassifyAt(JournalEntry e, string path)
    {
        string at = e.NvPath;
        e.NvPath = path;
        try { return Classify(e); }
        finally { e.NvPath = at; }
    }
    /// <summary>The entry's file is gone together with its folder, on a drive that is there: moved or removed, not just deleted.</summary>
    static bool Gone(JournalEntry e)
    {
        var full = Path.GetFullPath(e.NvPath);
        return !File.Exists(full) && Path.GetPathRoot(full) is { Length: > 0 } drive && Directory.Exists(drive)
               && (Path.GetDirectoryName(full) is not { } folder || !Directory.Exists(folder));
    }

    /// <summary>
    /// The NVRAM files of the tables on this PC that use the given ROM, as known now; null when that is not known at
    /// this moment (the tables are being read again) or at all (a command, not the running PinBot).
    /// </summary>
    public Func<string, IReadOnlyList<string>?>? WhereNow { get; set; }

    /// <summary>Whether the file at <paramref name="path"/> is what this entry's live file should be in its state.</summary>
    bool IsFileOf(JournalEntry e, string path, CompState state)
    {
        var kind = ClassifyAt(e, path);
        if (state == CompState.BackedUp) return kind != LiveKind.Unknown; // the player's own still, or swapped just before a crash
        // the competition file; or exactly the original: where a restore had begun and put it back, or where the entry
        // was given up on and the owner put it there
        return kind == LiveKind.Competition || ((state != CompState.Ready || e.Lost) && LiveSha(path) == e.OriginalSha256);
    }

    static bool SameRom(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The entry currently owning this NVRAM file, if any.</summary>
    public JournalEntry? Owner(string nvPath) =>
        LoadEntries().LastOrDefault(e => e.Blocking && SamePath(e.NvPath, nvPath));

    // ---------------- prepare ----------------

    void Prepare(LocalCompetition comp)
    {
        var map = maps.TryLoad(comp.Rom, out var why);
        var (original, status, detail) = HighScoreReader.ReadShared(comp.NvPath);
        if (original is null)
        {
            // absent original: nothing to protect, but also no verified base for a competition file - play once first
            if (status != ExtractStatus.NoFile) Log.Warn($"[nvram] {comp.Id} {comp.Rom}: deferred, {status} {detail}");
            return;
        }

        var e = new JournalEntry
        {
            CompetitionId = comp.Id,
            Rom = comp.Rom,
            NvPath = comp.NvPath,
            State = CompState.Preparing,
            Dir = Path.Combine(root, $"{utcNow():yyyyMMddTHHmmss}-{Sanitize(comp.Id)}-{Sanitize(comp.Rom)}-{Guid.NewGuid().ToString("N")[..6]}"),
        };

        var image = map?.BuildCompetitionImage(original);
        if (map is null || image is not { Ok: true })
        {
            Save(e);
            Transition(e, CompState.Refused, map is null ? $"no decoder: {why}" : $"no verified competition file: {image!.Problem}");
            return;
        }

        Save(e);
        Fault("prepare.journaled");

        // verified, read-only backup of the player's own NVRAM
        var tmp = e.BackupPath + ".tmp";
        WriteDurable(tmp, original, atomic: false);
        if (HighScoreReader.Sha256(File.ReadAllBytes(tmp)) != HighScoreReader.Sha256(original))
        {
            Transition(e, CompState.Abandoned, "backup did not verify; live file untouched");
            return;
        }
        File.Move(tmp, e.BackupPath);
        File.SetAttributes(e.BackupPath, FileAttributes.ReadOnly);
        Fault("prepare.backup-written");

        e.OriginalSha256 = HighScoreReader.Sha256(original);
        e.OriginalLength = original.Length;
        e.CompetitionSha256 = HighScoreReader.Sha256(image.Bytes!);
        e.Ladder = image.Ladder.ToList();
        Transition(e, CompState.BackedUp, $"backup verified ({original.Length} bytes)");
        Fault("prepare.backed-up");

        Swap(e, image.Bytes);
    }

    void Swap(JournalEntry e, byte[]? image)
    {
        if (image is null)
        {
            // resuming after a restart: rebuild deterministically from the verified backup
            var backup = File.ReadAllBytes(e.BackupPath);
            var map = maps.TryLoad(e.Rom, out _);
            image = HighScoreReader.Sha256(backup) == e.OriginalSha256 ? map?.BuildCompetitionImage(backup).Bytes : null;
            if (image is null || HighScoreReader.Sha256(image) != e.CompetitionSha256)
            {
                Transition(e, CompState.NeedsRecovery, "could not rebuild the competition file from the backup");
                return;
            }
        }

        var (live, status, _) = HighScoreReader.ReadShared(e.NvPath);
        if (live is null)
        {
            if (status == ExtractStatus.FileLocked) return; // defer
            Transition(e, CompState.NeedsRecovery, "NVRAM file disappeared after the backup");
            return;
        }
        if (HighScoreReader.Sha256(live) != e.OriginalSha256)
        {
            // a game was played between backup and swap: that backup is stale, start over (old files kept)
            Transition(e, CompState.Abandoned, "NVRAM changed after the backup; preparing again");
            return;
        }

        var tmp = e.NvPath + TempSuffix;
        WriteDurable(tmp, image, atomic: false);
        if (HighScoreReader.Sha256(File.ReadAllBytes(tmp)) != e.CompetitionSha256)
        {
            File.Delete(tmp);
            Transition(e, CompState.NeedsRecovery, "competition temp file did not verify");
            return;
        }
        Fault("swap.tmp-written");
        if (!mayTouch(e.NvPath)) { File.Delete(tmp); return; } // its table started: defer, live file untouched
        File.Move(tmp, e.NvPath, overwrite: true); // atomic replace on the same volume
        Replaced?.Invoke(e.NvPath);
        Fault("swap.moved");

        if (LiveSha(e.NvPath) != e.CompetitionSha256)
        {
            Transition(e, CompState.NeedsRecovery, "live file does not match the competition file after the swap");
            return;
        }
        Transition(e, CompState.Ready, $"competition file in place (ladder {string.Join("/", e.Ladder.Select(v => v.ToString("N0")))})");
    }

    // ---------------- restore ----------------

    void Restore(JournalEntry e)
    {
        var backup = File.Exists(e.BackupPath) ? File.ReadAllBytes(e.BackupPath) : null;
        if (backup is null || HighScoreReader.Sha256(backup) != e.OriginalSha256)
        {
            Transition(e, CompState.NeedsRecovery, "backup missing or its checksum does not match the journal; nothing overwritten");
            return;
        }

        // its folder is not there (a drive that is away, a folder that moved): nowhere to put it now; it waits
        var folder = Path.GetDirectoryName(Path.GetFullPath(e.NvPath));
        if (folder is null || !Directory.Exists(folder))
        {
            if (_reportedTargets.Add($"{e.CompetitionId}|{e.NvPath}|no folder"))
                Log.Warn($"[nvram] {e.CompetitionId} {e.Rom}: your own high scores can't be put back yet, {folder} is not there. They are kept in {e.BackupPath}");
            return;
        }
        var (live, status, _) = HighScoreReader.ReadShared(e.NvPath);
        if (status == ExtractStatus.FileLocked) return; // defer

        Transition(e, CompState.Restoring, "restoring the original");
        Fault("restore.journaled");

        if (live != null) WriteDurable(Path.Combine(e.Dir, "competition-final.nv"), live, atomic: true); // keep the competition's last state

        var tmp = e.NvPath + TempSuffix;
        WriteDurable(tmp, backup, atomic: false);
        if (HighScoreReader.Sha256(File.ReadAllBytes(tmp)) != e.OriginalSha256)
        {
            File.Delete(tmp);
            Transition(e, CompState.PendingRestore, "restore temp file did not verify; will retry");
            return;
        }
        Fault("restore.tmp-written");
        if (!mayTouch(e.NvPath)) { File.Delete(tmp); Transition(e, CompState.PendingRestore, "its table started; will retry"); return; }
        File.Move(tmp, e.NvPath, overwrite: true);
        Replaced?.Invoke(e.NvPath);
        Fault("restore.moved");

        if (LiveSha(e.NvPath) != e.OriginalSha256)
        {
            Transition(e, CompState.NeedsRecovery, "live file does not match the backup after restore; backup kept");
            return;
        }
        Transition(e, CompState.Restored, "original restored byte-for-byte");
    }

    // ---------------- recovery ----------------

    /// <summary>
    /// Reconciles steps interrupted by a crash or power loss, using the journal and the live file's hash.
    /// Never writes the live NVRAM file; only the journal and stale temp files.
    /// </summary>
    void RecoverLocked()
    {
        var (entries, unreadable) = LoadAll();
        foreach (var u in unreadable.Where(_reportedUnreadable.Add))
            Log.Error($"[nvram] unreadable journal, left untouched for manual recovery: {u}");

        foreach (var e in entries.Where(e => !e.Finished && e.State != CompState.NeedsRecovery))
        {
            var tmp = e.NvPath + TempSuffix;
            if (File.Exists(tmp)) File.Delete(tmp);
            var backupTmp = e.BackupPath + ".tmp";
            if (File.Exists(backupTmp)) File.Delete(backupTmp);

            switch (e.State)
            {
                case CompState.Preparing:
                    Transition(e, CompState.Abandoned, "interrupted before the backup completed; live file untouched");
                    break;
                case CompState.BackedUp:
                    switch (Classify(e))
                    {
                        case LiveKind.Competition:
                            Transition(e, CompState.Ready, "swap had completed before the interruption");
                            break;
                        case LiveKind.Unknown when !File.Exists(e.NvPath):
                            break; // gone from its place: the next pass looks where it went (FollowMoved), or says so
                        case LiveKind.Unknown:
                            Transition(e, CompState.NeedsRecovery, "after an interruption the live file is neither the player's file nor the competition file");
                            break;
                        // Original (possibly played on since the backup): the swap retries, and Swap() re-prepares if it changed
                    }
                    break;
                case CompState.Restoring:
                {
                    var backupOk = File.Exists(e.BackupPath) && HighScoreReader.Sha256(File.ReadAllBytes(e.BackupPath)) == e.OriginalSha256;
                    if (!backupOk) Transition(e, CompState.NeedsRecovery, "backup missing or changed; nothing overwritten");
                    else if (LiveSha(e.NvPath) == e.OriginalSha256) Transition(e, CompState.Restored, "restore had completed before the interruption");
                    else Transition(e, CompState.PendingRestore, "restore interrupted; will retry");
                    break;
                }
            }
        }
    }

    enum LiveKind { Original, Competition, Unknown }

    /// <summary>
    /// Is the live file the player's own NVRAM or the competition file, possibly with games played on it since?
    /// Exact hashes first; otherwise by content: a competition file's main table holds ladder values, while the
    /// player's file holds their own (initials, score) pairs, which the competition file never contains.
    /// </summary>
    LiveKind Classify(JournalEntry e)
    {
        var (live, _, _) = HighScoreReader.ReadShared(e.NvPath);
        if (live is null) return LiveKind.Unknown;
        var sha = HighScoreReader.Sha256(live);
        if (sha == e.OriginalSha256) return LiveKind.Original;
        if (sha == e.CompetitionSha256) return LiveKind.Competition;

        var map = maps.TryLoad(e.Rom, out _);
        if (map is null || !File.Exists(e.BackupPath)) return LiveKind.Unknown;
        var now = HighScoreReader.Extract(map, live);
        var orig = HighScoreReader.Extract(map, File.ReadAllBytes(e.BackupPath));
        if (!now.Ok || !orig.Ok) return LiveKind.Unknown;

        var ladder = e.Ladder.ToHashSet();
        var personal = orig.Entries.Where(x => x.IsHighScore && x.Score is > 0 && !ladder.Contains(x.Score!.Value))
            .Select(x => (x.RawInitials, x.Score)).ToHashSet();
        var main = now.Entries.Where(x => x.IsHighScore && x.Score is > 0).ToList();
        bool hasLadder = main.Any(x => ladder.Contains(x.Score!.Value));
        bool hasPersonal = main.Any(x => personal.Contains((x.RawInitials, x.Score)));
        return (hasLadder, hasPersonal) switch
        {
            (true, false) => LiveKind.Competition,
            (false, true) => LiveKind.Original,
            _ => LiveKind.Unknown,
        };
    }

    // ---------------- helpers ----------------

    static string? LiveSha(string path)
    {
        var (bytes, _, _) = HighScoreReader.ReadShared(path);
        return bytes is null ? null : HighScoreReader.Sha256(bytes);
    }

    /// <summary>Writes and flushes to disk; atomic=true replaces the target via a temp file + rename.</summary>
    static void WriteDurable(string path, byte[] data, bool atomic)
    {
        var target = atomic ? path + ".tmp" : path;
        using (var fs = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(data);
            fs.Flush(flushToDisk: true);
        }
        if (atomic) File.Move(target, path, overwrite: true);
    }

    static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    static string Sanitize(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_'));
}
