using System.Collections.Concurrent;
using System.Diagnostics;
using PinBot.Agent.Discovery;
using PinBot.Agent.Scoring;
using PinBot.Contracts;

namespace PinBot.Agent.Sessions;

/// <summary>
/// A game is over when PinMAME saves the table's score file. PinMAME writes &lt;rom&gt;.nv once, when a table stops
/// (also when it stops back to VPX's own wheel), and at no other moment: not on a reset, not from the service menu,
/// not while playing (vpinball/pinmame src/mame.c, run_machine_core). The file's name is the ROM and its content is
/// the result, so PinBot needs to know nothing about the frontend, the table file or how VPX was started.
///
/// Of VPX's processes PinBot knows only that one is open: what the score files held when it opened is what its games
/// start from, and no score file is swapped while one is open except by the rule in <see cref="MayTouch"/>.
/// </summary>
public sealed partial class SessionWatcher
{
    /// <summary>One open VPX process: that it is open, since when, and how it was started (for its PinMAME folders).</summary>
    internal sealed class Vpx
    {
        public required int Pid;
        public Process? Handle;
        /// <summary>When Windows says it started; null when that can't be read (a VPX run as administrator).</summary>
        public DateTime? StartedUtc;
        public string? Exe;
        public string? CommandLine;
        /// <summary>The table file its command line names, if any: what a frontend or a double-click started it with.</summary>
        public string? Table;
        public int Saves;
    }

    /// <summary>One save of one score file: the end of one game.</summary>
    internal sealed record Game(string Id, string Rom, string NvPath, DateTime SavedUtc, int VpxOpen);

    /// <summary>The open VPX processes' ids, asked of Windows afresh.</summary>
    internal Func<List<int>> RunningVpx { get; init; } = Native.VpxProcessIds;

    /// <summary>What Windows says about one VPX process, or null when it is gone already.</summary>
    internal Func<int, Vpx?> OpenVpx { get; init; } = LookAt;

    internal Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;

    /// <summary>How often a file that is being saved is looked at until it is whole.</summary>
    internal TimeSpan SettleStep { get; init; } = TimeSpan.FromMilliseconds(250);

    readonly Dictionary<int, Vpx> _vpx = [];

    /// <summary>What the score files held when the first VPX opened, kept up to date; null while no VPX is open.</summary>
    NvramSnapshot? _before;

    /// <summary>Score files Windows reported as written (or found changed when a VPX closed), and when: read at the next pass.</summary>
    readonly ConcurrentDictionary<string, DateTime> _changed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When each score file was last saved by a game, while a VPX is open.</summary>
    readonly Dictionary<string, DateTime> _saved = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Every game now running began at or after this moment: the start of the first VPX that opened, or the last save
    /// while only one VPX was open (its next game began after that). Null when that can't be told.
    /// </summary>
    DateTime? _since;

    /// <summary>A VPX older than PinBot works with is or was open since the snapshot: no save is read as a game.</summary>
    bool _oldVpx;

    /// <summary>
    /// Score files PinBot wrote while a VPX was open: the next save of each is checked against what PinBot put there
    /// (<see cref="Nvram.NvramCoordinator.Recheck"/>). 0: check it. 1: the check found it overwritten. 2: PinBot put
    /// that right, and the next save is not checked again (<see cref="ScoreFileReplaced"/>).
    /// </summary>
    readonly Dictionary<string, int> _check = new(StringComparer.OrdinalIgnoreCase);

    DateTime _lastExit = DateTime.MinValue;
    volatile bool _lookAtFolders;
    IDisposable? _scoreWatchers;

    /// <summary>A VPX is open (what the server shows as busy, and what updates, shared installs and the library wait for).</summary>
    bool VpxOpen => _vpx.Count > 0;

    /// <summary>After the last VPX closed, this long before anything is done that wants VPX closed: covers a frontend starting the next table.</summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(3);

    /// <summary>No VPX is open, and none closed a moment ago.</summary>
    bool Quiet => _vpx.Count == 0 && Now() - _lastExit >= QuietPeriod;

