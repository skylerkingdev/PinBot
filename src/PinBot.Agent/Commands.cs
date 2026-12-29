using PinBot.Agent.Discovery;
using PinBot.Agent.Scoring;
using PinBot.Agent.Sessions;
using PinBot.Contracts;

namespace PinBot.Agent;

/// <summary>The pinbot commands other than watch. Program.cs parses the command line and dispatches here.</summary>
sealed class Commands(MemoryMaps maps, IReadOnlyDictionary<string, List<string>> opts)
{
    string? Opt(string name) => opts.TryGetValue(name, out var v) ? v[^1] : null;

    /// <param name="brief">The setup window: only what was found. The details are printed when PinBot starts watching.</param>
    public (Installations, List<TableInfo>, LocalState) Discover(bool brief = false)
    {
        var state = LocalState.Load();
        if (LocalState.FormerFolders() is { Count: > 0 } former)
        {
            Log.Info($"The folders once given with --tables or --vpx are no longer used: {string.Join("; ", former)}. PinBot finds VPX and its tables by itself.");
            try { state = LocalState.Update(_ => { }); } // saved without them, so this is said once
            catch (IOException) { }
        }

        // the folder a community's library uses (docs/LIBRARY.md): asked for only when this VPin has several table folders
        if (Opt("library") is { } libraryDir)
        {
            var chosen = Path.GetFullPath(libraryDir).TrimEnd('\\');
            PinBot.Agent.Library.LibraryStore.Choose(chosen);
            Log.Info($"library folder: {chosen}{(Directory.Exists(chosen) ? "" : " (does not exist)")}");
        }

        var inst = Installations.Discover(state.VpxLaunches);
        if (!brief)
        {
            Log.Info($"memory maps: {maps.RomCount} ROM names indexed ({MemoryMaps.ParserVersion})");
            foreach (var n in inst.Notes) Log.Info("discovery: " + n);
        }
        foreach (var d in inst.VpxDirs) Log.Info($"VPX:    {d}");
        foreach (var d in inst.TableDirs) Log.Info($"tables: {d}");
        if (!brief) foreach (var d in inst.GlobalNvramDirs) Log.Info($"nvram:  {d}");
        var tables = Inventory.Build(inst, maps, state, PinBot.Agent.Discovery.TableScriptCache.Default);
        // VPinMAME is said only when it matters: a table that has no place for its scores because VPX is set to use an
        // installed VPinMAME and there is none. A VPX 10.9 that uses each table's own pinmame folder never needs one.
        var needVpm = tables.Count(t => t.Rom is not null && t.NvState == NvState.NoNvramFolder);
        if (needVpm > 0 && inst.Setups.Any(s => s.Problem?.Contains(VpxSetups.NotRegistered) == true))
            Log.Info($"{Plural.Of(needVpm, "table")} can't be in competitions yet: VPX is set to keep {(needVpm == 1 ? "its" : "their")} high scores with an " +
                     "installed VPinMAME, and none is installed for this Windows user.");
        PinBot.Agent.Discovery.TableScriptCache.Default.Save();
        PinBot.Agent.Discovery.ScriptStore.Prune(tables.Select(t => t.Meta?.ScriptHash).OfType<string>().ToHashSet(), TimeSpan.FromDays(30));
        return (inst, tables, state);
    }

    public void PrintInventory(Installations inst, List<TableInfo> tables)
    {
        PrintSetups(inst);
        // a table without a ROM in a VPX setup's own folders (a frontend placeholder for another game) is not PinBot's
        tables = tables.Where(t => !(t.InVpxSetupFolder && t.Rom is null)).ToList();
        Log.Out();
        Log.Out($"{"TABLE",-44} {"ROM",-12} {"SOURCE",-9} {"NVRAM",-13} STATUS");
        foreach (var t in tables)
        {
            var name = Path.GetFileNameWithoutExtension(t.TablePath);
            if (name.Length > 43) name = name[..40] + "...";
            var status = t.Eligible ? (t.Start is not null ? "eligible (its score file is prepared while VPX is closed)" : t.RomSource == RomSource.Observed ? "eligible" : "eligible (script + existing .nv)") : t.Problem;
            Log.Out($"{name,-44} {t.Rom ?? "-",-12} {t.RomSource,-9} {(t.Rom is null ? "-" : t.NvState.ToString()),-13} {status}");
        }
        int eligible = tables.Count(t => t.Eligible);
        Log.Out();
        Log.Out($"{Plural.Of(tables.Count, "table")}: {eligible} eligible, {tables.Count(t => t.Rom != null && !t.Supported)} unsupported ROM, "
                + $"{tables.Count(t => t.Rom == null)} without a determinable ROM, {tables.Count(t => t.NvState == NvState.Ambiguous)} ambiguous NVRAM");
        foreach (var t in tables.Where(t => t.NvState == NvState.Ambiguous))
            Log.Warn($"ambiguous NVRAM for {Path.GetFileName(t.TablePath)}: {string.Join(" | ", t.NvCandidates)} (play it once while 'watch' runs to confirm)");
    }

