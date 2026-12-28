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

    /// <summary>
    /// Which file this entry's score file is (<see cref="FileIdentity"/>), as last seen at its place: how it is known
    /// again after its table moved. Null where the drive gives files no lasting identity.
    /// </summary>
    public string? FileKey { get; set; }

    /// <summary>
    /// Which file the player's own scores are being put back with, written down just before it is renamed into place: when
    /// that is the file there, they are back, whatever games were played on it since. Null before and after a restore.
    /// </summary>
    public string? PutBackKey { get; set; }

    [JsonIgnore] public string Dir { get; set; } = "";
    [JsonIgnore] public bool Lost => LostFrom is not null && State is CompState.NeedsRecovery or CompState.Kept;
    [JsonIgnore] public bool Finished => State is CompState.Restored or CompState.Abandoned or CompState.Refused or CompState.Kept;
    [JsonIgnore] public bool Blocking => !Finished; // includes NeedsRecovery: never prepare that path again automatically
    [JsonIgnore] public string BackupPath => Path.Combine(Dir, "original.nv");
}

/// <summary>Settled: done, or there is nothing to set. Waits: for something PinBot hears of (a competition, a VPX). Retry: soon, by the clock.</summary>
public enum VolumeResult { Settled, Waits, Retry }

/// <summary>Thrown by fault-injection hooks in tests to simulate the process dying at a precise step.</summary>
public sealed class SimulatedCrash(string point) : Exception($"simulated crash at {point}");