    /// <summary>No VPX is open, asked of Windows now.</summary>
    bool NoVpx() => RunningVpx().Count == 0;

    public static bool VpxRunning() => Native.VpxProcessIds().Count > 0;

    /// <summary>
    /// How long after a score file's own save it may be swapped while the VPX that saved it stays open. The next game
    /// of that ROM can't have read the file yet: VPX has to leave the table, and load one again, first. Measured on a
    /// cabinet with VPX 10.9's own wheel (2026-12-22): the wheel is back 1.55-1.75 s after the save, and a table chosen
    /// at once has its PinMAME start about 1.5 s after that, so no ROM reads the file before about 3 s. This ends
    /// before the wheel is even back. PinBot itself needs well under a second: the save is read a quarter second after
    /// it settles. A swap that comes later than this waits until no VPX is open.
    /// </summary>
    public static readonly TimeSpan AfterSave = TimeSpan.FromSeconds(1.5);

    /// <summary>A VPX that closed this close to a save (or after it) may be the one that saved: the VPX still open is then not certainly it.</summary>
    public static readonly TimeSpan ExitMargin = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The one rule for when a score file may be swapped, for putting a competition file in place and for putting the
    /// player's own back alike (docs/NVRAM-SAFETY.md, rule 4):
    /// - no VPX is open (and none closed a moment ago), or
    /// - right after the file's own save, when the VPX that saved it is certainly the only one: exactly one VPX is open,
    ///   it was open before the save, and none closed within <see cref="ExitMargin"/> before the save or since.
    /// Never otherwise. A game's save is always read before its file is swapped.
    /// </summary>
    internal static bool SwapAllowed(DateTime now, int open, DateTime? onlyStartedUtc, DateTime lastExitUtc, DateTime? savedUtc) =>
        open == 0 ? now - lastExitUtc >= QuietPeriod
        : open == 1 && savedUtc is { } saved && onlyStartedUtc is { } started && started < saved
          && now - saved <= AfterSave && lastExitUtc < saved - ExitMargin;

    /// <summary>Whether the competition coordinator may replace this score file now. Asks Windows afresh every time.</summary>
    public bool MayTouch(string nvPath)
    {
        // what a game left is read before it is replaced: a save Windows reported, or one found only now
        if (_changed.ContainsKey(nvPath)) return false;
        if (_before is { } before && before.Differs(nvPath)) { ScoreFileChanged(nvPath); return false; }
        var running = RunningVpx();
        if (running.Any(pid => !_vpx.ContainsKey(pid))) Wake(); // a VPX not looked at yet
        // a VPX that closed this moment and is not noted yet: when it closed is not known, so not now
        if (_vpx.Keys.Any(pid => !running.Contains(pid))) { Wake(); return false; }
        return SwapAllowed(Now(), running.Count, running.Count == 1 && _vpx.TryGetValue(running[0], out var only) ? only.StartedUtc : null,
            _lastExit, _saved.TryGetValue(nvPath, out var saved) ? saved : null);
    }

    /// <summary>
    /// PinBot replaced a score file. What it put there is what the next game starts from. Windows is asked once more,
    /// right after the write: with a VPX open (the file's own save a moment ago, or one that started this instant), the
    /// file's next save is checked against what PinBot put there.
    /// </summary>
    void ScoreFileReplaced(string path)
    {
        _before?.Hold(path, maps);
        if (RunningVpx().Count == 0) return;
        if (_vpx.Count == 0) Log.Warn($"[nvram] a VPX started while {path} was being written: its next save is checked against what PinBot put there");
        // 1: a game's save was just found over what PinBot wrote, and this write puts it right. Its next save is not
        // checked again (2): found twice in a row it is the ROM that resets the file. Any other write is checked afresh.
        _check[path] = _check.GetValueOrDefault(path) == 1 ? 2 : 0;
    }

    /// <summary>Windows reported this score file as written.</summary>
    internal void ScoreFileChanged(string path)
    {
        _changed.TryAdd(path, Now());
        Wake();
    }