    /// <summary>
    /// Every VPX setup found and the NVRAM folder its games write. Exes sharing one setup (same settings, same folder) are
    /// listed on one line.
    /// </summary>
    static void PrintSetups(Installations inst)
    {
        Log.Out();
        Log.Out("VPX SETUPS");
        if (inst.Setups.Count == 0) Log.Out("  none found (a VPX started by a frontend is added once PinBot sees it running)");
        var groups = inst.Setups.GroupBy(s => (s.Version?.Major, s.Version?.Minor, s.UsesPlugin, s.IniPath, s.NvramDir, s.Problem,
            s.Launch.PrefPath, s.Launch.Ini, Dir: Path.GetDirectoryName(s.Launch.Exe)));
        foreach (var g in groups)
        {
            var s = g.First();
            var others = g.Skip(1).Select(x => Path.GetFileName(x.Launch.Exe)).ToList();
            Log.Out($"  VPX {s.VersionText,-8} {s.Launch}{(others.Count > 0 ? $"  (also {string.Join(", ", others)})" : "")}");
            if (s.IniPath != null) Log.Out($"           settings {s.IniPath}{(File.Exists(s.IniPath) ? "" : " (not created yet: VPX defaults)")}");
            if (s.TooOld) Log.Warn($"           too old: {VpxSetups.NeedsNewerVpx}");
            else if (s.Problem != null && s.UsesPlugin)
                Log.Out($"           NVRAM    each table's own pinmame folder. For a table without one: unknown ({s.Problem}), so no competitions for that table");
            else if (s.Problem != null) Log.Warn($"           NVRAM    unknown: {s.Problem} (competitions refused for its tables)");
            else Log.Out($"           NVRAM    {s.NvramDir}{(Directory.Exists(s.NvramDir) ? "" : " (missing)")}   [{s.NvramSource}]");
            if (s.TableDirs.Count > 0) Log.Out($"           tables   {string.Join("; ", s.TableDirs)}");
        }
    }

    public int Read(string path, string? rom)
    {
        rom ??= HighScoreReader.RomFromFileName(path);
        var x = HighScoreReader.Extract(maps, rom, path);
        Log.Out($"{path}  rom={rom}  status={x.Status}  {x.Detail}");
        if (x.Sha256 != null) Log.Out($"sha256={x.Sha256}");
        foreach (var e in x.Entries)
        {
            // show the stored bytes when initials normalize to nothing, to tell "blank in NVRAM" from a decoding problem
            var raw = e.Initials is null && e.RawInitials is { Length: > 0 } r
                ? $"   raw initials: {string.Join(" ", r.Select(c => ((int)c).ToString("X2")))}" : "";
            Log.Out($"  {e.Section switch { "high_scores" => "HS ", "mode_champions" => "MC ", _ => "SEC" }}  {e}{raw}");
        }
        return x.Ok ? 0 : 1;
    }

