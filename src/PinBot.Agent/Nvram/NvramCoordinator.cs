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
    /// <summary>
    /// Which file this entry's score file is (<see cref="FileIdentity"/>), as last seen at its place: how it is known
    /// again after its table moved. Null where the drive gives files no lasting identity.
    /// </summary>
    public string? FileKey { get; set; }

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

    /// <summary>Whether the drive or share of a path is there now (tests take one away).</summary>
    public Func<string, bool> DriveThere { get; init; } = path => Path.GetPathRoot(Path.GetFullPath(path)) is { Length: > 0 } drive && Directory.Exists(drive);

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
            // the file at its place is this entry's file: which file that is, is noted for the day it moves
            if (FileIdentity.Of(e.NvPath) is { } key && key != e.FileKey) { e.FileKey = key; Save(e); }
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

        foreach (var e in entries.Where(e => e.State is CompState.Restored or CompState.Kept && e.Copies.Count > 0)) RestoreCopies(e, entries);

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
    /// Only when the entry's file is gone from a drive that is there, and a file of the same ROM that no entry holds
    /// is certainly this entry's: the very file PinBot put there (<see cref="FileIdentity"/>: it keeps its number when
    /// it moves on its drive, and a copy never has it), or byte for byte the player's original. Nothing else is ever
    /// followed: when it is not certain, nothing is written, the original stays kept, and the owner is told.
    /// </summary>
    void FollowMoved(List<JournalEntry> entries, IReadOnlyList<LocalCompetition> competitions)
    {
        var now = utcNow();
        foreach (var e in entries)
        {
            AdoptOldLoss(e);
            // also an entry given up on earlier (NeedsRecovery or Kept because its file could not be found): what PinBot
            // knows about the tables may have been out of date then, so it is looked for again at every pass, for good
            if (!e.Lost && e.State is not (CompState.BackedUp or CompState.Ready or CompState.PendingRestore or CompState.Restoring)) continue;
            var was = e.Lost ? e.LostFrom!.Value : e.State;
            bool over = !competitions.Any(c => c.Id == e.CompetitionId && now < c.EffectiveEndUtc);
            string table = competitions.FirstOrDefault(c => c.Id == e.CompetitionId)?.Table is { Length: > 0 } t ? $"{t} ({e.Rom})" : e.Rom;
            var known = WhereNow?.Invoke(e.Rom);
            // a later competition holds this path now: whatever is there is that competition's, never this entry's
            bool heldByOther = entries.Any(x => x != e && x.Blocking && SamePath(x.NvPath, e.NvPath));
            if (File.Exists(e.NvPath))
            {
                if (!e.Lost || heldByOther) continue;
                if (IsFileOf(e, e.NvPath, was)) Resume(e, was, $"its score file is back at {e.NvPath}");
                // another file is at its place now, and its competition is over: closed, so this path is not held for good
                else if (e.State == CompState.NeedsRecovery && over && known is not null) Keep(e, table, e.NvPath, [e.NvPath]);
                continue;
            }
            if (Path.GetPathRoot(Path.GetFullPath(e.NvPath)) is not { Length: > 0 } drive || !Directory.Exists(drive)) continue;
            // where this ROM's score files are now: where its competition is mapped, and where the tables are (which
            // still says it once the competition has ended and is no longer listed). Never a file that was there
            // beside this one while this one was in its place.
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
            if (e.Lost)
            {
                // its folder is there again, without a score file, and the competition file had been in place: as when
                // the file alone was deleted, the player's own scores go back there
                if (!Gone(e) && !heldByOther && was != CompState.BackedUp) { Resume(e, was, $"its folder is there again; your own scores go back to {e.NvPath}"); continue; }
                // not found while its competition ran; that is over now and the tables here are known: closed, so
                // nothing else waits on it
                if (e.State != CompState.Kept && over && known is not null) Keep(e, table, from, free);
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
            else if (known is not null && over) Keep(e, table, from, free);
        }
    }

    /// <summary>
    /// An entry an earlier PinBot stopped on (NeedsRecovery, with nothing written down about why) whose score file is
    /// not at its place and whose backup is whole: it lost its file. It is looked for like any other lost entry, from
    /// the state its history says it had, so it is found again or closed, and never holds its table for good.
    /// </summary>
    void AdoptOldLoss(JournalEntry e)
    {
        if (e.State != CompState.NeedsRecovery || e.LostFrom is not null || File.Exists(e.NvPath)) return;
        if (e.History.Count == 0 || e.OriginalSha256 is null || !File.Exists(e.BackupPath)) return;
        var last = e.History[^1];
        int arrow = last.IndexOf(" -> NeedsRecovery:", StringComparison.Ordinal);
        if (arrow < 0 || !Enum.TryParse<CompState>(last[..arrow].Split(' ')[^1], out var from)) return;
        if (from is not (CompState.BackedUp or CompState.Ready or CompState.PendingRestore)) return;
        if (HighScoreReader.Sha256(File.ReadAllBytes(e.BackupPath)) != e.OriginalSha256) return;
        e.LostFrom = from;
        e.History.Add($"{utcNow():O} its score file is not at its place: looked for again");
        Save(e);
    }

    /// <summary>Where the player's own scores are put, by name, when their table is gone from this PC.</summary>
    public string KeptDir => Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + "-kept";

    /// <summary>
    /// The table is gone and its competition is over: the entry is closed. The player's own scores are copied, under a
    /// name that says what they are, to a folder of PinBot's own (the verified backup in the journal stays as well).
    /// Nothing waits on the entry any more; should its file turn up, it is taken up again and restored.
    /// </summary>
    void Keep(JournalEntry e, string table, string from, IReadOnlyList<string> notCertain)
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
        Transition(e, CompState.Kept, notCertain.Count > 0
            ? $"the score file of {table} is no longer the one PinBot prepared at {from}, and the file at {string.Join(" or ", notCertain)} is not certainly it, " +
              $"so nothing was changed. Your own high scores from before the competition are kept in {copy}: to have them back, copy that file over the table's score file"
            : $"{table} is no longer on this PC (its score file was at {from}), so your own high scores from before the competition " +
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
    /// Why the competition's file must not be backed up as a player's own, or null when nothing speaks against it.
    /// While an entry of this ROM has not given its original back (or was closed because its table was gone), a file
    /// elsewhere is refused when it is that entry's very file, when it holds scores a competition file starts with
    /// (a copy of that table's folder, played on or not), or, where that entry's own file is gone, when it was not
    /// there before and can't be told from it. A copy that still waits for the original of a finished entry is refused
    /// too. Exactly the player's original always passes: that is the way out, and every message names the file to copy.
    /// </summary>
    string? HeldElsewhere(List<JournalEntry> entries, LocalCompetition comp)
    {
        string here = Path.GetFullPath(comp.NvPath);
        string? sha = null;
        foreach (var e in entries.Where(e => (e.Blocking || (e.State == CompState.Kept && e.LostFrom is not null)) && e.CompetitionSha256 is not null && e.ReadyAtUtc is not null
                                             && SameRom(e.Rom, comp.Rom) && (e.State == CompState.Kept || !SamePath(e.NvPath, comp.NvPath))))
        {
            sha ??= LiveSha(comp.NvPath);
            if (sha is null) return null; // no file, or busy: nothing is prepared now anyway
            if (sha == e.OriginalSha256) continue;
            string kept = e.KeptCopy ?? e.BackupPath;
            string wayOut = $"The scores from before that competition are kept in {kept}: copy that file over this one and the table takes part again";
            if (e.FileKey is not null && FileIdentity.Of(comp.NvPath) == e.FileKey)
                return $"this is the score file of competition {e.CompetitionId} (prepared at {e.NvPath}), not a player's own. {wayOut}";
            var kind = ClassifyAt(e, comp.NvPath, out bool hasLadder);
            if (kind == LiveKind.Competition || hasLadder)
            {
                // a copy of that table, made while its competition file was in place: it gets the player's own
                // scores too when that competition is over (RestoreCopies), if it still is that file then
                if (e.Blocking && File.Exists(e.NvPath) && !e.Copies.Contains(here, StringComparer.OrdinalIgnoreCase))
                {
                    e.Copies.Add(here);
                    Save(e);
                }
                return $"this file holds scores of competition {e.CompetitionId} (prepared at {e.NvPath}), not only a player's own. {wayOut}";
            }
            if (kind == LiveKind.Unknown && (e.State == CompState.Kept || !File.Exists(e.NvPath)) && !e.Others.Contains(here, StringComparer.OrdinalIgnoreCase))
                return $"this file can't be told from the one of competition {e.CompetitionId}, which was at {e.NvPath} and is gone from there. {wayOut}";
        }
        // a copy that could not get the original yet (its drive was away, or it is not certainly that competition's file)
        if (entries.FirstOrDefault(e => e.Finished && e.Copies.Contains(here, StringComparer.OrdinalIgnoreCase)) is { } waiting)
        {
            if (LiveSha(comp.NvPath) is { } now && now == waiting.OriginalSha256) return null; // RestoreCopies forgets it at the next pass
            return $"this file is a copy of the score file of competition {waiting.CompetitionId} and has not got your own scores back yet. " +
                   $"They are kept in {waiting.KeptCopy ?? waiting.BackupPath}: copy that file over this one and the table takes part again";
        }
        return null;
    }

    /// <summary>
    /// The entry's own file has its original back (or the entry was closed because its table is gone). A copy of its
    /// competition file (the table's folder was copied while the competition ran) gets the same original when it
    /// certainly still is that competition file; its last state is kept in the journal folder.
    /// A copy is forgotten only once it is dealt with: it got the original, already is the original, holds none of the
    /// competition's scores any more, or is gone from a drive that is there. One on a drive that is away is
    /// remembered until the drive is back. One that holds competition scores beside others is not certainly that
    /// file: nothing is written, and it stays refused until its owner copies the kept file over it.
    /// </summary>
    void RestoreCopies(JournalEntry e, List<JournalEntry> entries)
    {
        var backup = File.Exists(e.BackupPath) ? File.ReadAllBytes(e.BackupPath) : null;
        if (backup is null || HighScoreReader.Sha256(backup) != e.OriginalSha256) return; // nothing to give: the copies stay refused
        foreach (var copy in e.Copies.ToList())
        {
            if (!DriveThere(copy)) continue; // away: remembered until it is back
            if (File.Exists(copy))
            {
                if (!mayTouch(copy)) continue; // its table runs: later
                var (live, status, _) = HighScoreReader.ReadShared(copy);
                if (live is null) { if (status == ExtractStatus.NoFile) Forget(e, copy); continue; }
                if (entries.Any(x => x.Blocking && SamePath(x.NvPath, copy))) continue; // another competition's now: looked at when that is over
                if (HighScoreReader.Sha256(live) != e.OriginalSha256)
                {
                    var kind = ClassifyAt(e, copy, out bool hasLadder);
                    if (kind != LiveKind.Competition && hasLadder)
                    {
                        if (_reportedTargets.Add($"{e.CompetitionId}|{copy}|copy not certain"))
                            Log.Warn($"[nvram] {e.CompetitionId} {e.Rom}: {copy} holds scores of that competition beside others, so nothing was changed there. " +
                                     $"Your own scores from before are kept in {e.KeptCopy ?? e.BackupPath}: copy that file over it and the table takes part again");
                        continue;
                    }
                    if (kind == LiveKind.Competition)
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
            }
            Forget(e, copy);
        }
    }

    void Forget(JournalEntry e, string copy)
    {
        e.Copies.Remove(copy);
        Save(e);
    }

    LiveKind ClassifyAt(JournalEntry e, string path) => ClassifyAt(e, path, out _);

    LiveKind ClassifyAt(JournalEntry e, string path, out bool hasLadder)
    {
        string at = e.NvPath;
        e.NvPath = path;
        try { return Classify(e, out hasLadder); }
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
        // the very file: what it holds by now does not matter, and no copy and no later competition's file is it
        if (e.FileKey is not null && FileIdentity.Of(path) == e.FileKey) return true;
        // or exactly the original: not swapped yet, or a restore had begun and put it back, or the entry was given up
        // on and the owner put it there. Writing the original over itself loses nothing.
        return (state != CompState.Ready || e.Lost) && LiveSha(path) == e.OriginalSha256;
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
        e.FileKey = FileIdentity.Of(e.NvPath);
        Transition(e, CompState.BackedUp, $"backup verified ({original.Length} bytes)");
        // An entry closed because its table was gone (Kept) ends here for good: a new competition now holds its
        // place, or the player's file here is exactly the original it kept. It is never taken up again, so it can
        // never put its old original over this competition's file. Its kept file stays.
        foreach (var k in LoadEntries().Where(k => k.State == CompState.Kept && k.LostFrom is not null && SameRom(k.Rom, e.Rom)
                                                   && (SamePath(k.NvPath, e.NvPath) || k.OriginalSha256 == e.OriginalSha256)))
        {
            k.LostFrom = null;
            k.History.Add($"{utcNow():O} closed for good: competition {e.CompetitionId} was prepared at {e.NvPath}");
            Save(k);
        }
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
        // The rename below makes this very file the live one. Which file it is, is written down first: stopped right
        // after the rename, PinBot still knows the file it put there, also when its table has moved by the next start.
        // (Stopped before the rename, the file at its place is the original, and that is noted at the next pass.)
        if (FileIdentity.Of(tmp) is { } key && key != e.FileKey) { e.FileKey = key; Save(e); }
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
        e.FileKey = FileIdentity.Of(e.NvPath);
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
    LiveKind Classify(JournalEntry e) => Classify(e, out _);

    /// <summary><paramref name="hasLadder"/>: the file holds a score PinBot's competition file starts with, whatever else it holds.</summary>
    LiveKind Classify(JournalEntry e, out bool hasLadder)
    {
        hasLadder = false;
        var (live, _, _) = HighScoreReader.ReadShared(e.NvPath);
        if (live is null) return LiveKind.Unknown;
        var sha = HighScoreReader.Sha256(live);
        if (sha == e.OriginalSha256) return LiveKind.Original;
        if (sha == e.CompetitionSha256) { hasLadder = true; return LiveKind.Competition; }

        var map = maps.TryLoad(e.Rom, out _);
        if (map is null || !File.Exists(e.BackupPath)) return LiveKind.Unknown;
        var now = HighScoreReader.Extract(map, live);
        var orig = HighScoreReader.Extract(map, File.ReadAllBytes(e.BackupPath));
        if (!now.Ok || !orig.Ok) return LiveKind.Unknown;

        var ladder = e.Ladder.ToHashSet();
        var personal = orig.Entries.Where(x => x.IsHighScore && x.Score is > 0 && !ladder.Contains(x.Score!.Value))
            .Select(x => (x.RawInitials, x.Score)).ToHashSet();
        var main = now.Entries.Where(x => x.IsHighScore && x.Score is > 0).ToList();
        hasLadder = main.Any(x => ladder.Contains(x.Score!.Value));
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