/// <summary>
/// Owns the competition NVRAM lifecycle: verified backup, atomic swap to a ladder-seeded competition file,
/// retention for the whole competition, idle-only byte-for-byte restoration, and journal-driven crash recovery.
///
/// Safety rules: the journal is written before the live file changes; the live file is only ever replaced by an
/// atomic rename of a verified temp file in the same folder, so it is always either the original or the competition
/// file; nothing touches a live file while an emulator may be using it (mayTouch: no VPX is open, or the file was
/// saved a moment ago by the only one that is; checked again just before the rename); a backup is never overwritten
/// or deleted;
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
        var (was, problem, readyAt) = (e.State, e.Problem, e.ReadyAtUtc);
        e.History.Add($"{utcNow():O} {e.State} -> {to}: {note}");
        e.State = to;
        if (to is CompState.NeedsRecovery or CompState.Refused) e.Problem = note;
        if (to == CompState.Ready) e.ReadyAtUtc = utcNow();
        if (to is CompState.Restoring or CompState.Restored) e.PutBackKey = null;
        try { Save(e); }
        catch
        {
            // not on disk, so not so: the rest of the pass goes by what the journal says
            (e.State, e.Problem, e.ReadyAtUtc) = (was, problem, readyAt);
            e.History.RemoveAt(e.History.Count - 1);
            throw;
        }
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

    /// <summary>The last pass left work that no event will bring up again: the next pass should come soon, by the clock.</summary>
    public bool RetrySoon { get; private set; }

    /// <summary>The entries something failed for in this pass: nothing more is done with them until the next.</summary>
    readonly HashSet<string> _stopped = [];

    void Try(JournalEntry e, Action work)
    {
        if (!_stopped.Contains(e.Dir) && !Try($"{e.CompetitionId} {e.Rom} at {e.NvPath}", work)) _stopped.Add(e.Dir);
    }

    /// <summary>
    /// Work on one file. When it can't be done now (the file is read-only, its folder may not be written, the disk is
    /// full), that is said once and tried again soon, and the other files go on.
    /// </summary>
    bool Try(string file, Action work)
    {
        try { work(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RetrySoon = true;
            if (_reportedTargets.Add($"{file}|{ex.Message}")) Log.Warn($"[nvram] {file}: can't be changed now, tried again every minute: {ex.Message}");
            return false;
        }
    }

    void TickLocked(IReadOnlyList<LocalCompetition> competitions)
    {
        RetrySoon = false;
        _stopped.Clear();
        var known = LoadEntries();
        foreach (var e in known) Try(e, () => FollowMoved(e, known, competitions));
        RecoverLocked();
        var now = utcNow();
        var entries = LoadEntries();

        foreach (var e in entries.Where(e => e.State is CompState.BackedUp or CompState.Ready or CompState.PendingRestore))
            Try(e, () => Advance(e, entries, competitions, now));

        foreach (var comp in competitions.Where(c => c.IsActive(now)))
            Try($"{comp.Id} {comp.Rom} at {comp.NvPath}", () => PrepareIfDue(comp, entries));
    }

    /// <summary>The next step for the file of an entry: it stays, or is swapped in, or put back.</summary>
    void Advance(JournalEntry e, List<JournalEntry> entries, IReadOnlyList<LocalCompetition> competitions, DateTime now)
    {
        // its competition, also when that is still mapped to where the table was before it moved (no word from the
        // server since): a file that was followed is not taken to be without a competition, and restored early
        var comp = competitions.FirstOrDefault(c => c.Id == e.CompetitionId && SamePath(c.NvPath, e.NvPath))
                   ?? competitions.FirstOrDefault(c => c.Id == e.CompetitionId && SameRom(c.Rom, e.Rom) && !File.Exists(c.NvPath));
        bool over = comp is null || now >= comp.EffectiveEndUtc;
        // its file is not at its place and the tables are being read again: where it went is not known yet, so
        // nothing is decided in this pass (not that its competition is over, and not where its scores go back)
        if (!File.Exists(e.NvPath) && WhereNow is not null && WhereNow(e.Rom) is null) { RetrySoon = true; return; }
        RememberOthers(e, entries, competitions);
        NoteFile(e);
        if (e.State == CompState.Ready && over) Transition(e, CompState.PendingRestore, "competition ended");
        if (e.State == CompState.BackedUp && over)
        {
            // never swapped (Recover has already promoted a completed swap to Ready): the live file is the player's own
            if (Classify(e) == LiveKind.Original) Transition(e, CompState.Restored, "competition ended before the swap; live file is the player's own");
            else Transition(e, CompState.NeedsRecovery, "competition ended before the swap but the live file cannot be identified");
            return;
        }
        if (!mayTouch(e.NvPath)) return;
        if (e.State == CompState.BackedUp) Swap(e, image: null);
        else if (e.State == CompState.PendingRestore) Restore(e);
    }

    /// <summary>Prepares an active competition's file, unless something still speaks against it.</summary>
    void PrepareIfDue(LocalCompetition comp, List<JournalEntry> entries)
    {
        var mine = entries.Where(e => e.CompetitionId == comp.Id && SamePath(e.NvPath, comp.NvPath)).ToList();
        if (mine.Any(e => e.Blocking || e.State == CompState.Refused)) return;
        if (entries.Any(e => e.Blocking && e.CompetitionId != comp.Id && SamePath(e.NvPath, comp.NvPath)))
            return; // an earlier competition still owns this file: wait until it is restored
        // a competition (this one or an earlier one) still holds a file of this ROM whose folder is no longer
        // where it was: this file may be that one, moved with its table, with competition scores in it. It is
        // never backed up as a second "original": FollowMoved takes it over and restores it, or says why not.
        if (entries.FirstOrDefault(e => e.Blocking && SameRom(e.Rom, comp.Rom) && !SamePath(e.NvPath, comp.NvPath) && !File.Exists(e.NvPath) && (Gone(e) || e.Lost)) is { } elsewhere)
        {
            if (_reportedTargets.Add($"{comp.Id}|{comp.NvPath}|moved"))
                Log.Warn($"[nvram] {comp.Id} {comp.Rom}: not prepared at {comp.NvPath} - competition {elsewhere.CompetitionId}'s score file for this ROM is no longer at {elsewhere.NvPath} and must be settled first");
            return;
        }
        // never the "original" of a new entry: a file that is, or can't be told from, the competition file of an
        // entry that was never restored (a copy of the table's folder, or a table that turned up again)
        if (NotCertainlyOwn(entries, comp) is { } held)
        {
            if (_reportedTargets.Add($"{comp.Id}|{comp.NvPath}|{held}")) Log.Warn($"[nvram] {comp.Id} {comp.Rom}: not prepared at {comp.NvPath} - {held}");
            return;
        }
        if (!mayTouch(comp.NvPath)) return;
        if (TargetCheck?.Invoke(comp) is { } refused)
        {
            // not a journal state: the next pass asks again (e.g. once the settings are fixed and PinBot restarted)
            if (_reportedTargets.Add($"{comp.Id}|{comp.NvPath}|{refused}")) Log.Warn($"[nvram] {comp.Id} {comp.Rom}: not prepared - {refused}");
            return;
        }
        Prepare(comp);
    }

    /// <summary>
    /// A table that moved while its competition file was in place (its folder renamed, or moved with its own pinmame
    /// folder): the entry goes with the file, so the player's own scores go back beside the table where it now is.
    /// Only when the entry's file is gone from a drive that is there, and a file of the same ROM that no entry holds
    /// is certainly this entry's: the very file PinBot put there (<see cref="FileIdentity"/>: it keeps its number when
    /// it moves on its drive, and a copy never has it), or byte for byte the player's original. Nothing else is ever
    /// followed: when it is not certain, nothing is written, the original stays kept, and the owner is told.
    /// </summary>
    void FollowMoved(JournalEntry e, List<JournalEntry> entries, IReadOnlyList<LocalCompetition> competitions)
    {
        var now = utcNow();
        AdoptOldLoss(e);
        // also an entry given up on earlier (NeedsRecovery or Kept because its file could not be found): what PinBot
        // knows about the tables may have been out of date then, so it is looked for again at every pass, for good
        if (!e.Lost && e.State is not (CompState.BackedUp or CompState.Ready or CompState.PendingRestore or CompState.Restoring)) return;
        var was = e.Lost ? e.LostFrom!.Value : e.State;
        bool over = !competitions.Any(c => c.Id == e.CompetitionId && now < c.EffectiveEndUtc);
        string table = competitions.FirstOrDefault(c => c.Id == e.CompetitionId)?.Table is { Length: > 0 } t ? $"{t} ({e.Rom})" : e.Rom;
        var known = WhereNow?.Invoke(e.Rom);
        // a later competition holds this path now: whatever is there is that competition's, never this entry's
        bool heldByOther = entries.Any(x => x != e && x.Blocking && SamePath(x.NvPath, e.NvPath));
        if (File.Exists(e.NvPath))
        {
            if (!e.Lost || heldByOther) return;
            if (IsFileOf(e, e.NvPath, was)) Resume(e, was, $"its score file is back at {e.NvPath}");
            // another file is at its place now, and its competition is over: closed, so this path is not held for good
            else if (e.State == CompState.NeedsRecovery && over && known is not null) Keep(e, table, e.NvPath, [e.NvPath]);
            return;
        }
        if (Path.GetPathRoot(Path.GetFullPath(e.NvPath)) is not { Length: > 0 } drive || !Directory.Exists(drive)) return;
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
            try { if (e.Lost) Resume(e, was, $"its score file was found at {e.NvPath}"); else Save(e); }
            catch { e.NvPath = from; throw; } // not on disk: it is looked for again
            Log.Info($"[nvram] {e.CompetitionId} {e.Rom}: the score file moved with its table, from {from} to {e.NvPath}; your own scores go back there");
            return;
        }
        // files that may be this entry's, moved where its number does not follow (another drive, or copied and
        // deleted): of this ROM, not there before, and not byte for byte the original (which the competition
        // file never is)
        var suspects = free.Where(p => LiveSha(p) != e.OriginalSha256).ToList();
        if (e.Lost)
        {
            // its folder is there (again) without a score file, the competition file had been in place, and no
            // file has turned up that may be it: as when the file alone was deleted, the player's own scores go
            // back there
            if (!Gone(e) && !heldByOther && was != CompState.BackedUp && suspects.Count == 0 && known is not null)
            {
                Resume(e, was, $"its folder is there and no other score file of this ROM has turned up; your own scores go back to {e.NvPath}");
                return;
            }
            // not found while its competition ran; that is over now and the tables here are known: closed, so
            // nothing else waits on it
            if (e.State != CompState.Kept && over && known is not null) Keep(e, table, from, suspects);
            return;
        }
        // only the file is gone, its folder is still there, and no file of this ROM has turned up anywhere that
        // was not there before (the player deleted it to reset the scores): nothing moved, and the player's own
        // scores go back there when the competition ends. With such a file somewhere (the score file was moved
        // out of a shared folder, or copied and deleted), that file may be this one: the entry stops, below.
        if (!Gone(e) && suspects.Count == 0) return;
        if (suspects.Count > 0)
        {
            e.LostFrom = e.State;
            Transition(e, CompState.NeedsRecovery, $"the score file of {table} is no longer at {from}, and the file at {string.Join(" or ", suspects)} is not certainly " +
                                                   $"the one PinBot prepared, so nothing was changed. Your own high scores from before are kept in {e.BackupPath}");
        }
        // Nothing says where it went. While its competition runs it waits (the table may yet be found, or come
        // back). Once that has ended and the tables here are known, the table is gone from this PC.
        else if (known is not null && over) Keep(e, table, from, suspects);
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
        if (KeptFile(e) is not { } copy)
        {
            e.LostFrom = null;
            Transition(e, CompState.NeedsRecovery, $"the score file of {table} is no longer at {from}, and the backup is missing or its checksum does not match the journal");
            return;
        }
        e.LostFrom ??= e.State;
        e.Problem = null;
        string how = "To have them back: rename the table's score file if there is one (so it is not lost), then copy the kept file to its name";
        Transition(e, CompState.Kept, notCertain.Count > 0
            ? $"the score file of {table} is no longer the one PinBot prepared at {from}, and the file at {string.Join(" or ", notCertain)} is not certainly it, " +
              $"so nothing was changed. Your own high scores from before the competition are kept in {copy}. {how}"
            : $"{table} is no longer on this PC (its score file was at {from}), so your own high scores from before the competition " +
              $"were not put back. They are kept in {copy}. PinBot puts them back by itself only if that same file comes back (the table moved back on its drive). {how}");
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
    /// Which file the entry's file is, is noted by PinBot when it puts it there (Prepare, Swap). Here for an entry
    /// that has no note yet (from an earlier version): the file at its place. And for one whose noted file is no
    /// longer the one at its place, only when what is there now shows itself as PinBot's: byte for byte the original before the swap, the
    /// competition file or one that still holds its scores after it. A stranger put at its place is never noted, so
    /// it is never followed as this entry's file.
    /// </summary>
    void NoteFile(JournalEntry e)
    {
        if (FileIdentity.Of(e.NvPath) is not { } key || key == e.FileKey) return;
        var (live, _, _) = HighScoreReader.ReadShared(e.NvPath);
        if (live is null) return;
        string sha = HighScoreReader.Sha256(live);
        // an entry from a version that noted no number: the file at its own place is taken for its file, once, as that
        // version did at every pass (it may hold none of PinBot's scores any more, and could never be noted otherwise)
        bool pinBots = e.FileKey is null || (e.State == CompState.BackedUp ? sha == e.OriginalSha256 || sha == e.CompetitionSha256
            : sha == e.CompetitionSha256 || maps.TryLoad(e.Rom, out _)?.HoldsCompetitionScores(live) == true);
        if (!pinBots) return;
        e.FileKey = key;
        Save(e);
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
            .Where(p => !e.Others.Contains(p, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase)
            // a file that may be a copy of this one is never noted as another; one that an entry of its own holds is another
            .Where(p => entries.Any(x => x != e && x.Blocking && SamePath(x.NvPath, p)) || !MayBeCopyOf(e, p)).ToList();
        if (seen.Count == 0) return;
        e.Others.AddRange(seen);
        Save(e);
    }

    /// <summary>
    /// Why the competition's file is not certainly a player's own, from what the journal knows, or null. (That it
    /// does not hold competition scores is Prepare's own check, whatever the journal says.)
    /// - It is the very file of an entry that has not given its original back (a second name for it, a hard link).
    /// - An entry of this ROM has not given its original back, and this file was not there beside that entry's file
    ///   and holds one of its ladder's scores: a copy made during the competition.
    /// - An entry of this ROM lost its file (or was closed because its table was gone), and this file was not there
    ///   beside that one and does not show itself as the player's own: it may be that file, played on until none of
    ///   PinBot's scores are left in it.
    /// Exactly that entry's original always passes: that is the way out.
    /// </summary>
    string? NotCertainlyOwn(List<JournalEntry> entries, LocalCompetition comp)
    {
        string here = Path.GetFullPath(comp.NvPath);
        string? sha = null;
        foreach (var e in entries.Where(e => (e.Blocking || (e.State == CompState.Kept && e.LostFrom is not null)) && e.CompetitionSha256 is not null && e.ReadyAtUtc is not null
                                             && SameRom(e.Rom, comp.Rom) && (e.State == CompState.Kept || !SamePath(e.NvPath, comp.NvPath))))
        {
            sha ??= LiveSha(comp.NvPath);
            if (sha is null) return null; // no file, or busy: nothing is prepared now anyway
            if (sha == e.OriginalSha256) continue;
            if (e.Blocking && e.FileKey is not null && FileIdentity.Of(comp.NvPath) == e.FileKey)
                return $"this is the score file of competition {e.CompetitionId} itself (prepared at {e.NvPath}) under a second name. It takes part again when that competition has given your own scores back";
            // while that entry is unfinished: a file that was not there beside its file before (a copy of the table
            // made during the competition) and still holds one of its ladder's scores
            if (e.Blocking && !e.Others.Contains(here, StringComparer.OrdinalIgnoreCase) && MayBeCopyOf(e, comp.NvPath))
                return $"this file holds scores competition {e.CompetitionId} started with (its score file is at {e.NvPath}), so it may be a copy made during that competition. " +
                       "It is not taken as your own while that competition has not given your own scores back";
            if ((e.State == CompState.Kept || !File.Exists(e.NvPath)) && ClassifyAt(e, comp.NvPath) != LiveKind.Original && !e.Others.Contains(here, StringComparer.OrdinalIgnoreCase))
                return $"this file can't be told from the one of competition {e.CompetitionId}, which was at {e.NvPath} and is gone from there. {WayOut(e)}";
        }
        return null;
    }

    /// <summary>
    /// What the owner can do about a score file PinBot will not take as a player's own, without losing that file:
    /// it is renamed, not overwritten, and the scores PinBot kept are put in its place.
    /// </summary>
    string WayOut(JournalEntry? kept) =>
        kept is not null && KeptFile(kept) is { } file
            ? $"Your scores from before competition {kept.CompetitionId} are kept in {file}. To let the table take part again: rename the table's score file (so it is not lost), then copy the kept file to its name"
            : "To let the table take part again: rename the table's score file (so it is not lost); its next game makes a new one";

    /// <summary>The entry's original as a file its owner can copy (the journal's own backup is read-only and stays where it is), or null.</summary>
    string? KeptFile(JournalEntry e)
    {
        if (e.KeptCopy is { } known && File.Exists(known) && LiveSha(known) == e.OriginalSha256) return known;
        var backup = File.Exists(e.BackupPath) ? File.ReadAllBytes(e.BackupPath) : null;
        if (backup is null || HighScoreReader.Sha256(backup) != e.OriginalSha256) return null;
        Directory.CreateDirectory(KeptDir);
        string name = $"{Sanitize(e.Rom)} - your scores before competition {Sanitize(e.CompetitionId)}";
        string copy = Path.Combine(KeptDir, name + ".nv");
        for (int i = 2; File.Exists(copy) && LiveSha(copy) != e.OriginalSha256; i++) copy = Path.Combine(KeptDir, $"{name} ({i}).nv");
        if (!File.Exists(copy)) WriteDurable(copy, backup, atomic: true);
        e.KeptCopy = copy;
        Save(e);
        return copy;
    }

    /// <summary>
    /// The one check every file passes before PinBot records it as a player's own, whatever the journal says or has
    /// forgotten: a file that holds the scores PinBot starts a competition with is not a player's file, and is never
    /// backed up as one. True when the file may be prepared.
    ///
    /// One case is put right here: the file is, byte for byte, the unplayed competition file of an entry that is
    /// finished (a copy of the table made during that competition, or a second name its file had). Those bytes are
    /// PinBot's own and nothing of the player's is in them, so that entry's original is written there, and the next
    /// pass prepares from it. Anything else that holds competition scores is left exactly as it is, and the owner is
    /// told what to do.
    /// </summary>
    bool PassesGate(LocalCompetition comp, RomMap? map, byte[] file)
    {
        if (map is null || !map.HoldsCompetitionScores(file)) return true;
        string sha = HighScoreReader.Sha256(file);
        var entries = LoadEntries().Where(e => SameRom(e.Rom, comp.Rom) && e.OriginalSha256 is not null).ToList();
        var running = entries.FirstOrDefault(e => e.Blocking && e.CompetitionSha256 == sha);
        // an entry whose "original" is itself a competition file (an earlier version could record one) owns nothing
        // that could be given back: it is passed over, here and in the way out
        var (owner, original) = entries.Where(e => e.State is CompState.Restored or CompState.Kept && e.CompetitionSha256 == sha)
            .Select(e => (Entry: e, Original: TrueOriginal(e, map))).LastOrDefault(x => x.Original is not null);
        if (running is null && owner is not null && original is not null)
        {
            var tmp = comp.NvPath + TempSuffix;
            WriteDurable(tmp, original, atomic: false);
            if (!mayTouch(comp.NvPath) || LiveSha(comp.NvPath) != sha) { File.Delete(tmp); return false; }
            File.Move(tmp, comp.NvPath, overwrite: true);
            Replaced?.Invoke(comp.NvPath);
            owner.History.Add($"{utcNow():O} {comp.NvPath} was a copy of the unplayed competition file: it got the original");
            Save(owner);
            Log.Info($"[nvram] {comp.Id} {comp.Rom}: {comp.NvPath} was a copy of competition {owner.CompetitionId}'s unplayed file; your own scores from before it were put there");
            RetrySoon = true; // prepared from the player's own scores at the next pass
            return false;
        }
        if (_reportedTargets.Add($"{comp.Id}|{comp.NvPath}|competition scores"))
            Log.Warn($"[nvram] {comp.Id} {comp.Rom}: not prepared at {comp.NvPath} - this file holds the scores PinBot starts a competition with, so it is not a player's own, " +
                     $"and PinBot does not keep it as one. " + (running is not null
                         ? $"It is a copy of competition {running.CompetitionId}'s file; it gets your own scores when that competition is over, if nobody plays on it"
                         : WayOut(entries.LastOrDefault(e => e.State is not (CompState.Abandoned or CompState.Refused or CompState.Preparing) && TrueOriginal(e, map) is not null))));
        return false;
    }

    /// <summary>The entry's verified backup, when that is a player's own file and not itself a competition file; else null.</summary>
    static byte[]? TrueOriginal(JournalEntry e, RomMap map)
    {
        if (e.OriginalSha256 is null || e.OriginalSha256 == e.CompetitionSha256 || !File.Exists(e.BackupPath)) return null;
        var bytes = File.ReadAllBytes(e.BackupPath);
        return HighScoreReader.Sha256(bytes) == e.OriginalSha256 && !map.HoldsCompetitionScores(bytes) ? bytes : null;
    }

    /// <summary>
    /// Whether the file may be a copy of this entry's competition file: not the player's original, and it is the
    /// competition file or holds at least one score of its ladder in a place the ladder is written to.
    /// </summary>
    bool MayBeCopyOf(JournalEntry e, string path)
    {
        var (live, _, _) = HighScoreReader.ReadShared(path);
        if (live is null) return false;
        string sha = HighScoreReader.Sha256(live);
        if (sha == e.OriginalSha256) return false;
        return sha == e.CompetitionSha256 || maps.TryLoad(e.Rom, out _)?.HoldsLadderScore(live, e.Ladder) == true;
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
        // the very file: what it holds by now does not matter, and no copy and no later competition's file is it
        if (FileIdentity.Of(path) is { } key && (key == e.FileKey || key == e.PutBackKey)) return true;
        // or exactly the original: not swapped yet, or a restore had begun and put it back, or the entry was given up
        // on and the owner put it there. Writing the original over itself loses nothing.
        return (state != CompState.Ready || e.Lost) && LiveSha(path) == e.OriginalSha256;
    }

    static bool SameRom(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The entry currently owning this NVRAM file, if any.</summary>
    public JournalEntry? Owner(string nvPath) =>
        LoadEntries().LastOrDefault(e => e.Blocking && SamePath(e.NvPath, nvPath));

    /// <summary>
    /// Looks at a score file PinBot wrote while a VPX was open, when that file is next saved. A game that had read
    /// the file before PinBot replaced it saves the old content over what PinBot put there. PinBot's rule for when it
    /// writes (mayTouch) leaves no room for that; it is checked all the same, from the file's content alone:
    /// - the competition file should be there, and the player's own scores are: the entry ends without a restore
    ///   (there is nothing to put back), and the next pass prepares again from the file as it is now;
    /// - the player's own scores were put back, and the file holds the competition's scores again: they are put back
    ///   once more, under the same rule.
    /// Returns what was found, or null when the file is as it should be. Nothing is written to the score file here.
    /// </summary>
    public string? Recheck(string nvPath)
    {
        string? found = null;
        Exclusive(() =>
        {
            var e = LoadEntries().LastOrDefault(x => SamePath(x.NvPath, nvPath) && x.State is not (CompState.Abandoned or CompState.Refused or CompState.Preparing));
            if (e is null) return;
            if (e.State is CompState.Ready or CompState.PendingRestore && Classify(e) == LiveKind.Original)
            {
                found = "a game that was already running saved your own high scores over the competition file";
                if (e.State == CompState.Ready) Transition(e, CompState.Abandoned, found + "; it is prepared again from them");
                else Transition(e, CompState.Restored, found + "; they are in place");
            }
            else if (e.State == CompState.Restored && e.CompetitionSha256 is not null && MayBeCopyOf(e, nvPath))
            {
                found = "a game that was already running saved the competition's scores over your own high scores";
                Transition(e, CompState.PendingRestore, found + "; your own are put back again");
            }
        });
        return found;
    }

    // ---------------- a table without a score file ----------------

    /// <summary>
    /// Whether a first score file may be put at <paramref name="nvPath"/>: there is none (or one its game never set up,
    /// without an initial or a score in it), and no unfinished entry waits
    /// for one. An entry whose own file is gone from its place may still get the player's scores put back there, and
    /// looks for its file among this ROM's others: a new file would stand in the way of both.
    /// </summary>
    public bool Lacks(string rom, string nvPath) => (!File.Exists(nvPath) || NeverSetUp(rom, nvPath)) && !Awaited(rom, nvPath);

    bool NeverSetUp(string rom, string nvPath) => HighScoreReader.NeverSetUp(maps.TryLoad(rom, out _), nvPath);

    /// <summary>An unfinished entry holds this place, or looks for its file among this ROM's.</summary>
    bool Awaited(string rom, string nvPath) =>
        LoadEntries().Any(e => (e.Blocking || e.Lost) && (SamePath(e.NvPath, nvPath) || (SameRom(e.Rom, rom) && !File.Exists(e.NvPath))));

    /// <summary>Puts a table's first score file in place, under the same rule as every swap. Never over a file with an initial or a score in it; one that is replaced is copied to <see cref="KeptDir"/> first.</summary>
    public bool Create(string rom, string nvPath, byte[] file)
    {
        bool created = false;
        Exclusive(() =>
        {
            if (!Lacks(rom, nvPath) || !mayTouch(nvPath)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(nvPath)!);
            var tmp = nvPath + TempSuffix;
            try
            {
                WriteDurable(tmp, file, atomic: false);
                Fault("create.tmp-written");
                bool blank = NeverSetUp(rom, nvPath);
                if (blank)
                {
                    Directory.CreateDirectory(KeptDir);
                    File.Copy(nvPath, Path.Combine(KeptDir, $"{Sanitize(rom)} - before it was set up {utcNow():yyyyMMddTHHmmssfff}.nv"), overwrite: true);
                    // a competition that could not use this file can use the new one
                    foreach (var e in LoadEntries().Where(e => e.State == CompState.Refused && SamePath(e.NvPath, nvPath)))
                        Transition(e, CompState.Abandoned, "the score file was never set up; it is prepared again once it is");
                }
                if (!mayTouch(nvPath)) return; // a VPX started
                File.Move(tmp, nvPath, overwrite: blank && NeverSetUp(rom, nvPath)); // fails when another file has appeared
                created = true;
            }
            catch (IOException) when (File.Exists(nvPath) && !NeverSetUp(rom, nvPath)) { }
            finally { File.Delete(tmp); }
            if (!created) return;
            Replaced?.Invoke(nvPath);
        });
        return created;
    }

    // ---------------- volume ----------------

    /// <summary>
    /// Sets the volume in a player's own score file: that byte and its check value, nothing else, and the file as it
    /// was is copied to <see cref="KeptDir"/> first. It waits for a competition on that file until the player's own
    /// file is back. A file without a valid volume is left alone (settled). Throws UnauthorizedAccessException for a
    /// file that may not be read or replaced.
    /// </summary>
    public VolumeResult SetVolume(string rom, string nvPath, int percent, IReadOnlyList<LocalCompetition> competitions)
    {
        var result = VolumeResult.Retry; // another PinBot process is busy with this journal
        Exclusive(() => result = SetVolumeLocked(rom, nvPath, percent, competitions));
        return result;
    }

    VolumeResult SetVolumeLocked(string rom, string nvPath, int percent, IReadOnlyList<LocalCompetition> competitions)
    {
        if (competitions.Any(c => SamePath(c.NvPath, nvPath) && utcNow() < c.EffectiveEndUtc) || Awaited(rom, nvPath) || !mayTouch(nvPath)) return VolumeResult.Waits;
        // read-only or not ours to write is said here (UnauthorizedAccessException); a rename says the same of a file another program has open
        try { using var _ = new FileStream(nvPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete); }
        catch (FileNotFoundException) { return VolumeResult.Waits; }
        catch (IOException) { return VolumeResult.Retry; } // in use, or its drive or share is away
        var (file, status, _) = HighScoreReader.ReadShared(nvPath);
        if (file is null) return status == ExtractStatus.NoFile ? VolumeResult.Waits : VolumeResult.Retry;
        // a stray copy of a competition file is known by its content: it stays as it is
        if (maps.Volume(rom)?.With(file, percent) is not { } changed || maps.TryLoad(rom, out _)?.HoldsCompetitionScores(file) == true) return VolumeResult.Settled;

        string sha = HighScoreReader.Sha256(file), tmp = nvPath + TempSuffix;
        string name = $"{Sanitize(rom)} - before its volume was set {utcNow():yyyyMMddTHHmmss}", copy = Path.Combine(KeptDir, name + ".nv");
        for (int i = 2; File.Exists(copy); i++) copy = Path.Combine(KeptDir, $"{name} ({i}).nv");
        bool moved = false;
        Directory.CreateDirectory(KeptDir);
        try
        {
            WriteDurable(copy, file, atomic: false);
            WriteDurable(tmp, changed, atomic: false);
            Fault("volume.tmp-written");
            if (LiveSha(copy) != sha || LiveSha(tmp) != HighScoreReader.Sha256(changed)) return VolumeResult.Retry;
            if (!mayTouch(nvPath)) return VolumeResult.Waits; // a VPX started
            if (LiveSha(nvPath) != sha) return VolumeResult.Retry; // a game was saved
            try { File.Move(tmp, nvPath, overwrite: true); }
            catch (UnauthorizedAccessException) { return VolumeResult.Retry; }
            moved = true;
        }
        finally
        {
            File.Delete(tmp);
            if (!moved) File.Delete(copy); // nothing was changed: nothing to keep
        }
        Replaced?.Invoke(nvPath);
        return VolumeResult.Settled;
    }
    // ---------------- prepare ----------------

    void Prepare(LocalCompetition comp)
    {
        var map = maps.TryLoad(comp.Rom, out var why);
        var (original, status, detail) = HighScoreReader.ReadShared(comp.NvPath);
        if (original is null)
        {
            // absent original: nothing to protect, but also no verified base for a competition file (see Create)
            if (status != ExtractStatus.NoFile) Log.Warn($"[nvram] {comp.Id} {comp.Rom}: deferred, {status} {detail}");
            return;
        }
        if (map?.NeverSetUp(original) == true) return; // as good as none: it waits for Create
        if (!PassesGate(comp, map, original)) return;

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
            try { Transition(e, CompState.Refused, map is null ? $"no decoder: {why}" : $"no verified competition file: {image!.Problem}"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Discard(e); throw; }
            return;
        }

        // verified, read-only backup of the player's own NVRAM
        var tmp = e.BackupPath + ".tmp";
        try
        {
            Save(e);
            Fault("prepare.journaled");
            WriteDurable(tmp, original, atomic: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Discard(e);
            throw;
        }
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

    /// <summary>A full disk: nothing was backed up or changed, and trying again every minute must not leave a folder each time.</summary>
    static void Discard(JournalEntry e)
    {
        try { Directory.Delete(e.Dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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
        if (status == ExtractStatus.FileLocked || (status == ExtractStatus.ReadError && e.PutBackKey is not null)) return; // defer
        if (PutBack(e, live)) { Transition(e, CompState.Restored, "the original was back in place already"); return; }

        // may the file be replaced at all? Asked before the journal says so: one that stays read-only is tried again
        // every minute, and leaves no trail there
        var tmp = e.NvPath + TempSuffix;
        if (live != null) using (new FileStream(e.NvPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)) { }
        using (new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }

        Transition(e, CompState.Restoring, "restoring the original");
        Fault("restore.journaled");

        if (live != null) WriteDurable(Path.Combine(e.Dir, "competition-final.nv"), live, atomic: true); // keep the competition's last state

        WriteDurable(tmp, backup, atomic: false);
        if (HighScoreReader.Sha256(File.ReadAllBytes(tmp)) != e.OriginalSha256)
        {
            File.Delete(tmp);
            Transition(e, CompState.PendingRestore, "restore temp file did not verify; will retry");
            return;
        }
        // as in Swap: which file goes there is written down first. Stopped right after the rename, or with the journal
        // busy, PinBot still knows it is the player's own, also when games were played on it by then
        if (FileIdentity.Of(tmp) is { } key) { e.PutBackKey = key; Save(e); }
        Fault("restore.tmp-written");
        if (!mayTouch(e.NvPath)) { File.Delete(tmp); Transition(e, CompState.PendingRestore, "its table started; will retry"); return; }
        try { File.Move(tmp, e.NvPath, overwrite: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // another program has the file open: nothing was put back, and it is tried again in a minute
            File.Delete(tmp);
            e.PutBackKey = null;
            Transition(e, CompState.PendingRestore, "the score file is in use; will retry");
            throw;
        }
        Replaced?.Invoke(e.NvPath);
        Fault("restore.moved");

        if (LiveSha(e.NvPath) != e.OriginalSha256)
        {
            Transition(e, CompState.NeedsRecovery, "live file does not match the backup after restore; backup kept");
            return;
        }
        Transition(e, CompState.Restored, "original restored byte-for-byte");
    }

    /// <summary>
    /// Whether the file at its place is the one a restore put there, so that it is the player's own now, with the games
    /// played on it since. Not when it holds competition scores: a game that was already running saved them over it.
    /// </summary>
    bool PutBack(JournalEntry e, byte[]? live) =>
        live is not null && e.PutBackKey is { } key && FileIdentity.Of(e.NvPath) == key
        && HighScoreReader.Sha256(live) != e.CompetitionSha256 && maps.TryLoad(e.Rom, out _)?.HoldsCompetitionScores(live) == false;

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

        foreach (var e in entries.Where(e => !e.Finished && e.State != CompState.NeedsRecovery)) Try(e, () => Recover(e));
    }

    void Recover(JournalEntry e)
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
                else if (LiveSha(e.NvPath) == e.OriginalSha256 || PutBack(e, HighScoreReader.ReadShared(e.NvPath).Bytes)) Transition(e, CompState.Restored, "restore had completed before the interruption");
                else Transition(e, CompState.PendingRestore, "restore interrupted; will retry");
                break;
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
        // something may be reading the old one this instant (a virus scanner, `pinbot status`), which blocks the replace briefly
        for (int attempt = 1; atomic; attempt++)
        {
            try { File.Move(target, path, overwrite: true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 10) { Thread.Sleep(100); }
        }
    }

    static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    static string Sanitize(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_'));
}