    public int Diff(string beforePath, string afterPath, string? rom)
    {
        rom ??= HighScoreReader.RomFromFileName(afterPath);
        var b = HighScoreReader.Extract(maps, rom, beforePath);
        var a = HighScoreReader.Extract(maps, rom, afterPath);
        if (!b.Ok || !a.Ok)
        {
            Log.Error($"before: {b.Status} {b.Detail}; after: {a.Status} {a.Detail}");
            return 1;
        }
        var d = ScoreDiff.Compare(b.Entries, a.Entries);
        foreach (var (be, ae) in d.ChangedSlots)
            Log.Out($"  slot {ae.ShortLabel ?? ae.Label,-14} {be?.Brief ?? "(none)"}  ->  {ae.Brief}");
        foreach (var e in d.NewEntries)
            Log.Good($"  NEW  {e.Initials ?? "(no initials)",-6} {e.Score:N0}  [{e.Label}]  rom={rom}");
        if (d.SuspectedReset) Log.Warn("  every previous high score disappeared: NVRAM looks re-initialized; nothing qualifies");
        if (!d.Any) Log.Out("  no changes");
        return 0;
    }

    PinBot.Agent.Nvram.NvramCoordinator Coordinator() =>
        new(Path.Combine(LocalState.Dir, "nvram"), maps, _ => !SessionWatcher.VpxRunning(), () => LocalState.Load().ServerNow());

    /// <summary>What a file that is to get the player's own scores back is really waiting for.</summary>
    static string WaitsFor(PinBot.Agent.Nvram.JournalEntry e)
    {
        var full = Path.GetFullPath(e.NvPath);
        if (Path.GetPathRoot(full) is { Length: > 0 } drive && !Directory.Exists(drive))
            return $"waiting for {drive} to be there again to restore the original (kept in {e.BackupPath})";
        if (Path.GetDirectoryName(full) is { } folder && !Directory.Exists(folder))
            return $"waiting for its table to be found: {folder} is no longer there. The original is kept in {e.BackupPath}";
        return "waiting for an idle moment to restore the original";
    }

    /// <summary>Nothing is searched here, so for a missing file: what is true whether or not PinBot can make it.</summary>
    internal static string NotPrepared(LocalCompetition c) => File.Exists(c.NvPath) ? "waiting for an idle moment"
        : "no score file yet: PinBot makes it while Visual Pinball is closed. If it stays like this, start the table once";

    public int ListCompetitions()
    {
        var state = LocalState.Load();
        var (now, comps) = (state.ServerNow(), state.Competitions);
        var (entries, unreadable) = Coordinator().LoadAll();
        if (comps.Count == 0 && entries.Count == 0) Log.Out("no competitions");
        foreach (var c in comps.OrderBy(c => c.StartsUtc))
        {
            // one competition is prepared in each NVRAM file a table of that ROM uses here (each VPX install can keep its own)
            var e = entries.LastOrDefault(x => x.CompetitionId == c.Id && string.Equals(x.NvPath, c.NvPath, StringComparison.OrdinalIgnoreCase));
            var timing = c.IsActive(now) ? $"running until {c.EffectiveEndUtc.ToLocalTime():yyyy-MM-dd HH:mm}"
                       : now < c.StartsUtc ? "scheduled" : $"ended {c.EffectiveEndUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
            var nv = e is null
                ? (!c.IsActive(now) ? "never prepared: nothing to restore" : NotPrepared(c))
                : e.State switch
                {
                    PinBot.Agent.Nvram.CompState.Ready => "competition NVRAM in place",
                    PinBot.Agent.Nvram.CompState.BackedUp => "original backed up; swap pending",
                    PinBot.Agent.Nvram.CompState.PendingRestore => WaitsFor(e),
                    PinBot.Agent.Nvram.CompState.Restored => "original restored",
                    var s => s.ToString(),
                };
            Log.Out($"{c.Id,-28} {c.Table} ({c.Rom})");
            Log.Out($"{"",-28} {timing}; {nv}");
            Log.Out($"{"",-28} file: {c.NvPath}");
            if (e?.Problem is { } p) Log.Warn($"{"",-28} {p}");
            if (e != null) Log.Out($"{"",-28} journal: {e.Dir}");
        }
        // files whose competition is no longer listed and that still wait, and scores kept because their table is gone
        foreach (var e in entries.Where(e => e.State is PinBot.Agent.Nvram.CompState.PendingRestore or PinBot.Agent.Nvram.CompState.Restoring
                                             && !comps.Any(c => c.Id == e.CompetitionId && string.Equals(c.NvPath, e.NvPath, StringComparison.OrdinalIgnoreCase))))
            Log.Warn($"{e.CompetitionId} {e.Rom}: {WaitsFor(e)} ({e.NvPath})");
        foreach (var e in entries.Where(e => e.State == PinBot.Agent.Nvram.CompState.Kept))
            Log.Out($"{e.CompetitionId} {e.Rom}: its table is no longer on this PC. Your own high scores from before the competition are kept in {e.KeptCopy ?? e.BackupPath}");
        foreach (var e in entries.Where(e => e.State == PinBot.Agent.Nvram.CompState.NeedsRecovery))
            Log.Error($"NEEDS RECOVERY: {e.CompetitionId} {e.NvPath} - {e.Problem}. Backup and journal kept in {e.Dir}");
        foreach (var u in unreadable) Log.Error($"NEEDS RECOVERY: unreadable journal {u}");
        return 0;
    }

