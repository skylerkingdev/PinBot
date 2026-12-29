using System.Diagnostics;
using System.Text.Json;
using PinBot.Agent.Discovery;
using PinBot.Agent.Scoring;
using PinBot.Contracts;

namespace PinBot.Agent.Sessions;

/// <summary>
/// Reads each game's result from the score file PinMAME saves when a table stops (SessionWatcher.Games.cs), whatever
/// started VPX: a frontend, a double-click, or VPX's own wheel.
///
/// Footprint: while a VPX is open PinBot sleeps until Windows reports a saved score file, that VPX closes, or a
/// competition arrives (no checks, no disk, no network). When none is open it looks for VPX every 5 s, keeps one
/// waiting connection to the server, and does any other work (competition files, readiness, inventory, uploads,
/// updates) only when something happened. Reads NVRAM only; the coordinator alone swaps competition files.
/// </summary>
public sealed partial class SessionWatcher(
    MemoryMaps maps, Installations inst, IReadOnlyList<TableInfo> initialTables, LocalState state,
    Nvram.NvramCoordinator? nvram = null, Sync.AgentSync? sync = null, Sync.Outbox? outbox = null, Sync.AutoUpdate? updater = null,
    Discovery.TableScriptCache? scriptCache = null, Library.LibraryWorker? library = null, HttpClient? github = null)
{
    /// <summary>The cabinet's tables; replaced as a whole when one is added, changed or played for the first time.</summary>
    volatile IReadOnlyList<TableInfo> _tables = initialTables;

    /// <summary>The tables as known now. The list is never changed, only replaced, so another task may read it.</summary>
    public IReadOnlyList<TableInfo> Tables => _tables;

    /// <summary>What was found on this PC, as known now: replaced as a whole when it is looked for again.</summary>
    public Installations Installed => inst;

    static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(60);
    static readonly TimeSpan MaxSyncBackoff = TimeSpan.FromMinutes(2); // the server is back within minutes after an update
    DateTime _nextSync = DateTime.MinValue; // MaxValue: nothing to send or fetch until something happens
    int _syncFailures;
    volatile bool _inventorySent;
    volatile bool _liveConnection;          // the waiting connection works: competitions arrive through it
    volatile bool _updatePending = true;    // check for a release once at start, then when the server announces one
    bool _resultsWaiting;                   // results are queued that the server has not taken yet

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
            // right after a game the list goes in any case: its results count only for a ROM the server knows here
            if (!_inventorySent && (now || Now() >= _inventoryNotBefore))
            {
                var tables = _tables;
                await sync.PushInventoryAsync(tables, ct);
                _inventorySent = true;
                _inventoryNotBefore = Now() + InventoryPause;
                Log.Info($"[sync] inventory sent: {Plural.Of(tables.Count(t => t.Eligible), "eligible table")}");
            }
            ApplyCompetitions(await sync.PullCompetitionsAsync(_tables, ct));
            Sync.CabinetStatus.Write(sync.Offered, _tables, ServerOffset);
            NoteVolume(sync.Volume);
            NoteFrame(sync.Frame);
            library?.Notify(sync.LibraryNumber, sync.LibraryRole, sync.LibraryNote);
            // the waiting connection normally announces releases; without it (a proxy that cuts long requests) this does
            if (sync.LatestRelease > Sync.AutoUpdate.Version && Sync.AutoUpdate.Enabled && !_updatePending) _updatePending = true;
            if (sync.PendingSetups > 0) _setupsPending = true;
            if (_syncFailures > 0) Log.Good("[sync] server reachable again");
            _syncFailures = 0;
            if (_refused) { _refused = _refusedTold = false; try { LocalState.Update(s => { s.ServerRefusedUtc = null; }); } catch (IOException) { } }
            _resultsWaiting = left > 0 || _unsaved.Count > 0;
            _nextSync = _resultsWaiting || !_liveConnection ? DateTime.UtcNow + RetryInterval : DateTime.MaxValue;
            if (left > 0) Log.Warn($"[sync] {Plural.Of(left, "result")} still queued");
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
                Sync.CabinetStatus.Remove(); // back with the next good answer
                if (!_refused) { _refused = true; try { LocalState.Update(s => { s.ServerRefusedUtc ??= DateTime.UtcNow; }); } catch (IOException) { } }
                return;
            }
            _syncFailures++;
            var backoff = TimeSpan.FromSeconds(Math.Min(MaxSyncBackoff.TotalSeconds, RetryInterval.TotalSeconds * Math.Pow(2, _syncFailures - 1)));
            _nextSync = DateTime.UtcNow + backoff;
            var queued = outbox?.Pending().Count ?? 0;
            Log.Warn($"[sync] server unreachable ({ex.Message}); {Plural.Of(queued, "result")} queued; retry in {backoff.TotalMinutes:0.#} min");
        }
    }

    bool _refused = state.ServerRefusedUtc is not null, _refusedTold;

    volatile bool _setupsPending;

    /// <summary>Installs the server does not know of yet (<see cref="LocalState.SetupsDone"/>).</summary>
    readonly Dictionary<long, SetupInstallResult> _setupsDone = new(state.SetupsDone);

    void NoteSetups(Action<Dictionary<long, SetupInstallResult>> change)
    {
        change(_setupsDone);
        try
        {
            LocalState.Update(s =>
            {
                if (s.Server?.ProtectedCredential != _link?.ProtectedCredential) return false; // paired again meanwhile: not that server's
                change(s.SetupsDone);
                return true;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn($"[setups] remembered only until PinBot restarts: {ex.Message}"); }
    }

    static readonly SetupInstallResult NotNow = new("refused", "a competition on this game is running on this VPin: try again after it ends");

    static bool Competing(TableInfo table)
    {
        var state = LocalState.Load();
        var now = state.ServerNow();
        return state.Competitions.Any(c => c.IsActive(now) && (c.Table.Equals(table.TablePath, StringComparison.OrdinalIgnoreCase)
                                                                           || (table.Rom is not null && c.Rom.Equals(table.Rom, StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>
    /// Shared settings of a table (options, volume, a view), or taking them back. Everything in it must be a setting of
    /// a table, and a view the one this VPin plays in. Options can set how hard a table is: never during a competition.
    /// </summary>
    internal static SetupInstallResult InstallSettings(TableInfo table, SetupInstall s, string? viewMode)
    {
        var settings = TableSettings.Parse(s.Content, out var bad);
        if (bad || settings.Count == 0) return new("refused", "the shared settings aren't a plain list of table settings");
        if (settings.Keys.Any(n => TableSettings.IsView(n) && !n.Equals(TableSettings.ViewOf(viewMode), StringComparison.OrdinalIgnoreCase)))
            return new("refused", $"this VPin plays in {viewMode ?? "an unknown"} view mode, not {s.Mode}");
        if (settings.Keys.Any(TableSettings.IsOption) && Competing(table)) return NotNow;
        try
        {
            var (before, after) = TableIni.Install(table.TablePath, settings, Path.Combine(LocalState.Dir, "setup-backups"));
            Log.Good($"[setups] {(s.UndoOf is null ? "installed" : "took back")} shared settings for {s.Table}");
            return new("installed", null, TableSettings.Text(before), TableSettings.Text(after));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new("refused", ex.Message); }
    }

    /// <summary>A script fix, or taking one back: never while a competition on that game is running here.</summary>
    static SetupInstallResult InstallFix(TableInfo table, SetupInstall s)
    {
        if (Competing(table)) return NotNow;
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
    /// With no VPX open: installs the shared POVs, settings and fixes a member chose for this VPin
    /// (docs/TABLE-UPDATES.md), each only into the table and view mode it was checked for, and tells the server what
    /// happened. The VPin checks everything again itself: the server is never trusted to write anything else.
    /// </summary>
    async Task MaybeInstallSetupsAsync(CancellationToken ct)
    {
        if (sync is null || !_setupsPending || !Quiet || !NoVpx()) return;
        _setupsPending = false;
        List<SetupInstall> pending;
        try { pending = await sync.GetSetupsAsync(ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _setupsPending = true; // next pass
            return;
        }
        if (_setupsDone.Keys.Except(pending.Select(s => s.Id)).ToList() is { Count: > 0 } settled) // the report had got through after all
            NoteSetups(done => { foreach (var id in settled) done.Remove(id); });
        foreach (var s in pending)
        {
            if (s.Kind == "vpx")
            {
                if (UpdateVpx(s, ct) is not { } did) continue; // being prepared: asked again when it is ready
                if (did.State == "refused") Log.Warn($"[vpx] not done: {did.Detail}");
                try { await sync.ReportSetupAsync(s.Id, did, ct); }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { _setupsPending = true; return; }
                continue;
            }
            // the copy whose description the server has (the preferred one when several VPX installs have the table)
            var table = Inventory.SharedByName(_tables).FirstOrDefault(g => g[0].Name.Equals(s.Table, StringComparison.OrdinalIgnoreCase))?[0];
            SetupInstallResult result;
            // done before, and the report did not get through. Installed again, what is here now would pass for the member's own
            if (_setupsDone.TryGetValue(s.Id, out var earlier)) result = earlier;
            else if (s.Kind is not ("pov" or "fix" or "settings")) result = new("refused", $"this PinBot can't install a {s.Kind} yet");
            else if (table is null || !File.Exists(table.TablePath)) result = new("refused", "the table isn't on this VPin any more");
            else if (s.Kind == "fix") result = InstallFix(table, s);
            else if (s.Kind == "settings") result = InstallSettings(table, s, inst.ViewMode);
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
            else if (earlier is null) NoteSetups(done => done[s.Id] = result);
            try { await sync.ReportSetupAsync(s.Id, result, ct); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { _setupsPending = true; return; }
            if (_setupsDone.ContainsKey(s.Id)) NoteSetups(done => done.Remove(s.Id));
            // the server now knows this view: refresh the table here too, so it isn't announced as the member's own change
            if (result.State == "installed" && table is not null)
            {
                var info = Inventory.Describe(table.TablePath, inst, maps, LocalState.Load(), scriptCache);
                _tables = _tables.Select(t => t.TablePath.Equals(table.TablePath, StringComparison.OrdinalIgnoreCase) ? info : t).ToList();
            }
        }
    }

    /// <summary>With no VPX open for a while: install a newer signed release if the server has one.</summary>
    async Task MaybeUpdateAsync(CancellationToken ct)
    {
        if (updater is null || !_updatePending || !Quiet) return;
        _updatePending = false;
        try
        {
            await updater.MaybeUpdateAsync(ct, () => Quiet && NoVpx());
            if (updater.Deferred) _updatePending = true; // a VPX opened during the download: after it closes
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or NotSupportedException)
        {
            // a server without a published release (or a hiccup) just means no update this time
        }
    }

    bool _leftovers = PluginLeftovers.MayBeHere;
    DateTime _leftoversNext = DateTime.MinValue;

    /// <summary>Where VPX keeps its settings by default (%APPDATA%).</summary>
    internal string AppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>With no VPX open: takes away what PinBot's former VPX plugin left on this PC (<see cref="PluginLeftovers"/>).</summary>
    void RemovePluginLeftovers()
    {
        if (!_leftovers || !Quiet || Now() < _leftoversNext) return;
        _leftoversNext = Now() + TimeSpan.FromMinutes(10); // something in use: again later
        _leftovers = !PluginLeftovers.Remove(inst.Setups, NoVpx, AppData);
    }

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
    static Installations Refreshed(Installations inst, string appData) => inst with
    {
        SetupList = inst.Setups.Select(s => VpxSetups.Resolve(s.Launch, s.Version, inst.Registration ?? new PinMameRegistration(null),
            appData)).ToList(),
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
        var now = ServerNow; // competitions start and end by the server's clock
        // a VPX closed a moment ago: after the quiet period. While one is open the coordinator asks MayTouch for each
        // file, and only a file that was saved a moment ago is touched then
        if (nvram is null || (_vpx.Count == 0 && !Quiet) || (!_tickSoon && now < _nextTick)) return;
        _tickSoon = false;
        _nextTick = now + RetryInterval; // if this pass fails: not again at once, and what comes after it in the loop has its turn
        _romsToStart = _volumesToSet = true; // what an unfinished competition held back may go on now
        var comps = LocalState.Load().Competitions;
        nvram.Tick(comps);
        _readinessChanged = true;
        var entries = nvram.LoadEntries();
        _nextTick = NextTick(comps, entries.Where(e => MayTouch(e.NvPath)), now);
        if (nvram.RetrySoon) _nextTick = Min(_nextTick, now + RetryInterval);
        // the player's own file may be back already, and only the journal does not say so yet: settled at the next wake,
        // before a game is played on it
        if (entries.Any(e => e.State == Nvram.CompState.Restoring)) _nextTick = now;
        // the library never replaces the ROM of a competition on this VPin: its high-score file is prepared (or about
        // to be), and another ROM file could reset it (docs/LIBRARY.md, Competitions)
        library?.SetHeldRoms(entries.Where(e => e.Blocking).Select(e => e.Rom)
            .Concat(comps.Where(c => now < c.EffectiveEndUtc).Select(c => c.Rom)));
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
            Log.Info($"[sync] competition {c.Id}: {c.Table} ({c.Rom}) until {c.EffectiveEndUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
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
                Sync.CabinetStatus.Write(sync.Offered, _tables, ServerOffset); // with every answer: scores of others don't change the version
                NoteVolume(sync.Volume);
                NoteFrame(sync.Frame);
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
        var now = ServerNow;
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
                _ => (CompetitionStates.Waiting, !NoVpx() ? "waiting for Visual Pinball to be closed there" : HasScoreFile(c.NvPath) ? "preparing" : "no score file yet: start the table once"),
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

    /// <summary>Tells the server a VPX is open (the cabinet is busy, not offline) or no longer is: one request each.</summary>
    async Task ReportPlayingAsync(bool playing, CancellationToken ct)
    {
        if (sync is null) return;
        try { await sync.SetPlayingAsync(playing, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { } // shown as offline at worst
    }

    bool? _reportedOpen;

    /// <summary>Tells the server when a VPX opens and when none is open any more.</summary>
    async Task SyncPlayingAsync(CancellationToken ct)
    {
        bool open = VpxOpen;
        if (_reportedOpen == open || (_reportedOpen is null && !open)) { _reportedOpen = open; return; }
        _reportedOpen = open;
        await ReportPlayingAsync(open, ct);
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
        try { inst = Installations.Discover(st.VpxLaunches); }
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
        // tables a game was seen on, wherever they are (a folder nothing names)
        foreach (var k in st.Observed.Keys.Where(k => Path.IsPathRooted(k) && File.Exists(k))) _tablesToRead[k] = 0;
        foreach (var t in _tables) _tablesToRead[t.TablePath] = 0;
        _allDirs = ScoreFolders(inst, _tables, st);
        _scoreWatchers?.Dispose();
        _scoreWatchers = WatchScoreFolders();
        _absent = null;
        _tickSoon = true;
        library?.FolderChanged(); // its folder may be one of those that came back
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
        var wanted = inst.Setups.SelectMany(s => s.TableDirs)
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

    internal void TableFolderChanged(string path)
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

    /// <summary>
    /// Re-reads only the tables that changed; the server hears about it only if the list really changed. With no VPX
    /// open, or right after a game (<paramref name="afterGame"/>): the table that was played has stopped, and what its
    /// save showed about it counts at once, also when its VPX stays open.
    /// </summary>
    void RefreshTables(bool afterGame = false)
    {
        if (!Quiet && !afterGame) return;
        if (!afterGame) ReadChangedFolders();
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
        _romsToStart = true;
        if (changed) _inventorySent = _inventoryAsked = false; // goes to the server at the next step that may send it (InventoryDue)
    }

    /// <summary>Starts a ROM once, in a folder of its own (a test's own instead of PinMAME).</summary>
    internal Func<Nvram.RomJob, string, CancellationToken, Task<bool>> StartRom { get; init; } = Nvram.RomStart.InOwnProcessAsync;

    Nvram.RomPreparer Roms => field ??= new(StartRom, NoVpx, maps);
    internal Task RomsStarting => Roms.Work;

    /// <summary>A table without a score file may be here: looked at while no VPX is open, until there is none left to start.</summary>
    volatile bool _romsToStart = true;

    /// <summary>
    /// With no VPX open: puts the first score files that are finished in place, then has the ROMs of the other tables
    /// without one started in the background. From then on such a table is like any other: its file is there before
    /// its first game, so nothing in it is ever read as played, and a competition prepares it as usual.
    /// </summary>
    void PrepareRoms(CancellationToken ct)
    {
        if (nvram is null || !Quiet) return;
        _romsAgain ??= Now() + RomsAgain;
        if (Now() >= _romsAgain)
        {
            // what could not be started or found: a ROM that was repaired or added since says so in no other way
            _romsAgain = Now() + RomsAgain;
            foreach (var t in _tables.Where(t => t.NvState == NvState.NotCreatedYet && t.Start is null)) _tablesToRead[t.TablePath] = 0;
            _notNow.Clear();
            Roms.Broken = false;
            _romsToStart = true;
        }
        foreach (var (job, file) in Roms.Done.ToArray())
        {
            Roms.Done.TryRemove(job, out _);
            if (file is null)
            {
                Log.Warn($"[roms] {job.Rom}: its score file could not be made (its ROM is incomplete, or only works with its table): start its table once");
                try { LocalState.Update(s => { s.RomsNotStarted[job.Key] = job.Files(); }); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn($"[roms] {ex.Message}"); }
            }
            bool made = file is { Length: > 0 };
            if (!made && file is not null) Log.Info($"[roms] {job.Rom}: not ready in time (a busy PC?): tried again within the hour");
            foreach (var t in _tables.Where(t => t.Start == job))
            {
                _tablesToRead[t.TablePath] = 0;
                if (!made) _notNow.Add(t.NvPath!);
                try { if (made && nvram.Create(job.Rom, t.NvPath!, AtVolume(job.Rom, t.NvPath!, file!))) Log.Good($"[roms] {t.Name}: score file prepared ({job.Rom})"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"[roms] {t.Name}: its score file could not be put in place: {ex.Message}");
                    _notNow.Add(t.NvPath!);
                }
            }
            _tickSoon = true; // a competition may be waiting for it
        }
        if (!_romsToStart || !Roms.Work.IsCompleted || !_tablesToRead.IsEmpty) return;
        var jobs = _tables.Where(ToPrepare).Select(t => t.Start!).ToHashSet();
        if (jobs.Count == 0 || Roms.Broken) (_romsToStart, _readinessChanged) = (false, true);
        else if (NoVpx())
        {
            Log.Info($"[roms] preparing the score file of {Plural.Of(jobs.Count, "ROM")} in the background");
            Roms.Begin(jobs, Wake, ct);
        }
    }

    /// <summary>How long what failed is left: a full disk, a folder that can't be written, a ROM that did not start.</summary>
    static readonly TimeSpan RomsAgain = TimeSpan.FromHours(1);
    DateTime? _romsAgain;

    /// <summary>Score files that could not be made: not tried again before <see cref="_romsAgain"/>.</summary>
    readonly HashSet<string> _notNow = new(StringComparer.OrdinalIgnoreCase);

    bool ToPrepare(TableInfo t) => t.Start is not null && t.NeedsVpx is null && !_notNow.Contains(t.NvPath!) && nvram!.Lacks(t.Rom!, t.NvPath!);

    /// <summary>Whether a table's score file is there, or PinBot is about to make it.</summary>
    bool HasScoreFile(string nvPath)
    {
        var here = _tables.Where(t => t.NvPath is not null && SamePath(t.NvPath, nvPath)).ToList();
        return _romsToStart && here.Any(ToPrepare) || File.Exists(nvPath) && !here.Any(t => t.NvState == NvState.NotCreatedYet && nvram!.Lacks(t.Rom!, nvPath));
    }

    volatile bool _volumesToSet = true;
    DateTime _volumesAgain = DateTime.MaxValue;
    int? _volume = state.Volume;
    readonly Sync.ServerLink? _link = state.Server;
    readonly Lock _volumeLock = new();

    /// <summary>
    /// What the member asked for with /pinbot setup (Volume): the volume of score files made from now on, and the tables here
    /// to set once. Saved together with which changes these were, before the server is told, so that a change is noted
    /// exactly once however PinBot ends. From the waiting connection and the main loop.
    /// </summary>
    void NoteVolume(VolumeSettings? asked)
    {
        if (asked is null || sync is null) return; // a server from before /pinbot setup (Volume)
        lock (_volumeLock)
        {
            var changes = asked.Changes.Where(c => c.Id > sync.VolumeTaken).OrderBy(c => c.Id).ToList();
            if (asked.Level == _volume && changes.Count == 0) return;
            long taken = changes.Count == 0 ? sync.VolumeTaken : changes[^1].Id;
            bool ours = true;
            LocalState.Update(s =>
            {
                // paired again meanwhile: this answer is for the pairing before
                if (s.Server?.ProtectedCredential != _link?.ProtectedCredential) return ours = false;
                s.Server = s.Server is { } link ? link with { VolumeTaken = taken } : null;
                s.Volume = asked.Level;
                foreach (var c in changes)
                {
                    if (c.Table is null) s.VolumesToSet.Clear();
                    if (c.Level is not { } level) continue;
                    foreach (var t in _tables.Where(t => t.Volume && (c.Table is null || c.Table.Trim().Equals(t.Name.Trim(), StringComparison.OrdinalIgnoreCase))))
                        s.VolumesToSet[t.NvPath!] = level;
                }
                return true;
            });
            if (!ours) return;
            _volume = asked.Level;
            sync.VolumeTaken = taken;
            if (changes.Count == 0) return;
        }
        _volumesToSet = true;
        Wake();
    }

    /// <summary>A first score file with the volume asked for this table or for new ones; as the ROM made it when none is.</summary>
    byte[] AtVolume(string rom, string nvPath, byte[] file)
    {
        var s = LocalState.Load();
        int? level = s.VolumesToSet.TryGetValue(nvPath, out var once) ? once : s.Volume;
        return level is { } l ? maps.Volume(rom)?.With(file, l) ?? file : file;
    }

    /// <summary>
    /// With no VPX open: sets the volumes asked for. What must wait is looked at again with the competition files, and
    /// what failed for a moment (a locked file) a minute later.
    /// </summary>
    void SetVolumes()
    {
        if (nvram is null || !Quiet || (!_volumesToSet && Now() < _volumesAgain)) return;
        lock (_volumeLock) // not while a newer answer cancels or replaces them
        {
            _volumesToSet = false;
            _volumesAgain = DateTime.MaxValue;
            var s = LocalState.Load();
            var over = new List<string>();
            int set = 0;
            foreach (var (path, level) in s.VolumesToSet)
            {
                if (_tables.FirstOrDefault(t => t.NvPath is not null && SamePath(t.NvPath, path)) is not { Rom: { } rom })
                {
                    // its table is gone, unless its drive is only away or the tables are being read again
                    if (NvramFilesNow("") is not null && Directory.Exists(Path.GetPathRoot(path))) over.Add(path);
                    continue;
                }
                try
                {
                    var result = nvram.SetVolume(rom, path, level, s.Competitions);
                    if (result == Nvram.VolumeResult.Settled) { over.Add(path); set++; }
                    else if (result == Nvram.VolumeResult.Retry) _volumesAgain = Now() + RetryInterval;
                }
                catch (UnauthorizedAccessException ex)
                {
                    over.Add(path); // not kept for later: by then the player may have set another
                    Log.Warn($"[volume] {rom}: left as it is, {path} can't be changed: {ex.Message}");
                }
                catch (IOException ex)
                {
                    _volumesAgain = Now() + RetryInterval;
                    Log.Warn($"[volume] {rom}: not set yet: {ex.Message}");
                }
            }
            if (over.Count == 0) return;
            LocalState.Update(st => { foreach (var path in over) st.VolumesToSet.Remove(path); });
            if (set > 0) Log.Good($"[volume] set for {Plural.Of(set, "table")}");
        }
    }


    /// <summary>
    /// While tables keep changing (the library places one after another), the table list goes to the server at most
    /// this often. A change after a quiet stretch still goes at once, and so does the list after a game.
    /// </summary>
    public static readonly TimeSpan InventoryPause = TimeSpan.FromSeconds(60);
    DateTime _inventoryNotBefore = DateTime.MinValue;

    bool _inventoryAsked = true;

    /// <summary>
    /// A changed table list that may go now: the next sync is due. Asked for once per change, so a server that can't be
    /// reached is tried again at the usual pace.
    /// </summary>
    void InventoryDue()
    {
        if (_inventorySent || _inventoryAsked || Now() < _inventoryNotBefore) return;
        _inventoryAsked = true;
        _nextSync = DateTime.MinValue;
    }

    /// <summary>
    /// How far this PC's clock is from the server's (the server's minus this PC's).
    /// A game's end is stamped with the server's time and its deadline judged by it, so a PC whose clock is
    /// wrong loses no score: the server refuses results from "the future". Remembered, for games played offline.
    /// </summary>
    long _serverOffsetTicks = TimeSpan.FromSeconds(state.ServerOffsetSeconds ?? 0).Ticks; // written by the waiting connection too
    TimeSpan ServerOffset => new(Interlocked.Read(ref _serverOffsetTicks));

    /// <summary>From this much, the owner is told (window and status): Windows should be keeping the clock right.</summary>
    public static readonly TimeSpan ClockSaid = TimeSpan.FromMinutes(2);

    internal static string ClockText(TimeSpan serverMinusPc) =>
        $"This PC's clock is {Math.Abs(serverMinusPc.TotalMinutes):0} min {(serverMinusPc < TimeSpan.Zero ? "ahead of" : "behind")} the server's. " +
        "PinBot stamps your scores with the server's time, so they still count. Set the clock in Windows (Settings, Time & language) to be safe.";

    /// <summary>A smaller drop than this is an answer that took longer to arrive, not a clock that was set.</summary>
    static readonly TimeSpan ClockNoise = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Follows the server's clock. An answer's travel time only ever makes the difference look too low, so the highest
    /// one seen is the best, and a competition that has started or ended never seems not to have.
    /// </summary>
    internal void NoteClock(TimeSpan offset)
    {
        var was = ServerOffset;
        if (offset <= was && was - offset < ClockNoise) return;
        Interlocked.Exchange(ref _serverOffsetTicks, offset.Ticks);
        // this PC's clock was set forward: until now a competition may have seemed over that is not, so it is prepared again
        if (offset < was) { _tickSoon = true; Wake(); }
        if ((offset - was).Duration() < TimeSpan.FromSeconds(1)) return; // not worth a disk write
        try { LocalState.Update(s => { s.ServerOffsetSeconds = offset.TotalSeconds; }); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        bool said = offset.Duration() >= ClockSaid, wasSaid = was.Duration() >= ClockSaid;
        if (said && (!wasSaid || (offset - was).Duration() >= TimeSpan.FromSeconds(30))) Log.Warn(ClockText(offset));
        else if (wasSaid && !said) Log.Good("This PC's clock agrees with the server's again.");
    }

    /// <summary>A moment on this PC's clock as the server's clock has it.</summary>
    DateTime ServerTime(DateTime local) => local + ServerOffset;

    /// <summary>The time by the server's clock: competitions start and end by it, whatever this PC's clock says.</summary>
    internal DateTime ServerNow => ServerTime(Now());

    /// <summary>Every folder PinMAME may save a score file in here: each VPX setup's, each table's, and where a game was seen to save.</summary>
    IReadOnlyList<string> _allDirs = ScoreFolders(inst, initialTables, state);

    internal static IReadOnlyList<string> ScoreFolders(Installations inst, IReadOnlyList<TableInfo> tables, LocalState state) =>
        inst.AllNvramDirs
            .Concat(tables.SelectMany(t => Inventory.NvramDirsFor(t.TablePath, inst)))
            .Concat(state.Observed.Values.Select(o => Path.GetDirectoryName(o.NvPath)).OfType<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// How often PinBot looks for a VPX while none is open. Noticing one late loses nothing: PinMAME saves a score file
    /// only when a table stops, so what the files hold seconds after VPX opened is still what its first game starts
    /// from, and competition files are never touched without asking Windows afresh (<see cref="MayTouch"/>).
    /// </summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    /// <summary>Connects the coordinator to this loop: it runs on this loop's thread.</summary>
    internal void Attach()
    {
        if (sync is not null)
        {
            sync.VolumeTaken = _link?.VolumeTaken ?? 0;
            sync.Vpx = () => VpxHere()?.Report;
            sync.ClockSeen = NoteClock;
        }
        if (nvram is null) return;
        nvram.Replaced = ScoreFileReplaced;
        nvram.TargetCheck = c => TargetProblem(c, _tables, Refreshed(inst, AppData));
        nvram.WhereNow = NvramFilesNow;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        // one that is not there (gone since, or a table not played yet) stays known and watched for, but is not listed
        var here = _allDirs.Where(Directory.Exists).ToList();
        Log.Info($"watching for VPinball*.exe; NVRAM folders found: {here.Count}");
        foreach (var d in here) Log.Info($"  nvram: {d}");
        if (inst.OnlyOldVpx) Log.Warn($"Only VPX {inst.Setups[0].VersionText} was found on this PC, so no scores are read and no competition is prepared. {VpxSetups.NeedsNewerVpx}.");
        else if (_allDirs.Count == 0) Log.Warn("no NVRAM folder known: no scores can be read until one is found (start a table in VPX once)");

        Attach();
        if (nvram != null)
        {
            nvram.Recover();
            Log.Info($"competition NVRAM: journal at {nvram.Root}; a score file changes only while no VPX is open, or right after its own save");
        }

        _scoreWatchers = WatchScoreFolders();
        using var scoreFiles = new Late(() => _scoreWatchers);
        await PassAsync(ct); // a VPX that is open already
        await SyncPlayingAsync(ct);
        _tableWatchers = WatchTableFolders();
        using var tableFiles = new Late(() => _tableWatchers);
        var watching = Task.Run(() => WatchCompetitionsAsync(ct), CancellationToken.None);
        bool trimmed = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_vpx.Count > 0 && _vpx.Values.All(v => v.Handle != null))
                    // a VPX is open: asleep until it closes, a score file is saved, or a competition arrives
                    await WaitForExitOrWakeAsync(_resultsWaiting || !_changed.IsEmpty ? RetryInterval : null, ct);
                else
                    await _wake.WaitAsync(PollInterval, ct);

                if (await StepAsync(ct) > 0 || VpxOpen) trimmed = false;
                else if (!trimmed && Quiet) { Native.TrimMemory(); trimmed = true; }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                // one bad pass must never stop monitoring
                Log.Error($"watch loop: {ex}");
            }
        }
        await watching;
        await Roms.Work; // the ROMs being started are ended with it
    }

    /// <summary>What is done each time the loop wakes. Returns how many games ended.</summary>
    internal async Task<int> StepAsync(CancellationToken ct)
    {
        var (games, _) = await PassAsync(ct);
        await SyncPlayingAsync(ct);
        // the library works in its own task, and only while no VPX is open
        library?.SetIdle(Quiet);

        // event-driven, also while a VPX is open: a score file that was just saved, and the card's readiness
        TickIfDue();
        await ReportReadinessAsync(ct);
        if (games > 0)
        {
            // what the game showed, and its results, at once: also when its VPX stays open
            RefreshTables(afterGame: true);
            await MaybeSyncAsync(now: true, ct);
        }
        else if (VpxOpen && _resultsWaiting) await MaybeSyncAsync(now: false, ct); // results the server did not take yet
        if (VpxOpen) return games;

        // no VPX open: each step checks in-memory flags first and touches disk or network only when due
        ApplyLibraryChanges();
        RecoverVpx();
        CheckRoots();
        Rediscover();
        RefreshTables();
        PrepareRoms(ct);
        RefreshTables(); // those that just got their score file
        SetVolumes();
        KeepFrame();
        LookAtVpx();
        InventoryDue();
        await MaybeSyncAsync(now: false, ct);
        RemovePluginLeftovers();
        await MaybeUpdateAsync(ct);
        await MaybeInstallSetupsAsync(ct);
        return games;
    }

    /// <summary>The competition files are looked at on the next step, whatever the clock says (a test's own clock).</summary>
    internal void TickSoon() => _tickSoon = true;

    /// <summary>
    /// Returns when an open VPX closes or something needs attention (Windows signals the exit; nothing is checked
    /// meanwhile). The waits that did not fire are cancelled, so none of them consumes a later signal.
    /// </summary>
    async Task WaitForExitOrWakeAsync(TimeSpan? limit, CancellationToken ct)
    {
        using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var waits = _vpx.Values.Select(v => v.Handle!.WaitForExitAsync(done.Token)).Append(_wake.WaitAsync(done.Token)).ToList();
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
}
