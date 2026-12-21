using System.Diagnostics;
using System.Text.Json;
using PinBot.Agent.Discovery;
using PinBot.Agent.Scoring;
using PinBot.Contracts;

namespace PinBot.Agent.Sessions;

/// <summary>
/// Observes real VPX processes (VPinball*.exe) independently of any frontend. On exit it waits for the
/// NVRAM folders to settle, finds the .nv files that changed, and reports new high-score entries.
///
/// Footprint: while a table runs PinBot sleeps until VPX exits (no checks, no disk, no network). When idle it looks
/// for VPX every 5 s, keeps one waiting connection to the server, and does any other work
/// (competition files, readiness, inventory, uploads, updates) only when something happened. Reads NVRAM only; the
/// coordinator alone swaps competition files.
/// </summary>
public sealed partial class SessionWatcher(
    MemoryMaps maps, Installations inst, IReadOnlyList<TableInfo> initialTables, LocalState state,
    Nvram.NvramCoordinator? nvram = null, Sync.AgentSync? sync = null, Sync.Outbox? outbox = null, Sync.AutoUpdate? updater = null,
    Discovery.TableScriptCache? scriptCache = null, Library.LibraryWorker? library = null)
{
    /// <summary>The cabinet's tables; replaced as a whole when one is added, changed or played for the first time.</summary>
    volatile IReadOnlyList<TableInfo> _tables = initialTables;

    /// <summary>The tables as known now. The list is never changed, only replaced, so another task may read it.</summary>
    public IReadOnlyList<TableInfo> Tables => _tables;

    static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(60);
    static readonly TimeSpan MaxSyncBackoff = TimeSpan.FromMinutes(2); // the server is back within minutes after an update
    DateTime _nextSync = DateTime.MinValue; // MaxValue: nothing to send or fetch until something happens
    int _syncFailures;
    volatile bool _inventorySent;
    volatile bool _liveConnection;          // the waiting connection works: competitions arrive through it
    volatile bool _updatePending = true;    // check for a release once at start, then when the server announces one

    /// <summary>
    /// Inventory up (when it changed), queued results up, competitions down. Runs at start, after a game, and as the
    /// fallback while the waiting connection is down; otherwise not at all. Failures back off up to 2 minutes; gameplay
    /// and NVRAM handling never wait for the server.
    /// </summary>
    async Task MaybeSyncAsync(bool now, CancellationToken ct)
    {
        if (sync is null || (!now && DateTime.UtcNow < _nextSync)) return;
        try
        {
            // results first: a game finished just before a deadline is uploaded as early as possible, and the server
            // accepts a result only for a ROM this cabinet lists, so results go up before a new list can drop that ROM
            var left = await sync.FlushOutboxAsync(ct);
            if (!_inventorySent)
            {
                var tables = _tables;
                await sync.PushInventoryAsync(tables, ct);
                _inventorySent = true;
                Log.Info($"[sync] inventory sent: {tables.Count(t => t.Eligible)} eligible tables");
            }
            ApplyCompetitions(await sync.PullCompetitionsAsync(_tables, ct));
            NoteClock(sync.ServerOffset);
            library?.Notify(sync.LibraryNumber, sync.LibraryRole, sync.LibraryNote);
            // the waiting connection normally announces releases; without it (a proxy that cuts long requests) this does
            if (sync.LatestRelease > Sync.AutoUpdate.Version && Sync.AutoUpdate.Enabled && !_updatePending) _updatePending = true;
            if (sync.PendingSetups > 0) _setupsPending = true;
            if (_syncFailures > 0) Log.Good("[sync] server reachable again");
            _syncFailures = 0;
            if (_refused) { _refused = _refusedTold = false; try { LocalState.Update(s => { s.ServerRefusedUtc = null; }); } catch (IOException) { } }
            _nextSync = left > 0 || !_liveConnection ? DateTime.UtcNow + RetryInterval : DateTime.MaxValue;
            if (left > 0) Log.Warn($"[sync] {left} results still queued");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or System.Text.Json.JsonException)
        {
            if (ct.IsCancellationRequested) return;
            // only the PinBot server's own answer counts: a proxy or sign-in page in front of it that says 401 (and
            // then does not let the server's open address through either) is the server being unreachable
            if (Setup.NoLongerPaired(ex) && await sync.ServerAnswersAsync(ct))
            {
                // not "unreachable": the server answered, and does not know this VPin. Said once, shown by status, and
                // asked again now and then (a server put back from a backup knows it again). Score files: as ever.
                _syncFailures++;
                _nextSync = DateTime.UtcNow + MaxSyncBackoff;
                if (!_refusedTold) Log.Error(Setup.NotPairedAnyMore);
                _refusedTold = true;
                if (!_refused) { _refused = true; try { LocalState.Update(s => { s.ServerRefusedUtc ??= DateTime.UtcNow; }); } catch (IOException) { } }
                return;
            }
            _syncFailures++;
            var backoff = TimeSpan.FromSeconds(Math.Min(MaxSyncBackoff.TotalSeconds, RetryInterval.TotalSeconds * Math.Pow(2, _syncFailures - 1)));
            _nextSync = DateTime.UtcNow + backoff;
            var queued = outbox?.Pending().Count ?? 0;
            Log.Warn($"[sync] server unreachable ({ex.Message}); {queued} results queued; retry in {backoff.TotalMinutes:0.#} min");
        }
    }

    bool _refused = state.ServerRefusedUtc is not null, _refusedTold;

    volatile bool _setupsPending;

    /// <summary>A script fix, or taking one back: never while a competition on that game is running here.</summary>
    static SetupInstallResult InstallFix(TableInfo table, SetupInstall s)
    {
        var now = DateTime.UtcNow;
        if (LocalState.Load().Competitions.Any(c => c.IsActive(now) && (c.Table.Equals(table.TablePath, StringComparison.OrdinalIgnoreCase)
                                                                        || (table.Rom is not null && c.Rom.Equals(table.Rom, StringComparison.OrdinalIgnoreCase)))))
            return new("refused", "a competition on this game is running on this VPin: try again after it ends");
        try
        {
            if (s.UndoOf is { } undo)
            {
                var after = FixFiles.Undo(table.TablePath, undo);
                Log.Good($"[setups] took back a shared fix for {s.Table}");
                return new("installed", null, s.Target, after);
            }
            var (before, now2) = FixFiles.Install(table.TablePath, s.Id, s.Content, s.Base, s.Target);
            Log.Good($"[setups] installed a shared script fix for {s.Table} (as {Path.GetFileName(Path.ChangeExtension(table.TablePath, ".vbs"))})");
            return new("installed", null, before, now2);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new("refused", ex.Message);
        }
    }

    /// <summary>
    /// With no table running: installs the shared POVs a member chose for this VPin (docs/TABLE-UPDATES.md), each only
    /// into the table and view mode it was checked for, and tells the server what happened. The VPin checks everything
    /// again itself: the server is never trusted to write anything but view settings.
    /// </summary>
    async Task MaybeInstallSetupsAsync(CancellationToken ct)
    {
        if (sync is null || !_setupsPending || !Quiet || !NoTableRunning()) return;
        _setupsPending = false;
        List<SetupInstall> pending;
        try { pending = await sync.GetSetupsAsync(ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _setupsPending = true; // next pass
            return;
        }
        foreach (var s in pending)
        {
            // the copy whose description the server has (the preferred one when several VPX installs have the table)
            var table = Inventory.SharedByName(_tables).FirstOrDefault(g => g[0].Name.Equals(s.Table, StringComparison.OrdinalIgnoreCase))?[0];
            SetupInstallResult result;
            if (s.Kind is not ("pov" or "fix")) result = new("refused", $"this PinBot can't install a {s.Kind} yet");
            else if (table is null || !File.Exists(table.TablePath)) result = new("refused", "the table isn't on this VPin any more");
            else if (s.Kind == "fix") result = InstallFix(table, s);
            else if (inst.ViewMode is not { } mode || mode != s.Mode) result = new("refused", $"this VPin plays in {inst.ViewMode ?? "an unknown"} view mode, not {s.Mode}");
            else
            {
                try
                {
                    var (before, after) = Discovery.Pov.Install(table.TablePath, mode, s.Content, Path.Combine(LocalState.Dir, "setup-backups"));
                    result = new("installed", null, before, after);
                    Log.Good($"[setups] installed a shared {mode} view for {s.Table}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    result = new("refused", ex.Message);
                }
            }
            if (result.State == "refused") Log.Warn($"[setups] not installed for {s.Table}: {result.Detail}");
            try { await sync.ReportSetupAsync(s.Id, result, ct); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { _setupsPending = true; return; }
            // the server now knows this view: refresh the table here too, so it isn't announced as the member's own change
            if (result.State == "installed" && table is not null)
            {
                var info = Inventory.Describe(table.TablePath, inst, maps, LocalState.Load(), scriptCache);
                _tables = _tables.Select(t => t.TablePath.Equals(table.TablePath, StringComparison.OrdinalIgnoreCase) ? info : t).ToList();
            }
        }
    }

    /// <summary>With no table running for a while: install a newer signed release if the server has one.</summary>
    async Task MaybeUpdateAsync(CancellationToken ct)
    {
        if (updater is null || !_updatePending || !Quiet) return;
        _updatePending = false;
        try
        {
            // VPX without PinBot's plugin: only with VPX closed. A wheel left open with
            // the plugin no longer holds updates back: the new PinBot picks the wheel up where this one leaves it
            await updater.MaybeUpdateAsync(ct, () => Quiet && NoTableRunning());
            if (updater.Deferred) _updatePending = true; // a table started during the download: after it closes
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or NotSupportedException)
        {
            // a server without a published release (or a hiccup) just means no update this time
        }
    }

    /// <summary>Durably queues every new, trusted, attributable entry that counts for a server competition.</summary>
    void QueueResults(Session s, DateTime exited, List<RomOutcome> outcomes, List<string> sessionProblems,
        Dictionary<string, (string Id, bool Counts, string Text)?> verdicts)
    {
        if (outbox is null || sessionProblems.Count > 0) return;
        foreach (var o in outcomes.Where(o => o.Trusted && o.Diff != null))
        {
            if (verdicts.GetValueOrDefault(o.NvPath) is not { Counts: true } v || !long.TryParse(v.Id, out var competitionId)) continue;
            foreach (var e in o.Diff!.NewEntries.Where(e => e.Initials != null && e.Score > 0))
            {
                var ev = new ResultEvent(Guid.NewGuid(), competitionId, s.Id, o.Rom, e.Initials!, e.Score!.Value, ServerTime(exited), MemoryMaps.ParserVersion);
                outbox.Enqueue(ev);
                Log.Info($"[sync] queued {e.Initials} {e.Score:N0} for competition {competitionId} (event {ev.EventId})");
            }
        }
    }

    /// <summary>
    /// After a table closes (and its NVRAM has settled), this long before its competition file is swapped: covers a
    /// frontend relaunching. Other tables' files are handled even while a table runs (see <see cref="MayTouch"/>).
    /// </summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(3);
    DateTime _lastExit = DateTime.MinValue;

    /// <summary>No table running for a while: no VPX at all, or (VPX 10.9 with PinBot's plugin) each one sitting on its wheel.</summary>
    bool Quiet
    {
        get
        {
            var now = DateTime.UtcNow;
            return now - _lastExit >= QuietPeriod && _active.Values.All(s => RestingFor(s, now));
        }
    }

    /// <summary>A game is running or loading somewhere (what the server shows as busy).</summary>
    bool Playing => _active.Values.Any(s => !s.Resting);

    static bool RestingFor(Session s, DateTime now) => s.Resting && now - s.RestingSinceUtc >= QuietPeriod;

    /// <summary>
    /// Read again now: the plugin has written nothing since PinBot last looked, so this VPX still sits on its wheel. A
    /// table that has just started (its game state not yet acted on) makes it busy at once.
    /// </summary>
    bool StillResting(Session s)
    {
        if (VpxBridge.Read(s.Pid, s.ProcessStartUtc) is { } b && b.Seq == s.Bridge.Seq) return true;
        Wake();
        return false;
    }

    /// <summary>The running VPX processes that sit on their wheel, confirmed afresh (none without PinBot's plugin).</summary>
    HashSet<int> RestingPids(IReadOnlyCollection<int> running)
    {
        var now = DateTime.UtcNow;
        return running.Where(pid => _active.TryGetValue(pid, out var s) && RestingFor(s, now) && StillResting(s)).ToHashSet();
    }

    /// <summary>
    /// No table can be running: no VPX, or every one sits on its wheel (VPX 10.9 with PinBot's plugin). What updates and
    /// shared setups wait for; without PinBot's plugin that is still "VPX is closed".
    /// </summary>
    bool NoTableRunning()
    {
        var running = Native.VpxProcessIds();
        return running.Count == 0 || RestingPids(running).Count == running.Count;
    }

    /// <summary>
    /// Whether the competition coordinator may replace this NVRAM file now: no running VPX may be using it. Each
    /// running table uses only its own ROM's file, so other files are free; a VPX whose table or ROM is unknown (or one
    /// not seen yet) keeps every file off limits, except one that sits on its wheel (PinBot's plugin says so, read again
    /// now). Asks Windows afresh, so a table that just started is never missed.
    /// </summary>
    public bool MayTouch(string nvPath)
    {
        var running = Native.VpxProcessIds();
        if (running.Count == 0) return DateTime.UtcNow - _lastExit >= QuietPeriod;
        var resting = RestingPids(running);
        return FileFree(nvPath, running.Where(p => !resting.Contains(p)).ToList(),
            _active.Values.Where(s => !resting.Contains(s.Pid)).Select(s => (s.Pid, s.RomConfirmed ? s.ExpectedRoms : [], LearnedNv(s))).ToList());
    }

    /// <summary>
    /// Whether no running VPX can be using <paramref name="nvPath"/>: every running process is a known session, each
    /// with a known ROM, and none of them uses this file (by ROM name, or the NVRAM file learned for its table).
    /// </summary>
    internal static bool FileFree(string nvPath, IReadOnlyCollection<int> runningPids,
        IReadOnlyCollection<(int Pid, IReadOnlyList<string> Roms, string? LearnedNv)> sessions)
    {
        if (runningPids.Any(pid => sessions.All(s => s.Pid != pid))) return false; // a table PinBot has not looked at yet
        var name = Path.GetFileNameWithoutExtension(nvPath);
        return sessions.All(s => s.Roms.Count > 0 && !s.Roms.Any(r => UsesFile(r, name))
                                 && !string.Equals(s.LearnedNv, nvPath, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>"afm_113b" uses afm_113b.nv, and "afm_113b v2.nv" with an NVRAM offset.</summary>
    internal static bool UsesFile(string rom, string nvName) =>
        nvName.Equals(rom, StringComparison.OrdinalIgnoreCase) || nvName.StartsWith(rom + " v", StringComparison.OrdinalIgnoreCase);

    string? LearnedNv(Session s) => s.TablePath is null ? null
        : _tables.FirstOrDefault(t => t.TablePath.Equals(s.TablePath, StringComparison.OrdinalIgnoreCase))?.NvPath;


    public static bool VpxRunning() => Native.VpxProcessIds().Count > 0;

    /// <summary>
    /// Why the competition's NVRAM file is not certainly the one its table's VPX writes, or null. The file must be the
    /// resolved NVRAM file of an eligible table here, in a folder the VPX setups (their settings files read again now)
    /// still give that table: a folder that moved, or a setup that can't tell its folder, is refused rather than guessed.
    /// </summary>
    internal static string? TargetProblem(LocalCompetition c, IReadOnlyList<TableInfo> tables, Installations inst)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(c.NvPath));
        var mine = tables.Where(t => t.Eligible && t.NvPath is { } p && SamePath(p, c.NvPath)).ToList();
        if (mine.Count == 0) return $"no table here resolves to {c.NvPath} any more";
        foreach (var t in mine)
        {
            var dirs = Inventory.NvramDirsFor(t.TablePath, inst);
            if (dirs.Count == 0) return $"the NVRAM folder of {Path.GetFileName(t.TablePath)} can't be worked out for certain (pinbot scan shows why)";
            if (!dirs.Any(d => SamePath(d, dir!))) return $"{Path.GetFileName(t.TablePath)} now uses {string.Join(" | ", dirs)}, not {dir}";
        }
        return null;
    }

    static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The installations with each VPX setup resolved again from its settings file as it is now.</summary>
    static Installations Refreshed(Installations inst) => inst with
    {
        SetupList = inst.Setups.Select(s => VpxSetups.Resolve(s.Launch, s.Version, inst.Registration ?? new PinMameRegistration(null),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData))).ToList(),
    };

    /// <summary>
    /// When the competition files next need attention: set by events (competitions arrived, a table closed) and by
    /// the clock only where a competition starts or ends, or the coordinator has work it could not finish.
    /// </summary>
    DateTime _nextTick = DateTime.MinValue;
    volatile bool _tickSoon;
    volatile bool _readinessChanged = true;

    void TickIfDue()
    {
        // while a table runs too: the coordinator asks MayTouch for each file, so only that table's file waits
        if (nvram is null || DateTime.UtcNow - _lastExit < QuietPeriod || (!_tickSoon && DateTime.UtcNow < _nextTick)) return;
        _tickSoon = false;
        var comps = LocalState.Load().Competitions;
        nvram.Tick(comps);
        _readinessChanged = true;
        var entries = nvram.LoadEntries();
        _nextTick = NextTick(comps, entries.Where(e => MayTouch(e.NvPath)), DateTime.UtcNow);
        if (nvram.RetrySoon) _nextTick = Min(_nextTick, DateTime.UtcNow + RetryInterval);
        // the library never replaces the ROM of a competition on this VPin: its high-score file is prepared (or about
        // to be), and another ROM file could reset it (docs/LIBRARY.md, Competitions)
        library?.SetHeldRoms(entries.Where(e => e.Blocking).Select(e => e.Rom)
            .Concat(comps.Where(c => DateTime.UtcNow < c.EffectiveEndUtc).Select(c => c.Rom)));
    }

    /// <summary>Whether the table file now at <paramref name="vpx"/> names <paramref name="rom"/> in its script (after VPMAlias). False when it can't be read.</summary>
    internal static bool StillUses(string vpx, string rom, Installations inst)
    {
        try
        {
            if (!File.Exists(vpx) || TableScript.Read(vpx).Script is not { } script) return false;
            return TableScript.FindRoms(script).Select(inst.ResolveAlias).Contains(rom, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
    }

    /// <summary>
    /// A table file the library replaced, removed or moved: the ROM and NVRAM file PinBot saw the old file use are
    /// kept when the new file's script still names that ROM, forgotten otherwise, or go with the file when it only
    /// moved; and the table is read again. Done here, in the loop that owns this state; the library's task only says
    /// what it changed.
    /// </summary>
    void ApplyLibraryChanges()
    {
        if (library is not { HasTableChanges: true }) return;
        try
        {
            foreach (var (from, to) in library.TakeTableChanges())
            {
                // a replaced table whose script still names the ROM PinBot saw it use: that is still true, so it is kept
                // (and the table stays in its competitions); anything else is forgotten until the table is played again
                bool keep = to is null && state.Observed.TryGetValue(from, out var known) && StillUses(from, known.Rom, inst);
                if (!keep)
                {
                    if (state.Observed.Remove(from, out var seen) && to is not null) state.Observed[to] = seen;
                    LocalState.Update(st =>
                    {
                        if (!st.Observed.Remove(from, out var kept)) return false; // nothing was remembered: no disk write
                        if (to is not null) st.Observed[to] = kept;
                        return true;
                    });
                }
                _tablesToRead[from] = 0;
                if (to is not null) _tablesToRead[to] = 0;
            }
        }
        catch (IOException ex) { Log.Warn($"[library] what PinBot remembered about a changed table was not updated: {ex.Message}"); }
    }

    /// <summary>The next moment the coordinator has something to do on its own: a competition starts or ends, or it retries.</summary>
    internal static DateTime NextTick(IEnumerable<LocalCompetition> comps, IEnumerable<Nvram.JournalEntry> entries, DateTime now)
    {
        var next = comps.SelectMany(c => new[] { c.StartsUtc, c.EffectiveEndUtc }).Where(t => t > now).DefaultIfEmpty(DateTime.MaxValue).Min();
        // work the coordinator could not finish (a locked file, a temp file that did not verify): try again shortly;
        // a file whose table is running is not retried on the clock (that table closing triggers the next pass)
        if (entries.Any(e => e.State is Nvram.CompState.BackedUp or Nvram.CompState.PendingRestore or Nvram.CompState.Preparing or Nvram.CompState.Restoring))
            next = Min(next, now + RetryInterval);
        return next;
    }

    static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    /// <summary>Applies the server's competitions: remembered for offline use, new ones logged and prepared right away.</summary>
    /// <remarks>
    /// Called from the waiting connection's thread and from the main loop. The rejected-ROM filter and the comparison
    /// run on the state loaded under the state lock, so a ROM rejected a moment ago is never written back.
    /// </remarks>
    void ApplyCompetitions(List<LocalCompetition> offered)
    {
        HashSet<string> before = [];
        List<LocalCompetition> applied = [];
        bool changed = false;
        LocalState.Update(s =>
        {
            // never prepared again here (the server stops sending them once the inventory says so; this covers the gap)
            applied = offered.Where(c => !RejectedRom.Applies(s, c.Rom, Sync.AutoUpdate.Version)).ToList();
            before = s.Competitions.Select(c => c.Id).ToHashSet();
            changed = applied.Count != s.Competitions.Count || applied.Any(c => !s.Competitions.Contains(c));
            if (changed) s.Competitions = applied;
            return changed; // nothing new: no disk write
        });
        if (!changed) return;
        foreach (var c in applied.Where(c => !before.Contains(c.Id)))
        {
            Log.Info($"[sync] competition {c.Id}: {c.Table} ({c.Rom}) until {c.EffectiveEndUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
            if (!File.Exists(c.NvPath)) Log.Warn($"[sync] competition {c.Id}: {c.Table} was {TableInfo.FirstGameNote}. Play it once, then your games count.");
        }
        _tickSoon = true;
        _readinessChanged = true;
        Wake();
    }

    /// <summary>Wakes the idle loop early (competitions arrived, a table file appeared). Wakes coalesce into one pass.</summary>
    readonly SemaphoreSlim _wake = new(0, 1);

    void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { } // a pass is already due
    }

    /// <summary>
    /// Keeps one request open with the server; the server answers as soon as a competition starts or ends (or a
    /// release is published), so a competition started in Discord is on this cabinet within seconds, also while
    /// another table is being played. An idle connection: a few bytes every 25 s. If it cannot be held, the sync falls
    /// back to fetching every minute.
    /// </summary>
    async Task WatchCompetitionsAsync(CancellationToken ct)
    {
        if (sync is null) return;
        long known = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var (comps, version, release) = await sync.WaitForCompetitionsAsync(_tables, known, ct);
                _liveConnection = true;
                library?.Notify(sync.LibraryNumber, sync.LibraryRole, sync.LibraryNote); // the library works in its own task; this only tells it
                if (version != known) ApplyCompetitions(comps);
                known = version;
                if (release > Sync.AutoUpdate.Version && Sync.AutoUpdate.Enabled && !_updatePending) { _updatePending = true; Wake(); }
                if (sync.PendingSetups > 0 && !_setupsPending) { _setupsPending = true; Wake(); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // anything at all (the server, the network, a busy state file): this loop must outlive it, and while it
                // is down the minute-by-minute sync takes over
                if (ex is not (HttpRequestException or TaskCanceledException or InvalidDataException or System.Text.Json.JsonException))
                    Log.Warn($"[sync] waiting connection: {ex.GetType().Name}: {ex.Message}; retrying in 30 s");
                if (_liveConnection) { _liveConnection = false; _nextSync = Min(_nextSync, DateTime.UtcNow + RetryInterval); }
                try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    Dictionary<long, (string State, string? Detail)> _reported = [];

    /// <summary>Tells the server, when it changes, which competitions this cabinet is ready for (shown on the Discord card).</summary>
    async Task ReportReadinessAsync(CancellationToken ct)
    {
        if (sync is null || nvram is null || !_readinessChanged) return;
        _readinessChanged = false;
        var now = DateTime.UtcNow;
        var entries = nvram.LoadEntries();
        var states = new Dictionary<long, (string State, string? Detail)>();
        foreach (var c in LocalState.Load().Competitions.Where(c => c.IsActive(now)))
        {
            if (!long.TryParse(c.Id, out var id)) continue;
            var e = entries.LastOrDefault(x => x.CompetitionId == c.Id && string.Equals(x.NvPath, c.NvPath, StringComparison.OrdinalIgnoreCase));
            var state = e?.State switch
            {
                Nvram.CompState.Ready => (CompetitionStates.Ready, (string?)null),
                // shown on the leaderboard card to everyone: what it means for them; the technical reason stays in this PC's log
                Nvram.CompState.Refused => (CompetitionStates.Refused, "this table's ROM can't be used for competitions yet"),
                Nvram.CompState.NeedsRecovery => (CompetitionStates.Refused, "needs a check on that VPin (pinbot status)"),
                // shown on the card: a table nobody has played there yet needs one game before games count
                null when !File.Exists(c.NvPath) => (CompetitionStates.Waiting, "never played there: the first game creates the score file and does not count"),
                _ => (CompetitionStates.Waiting, MayTouch(c.NvPath) ? "preparing" : "being played right now"),
            };
            // a cabinet with several revisions of the game is ready once one of them is
            if (!states.TryGetValue(id, out var have) || state.Item1 == CompetitionStates.Ready || have.State != CompetitionStates.Ready && state.Item1 == CompetitionStates.Waiting)
                states[id] = state;
        }
        if (states.Count == _reported.Count && states.All(kv => _reported.TryGetValue(kv.Key, out var r) && r == kv.Value)) return;
        try
        {
            await sync.PushStatesAsync(states.Select(kv => new CompetitionState(kv.Key, kv.Value.State, kv.Value.Detail)).ToList(), ct);
            _reported = states;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { _readinessChanged = true; } // again next time
    }

    /// <summary>Tells the server a table is running (the cabinet is busy, not offline) or no longer is: one request each.</summary>
    async Task ReportPlayingAsync(bool playing, CancellationToken ct)
    {
        if (sync is null) return;
        try { await sync.SetPlayingAsync(playing, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { } // shown as offline at worst
    }

    /// <summary>Table files that appeared, changed or were played for the first time: re-read when idle.</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _tablesToRead = new(StringComparer.OrdinalIgnoreCase);

    public void TableFileChanged(string vpxPath)
    {
        library?.FolderChanged(); // a hint only; without a part in the library it does nothing
        _tablesToRead[vpxPath] = 0;
        Wake();
    }

    /// <summary>
    /// Folders inside the table folders that were renamed, moved in or removed. Windows reports only the folder, not
    /// the files inside, so the tables are looked at again: those whose file is gone, and those in the folder as it is
    /// now. What PinBot learned about a moved table goes with it (<see cref="Inventory.Follow"/>), and so does a
    /// competition file that was in place (the coordinator, asked at once).
    /// </summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _foldersChanged = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Look for everything again, as at a start: Windows lost folder events (too many at once), a watched table folder
    /// is gone (renamed, or its drive went away), or a folder that was absent is there now (a drive or share that came
    /// back). The VPX setups and table folders are found afresh, every table is looked at, and the folders are watched
    /// anew. What PinBot learned about tables on a drive that is away is kept, and counts again when it returns.
    /// </summary>
    volatile bool _rediscover;
    IDisposable? _tableWatchers;
    IReadOnlyList<string> _watchedRoots = [];
    IReadOnlyList<string>? _absent;
    Task? _rootCheck;
    DateTime _nextRootCheck = DateTime.MinValue;
    static readonly TimeSpan RootCheckInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// A folder that keeps failing (a share that is there but errors, a disk on its way out) asks for this again and
    /// again. Asked again soon after the last time, it waits: a minute, then twice as long each time, an hour at most.
    /// </summary>
    DateTime _lastRediscover = DateTime.MinValue, _rediscoverNotBefore = DateTime.MinValue;
    TimeSpan _rediscoverPause = TimeSpan.Zero;

    internal static TimeSpan NextRediscoverPause(TimeSpan pause, TimeSpan sinceLast) =>
        sinceLast > TimeSpan.FromMinutes(10) + pause + pause ? TimeSpan.Zero // quiet for a good while: at once again
        : pause == TimeSpan.Zero ? TimeSpan.FromMinutes(1)
        : TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, TimeSpan.FromHours(1).Ticks));

    void Rediscover()
    {
        if (!_rediscover || !Quiet) return;
        var at = DateTime.UtcNow;
        if (at < _rediscoverNotBefore) return;
        _rediscoverPause = NextRediscoverPause(_rediscoverPause, at - _lastRediscover);
        _lastRediscover = at;
        _rediscoverNotBefore = at + _rediscoverPause;
        if (_rediscoverPause >= TimeSpan.FromMinutes(4))
            Log.Warn($"[tables] the table folders keep changing or failing: looked at again, and not before {_rediscoverPause.TotalMinutes:0} min from now");
        _rediscover = false;
        var st = LocalState.Load();
        try { inst = Installations.Discover(st.TableDirs, st.VpxDirs, st.VpxLaunches); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"[tables] the table folders could not be looked at again ({ex.Message}); tried again in a minute");
            _nextRootCheck = DateTime.UtcNow + RootCheckInterval;
            _absent = null;
            return;
        }
        var roots = inst.TableDirs.Where(Directory.Exists).ToList();
        if (!roots.SequenceEqual(_watchedRoots, StringComparer.OrdinalIgnoreCase))
            Log.Info($"[tables] table folders now: {(roots.Count > 0 ? string.Join("; ", roots) : "none")}");
        _tableWatchers?.Dispose();
        _tableWatchers = WatchTableFolders();
        foreach (var d in roots) _foldersChanged[d] = 0;
        // tables a game was watched on, wherever they are (a folder nothing names)
        foreach (var k in st.Observed.Keys.Where(k => Path.IsPathRooted(k) && File.Exists(k))) _tablesToRead[k] = 0;
        foreach (var t in _tables) _tablesToRead[t.TablePath] = 0;
        _allDirs = inst.AllNvramDirs.Concat(_tables.SelectMany(t => Inventory.NvramDirsFor(t.TablePath, inst)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _absent = null;
        _tickSoon = true;
    }

    /// <summary>
    /// Once a minute while idle, off this loop's thread (a share that is offline can take seconds to say so): are the
    /// watched table folders still there, and is a folder that was absent there now? Either asks for <see cref="Rediscover"/>.
    /// </summary>
    void CheckRoots()
    {
        var now = DateTime.UtcNow;
        if (now < _nextRootCheck || _rootCheck is { IsCompleted: false }) return;
        _nextRootCheck = now + RootCheckInterval;
        var watched = _watchedRoots;
        var before = _absent;
        var st = state; // as known in memory: nothing is read from disk for this
        var wanted = st.TableDirs.Concat(st.VpxDirs).Concat(inst.Setups.SelectMany(s => s.TableDirs))
            .Concat(st.Observed.Keys.Select(k => Path.IsPathRooted(k) ? Path.GetPathRoot(k) : null).OfType<string>())
            .Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (watched.Count + wanted.Count == 0) return;
        _rootCheck = Task.Run(() =>
        {
            try
            {
                var absent = wanted.Where(d => !Directory.Exists(d)).ToList();
                bool back = before is not null && before.Any(d => !absent.Contains(d, StringComparer.OrdinalIgnoreCase));
                _absent = absent;
                if (back || watched.Any(d => !Directory.Exists(d))) { _rediscover = true; Wake(); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        });
    }

    void TableFolderChanged(string path)
    {
        _foldersChanged[path] = 0;
        Wake();
    }

    void ReadChangedFolders()
    {
        if (_foldersChanged.IsEmpty) return;
        var folders = _foldersChanged.Keys.ToList();
        foreach (var f in folders) _foldersChanged.TryRemove(f, out _);
        var known = _tables.Select(t => t.TablePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in known.Where(p => !File.Exists(p))) _tablesToRead[gone] = 0;
        foreach (var folder in folders)
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var vpx in Inventory.SafeEnumerate(folder))
                    if (!known.Contains(vpx)) _tablesToRead[vpx] = 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // gone again, or closed: its tables show when played
        }
        _tickSoon = true; // a competition file that moved with its table is followed now, not at the next game
    }

    /// <summary>
    /// Where the score files of a ROM's tables are now, for the coordinator; null while tables are waiting to be read
    /// again (it then decides nothing about a file that moved).
    /// </summary>
    IReadOnlyList<string>? NvramFilesNow(string rom) => _rediscover || !_foldersChanged.IsEmpty || !_tablesToRead.IsEmpty ? null
        : _tables.Where(t => t.NvPath is not null && string.Equals(t.Rom, rom, StringComparison.OrdinalIgnoreCase)).Select(t => t.NvPath!).ToList();

    /// <summary>A shared fix shows its whole change: larger ones are a new version of the table, not a fix.</summary>
    const int MaxFixDiff = 16_000;

    /// <summary>Re-reads only the tables that changed; the server hears about it only if the list really changed.</summary>
    void RefreshTables()
    {
        if (!Quiet) return;
        ReadChangedFolders();
        if (_tablesToRead.IsEmpty) return;
        var paths = _tablesToRead.Keys.ToList();
        foreach (var p in paths) _tablesToRead.TryRemove(p, out _);
        var current = LocalState.Load();
        var list = _tables.ToList();
        bool changed = false;
        // a drive or share that is not there now: its tables are away, not gone. They stay as they were known (and
        // on the server), and are read again when it is back. Asked once per drive: a share that is off answers slowly.
        var driveThere = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Away(string path)
        {
            if (Path.GetPathRoot(path) is not { Length: > 0 } drive) return false;
            if (!driveThere.TryGetValue(drive, out var there)) driveThere[drive] = there = Directory.Exists(drive);
            return !there;
        }
        foreach (var path in paths)
        {
            int i = list.FindIndex(t => t.TablePath.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (Away(path)) continue;
            if (!File.Exists(path))
            {
                if (i >= 0) { list.RemoveAt(i); changed = true; }
                continue;
            }
            var info = Inventory.Describe(path, inst, maps, current, scriptCache);
            // the script changed but not the version: the changed lines go with the table list, to be offered as a fix
            if (i >= 0 && list[i].Meta is { ScriptHash: { } was } old && info.Meta is { ScriptHash: { } now } meta && was != now
                && old.Version == meta.Version && ScriptStore.Load(was) is { } before && ScriptStore.Load(now) is { } after
                && ScriptDiff.Make(before, after) is { Length: <= MaxFixDiff } diff)
                info = info with { Change = new(was, diff) };
            if (i >= 0 && Sync.AgentSync.Inventory([list[i]], current).SequenceEqual(Sync.AgentSync.Inventory([info], current))
                && Sync.AgentSync.Files([list[i]]).SequenceEqual(Sync.AgentSync.Files([info]))) { list[i] = info; continue; }
            if (i >= 0) list[i] = info; else list.Add(info);
            changed = true;
            Log.Info($"[tables] {Path.GetFileNameWithoutExtension(path)}: {(info.Eligible ? $"eligible ({info.Rom})" : info.Problem)}");
        }
        scriptCache?.Save();
        _tables = list;
        if (changed) { _inventorySent = false; _nextSync = DateTime.MinValue; }
    }

    /// <summary>
    /// How far this PC's clock is from the server's (the server's minus this PC's), once that is more than half a
    /// minute. A game's end is stamped with the server's time and its deadline judged by it, so a PC whose clock is
    /// wrong loses no score: the server refuses results from "the future". Remembered, for games played offline.
    /// </summary>
    TimeSpan _serverOffset = TimeSpan.FromSeconds(state.ServerOffsetSeconds ?? 0);

    /// <summary>From this much, the owner is told (window and status): Windows should be keeping the clock right.</summary>
    public static readonly TimeSpan ClockSaid = TimeSpan.FromMinutes(2);

    internal static string ClockText(TimeSpan serverMinusPc) =>
        $"This PC's clock is {Math.Abs(serverMinusPc.TotalMinutes):0} min {(serverMinusPc < TimeSpan.Zero ? "ahead of" : "behind")} the server's. " +
        "PinBot stamps your scores with the server's time, so they still count. Set the clock in Windows (Settings, Time & language) to be safe.";

    void NoteClock(TimeSpan? offset)
    {
        if (offset is not { } o) return;
        var use = Math.Abs(o.TotalSeconds) < 30 ? TimeSpan.Zero : o;
        if (Math.Abs((use - _serverOffset).TotalSeconds) < 30) return;
        bool wasSaid = _serverOffset.Duration() >= ClockSaid;
        _serverOffset = use;
        try { LocalState.Update(s => { s.ServerOffsetSeconds = use == TimeSpan.Zero ? null : use.TotalSeconds; }); } catch (IOException) { }
        if (use.Duration() >= ClockSaid) Log.Warn(ClockText(use));
        else if (wasSaid) Log.Good("This PC's clock agrees with the server's again.");
    }

    /// <summary>A moment on this PC's clock as the server's clock has it.</summary>
    DateTime ServerTime(DateTime local) => local + _serverOffset;

    /// <summary>The competition for this NVRAM file that was running when a game started (it had begun, not ended), if any.</summary>
    internal static LocalCompetition? CompetitionAtStart(IEnumerable<LocalCompetition> competitions, string nvPath, DateTime startedUtc) =>
        competitions.FirstOrDefault(c => string.Equals(c.NvPath, nvPath, StringComparison.OrdinalIgnoreCase)
                                         && startedUtc >= c.StartsUtc && startedUtc < c.EffectiveEndUtc);

    /// <summary>Whether this session's new entries count for the competition that owns the NVRAM file, if any.</summary>
    (string Id, bool Counts, string Text)? CompetitionVerdict(Session s, DateTime exited, string nvPath)
    {
        exited = ServerTime(exited); // deadlines are the server's
        var owner = nvram?.Owner(nvPath);
        if (owner is null || owner.State is not (Nvram.CompState.Ready or Nvram.CompState.PendingRestore))
        {
            // the competition had begun but its file was not in place yet (the game started first): the game ran on
            // the table's own high scores, and a new entry there was still earned during the competition
            var running = s.StartObserved ? CompetitionAtStart(LocalState.Load().Competitions, nvPath, ServerTime(s.StartedUtc)) : null;
            if (running is null || nvram is null) return null;
            if (exited >= running.EffectiveEndUtc) return (running.Id, false, $"session exited after the deadline {running.EffectiveEndUtc:yyyy-MM-dd HH:mm}Z");
            return (running.Id, true, $"deadline {running.EffectiveEndUtc:yyyy-MM-dd HH:mm}Z; played on the table's own high scores (the competition file was not in place yet)");
        }
        var comp = LocalState.Load().Competitions.FirstOrDefault(c => c.Id == owner.CompetitionId);
        string id = owner.CompetitionId;
        if (comp is null) return (id, false, "competition no longer exists");
        if (owner.ReadyAtUtc is null || owner.ReadyAtUtc > s.StartedUtc || !s.StartObserved)
            return (id, false, "competition file was not in place when this session started");
        if (exited >= comp.EffectiveEndUtc) return (id, false, $"session exited after the deadline {comp.EffectiveEndUtc:yyyy-MM-dd HH:mm}Z");
        return (id, true, $"deadline {comp.EffectiveEndUtc:yyyy-MM-dd HH:mm}Z");
    }

    internal sealed class Session
    {
        public required string Id;
        public required int Pid;
        public required string Exe;
        public Process? Handle;
        public string? CommandLine;
        /// <summary>The exe and settings file this VPX runs with, and so its NVRAM folder (null: unknown).</summary>
        public VpxSetup? Setup;
        public string? TablePath;
        public DateTime StartedUtc;
        public bool StartObserved;
        /// <summary>VPX processes that ran at the same time as this one.</summary>
        public readonly List<Session> Others = [];
        /// <summary>Predecessors this session's baseline was re-read after (their exit-time NVRAM writes are theirs, not ours).</summary>
        public readonly HashSet<Session> RebasedAfter = [];
        public IReadOnlyList<string> ExpectedRoms = [];
        /// <summary>The table's ROM is confirmed (seen in a session, or its script's ROM matches an existing .nv): only then
        /// are other tables' competition files handled while this one runs.</summary>
        public bool RomConfirmed;
        public DateTime? ExitedUtc;
        /// <summary>When the process started (Windows), to tell its plugin file from one of an earlier process with the same id.</summary>
        public DateTime? ProcessStartUtc;
        /// <summary>
        /// What its PinBot plugin (VPX 10.9) last said. Without the plugin (Seq 0) the whole process is one game, as
        /// always; with it, this session is one game, or the wheel (or editor) between games.
        /// </summary>
        public BridgeView Bridge = new(0, true, null);
        /// <summary>When this session started sitting on the wheel or editor (no game, nothing loading).</summary>
        public DateTime? RestingSinceUtc;
        /// <summary>On the wheel or in the editor: no game runs and none is loading (only known through the plugin).</summary>
        public bool Resting => Bridge.Seq > 0 && !Bridge.Game && Bridge.EndingUtc is null && RestingSinceUtc is not null;
        public required NvramSnapshot Baseline;
        /// <summary>Other tables' NVRAM files PinBot swapped or restored while this one ran: changed, but not by this game.</summary>
        public readonly HashSet<string> ReplacedByPinBot = new(StringComparer.OrdinalIgnoreCase);
    }

    readonly Dictionary<int, Session> _active = [];

    /// <summary>Every NVRAM folder known: watched by a session whose own folder can't be worked out (one VPX runs at a time).</summary>
    IReadOnlyList<string> _allDirs = inst.AllNvramDirs
        .Concat(initialTables.SelectMany(t => Inventory.NvramDirsFor(t.TablePath, inst)))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The folders a VPX using the registered VPinMAME (its PinMAME plugin turned off) may write.</summary>
    readonly IReadOnlyList<string> _registeredDirs = inst.GlobalNvramDirs
        .Concat(initialTables.Where(t => !inst.Setups.Any(s => s.Claims(t.TablePath))).SelectMany(t => Inventory.NvramDirsFor(t.TablePath, inst)))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// How often PinBot looks for a starting VPX while none runs. Noticing a start late loses nothing: a game's start
    /// time comes from Windows, PinMAME writes NVRAM only when it exits, and competition files are never touched without
    /// asking Windows afresh (<see cref="MayTouch"/>). A "game" shorter than this cannot post a score anyway.
    /// </summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    public async Task RunAsync(CancellationToken ct)
    {
        Log.Info($"watching for VPinball*.exe; NVRAM folders watched: {_allDirs.Count}");
        foreach (var d in _allDirs) Log.Info($"  nvram: {d}");
        if (inst.OnlyOldVpx) Log.Warn($"Only VPX {inst.Setups[0].VersionText} was found on this PC, so no scores are read and no competition is prepared. {VpxSetups.NeedsNewerVpx}.");
        else if (_allDirs.Count == 0) Log.Warn("no NVRAM folder known: sessions will be observed but no scores can be read");

        if (nvram != null)
        {
            // the coordinator runs on this loop's thread, like everything that reads _active
            nvram.Replaced = path => { foreach (var s in _active.Values) s.ReplacedByPinBot.Add(path); };
            nvram.TargetCheck = c => TargetProblem(c, _tables, Refreshed(inst));
            nvram.WhereNow = NvramFilesNow;
            nvram.Recover();
            Log.Info($"competition NVRAM: journal at {nvram.Root}; a table's file changes only while that table is closed");
        }

        Poll(startup: true);
        VpxBridge.DeleteStale(_active.Keys.ToList());
        await ApplyBridgeAsync(ct); // a VPX already open: its plugin says whether it sits on the wheel
        await SyncPlayingAsync(ct);
        _tableWatchers = WatchTableFolders();
        using var tableFiles = new Disposables([new Late(() => _tableWatchers)]);
        using var bridgeFiles = VpxBridge.Watch(Wake);
        _bridgeWatched = bridgeFiles is not null;
        var watching = Task.Run(() => WatchCompetitionsAsync(ct), CancellationToken.None);
        bool trimmed = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_active.Count > 0 && _active.Values.All(s => s.Handle != null))
                    await WaitForExitOrWakeAsync(BridgeRecheck(DateTime.UtcNow), ct); // a table runs: asleep until it exits, its plugin writes, or a competition arrives
                else
                    await _wake.WaitAsync(PollInterval, ct);

                var ended = Poll(startup: false);
                foreach (var s in ended)
                {
                    await ReportAsync(s, ct);
                    VpxBridge.Delete(s.Pid);
                    _pluginCheck = true; // a 10.9 VPX closed: its plugin files can be replaced now
                }
                // VPX 10.9 with PinBot's plugin: games that ended on the wheel while VPX stays open
                var games = await ApplyBridgeAsync(ct);
                if (ended.Count + games > 0)
                {
                    _lastExit = DateTime.UtcNow; // its NVRAM has settled: the quiet period counts from here
                    _tickSoon = true;
                    _readinessChanged = true;
                    trimmed = false;
                }
                await SyncPlayingAsync(ct);
                // the library works in its own task, and only while no table runs
                library?.SetIdle(!Playing && Quiet, _active.Count);

                // event-driven, also while a table runs: competition files of other tables, and the card's readiness
                TickIfDue();
                await ReportReadinessAsync(ct);
                if (Playing) continue;

                if (ended.Count + games > 0) await MaybeSyncAsync(now: true, ct); // upload the game's results at once
                // idle (no VPX, or each one on its wheel): each step checks in-memory flags first and touches disk or
                // network only when due
                ApplyLibraryChanges();
                CheckRoots();
                Rediscover();
                RefreshTables();
                await MaybeSyncAsync(now: false, ct);
                MaybeInstallPlugin();
                await MaybeUpdateAsync(ct);
                await MaybeInstallSetupsAsync(ct);
                if (!trimmed && Quiet) { Native.TrimMemory(); trimmed = true; }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                // one bad pass must never stop monitoring
                Log.Error($"watch loop: {ex}");
            }
        }
        await watching;
    }

    /// <summary>
    /// Returns when a running table exits or something needs attention (Windows signals the exit; nothing is checked
    /// meanwhile). The waits that did not fire are cancelled, so none of them consumes a later signal.
    /// </summary>
    async Task WaitForExitOrWakeAsync(TimeSpan? limit, CancellationToken ct)
    {
        using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var waits = _active.Values.Select(s => s.Handle!.WaitForExitAsync(done.Token)).Append(_wake.WaitAsync(done.Token)).ToList();
            if (limit is { } l) waits.Add(Task.Delay(l, done.Token));
            await await Task.WhenAny(waits);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            await Task.Delay(PollInterval, ct); // a handle cannot be waited on: fall back to looking
        }
        finally { done.Cancel(); }
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// New or changed .vpx files in the table folders: Windows reports them (no scanning); they are read when idle.
    /// </summary>
    /// <summary>Disposes whatever is there at the end (the watchers are replaced when the table folders change).</summary>
    sealed class Late(Func<IDisposable?> current) : IDisposable
    {
        public void Dispose() => current()?.Dispose();
    }

    IDisposable WatchTableFolders()
    {
        var watchers = new List<FileSystemWatcher>();
        var roots = inst.TableDirs.Where(Directory.Exists).ToList();
        _watchedRoots = roots;
        // Windows gave up on events (too many changes at once) or the folder is gone: everything is looked at again
        void Lost(object _, ErrorEventArgs e) { _rediscover = true; Wake(); }
        foreach (var dir in roots)
        {
            try
            {
                var w = new FileSystemWatcher(dir, "*.vpx")
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                    InternalBufferSize = 8192,
                };
                w.Created += (_, e) => TableFileChanged(e.FullPath);
                w.Changed += (_, e) => TableFileChanged(e.FullPath);
                w.Deleted += (_, e) => TableFileChanged(e.FullPath);
                w.Renamed += (_, e) => { TableFileChanged(e.OldFullPath); TableFileChanged(e.FullPath); };
                w.Error += Lost;
                w.EnableRaisingEvents = true;
                watchers.Add(w);
                // a folder renamed or moved: Windows says nothing about the table files inside it
                var folders = new FileSystemWatcher(dir)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.DirectoryName,
                    InternalBufferSize = 8192,
                };
                folders.Created += (_, e) => TableFolderChanged(e.FullPath);
                folders.Deleted += (_, e) => TableFolderChanged(e.FullPath);
                folders.Renamed += (_, e) => TableFolderChanged(e.FullPath);
                folders.Error += Lost;
                folders.EnableRaisingEvents = true;
                watchers.Add(folders);
                // a new or replaced backglass changes the table's description (table-update posts), not its competitions
                var b = new FileSystemWatcher(dir, "*.directb2s")
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                    InternalBufferSize = 8192,
                };
                // a file next to a table (backglass, settings): the table is read again when idle
                void BackglassChanged(string path)
                {
                    var vpx = Path.ChangeExtension(path, ".vpx");
                    if (File.Exists(vpx)) TableFileChanged(vpx);
                }
                b.Created += (_, e) => BackglassChanged(e.FullPath);
                b.Changed += (_, e) => BackglassChanged(e.FullPath);
                b.Deleted += (_, e) => BackglassChanged(e.FullPath);
                b.Renamed += (_, e) => { BackglassChanged(e.OldFullPath); BackglassChanged(e.FullPath); };
                b.Error += Lost;
                b.EnableRaisingEvents = true;
                watchers.Add(b);
                // a table's .ini holds its view (POV): VPX writes it when a table's settings are saved
                var p = new FileSystemWatcher(dir, "*.ini")
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                    InternalBufferSize = 8192,
                };
                p.Created += (_, e) => BackglassChanged(e.FullPath);
                p.Changed += (_, e) => BackglassChanged(e.FullPath);
                p.Deleted += (_, e) => BackglassChanged(e.FullPath);
                p.Renamed += (_, e) => { BackglassChanged(e.OldFullPath); BackglassChanged(e.FullPath); };
                p.Error += Lost;
                p.EnableRaisingEvents = true;
                watchers.Add(p);
                // a sidecar .vbs is the table's script: a fix written next to it changes the table
                var v = new FileSystemWatcher(dir, "*.vbs")
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                    InternalBufferSize = 8192,
                };
                v.Created += (_, e) => BackglassChanged(e.FullPath);
                v.Changed += (_, e) => BackglassChanged(e.FullPath);
                v.Deleted += (_, e) => BackglassChanged(e.FullPath);
                v.Renamed += (_, e) => { BackglassChanged(e.OldFullPath); BackglassChanged(e.FullPath); };
                v.Error += Lost;
                v.EnableRaisingEvents = true;
                watchers.Add(v);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                Log.Warn($"new tables in {dir} are noticed only when PinBot restarts: {ex.Message}");
            }
        }
        return new Disposables(watchers);
    }

    sealed class Disposables(IEnumerable<IDisposable> items) : IDisposable
    {
        public void Dispose() { foreach (var i in items) i.Dispose(); }
    }

    /// <summary>
    /// Finds VPX processes that started and ones that exited. After a table ran, a VPX found now may have started
    /// while PinBot slept: its real start time (from Windows) is what the overlap and relaunch rules judge.
    /// </summary>
    List<Session> Poll(bool startup)
    {
        var running = Native.VpxProcessIds().ToHashSet();
        foreach (var pid in running.Where(pid => !_active.ContainsKey(pid)))
        {
            Process p;
            try { p = Process.GetProcessById(pid); }
            catch (ArgumentException) { continue; } // already gone
            var s = Begin(p, startObserved: !startup);
            foreach (var other in _active.Values)
            {
                other.Others.Add(s);
                s.Others.Add(other);
            }
            _active[pid] = s;
        }


        var ended = _active.Values.Where(s => !running.Contains(s.Pid) || (s.Handle?.HasExited ?? false)).ToList();
        foreach (var s in ended) _active.Remove(s.Pid);

        return ended;
    }

    Session Begin(Process p, bool startObserved)
    {
        int pid = p.Id;
        string exe = p.ProcessName + ".exe";
        Process? handle = null;
        DateTime started = DateTime.UtcNow;
        try { started = p.StartTime.ToUniversalTime(); handle = p; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            p.Dispose(); // e.g. VPX elevated while the agent is not: exit time falls back to detection time
        }
        var cmd = QueryCommandLine(pid);
        var table = ResolveTable(TableFromCommandLine(cmd), inst.VpxDirs.Concat(inst.TableDirs), _tables.Select(t => t.TablePath));
        var info = table is null ? null : _tables.FirstOrDefault(t => t.TablePath.Equals(table, StringComparison.OrdinalIgnoreCase))
                                          ?? Inventory.Describe(table, inst, maps, state);
        var expected = info is null ? [] : info.ScriptRoms.Concat(info.Rom is null ? [] : [info.Rom])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var setup = ResolveSetup(p, cmd);
        var dirs = setup is { TooOld: true } ? [] : WithRemembered(SessionDirs(setup, table, inst, _tables, _registeredDirs, _allDirs), table);

        var s = new Session
        {
            Id = "s-" + Guid.NewGuid().ToString("N")[..8],
            Pid = pid,
            Exe = exe,
            Handle = handle,
            CommandLine = cmd,
            Setup = setup,
            TablePath = table,
            StartedUtc = started,
            ProcessStartUtc = handle is null ? null : started,
            StartObserved = startObserved,
            ExpectedRoms = expected,
            RomConfirmed = info is { Rom: not null, NvState: NvState.Resolved, RomSource: RomSource.Observed or RomSource.Script },
            Baseline = NvramSnapshot.Capture(dirs, expected, maps),
        };
        Log.Info($"[{s.Id}] VPX start  pid={s.Pid} exe={s.Exe} table={table ?? "(unknown)"} rom={(expected.Count > 0 ? string.Join("/", expected) : "(unknown)")}"
                 + $" baseline_files={s.Baseline.Bytes.Count}{(startObserved ? "" : " ALREADY RUNNING AT AGENT START")}");
        if (cmd is null) Log.Warn($"[{s.Id}] command line unavailable (access denied?) - table identity unknown");
        else if (table is null)
            Log.Info($"[{s.Id}] no .vpx on the command line ({(setup?.IniPath is { } ini ? $"table read from {ini} when its NVRAM changes" : "table unknown; scores still read from NVRAM")}): {cmd}");
        if (setup is { TooOld: true }) Log.Warn($"[{s.Id}] VPX {setup.VersionText}: this game's scores are not read. {VpxSetups.NeedsNewerVpx}.");
        else if (setup is null) Log.Warn($"[{s.Id}] VPX setup unknown: watching every known NVRAM folder ({dirs.Count})");
        else if (!setup.Certain && table is not null && setup.NvramFor(table) is { } ownFolder)
            Log.Info($"[{s.Id}] VPX {setup.VersionText}{(setup.IniPath is { } own ? $" settings {own}" : "")}; NVRAM {ownFolder} [the table's own pinmame folder]; every known NVRAM folder is watched too ({dirs.Count})");
        else if (!setup.Certain) Log.Warn($"[{s.Id}] VPX {setup.VersionText} NVRAM folder unknown ({setup.Problem}): watching every known NVRAM folder ({dirs.Count})");
        else Log.Info($"[{s.Id}] VPX {setup.VersionText}{(setup.IniPath is { } i ? $" settings {i}" : "")}; NVRAM {string.Join(", ", dirs)} [{setup.NvramSource}]");
        return s;
    }

    /// <summary>
    /// This VPX's setup from its exe and command line (-PrefPath / -Ini), remembered so `pinbot scan` lists it from then
    /// on. Null when the process can't be read (then every known NVRAM folder is watched).
    /// </summary>
    VpxSetup? ResolveSetup(Process p, string? cmd)
    {
        string? exe = null;
        try { exe = p.MainModule?.FileName; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
        if (VpxLaunch.FromCommandLine(cmd, exe) is not { } launch) return null;
        var setup = VpxSetups.Resolve(launch, VpxSetups.ExeVersion(launch.Exe), inst.Registration ?? new PinMameRegistration(null),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        if (!inst.Setups.Any(x => x.Launch.SameAs(launch)) && !_seenSetups.Any(x => x.Launch.SameAs(launch))) _seenSetups.Add(setup);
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
    /// Also the folder this table's game wrote to the last time it was watched, so that what PinBot remembers and
    /// what it works out can never look past each other: whichever file the game changes is seen, and remembered.
    /// </summary>
    IReadOnlyList<string> WithRemembered(IReadOnlyList<string> dirs, string? table) => WithRemembered(dirs, table, state);

    internal static IReadOnlyList<string> WithRemembered(IReadOnlyList<string> dirs, string? table, LocalState state) =>
        table is not null && state.Observed.TryGetValue(table, out var seen) && Path.GetDirectoryName(seen.NvPath) is { } dir
        && Directory.Exists(dir) && !dirs.Contains(dir, StringComparer.OrdinalIgnoreCase)
            ? [.. dirs, dir]
            : dirs;

    /// <summary>
    /// The NVRAM folders to baseline and diff for one VPX session. A VPX running its own PinMAME plugin writes only its
    /// setup's folder (the table's own pinmame folder when it has one): exactly that, or, with the table not known yet
    /// (started on the 10.9 wheel), that folder plus the table-own folders of its tables. A VPX using the registered
    /// VPinMAME: the registered folders, as always. Unknown setup, or one whose shared folder is not certain: every
    /// known folder, and the table's own.
    /// </summary>
    internal static IReadOnlyList<string> SessionDirs(VpxSetup? setup, string? table, Installations inst, IReadOnlyList<TableInfo> tables,
        IReadOnlyList<string> registeredDirs, IReadOnlyList<string> allDirs)
    {
        static List<string> Distinct(IEnumerable<string> d) => d.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (setup is { TooOld: true }) return []; // nothing is read from a VPX before 10.9; the game still keeps files off limits
        if (setup is not { Certain: true })
            return Distinct(table is null ? allDirs : allDirs.Concat(Inventory.NvramDirsFor(table, inst)));
        if (setup.UsesPlugin)
            return table is not null ? [setup.NvramFor(table)!]
                : Distinct(tables.Where(t => setup.Claims(t.TablePath)).Select(t => VpxSetups.TableLocalNvram(t.TablePath)).OfType<string>()
                    .Where(Directory.Exists).Prepend(setup.NvramDir!));
        return Distinct(table is null ? registeredDirs : registeredDirs.Concat(Inventory.NvramDirsFor(table, inst)));
    }

    /// <summary>
    /// A VPX started on its own wheel names no table: the one it launched is [Frontend] LastTable in its settings file
    /// (saved as the table loads). Taken only when every changed file is that table's ROM: LastTable also follows the
    /// wheel, so after browsing it can name another table.
    /// </summary>
    internal static string? TableFromLastTable(string? lastTable, IReadOnlyCollection<string> tableRoms, IReadOnlyList<string> changed, out string? why)
    {
        why = null;
        if (lastTable is null) { why = "no [Frontend] LastTable in the settings file"; return null; }
        if (!File.Exists(lastTable)) { why = $"LastTable {lastTable} does not exist"; return null; }
        var wrote = changed.Select(HighScoreReader.RomFromFileName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (tableRoms.Count == 0 || wrote.Any(r => !tableRoms.Contains(r, StringComparer.OrdinalIgnoreCase)))
        {
            why = $"LastTable {Path.GetFileName(lastTable)} ({(tableRoms.Count == 0 ? "no ROM known" : string.Join("/", tableRoms))}) did not write {string.Join(", ", wrote)}";
            return null;
        }
        return lastTable;
    }

    /// <summary>For a session that started without a table: the table from its settings file, once its NVRAM changed.</summary>
    void AdoptLastTable(Session s, IReadOnlyList<string> changed)
    {
        if (s.TablePath != null || changed.Count == 0 || s.Setup?.IniPath is not { } ini) return;
        var last = VpxSetups.LastTable(ini);
        var info = last is null || !File.Exists(last) ? null
            : _tables.FirstOrDefault(t => t.TablePath.Equals(last, StringComparison.OrdinalIgnoreCase)) ?? Inventory.Describe(last, inst, maps, state);
        var roms = info is null ? [] : info.ScriptRoms.Concat(info.Rom is null ? [] : [info.Rom]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (TableFromLastTable(last, roms, changed, out var why) is { } table)
        {
            s.TablePath = table;
            Log.Info($"[{s.Id}] table {table} (the one VPX launched from its wheel: LastTable in {ini})");
        }
        else Log.Info($"[{s.Id}] table left unknown: {why}");
    }

    /// <param name="gameEndedUtc">Set for a game that ended while its VPX stays open (VPX 10.9 wheel, PinBot's plugin); null when VPX exited.</param>
    async Task ReportAsync(Session s, CancellationToken ct, DateTime? gameEndedUtc = null)
    {
        DateTime exited = DateTime.UtcNow;
        if (gameEndedUtc is { } e) exited = e;
        else
        {
            try { if (s.Handle is { HasExited: true }) exited = s.Handle.ExitTime.ToUniversalTime(); }
            catch (InvalidOperationException) { }
            s.Handle?.Dispose();
        }

        bool game = s.Bridge.Game;
        Log.Info(gameEndedUtc is null
            ? $"[{s.Id}] VPX exit   pid={s.Pid} exited_utc={exited:O} - waiting for NVRAM to settle"
            : $"[{s.Id}] {(game ? "game end" : "wheel left")} pid={s.Pid} at_utc={exited:O} (VPX stays open) - waiting for NVRAM to settle");
        var (stable, after) = await NvramSnapshot.WaitForStableAsync(s.Baseline.Dirs, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), ct);
        var changed = ChangedByGame(s.Baseline.ChangedFiles(after), s.ReplacedByPinBot);
        if (!game && changed.Count == 0)
        {
            // time on the wheel (or editor) with no game: nothing to report
            s.ExitedUtc = exited;
            return;
        }
        AdoptLastTable(s, changed);

        var outcomes = new List<RomOutcome>();
        foreach (var path in changed)
        {
            var o = s.Baseline.Analyze(path, maps);
            for (int i = 0; i < 5 && o.After?.Status == ExtractStatus.FileLocked; i++)
            {
                await Task.Delay(1000, ct);
                o = s.Baseline.Analyze(path, maps);
            }
            outcomes.Add(o);
        }

        var sessionProblems = new List<string>();
        if (!s.StartObserved) sessionProblems.Add("session began before the agent started: baseline not trustworthy");
        if (OverlapProblem(s, exited) is { } overlap) sessionProblems.Add(overlap);
        if (!stable) sessionProblems.Add("NVRAM folders kept changing for 30 s after exit");

        var verdicts = outcomes.ToDictionary(o => o.NvPath, o => CompetitionVerdict(s, exited, o.NvPath), StringComparer.OrdinalIgnoreCase);
        foreach (var o in outcomes.Where(o => o.Diff?.SuspectedReset == true)) DetectRejection(s, o);
        LearnAssociation(s, changed);
        if (s.TablePath != null) _tablesToRead[s.TablePath] = 0; // a first play can make a table eligible
        Print(s, exited, changed, outcomes, sessionProblems, verdicts, vpxStillOpen: gameEndedUtc is not null);
        // a table's first game here, during its competition: said plainly, so nobody waits for a score that can't come
        foreach (var o in outcomes.Where(o => !s.Baseline.Stamps.ContainsKey(o.NvPath)))
            if (CompetitionAtStart(LocalState.Load().Competitions, o.NvPath, s.StartedUtc) is { } first)
            {
                Log.Warn($"[{s.Id}] {first.Table}: this was its first game on this VPin. It created the table's score file and does not count for " +
                         "the competition. Your next game on it counts.");
                _readinessChanged = true;
            }
        QueueResults(s, exited, outcomes, sessionProblems, verdicts);
        AppendJournal(s, exited, outcomes, sessionProblems, verdicts);
        s.ExitedUtc = exited;

        // a table relaunched as this one closed: what this session just saved is not the newcomer's doing, so the
        // newcomer starts counting from here (PinMAME writes NVRAM when it exits, so it has written nothing yet)
        foreach (var o in s.Others.Where(o => IsHandoff(s, exited, o) && _active.ContainsKey(o.Pid)))
        {
            o.Baseline = NvramSnapshot.Capture(o.Baseline.Dirs, o.ExpectedRoms, maps);
            o.RebasedAfter.Add(s);
            Log.Info($"[{o.Id}] started while {s.Id} was closing: its starting point was re-read after {s.Id}'s scores were saved");
        }
    }

    /// <summary>
    /// A ROM that wiped its high-score table during a game on a competition file rejected that file (its checks found
    /// something the competition image got wrong). The ROM is taken off this cabinet's competition list until a
    /// release fixes it: the competition is dropped here (so the player's own file is restored once the table is
    /// closed), the server is told at once, and the three files needed to find the fix are kept.
    /// </summary>
    void DetectRejection(Session s, RomOutcome o)
    {
        var owner = nvram?.Owner(o.NvPath);
        if (owner is null || !PlayedOnCompetitionFile(owner, s.StartObserved, s.StartedUtc)) return;
        if (RejectedRom.Applies(LocalState.Load(), o.Rom, Sync.AutoUpdate.Version)) return;

        var now = DateTime.UtcNow;
        var dir = Path.Combine(LocalState.Dir, "diagnostics", $"{o.Rom}-{now:yyyyMMddTHHmmss}");
        try
        {
            Directory.CreateDirectory(dir);
            if (s.Baseline.Bytes.TryGetValue(o.NvPath, out var before)) File.WriteAllBytes(Path.Combine(dir, "competition-file.nv"), before);
            if (Scoring.HighScoreReader.ReadShared(o.NvPath).Bytes is { } after) File.WriteAllBytes(Path.Combine(dir, "after-game.nv"), after);
            if (File.Exists(owner.BackupPath)) File.Copy(owner.BackupPath, Path.Combine(dir, "original.nv"), overwrite: true);
        }
        catch (IOException ex) { Log.Warn($"[{s.Id}] some diagnostic files could not be saved: {ex.Message}"); }

        LocalState.Update(st =>
        {
            st.RejectedRoms[o.Rom] = new RejectedRom(now, Sync.AutoUpdate.Version, owner.CompetitionId, dir);
            st.Competitions.RemoveAll(c => string.Equals(c.Rom, o.Rom, StringComparison.OrdinalIgnoreCase)); // restore even offline
        });
        _tickSoon = true;
        Log.Error($"[{s.Id}] {o.Rom} reset its high scores on the competition file: it is no longer offered for competitions on this " +
                  $"VPin, and your own high scores are put back once no table is running. The files needed to fix it are in {dir}. " +
                  Setup.ReportHint);
        _inventorySent = false;      // the server learns the ROM is not eligible here
        _nextSync = DateTime.MinValue; // at once
    }

    /// <summary>Whether the ROM loaded the competition file: it was in place before the game started (seen starting).</summary>
    internal static bool PlayedOnCompetitionFile(Nvram.JournalEntry owner, bool startObserved, DateTime startedUtc) =>
        owner.State is Nvram.CompState.Ready or Nvram.CompState.PendingRestore
        && startObserved && owner.ReadyAtUtc is { } ready && ready <= startedUtc;

    /// <summary>A VPX started this close to another one's exit is a relaunch, not a second game running alongside.</summary>
    public static readonly TimeSpan HandoffWindow = TimeSpan.FromSeconds(15);

    internal static bool IsHandoff(Session earlier, DateTime earlierExit, Session later) =>
        later.StartedUtc >= earlier.StartedUtc && earlierExit - later.StartedUtc <= HandoffWindow;

    /// <summary>
    /// Why changes cannot be attributed to this session because of other VPX processes, or null. Two games running side
    /// by side are untrustworthy; a handoff (one starting in the last seconds of the other) is not, on either side: the
    /// earlier one saved its scores at exit, and the later one's baseline was re-read after that.
    /// </summary>
    internal static string? OverlapProblem(Session s, DateTime exited)
    {
        foreach (var o in s.Others)
        {
            var fine = o.StartedUtc >= s.StartedUtc
                ? exited - o.StartedUtc <= HandoffWindow   // o is a relaunch that began as we were closing
                : s.RebasedAfter.Contains(o);              // we are that relaunch, and counted only from after o's exit
            if (!fine) return "another VPX process ran at the same time: changes cannot be attributed";
        }
        return null;
    }

    /// <summary>The changed NVRAM files a game wrote: files PinBot itself replaced during the session are not the game's.</summary>
    internal static List<string> ChangedByGame(IReadOnlyList<string> changed, IReadOnlySet<string> replacedByPinBot)
    {
        var mine = changed.Where(p => !replacedByPinBot.Contains(p)).ToList();
        if (mine.Count < changed.Count)
            Log.Info($"    ignored (competition file swapped or restored by PinBot meanwhile): {string.Join(", ", changed.Except(mine).Select(Path.GetFileName))}");
        return mine;
    }

    /// <summary>A table launch that wrote exactly one .nv file confirms the table's actual ROM and NVRAM path.</summary>
    void LearnAssociation(Session s, IReadOnlyList<string> changed)
    {
        if (s.TablePath is null || s.Others.Count > 0 || !s.StartObserved) return;
        if (changed.Count != 1)
        {
            if (changed.Count > 1) Log.Warn($"[{s.Id}] {changed.Count} NVRAM files changed; association not learned");
            return;
        }
        var rom = HighScoreReader.RomFromFileName(changed[0]);
        var prev = state.Observed.GetValueOrDefault(s.TablePath);
        if (prev is not null && prev.Rom == rom && prev.NvPath.Equals(changed[0], StringComparison.OrdinalIgnoreCase)) return;
        var assoc = new ObservedAssociation(rom, changed[0], DateTime.UtcNow);
        state.Observed[s.TablePath] = assoc;
        LocalState.Update(st => st.Observed[s.TablePath!] = assoc);
        var script = _tables.FirstOrDefault(t => t.TablePath.Equals(s.TablePath, StringComparison.OrdinalIgnoreCase))?.ScriptRoms ?? [];
        var note = script.Count == 1 && !script[0].Equals(rom, StringComparison.OrdinalIgnoreCase) ? $" (script said {script[0]})" : "";
        Log.Good($"[{s.Id}] learned: {Path.GetFileName(s.TablePath)} -> {rom} @ {changed[0]}{note}");
    }
}