    // Double-click (no arguments): pair if needed, install, start with Windows, run. Again later: status, or an update.
    public async Task<int> SetUp()
    {
        Log.Out("PinBot - automatic pinball competitions for your Discord server");
        Log.Out();
        var state = LocalState.Load();
        if (state.Server is not null && state.ServerRefusedUtc is not null)
        {
            Log.Warn("The server no longer knows this VPin (it was removed there, or the server was set up again). Pair it again:");
            Log.Out();
        }
        if (state.Server is null || state.ServerRefusedUtc is not null)
        {
            string? name = null;
            while (true)
            {
                Log.Out("In Discord, run /pinbot setup and press Pair. Paste the line it gives you here and press Enter:");
                Console.Write("> ");
                var line = Console.ReadLine();
                if (line is null) return 1;
                if (Setup.ParsePairingLine(line) is not { } p)
                {
                    Log.Warn("That isn't the pairing line from Discord (it looks like https://.../pair/ABCDE-FGHJK). Try again.");
                    continue;
                }
                // shown on leaderboards and in /pinbot status next to the owner's initials
                name ??= AskName();
                if (await Setup.PairAsync(p.Url, p.Code, name)) break;
            }
            Log.Out();
        }
        else if (Setup.IsWatching() && File.Exists(Setup.InstalledExe) && SameFile(Environment.ProcessPath!, Setup.InstalledExe))
        {
            Status();
            return Pause(0);
        }

        var (inst, tables, _) = Discover(brief: true);
        var eligible = tables.Count(t => t.Eligible);
        if (tables.Count == 0)
            Log.Warn("No Visual Pinball tables were found yet. Start a table in VPX 10.9 once: PinBot then finds VPX and your tables by itself.");
        else Log.Good($"{Plural.Of(tables.Count, "table")} found; {eligible} can be used in competitions.");

        if (!Setup.StopRunning(TimeSpan.FromSeconds(30)))
        {
            Log.Error("PinBot is already running and did not stop. Close its window (taskbar) and run this again.");
            return Pause(1);
        }
        Setup.Install();
        Setup.Start();
        Log.Out();
        Log.Good("PinBot is running (minimized in the taskbar) and starts by itself whenever you log in to Windows.");
        Log.Out("Put your initials in your Discord server nickname, e.g.  Name | [ABC], and enter them when you get a high score.");
        Log.Out("Open 'PinBot' from the Start menu any time to see what it is doing.");
        return Pause(0);
    }