    /// <summary>
    /// The folders PinMAME may write score files to, watched by Windows (nothing is scanned). A folder that is not there
    /// yet (a table's own pinmame folder before its first game) is watched from its parent.
    /// </summary>
    IDisposable WatchScoreFolders()
    {
        var watchers = new List<FileSystemWatcher>();
        foreach (var dir in _allDirs)
        {
            bool there = Directory.Exists(dir);
            var root = there ? dir : Path.GetDirectoryName(dir);
            if (root is null || !Directory.Exists(root)) continue;
            try
            {
                var w = new FileSystemWatcher(root, "*.nv")
                {
                    IncludeSubdirectories = !there,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 8192,
                };
                w.Created += (_, e) => ScoreFileChanged(e.FullPath);
                w.Changed += (_, e) => ScoreFileChanged(e.FullPath);
                w.Renamed += (_, e) => ScoreFileChanged(e.FullPath);
                // Windows gave up on events: every folder is looked at instead
                w.Error += (_, _) => { _lookAtFolders = true; Wake(); };
                w.EnableRaisingEvents = true;
                watchers.Add(w);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                Log.Warn($"games saved in {dir} are noticed only when VPX closes: {ex.Message}");
            }
        }
        return new Disposables(watchers);
    }

    /// <summary>More folders to watch (a VPX started with settings of its own, or the folders were found again).</summary>
    void WatchAlso(IEnumerable<string> dirs)
    {
        var added = dirs.Where(d => !_allDirs.Contains(d, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (added.Count == 0) return;
        _allDirs = [.. _allDirs, .. added];
        _before?.Include(_allDirs, maps);
        _scoreWatchers?.Dispose();
        _scoreWatchers = WatchScoreFolders();
        foreach (var d in added) Log.Info($"  nvram: {d}");
    }

    static Vpx? LookAt(int pid)
    {
        Process p;
        try { p = Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; } // already gone
        var v = new Vpx { Pid = pid, CommandLine = QueryCommandLine(pid) };
        try { v.Exe = p.MainModule?.FileName; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
        try { v.StartedUtc = p.StartTime.ToUniversalTime(); v.Handle = p; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            p.Dispose(); // e.g. VPX run as administrator while PinBot is not: its end is noticed by looking
        }
        return v;
    }

    /// <summary>
    /// Finds VPX processes that opened and ones that closed. When the first one opens, what every score file holds is
    /// kept: PinMAME saves only when a table stops, so that is what its games start from, also when it is noticed
    /// seconds late. Returns whether a VPX closed.
    /// </summary>
    bool Poll()
    {
        var running = RunningVpx().ToHashSet();
        foreach (var pid in running.Where(pid => !_vpx.ContainsKey(pid)))
        {
            if (OpenVpx(pid) is not { } v) continue;
            var setup = ResolveSetup(v);
            v.Table = ResolveTable(TableFromCommandLine(v.CommandLine), inst.VpxDirs.Concat(inst.TableDirs), _tables.Select(t => t.TablePath));
            if (setup is { TooOld: true })
            {
                _oldVpx = true;
                Log.Warn($"VPX {setup.VersionText} opened (pid {pid}): its games are not read. {VpxSetups.NeedsNewerVpx}.");
            }
            else
            {
                // where this VPX's PinMAME saves, when PinBot did not know that folder yet
                var own = new List<string?> { setup?.NvramFor(null) };
                if (v.Table is { } t && Path.IsPathRooted(t)) { own.Add(setup?.NvramFor(t)); own.AddRange(Inventory.NvramDirsFor(t, inst)); }
                WatchAlso(own.OfType<string>());
            }
            if (_before is not null) _before.Include(_allDirs, maps); // also kept without a VPX: a save of the last one is not read yet
            else
            {
                _before = NvramSnapshot.Capture(_allDirs, [], maps);
                _since = v.StartedUtc;
            }
            if (_since is { } since && (v.StartedUtc is not { } started || started < since)) _since = v.StartedUtc;
            _vpx[pid] = v;
            Log.Info($"VPX open    pid={pid}{(setup is null ? "" : $" {setup.VersionText}")}{(v.Table is null ? "" : $" table={v.Table}")}; " +
                     $"{Plural.Of(_before!.Bytes.Count, "score file")} kept to compare ({_vpx.Count} VPX open)");
        }

        bool closed = false;
        foreach (var v in _vpx.Values.Where(v => !running.Contains(v.Pid) || (v.Handle?.HasExited ?? false)).ToList())
        {
            _vpx.Remove(v.Pid);
            var at = Now();
            try { if (v.Handle is { HasExited: true }) at = v.Handle.ExitTime.ToUniversalTime(); }
            catch (InvalidOperationException) { }
            v.Handle?.Dispose();
            if (at > _lastExit) _lastExit = at;
            closed = _vpxLook = _frameLook = true;
            Log.Info($"VPX closed  pid={v.Pid}{(v.Saves == 0 ? "; no score file was saved while it was open (a table without a ROM, or VPX did not close normally)" : "")}");
        }
        return closed;
    }

    /// <summary>
    /// This VPX's setup from its exe and command line (-PrefPath / -Ini), remembered so its tables keep their place
    /// after a restart. Null when the process can't be read.
    /// </summary>
    VpxSetup? ResolveSetup(Vpx v)
    {
        if (VpxLaunch.FromCommandLine(v.CommandLine, v.Exe) is not { } launch) return null;
        var setup = VpxSetups.Resolve(launch, VpxSetups.ExeVersion(launch.Exe), inst.Registration ?? new PinMameRegistration(null),
            AppData);
        // the first VPX new enough, on a PC that had only older ones: it counts from now on, not after a restart
        if (WithNewerVpx(inst, setup) is { } now)
        {
            inst = now;
            foreach (var t in _tables) _tablesToRead[t.TablePath] = 0;
            Log.Good($"VPX {setup.VersionText} found: PinBot reads scores again, and tables can take part in competitions.");
        }
        if (!state.VpxLaunches.Any(l => l.SameAs(launch)))
        {
            state.VpxLaunches.Add(launch);
            try { LocalState.Update(st => { if (!st.VpxLaunches.Any(l => l.SameAs(launch))) st.VpxLaunches.Add(launch); }); }
            catch (IOException ex) { Log.Warn($"could not remember the VPX setup {launch}: {ex.Message}"); }
        }
        return setup;
    }

    /// <summary>What is known about this PC once a VPX new enough was seen running where only older ones were found, or null.</summary>
    internal static Installations? WithNewerVpx(Installations inst, VpxSetup seen) =>
        inst.OnlyOldVpx && !seen.TooOld && seen.Version is not null ? inst with { SetupList = [.. inst.Setups, seen] } : null;

    /// <summary>
    /// One pass over what happened: VPX processes that opened or closed, and score files that were saved. When a VPX
    /// closed, every watched folder is looked at, in case Windows reported a save late or not at all. Returns how
    /// many games ended, and whether a VPX closed.
    /// </summary>
    internal async Task<(int Games, bool Closed)> PassAsync(CancellationToken ct)
    {
        bool closed = Poll();
        SaveResults(); // those the disk did not take before
        if ((closed || _lookAtFolders) && _before is { } before)
        {
            _lookAtFolders = false;
            foreach (var path in before.ChangedFiles(NvramSnapshot.Stamp(before.Dirs))) _changed.TryAdd(path, Now());
        }
        int games = await ReadSavesAsync(ct);
        // the saves of a VPX that closed are read (while one is not, it is still judged by when that VPX opened): every
        // game still running began after the oldest open VPX did
        if (_vpx.Count > 0 && _changed.IsEmpty)
            _since = _vpx.Values.All(v => v.StartedUtc is not null) && _vpx.Values.Min(v => v.StartedUtc!.Value) is var oldest
                ? _since is { } since && since > oldest ? since : oldest
                : null;
        if (_vpx.Count == 0 && _changed.IsEmpty && _before is not null)
        {
            // nothing is kept while no VPX is open
            _before = null;
            _since = null;
            _oldVpx = false;
            _saved.Clear();
            _check.Clear();
        }
        if (closed || games > 0)
        {
            _tickSoon = true;
            _readinessChanged = true;
        }
        return (games, closed);
    }

    async Task<int> ReadSavesAsync(CancellationToken ct)
    {
        if (_changed.IsEmpty) return 0;
        var reported = _changed.ToArray();
        foreach (var kv in reported) _changed.TryRemove(kv.Key, out _);
        // no VPX was seen open: not a game (a file put there by hand, or by PinBot itself), but a competition may have
        // waited for it
        if (_before is not { } before)
        {
            foreach (var t in _tables.Where(t => t.NvState != NvState.Resolved && t.NvCandidates.Any(c => reported.Any(r => SamePath(r.Key, c)))))
                _tablesToRead[t.TablePath] = 0;
            _tickSoon = true;
            return 0;
        }
        var saves = reported.Where(kv => before.Differs(kv.Key) && Path.GetDirectoryName(kv.Key) is { } dir && before.Dirs.Contains(dir, StringComparer.OrdinalIgnoreCase))
            .OrderBy(kv => kv.Value).ToList();
        if (saves.Count == 0) return 0;
        bool whole = await NvramSnapshot.WaitUntilWrittenAsync(saves.Select(kv => kv.Key).ToList(), maps, SettleStep, TimeSpan.FromSeconds(30), ct);
        int read = 0;
        foreach (var (path, seen) in saves)
        {
            // a file that is in use for a moment (the score file, state.json, the journal) must not cost the game, nor the
            // other games their turn. Nothing is reported before all of it was read, so no game is ever reported twice
            for (int tries = 1; ; tries++)
            {
                try { ReadSave(before, path, seen, whole); read++; _unreadTold.Remove(path); break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (tries == ReadTries)
                    {
                        // it stays to be read at the next pass, and its file is not replaced before that (MayTouch)
                        _changed.TryAdd(path, seen);
                        if (_unreadTold.Add(path)) Log.Error($"{path}: this game can't be read yet, tried again: {ex.Message}");
                        break;
                    }
                    await Task.Delay(SettleStep, ct);
                }
            }
        }
        return read;
    }

    /// <summary>Score files with a game that could not be read yet: said once.</summary>
    readonly HashSet<string> _unreadTold = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How often a save is tried to be read, <see cref="SettleStep"/> apart.</summary>
    const int ReadTries = 5;

    /// <summary>One save: what it changed, whether that counts for a competition, and what it teaches about its table.</summary>
    void ReadSave(NvramSnapshot before, string path, DateTime seenUtc, bool whole)
    {
        // size and time first, then the bytes: a save that lands in between is seen as the next one
        var stamp = NvramSnapshot.StampOf(path);
        var (bytes, status, detail) = HighScoreReader.ReadShared(path);
        if (stamp is null || status == ExtractStatus.NoFile) return; // gone again
        var o = before.Analyze(path, maps, bytes, status, detail);
        // when it was saved: the file's own time, unless that is later than the moment PinBot noticed (a share whose clock is ahead)
        var saved = stamp.LastWriteUtc < seenUtc ? stamp.LastWriteUtc : seenUtc;
        var game = new Game("g-" + Guid.NewGuid().ToString("N")[..8], o.Rom, path, saved, _vpx.Count);

        var problems = new List<string>();
        if (!whole) problems.Add("the score file kept changing for 30 s after it was saved");
        if (_oldVpx) problems.Add($"a VPX older than {VpxSetups.Needed} was open: its games are not read");

        // a file PinBot wrote while a VPX was open: was that overwritten by a game that had read the file before?
        string? overwritten = null;
        if (_check.TryGetValue(path, out int times) && times == 0 && nvram?.Recheck(path) is { } found)
        {
            overwritten = found;
            _check[path] = 1; // see ScoreFileReplaced: found twice in a row it is the ROM itself (DetectRejection)
            problems.Add(found);
        }
        else _check.Remove(path);

        var verdict = overwritten is null ? CompetitionVerdict(path, saved) : null;
        if (overwritten is null && o.Diff?.SuspectedReset == true) DetectRejection(game, o, before.Bytes.GetValueOrDefault(path));
        // from here on this is what the file held before the next game: nothing below reads this one again
        before.Hold(path, stamp, o.After is null ? null : bytes);
        Print(game, o, problems, verdict);
        QueueResults(game, o, problems, verdict);
        Learn(game); // after the score is safe
        _saved[path] = saved;
        foreach (var v in _vpx.Values.Where(v => !(v.StartedUtc > saved))) v.Saves++;
        // with one VPX open, its next game begins after this save
        if (SaverOf(saved)?.StartedUtc is { } started && started < saved) _since = saved;
    }

    /// <summary>The only open VPX, when it can be the one that saved at that moment: it was open then, and none closed since.</summary>
    Vpx? SaverOf(DateTime savedUtc) =>
        _vpx.Count == 1 && _lastExit < savedUtc && _vpx.Values.First() is var v && !(v.StartedUtc > savedUtc) ? v : null;

    /// <summary>Durably queues every new, trusted, attributable entry that counts for a server competition.</summary>
    void QueueResults(Game game, RomOutcome o, List<string> problems, (string Id, bool Counts, string Text)? verdict)
    {
        if (outbox is null || problems.Count > 0 || !o.Trusted || o.Diff is null) return;
        if (verdict is not { Counts: true } v || !long.TryParse(v.Id, out var competitionId)) return;
        foreach (var e in o.Diff.NewEntries.Where(e => e.Initials != null && e.Score > 0))
        {
            _unsaved.Add(new ResultEvent(Guid.NewGuid(), competitionId, game.Id, o.Rom, e.Initials!, e.Score!.Value, ServerTime(game.SavedUtc), MemoryMaps.ParserVersion));
            _resultsWaiting = true;
        }
        SaveResults();
    }

    /// <summary>Results that are not in the outbox yet. Each keeps its id, so the server counts it once however often it is written.</summary>
    readonly List<ResultEvent> _unsaved = [];
    bool _unsavedTold;

    /// <summary>Writes them to the outbox. What the disk does not take now (full, a file in use) stays, for the next pass.</summary>
    void SaveResults()
    {
        while (outbox is not null && _unsaved.Count > 0)
        {
            var ev = _unsaved[0];
            try { outbox.Enqueue(ev); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!_unsavedTold) Log.Error($"[sync] {ev.Initials} {ev.Score:N0} can't be saved yet, tried again: {ex.Message}");
                _unsavedTold = true;
                return;
            }
            _unsaved.RemoveAt(0);
            Log.Info($"[sync] queued {ev.Initials} {ev.Score:N0} for competition {ev.CompetitionId} (event {ev.EventId})");
        }
        _unsavedTold = false;
    }

    /// <summary>The competition for this NVRAM file that was running at that moment (it had begun, not ended), if any.</summary>
    internal static LocalCompetition? CompetitionAtStart(IEnumerable<LocalCompetition> competitions, string nvPath, DateTime startedUtc) =>
        competitions.FirstOrDefault(c => string.Equals(c.NvPath, nvPath, StringComparison.OrdinalIgnoreCase)
                                         && startedUtc >= c.StartsUtc && startedUtc < c.EffectiveEndUtc);

    /// <summary>
    /// Whether this game's new entries count for a competition on its score file, if there is one. With the
    /// competition file in place, every save of it is a game played on it: PinBot swaps a file only when no game can
    /// be running on it. Before that, a game counts when it certainly began after the competition did.
    /// </summary>
    (string Id, bool Counts, string Text)? CompetitionVerdict(string nvPath, DateTime savedUtc)
    {
        if (nvram is null) return null;
        var saved = ServerTime(savedUtc); // deadlines are the server's
        var comps = LocalState.Load().Competitions;
        var owner = nvram.Owner(nvPath);
        if (owner is null || owner.State is not (Nvram.CompState.Ready or Nvram.CompState.PendingRestore))
        {
            // the competition had begun but its file was not in place yet: the game ran on the table's own high scores,
            // and a new entry there was still earned during the competition
            if (_since is { } since && CompetitionAtStart(comps, nvPath, ServerTime(since)) is { } running)
                return saved >= running.EffectiveEndUtc
                    ? (running.Id, false, $"the game ended after the deadline {running.EffectiveEndUtc:yyyy-MM-dd HH:mm}Z")
                    : (running.Id, true, $"deadline {running.EffectiveEndUtc:yyyy-MM-dd HH:mm}Z; played on the table's own high scores (the competition file was not in place yet)");
            return CompetitionAtStart(comps, nvPath, saved) is { } begun
                ? (begun.Id, false, "VPX was open before this competition began, so this game may have begun before it")
                : null;
        }
        var comp = comps.FirstOrDefault(c => c.Id == owner.CompetitionId);
        if (comp is null) return (owner.CompetitionId, false, "competition no longer exists");
        if (saved >= comp.EffectiveEndUtc) return (comp.Id, false, $"the game ended after the deadline {comp.EffectiveEndUtc:yyyy-MM-dd HH:mm}Z");
        return (comp.Id, true, $"deadline {comp.EffectiveEndUtc:yyyy-MM-dd HH:mm}Z");
    }

    /// <summary>
    /// A ROM that wiped its high-score table during a game on a competition file rejected that file (its checks found
    /// something the competition image got wrong). The ROM is taken off this cabinet's competition list until a
    /// release fixes it: the competition is dropped here (so the player's own file is restored under the usual rule),
    /// the server is told at once, and the three files needed to find the fix are kept.
    /// </summary>
    void DetectRejection(Game game, RomOutcome o, byte[]? competitionFile)
    {
        var owner = nvram?.Owner(o.NvPath);
        if (owner is null || !PlayedOnCompetitionFile(owner)) return;
        if (RejectedRom.Applies(LocalState.Load(), o.Rom, Sync.AutoUpdate.Version)) return;

        var now = DateTime.UtcNow;
        var dir = Path.Combine(LocalState.Dir, "diagnostics", $"{o.Rom}-{game.SavedUtc:yyyyMMddTHHmmss}"); // one folder, however often this is tried
        try
        {
            Directory.CreateDirectory(dir);
            if (competitionFile is not null) File.WriteAllBytes(Path.Combine(dir, "competition-file.nv"), competitionFile);
            if (HighScoreReader.ReadShared(o.NvPath).Bytes is { } after) File.WriteAllBytes(Path.Combine(dir, "after-game.nv"), after);
            if (File.Exists(owner.BackupPath) && !File.Exists(Path.Combine(dir, "original.nv"))) File.Copy(owner.BackupPath, Path.Combine(dir, "original.nv"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn($"[{game.Id}] some diagnostic files could not be saved: {ex.Message}"); }

        LocalState.Update(st =>
        {
            st.RejectedRoms[o.Rom] = new RejectedRom(now, Sync.AutoUpdate.Version, owner.CompetitionId, dir);
            st.Competitions.RemoveAll(c => string.Equals(c.Rom, o.Rom, StringComparison.OrdinalIgnoreCase)); // restore even offline
        });
        _tickSoon = true;
        Log.Error($"[{game.Id}] {o.Rom} reset its high scores on the competition file: it is no longer offered for competitions on this " +
                  $"VPin, and your own high scores are put back. The files needed to fix it are in {dir}. " +
                  Setup.ReportHint);
        _inventorySent = false;      // the server learns the ROM is not eligible here
        _inventoryNotBefore = DateTime.MinValue;
        _nextSync = DateTime.MinValue; // at once
    }

    /// <summary>Whether a game that saved this entry's file played on the competition file: it was in place.</summary>
    internal static bool PlayedOnCompetitionFile(Nvram.JournalEntry owner) =>
        owner.State is Nvram.CompState.Ready or Nvram.CompState.PendingRestore && owner.ReadyAtUtc is not null;

    /// <summary>
    /// What a save teaches: which table uses this ROM, and where its score file is. The table is the one the only open
    /// VPX was started with, when its command line names one and this is its first save (a frontend or a double-click
    /// starts VPX with one table). Otherwise, as on VPX's own wheel, it is the one table here whose script names this
    /// ROM and that can save in this folder. With several such tables, or none, nothing is learned.
    /// </summary>
    void Learn(Game game)
    {
        string name = Path.GetFileNameWithoutExtension(game.NvPath);
        var dir = Path.GetDirectoryName(game.NvPath)!;
        bool Names(TableInfo t) => t.ScriptRoms.Contains(game.Rom, StringComparer.OrdinalIgnoreCase) || string.Equals(t.Rom, game.Rom, StringComparison.OrdinalIgnoreCase);
        // the file name the table saves under, when that is known (its NVOffset is part of it)
        bool SavesAs(TableInfo t) => string.Equals(t.Rom, game.Rom, StringComparison.OrdinalIgnoreCase) && t.NvCandidates.Count > 0
            ? t.NvCandidates.Any(c => Path.GetFileName(c).Equals(Path.GetFileName(game.NvPath), StringComparison.OrdinalIgnoreCase))
            : UsesFile(game.Rom, name);

        string? table = null;
        if (SaverOf(game.SavedUtc) is { Table: { } started, Saves: 0 } && Path.IsPathRooted(started) && File.Exists(started))
        {
            var info = _tables.FirstOrDefault(t => t.TablePath.Equals(started, StringComparison.OrdinalIgnoreCase));
            // a script that names its ROMs must name this one; one PinBot can't read a ROM from is taken at its word
            if (info is null || info.ScriptRoms.Count == 0 || Names(info)) table = started;
        }
        var candidates = _tables.Where(t => Names(t) && SavesAs(t)
                                            && (Inventory.NvramDirsFor(t.TablePath, inst).Contains(dir, StringComparer.OrdinalIgnoreCase)
                                                || t.NvCandidates.Contains(game.NvPath, StringComparer.OrdinalIgnoreCase))).ToList();
        table ??= candidates.Count == 1 ? candidates[0].TablePath : null;
        // a first play can make a table eligible
        foreach (var t in candidates) _tablesToRead[t.TablePath] = 0;
        if (table is null)
        {
            if (candidates.Count > 1 && candidates.Any(t => !t.Eligible))
                Log.Info($"[{game.Id}] {candidates.Count} tables here use {game.Rom}: which of them was played is not known, so nothing was learned about them");
            return;
        }
        _tablesToRead[table] = 0;
        var prev = state.Observed.GetValueOrDefault(table);
        if (prev is not null && prev.Rom == game.Rom && prev.NvPath.Equals(game.NvPath, StringComparison.OrdinalIgnoreCase)) return;
        var assoc = new ObservedAssociation(game.Rom, game.NvPath, DateTime.UtcNow);
        state.Observed[table] = assoc;
        try { LocalState.Update(st => st.Observed[table] = assoc); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn($"[{game.Id}] what this game showed could not be saved: {ex.Message}"); return; }
        var script = _tables.FirstOrDefault(t => t.TablePath.Equals(table, StringComparison.OrdinalIgnoreCase))?.ScriptRoms ?? [];
        var note = script.Count == 1 && !script[0].Equals(game.Rom, StringComparison.OrdinalIgnoreCase) ? $" (script said {script[0]})" : "";
        Log.Good($"[{game.Id}] learned: {Path.GetFileName(table)} -> {game.Rom} @ {game.NvPath}{note}");
    }

    /// <summary>"afm_113b" uses afm_113b.nv, and "afm_113b v2.nv" with an NVRAM offset.</summary>
    internal static bool UsesFile(string rom, string nvName) =>
        nvName.Equals(rom, StringComparison.OrdinalIgnoreCase) || nvName.StartsWith(rom + " v", StringComparison.OrdinalIgnoreCase);
}