    static bool SameFile(string a, string b)
    {
        if (string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase)) return true;
        var (fa, fb) = (new FileInfo(a), new FileInfo(b));
        if (fa.Length != fb.Length) return false;
        using var sa = fa.OpenRead();
        using var sb = fb.OpenRead();
        return System.Security.Cryptography.SHA256.HashData(sa).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(sb));
    }

    /// <summary>"20261021004511" -> "21 Oct 2026, 00:45 UTC", as releases are titled on GitHub and in Discord.</summary>
    internal static string ReleaseDate(long release) =>
        DateTime.TryParseExact(release.ToString(System.Globalization.CultureInfo.InvariantCulture), "yyyyMMddHHmmss",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? t.ToString("d MMM yyyy, HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture) : "unknown date";

    // The name others see for this VPin; Enter keeps the Windows PC name.
    static string AskName()
    {
        var pc = Environment.MachineName;
        Log.Out($"Name this VPin as others will see it, e.g. Game room (press Enter to keep '{pc}'):");
        Console.Write("> ");
        var typed = Console.ReadLine()?.Trim();
        return typed is { Length: > 0 and <= 100 } ? typed : pc;
    }

    static int Pause(int code)
    {
        Log.Out();
        Console.Write("Press Enter to close this window.");
        Console.ReadLine();
        return code;
    }

    // Run by a running PinBot that downloaded and verified this newer release: take over without any window or prompt.
    // The running watcher was already told to stop (it finishes its current step first), so from here on this process is
    // responsible for a watcher running again: whatever fails, it never leaves the VPin without one.
    public int InstallUpdate()
    {
        // one hand-over at a time: a second one (an older PinBot that asked twice) leaves it to the first
        using var installer = Setup.ClaimInstaller();
        if (installer is null)
        {
            Log.Info("[update] another PinBot is already installing a release; leaving it to that one");
            return 0;
        }
        // ...or one that came after the first had finished: this release already runs
        if (Setup.IsWatching() && File.Exists(Setup.InstalledExe) && SameFile(Environment.ProcessPath!, Setup.InstalledExe))
        {
            Log.Info($"[update] release {PinBot.Agent.Sync.AutoUpdate.Version} is already installed and running");
            return 0;
        }
        if (!Setup.StopRunning(TimeSpan.FromMinutes(5)))
        {
            Log.Error("[update] the running PinBot did not stop within 5 minutes; it keeps running and tries again later");
            return 1;
        }
        try
        {
            Setup.Install();
            Setup.Start();
            Log.Good($"[update] now running release {PinBot.Agent.Sync.AutoUpdate.Version}");
            return 0;
        }
        catch (Exception ex)
        {
            // could not replace the installed copy: run the one already installed (or this one) rather than nothing
            Log.Error($"[update] installing release {PinBot.Agent.Sync.AutoUpdate.Version} failed: {ex.Message}");
            var exe = File.Exists(Setup.InstalledExe) ? Setup.InstalledExe : Environment.ProcessPath!;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "watch --minimized --after-crash")
                    { UseShellExecute = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Minimized })?.Dispose();
            }
            catch (Exception again) { Log.Error($"[update] starting PinBot again failed too: {again.Message}"); }
            return 1;
        }
    }

    public int Status()
    {
        var state = LocalState.Load();
        Log.Out(PinBot.Agent.Sync.AutoUpdate.Enabled
            ? $"version:    release {PinBot.Agent.Sync.AutoUpdate.Version} ({ReleaseDate(PinBot.Agent.Sync.AutoUpdate.Version)}; updates itself from the server)"
            : "version:    development build (does not update itself)");
        if (state.ServerOffsetSeconds is { } off && Math.Abs(off) >= SessionWatcher.ClockSaid.TotalSeconds)
            Log.Warn($"clock:      {SessionWatcher.ClockText(TimeSpan.FromSeconds(off))}");
        if (state is { Server: { } gone, ServerRefusedUtc: not null }) Log.Warn($"server:     {gone.Url} - not paired any more. {Setup.NotPairedAnyMore}");
        else Log.Out(state.Server is { } s ? $"server:     {s.Url} (VPin {s.CabinetId})" : "server:     not paired (open 'PinBot' from the Start menu and paste the line you get from /pinbot setup in Discord)");
        Log.Out($"running:    {(Setup.IsWatching() ? "yes" : "no")}");
        Log.Out($"autostart:  {(File.Exists(Setup.StartupShortcut) ? "yes, minimized when you log in to Windows" : "no")}");
        var outbox = Setup.OutboxDir;
        var waiting = Directory.Exists(outbox) ? Directory.GetFiles(outbox, "*.json").Length : 0;
        Log.Out($"to upload:  {(waiting == 0 ? "nothing" : $"{Plural.Of(waiting, "result")} waiting for the server")}");
        Log.Out($"files:      {LocalState.Dir}  (logs in {Log.LogDir})");
        // from what PinBot remembers, nothing is searched or read here: every VPX it saw running is older than it needs
        var seen = state.VpxLaunches.Select(l => VpxSetups.ExeVersion(l.Exe)).OfType<Version>().ToList();
        if (seen.Count > 0 && seen.All(v => v < VpxSetups.Needed))
            Log.Warn($"VPX:        only VPX {seen.Max()!.ToString(2)} was seen running, so no scores are read. {VpxSetups.NeedsNewerVpx}.");
        if (File.Exists(PinBot.Agent.Library.LibraryStore.FilePath) && PinBot.Agent.Library.LibraryStore.Load() is { Folder: { } libraryFolder } lib)
            Log.Out($"library:    {libraryFolder}" +
                    (lib.PublicKey is { } own ? $"  (curator key {PinBot.Contracts.UpdateSigning.ShortKey(own)}, list {lib.Number})" : "") +
                    (lib.CuratorKey is { } theirs ? $"  (following; curator key {PinBot.Contracts.UpdateSigning.ShortKey(theirs)}, list {lib.SeenNumber})" : ""));
        foreach (var (rom, r) in state.RejectedRoms.Where(kv => RejectedRom.Applies(state, kv.Key, PinBot.Agent.Sync.AutoUpdate.Version)))
            Log.Warn($"not offered: {rom} reset its high scores on a competition file {r.AtUtc.ToLocalTime():yyyy-MM-dd HH:mm} (the files to fix it are in {r.Evidence}). {Setup.ReportHint}");
        Log.Out();
        return ListCompetitions();
    }

    /// <summary>
    /// "Remove PinBot" in the Start menu: one question, then <see cref="Uninstall"/> as it is, and the window stays
    /// open so that what happened (or why nothing did) can be read.
    /// </summary>
    public int UninstallAsked(TextReader input, Func<int>? uninstall = null)
    {
        Log.Out("Remove PinBot from this PC?");
        Log.Out("Your own high scores are put back, this VPin is unpaired, and PinBot no longer starts with Windows.");
        Log.Out();
        Console.Write("Type y and press Enter to remove it. Anything else leaves everything as it is: ");
        int code = 0;
        if (Confirmed(input.ReadLine()))
        {
            Log.Out();
            code = (uninstall ?? Uninstall)();
        }
        else Log.Out("Nothing was changed.");
        Log.Out();
        Console.Write("Press Enter to close this window.");
        input.ReadLine();
        return code;
    }

    internal static bool Confirmed(string? answer) => answer?.Trim().ToLowerInvariant() is "y" or "yes";

    public int Uninstall()
    {
        if (SessionWatcher.VpxRunning())
        {
            Log.Error("Visual Pinball is open. Close it first, so PinBot can put your original high scores back.");
            return 1;
        }
        if (!Setup.StopRunning(TimeSpan.FromSeconds(30)))
        {
            Log.Error("PinBot is running and did not stop. Close its window (taskbar) and try again.");
            return 1;
        }
        // an update of VPX that was cut off: put back before anything else, or no one ever would
        using (var http = new HttpClient())
            if (!new PinBot.Agent.Sync.VpxUpdater(http, () => !SessionWatcher.VpxRunning()).Recover())
            {
                // a drive that never comes back must not keep PinBot here for good
                if (PinBot.Agent.Sync.VpxUpdater.Away() is { } away)
                    Log.Warn($"An update of VPX in {away} was cut off, and that drive is not connected. If you still use it, install VPX there again; its old files are in {Path.Combine(away, PinBot.Agent.Sync.VpxUpdater.BackupFolder)}.");
                else
                {
                    Log.Error("Your VPX is not completely back after an update (a file is in use), so PinBot stays installed. Restart the PC and try again.");
                    return 1;
                }
            }
        // where the tables are now, so a file whose table moved is followed, and one whose table is gone is closed
        // (the original kept in PinBot's folder) instead of holding PinBot here for good. Looked up first: if that
        // fails, nothing has been ended yet.
        var (_, tablesNow, _) = Discover();
        // end every competition locally so the original NVRAM is restored before PinBot lets go
        var now = LocalState.Load().ServerNow();
        var ended = LocalState.Update(s => s.Competitions = s.Competitions
            .Select(c => c.IsActive(now) ? c with { EndedEarlyUtc = now } : c).ToList()).Competitions;
        var coordinator = Coordinator();
        coordinator.WhereNow = rom => tablesNow.Where(t => t.NvPath is not null && string.Equals(t.Rom, rom, StringComparison.OrdinalIgnoreCase)).Select(t => t.NvPath!).ToList();
        coordinator.Tick(ended);
        coordinator.Tick(ended); // a file found in the first pass is restored in the second
        var (entries, unreadable) = coordinator.LoadAll();
        var inPlace = entries.GroupBy(e => e.NvPath, StringComparer.OrdinalIgnoreCase).Select(g => g.Last())
            .Where(e => e.State is PinBot.Agent.Nvram.CompState.Ready or PinBot.Agent.Nvram.CompState.PendingRestore
                or PinBot.Agent.Nvram.CompState.Restoring or PinBot.Agent.Nvram.CompState.NeedsRecovery).ToList();
        if (inPlace.Count > 0 || unreadable.Count > 0)
        {
            ListCompetitions();
            Log.Error("Some original NVRAM could not be restored (above), so PinBot stays installed. Nothing was deleted.");
            return 1;
        }
        bool? told = LocalState.Load().Server is { } link ? Setup.Unpair(link) : null;
        LocalState.Update(s => { s.Server = null; s.ServerRefusedUtc = null; s.Competitions = []; s.Volume = null; s.VolumesToSet.Clear(); s.SetupsDone.Clear(); });
        Setup.RemoveShortcuts();
        PinBot.Agent.Sync.CabinetStatus.Remove();
        var (inst, _, _) = Discover();
        // what an earlier PinBot put into VPX (see PluginLeftovers; goes away with it): also on a VPin that never ran this release
        PluginLeftovers.Remove(inst.Setups, () => !SessionWatcher.VpxRunning());
        // the frame of /pinbot setup (Frame): VPX draws its score display as it did before
        try
        {
            SessionWatcher.UnframeLibrary();
            if (ScoreFrame.Apply(false, asked: true, inst.Setups, () => !SessionWatcher.VpxRunning()) is null)
                Log.Warn("Visual Pinball was opened, so the frame around the score display stays: empty LayoutFolder under [Plugin.Nixie] in its settings to remove it.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException) { Log.Warn($"The frame around the score display could not be taken away: {ex.Message}"); }
        LocalState.Update(s => { (s.Frame, s.FrameState) = (null, null); s.FrameBefore.Clear(); });
        // the VPX from before an update made with /pinbot setup (Visual Pinball); the one in use stays as it is
        PinBot.Agent.Sync.VpxUpdater.ForgetAll();
        Log.Good("PinBot removed: your original high scores are in place, this PC is unpaired, and it no longer starts with Windows.");
        if (told == true) Log.Out("The server was told: this VPin is no longer listed there.");
        else if (told == false) Log.Out("The server could not be told. It leaves this VPin out by itself after 30 days without contact.");
        foreach (var e in entries.Where(e => e.State == PinBot.Agent.Nvram.CompState.Kept))
            Log.Warn($"Your own high scores for {e.Rom} from before competition {e.CompetitionId} are in {e.KeptCopy ?? e.BackupPath}: its table was no longer on this PC. Keep that file if you want them.");
        Log.Out($"Its files (program, logs, NVRAM backups) are in {LocalState.Dir}; delete that folder to remove everything.");
        return 0;
    }

    /// <summary>
    /// Text as it goes into a report: this Windows user's folder reads %USERPROFILE% and the PC's name "(this PC)", in
    /// plain text and inside JSON. Nobody needs either to understand a problem.
    /// </summary>
    internal static string WithoutPersonalDetails(string text, string? profile = null, string? pc = null)
    {
        profile ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        pc ??= Environment.MachineName;
        if (profile.Length > 3)
        {
            // as JSON writes it (\\ for \, and \u00F6 or \u0027 for letters and signs outside plain ASCII), with only
            // the backslashes doubled, and as it is
            var forms = new[] { System.Text.Json.JsonSerializer.Serialize(profile)[1..^1], profile.Replace(@"\", @"\\"), profile };
            foreach (var form in forms.Distinct().OrderByDescending(f => f.Length))
                text = text.Replace(form, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }
        if (pc.Length == 0) return text;
        // the PC's name only where it stands alone: a PC called VPX must not turn "AFM.vpx" or a folder into "(this PC)"
        var name = System.Text.RegularExpressions.Regex.Escape(pc);
        foreach (var form in new[] { System.Text.RegularExpressions.Regex.Escape(System.Text.Json.JsonSerializer.Serialize(pc)[1..^1]), name }.Distinct())
            // alone, as \\PC\share (also as JSON writes it) and as PC\user; never a folder of that name inside a path
            text = System.Text.RegularExpressions.Regex.Replace(text, $@"(?:(?<![\w.\\/-])|(?<=(?<![\w.:\\/-])(?:\\{{2}}|\\{{4}}))){form}(?![\w/-]|\.\w)", "(this PC)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return text;
    }

    // Everything needed to understand a problem on this PC, in one file on the desktop: recent logs, journal
    // entries, diagnostics, the library's notes and the state file, without the server credential, the curator key,
    // this Windows user's folder name or the PC's name. High scores are the only game data in it.
    public int Report()
    {
        var zipPath = Path.Combine(Opt("out") ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"PinBot-report-{DateTime.Now:yyyyMMdd-HHmm}.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            void AddText(string name, string text)
            {
                using var w = new StreamWriter(zip.CreateEntry(name.Replace(Path.DirectorySeparatorChar, '/')).Open());
                w.Write(WithoutPersonalDetails(text));
            }
            void Add(string path, string name)
            {
                try
                {
                    if (Path.GetExtension(path).ToLowerInvariant() is ".log" or ".json" or ".jsonl" or ".txt")
                    {
                        // the running PinBot may be writing it: read what is there
                        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var reader = new StreamReader(fs);
                        AddText(name, reader.ReadToEnd());
                    }
                    else System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(zip, path, name.Replace(Path.DirectorySeparatorChar, '/'));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // in use or gone: the rest still helps
            }
            string Rel(string path) => Path.GetRelativePath(LocalState.Dir, path);
            if (Directory.Exists(Log.LogDir))
                foreach (var log in Directory.GetFiles(Log.LogDir, "pinbot-*.log").OrderDescending().Take(3)) Add(log, Rel(log));
            foreach (var name in new[] { "crashes.txt", "tables-cache.json", "library-cache.json" })
                if (File.Exists(Path.Combine(LocalState.Dir, name))) Add(Path.Combine(LocalState.Dir, name), name);
            foreach (var dir in new[] { "nvram", "diagnostics", "outbox" }.Select(d => Path.Combine(LocalState.Dir, d)).Where(Directory.Exists))
                foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) Add(file, Rel(file));
            var state = LocalState.Load();
            state.Server = state.Server is { } s ? s with { ProtectedCredential = "(removed)" } : null; // never leaves this PC
            var indented = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
            AddText("state.json", System.Text.Json.JsonSerializer.Serialize(state, indented));
            if (File.Exists(PinBot.Agent.Library.LibraryStore.FilePath))
            {
                var library = PinBot.Agent.Library.LibraryStore.Load();
                if (library.ProtectedKey is not null) library.ProtectedKey = "(removed)"; // the curator key never leaves this PC
                AddText("library.json", System.Text.Json.JsonSerializer.Serialize(library, indented));
            }
            AddText("about.txt", $"{(PinBot.Agent.Sync.AutoUpdate.Enabled ? $"release {PinBot.Agent.Sync.AutoUpdate.Version}" : "development build")}\n" +
                                 $"Windows {Environment.OSVersion.Version}, {Environment.ProcessorCount} CPUs\nwatching: {Setup.IsWatching()}\n");
        }
        Log.Good($"Report saved: {zipPath}");
        Log.Out("Attach it to a bug report (https://github.com/skylerkingdev/PinBot/issues/new/choose) or give it to your server's admin. " +
                "It holds logs and high scores, never your server credential, the name of your Windows user folder or your PC's name.");
        // started from the Start menu ("PinBot report"): show the file, since this window closes
        if (Opt("out") is null && Environment.UserInteractive)
            try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{zipPath}\"")?.Dispose(); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        return 0;
    }
}
