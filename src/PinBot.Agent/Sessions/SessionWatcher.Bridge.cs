using PinBot.Agent.Discovery;

namespace PinBot.Agent.Sessions;

/// <summary>
/// VPX 10.9 with PinBot's plugin (<see cref="VpxBridge"/>): one VPX process can play many tables from its wheel, so a
/// session is one game (or the time on the wheel between games), not one process. A VPX without the plugin (10.8,
/// Popper and other frontends launching VPX per table) has no plugin file and is followed exactly as before.
/// </summary>
public sealed partial class SessionWatcher
{
    /// <summary>While a VPX with the plugin is open, its file is also read this often, in case Windows' notice was missed.</summary>
    public static readonly TimeSpan BridgeFallback = TimeSpan.FromSeconds(30);

    bool _bridgeWatched;
    bool? _reportedPlaying;
    bool _pluginCheck = true; // at start (so after every update), then whenever a VPX closes until it is current
    /// <summary>Setups first seen running (a frontend's launch), which discovery at start did not know.</summary>
    readonly List<VpxSetup> _seenSetups = [];

    /// <summary>Acts on what each VPX's plugin wrote since the last pass. Returns how many games ended (VPX still open).</summary>
    async Task<int> ApplyBridgeAsync(CancellationToken ct)
    {
        int games = 0;
        foreach (var s in _active.Values.ToList())
        {
            var b = VpxBridge.Read(s.Pid, s.ProcessStartUtc);
            var now = DateTime.UtcNow;
            switch (BridgeRules.Next(s.Bridge, b, now))
            {
                case BridgeStep.Adopt:
                    Adopt(s, b!);
                    break;
                case BridgeStep.Ending:
                    s.Bridge = s.Bridge with { Seq = b!.Seq, EndingUtc = b.AtUtc };
                    s.RestingSinceUtc = null; // a table may be loading
                    break;
                case BridgeStep.NextSession:
                    if (s.Bridge.Game) games++;
                    await ReportAsync(s, ct, s.Bridge.EndingUtc ?? b!.AtUtc);
                    _active[s.Pid] = NextSession(s, b!, now);
                    break;
                case BridgeStep.GameOverInEditor:
                    games++;
                    await ReportAsync(s, ct, s.Bridge.EndingUtc!.Value);
                    _active[s.Pid] = NextSession(s, null, now);
                    break;
            }
        }
        return games;
    }

    /// <summary>The plugin's first word on a session PinBot already follows: which table it plays, or that it sits on the wheel.</summary>
    void Adopt(Session s, BridgeState b)
    {
        var table = b.State != BridgeState.Wheel ? TablePath(b.Table) : null;
        s.Bridge = new(b.Seq, Game: b.State == BridgeState.Table_ || (b.State == BridgeState.Ending && (s.TablePath ?? table) is not null),
            EndingUtc: b.State == BridgeState.Ending ? b.AtUtc : null);
        if (b.State == BridgeState.Wheel)
        {
            s.RestingSinceUtc = b.AtUtc;
            Log.Info($"[{s.Id}] VPX {s.Setup?.VersionText} with PinBot's plugin: on its wheel; each game it plays is its own session");
            return;
        }
        if (table is null) return;
        if (s.TablePath is null)
        {
            var (info, expected) = Describe(table);
            s.TablePath = table;
            s.ExpectedRoms = expected;
            s.RomConfirmed = info is { Rom: not null, NvState: NvState.Resolved, RomSource: RomSource.Observed or RomSource.Script };
            Log.Info($"[{s.Id}] table {table} (from PinBot's plugin)");
        }
        else if (!s.TablePath.Equals(table, StringComparison.OrdinalIgnoreCase))
            Log.Warn($"[{s.Id}] the command line names {s.TablePath}, PinBot's plugin {table}: kept {s.TablePath}");
    }

    /// <summary>
    /// The session after one ended in a VPX that stays open: a game of the table the plugin names (started now, its
    /// starting point read now: PinMAME writes NVRAM only when a game closes), or the wheel/editor (no game).
    /// </summary>
    Session NextSession(Session old, BridgeState? b, DateTime now)
    {
        var table = b?.State == BridgeState.Table_ ? TablePath(b.Table) : null;
        bool game = b?.State == BridgeState.Table_;
        var (info, expected) = Describe(table);
        var dirs = WithRemembered(SessionDirs(old.Setup, table, inst, _tables, _registeredDirs, _allDirs), table);
        var started = b?.AtUtc ?? now;
        var s = new Session
        {
            Id = "s-" + Guid.NewGuid().ToString("N")[..8],
            Pid = old.Pid,
            Exe = old.Exe,
            Handle = old.Handle,
            CommandLine = old.CommandLine,
            Setup = old.Setup,
            ProcessStartUtc = old.ProcessStartUtc,
            TablePath = table,
            // the plugin's time: when the table began loading (before its ROM reads NVRAM)
            StartedUtc = started > now ? now : started,
            StartObserved = true,
            ExpectedRoms = expected,
            RomConfirmed = info is { Rom: not null, NvState: NvState.Resolved, RomSource: RomSource.Observed or RomSource.Script },
            Baseline = NvramSnapshot.Capture(dirs, expected, maps),
            Bridge = new(b?.Seq ?? old.Bridge.Seq, game, null),
            RestingSinceUtc = game ? null : started,
        };
        foreach (var o in old.Others.Where(o => _active.TryGetValue(o.Pid, out var a) && a == o))
        {
            o.Others.Remove(old);
            o.Others.Add(s);
            s.Others.Add(o);
        }
        if (game)
            Log.Info($"[{s.Id}] game start pid={s.Pid} table={table ?? "(unknown)"} rom={(expected.Count > 0 ? string.Join("/", expected) : "(unknown)")}"
                     + $" baseline_files={s.Baseline.Bytes.Count} (VPX {old.Setup?.VersionText} wheel, PinBot's plugin)");
        else Log.Info($"[{s.Id}] VPX {old.Setup?.VersionText} pid={s.Pid} {(b is null ? "stays open after the game (editor)" : "back on its wheel")}");
        return s;
    }

    static string? TablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    (TableInfo? Info, IReadOnlyList<string> Expected) Describe(string? table)
    {
        var info = table is null ? null : _tables.FirstOrDefault(t => t.TablePath.Equals(table, StringComparison.OrdinalIgnoreCase))
                                          ?? (File.Exists(table) ? Inventory.Describe(table, inst, maps, state) : null);
        var expected = info is null ? [] : info.ScriptRoms.Concat(info.Rom is null ? [] : [info.Rom]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return (info, expected);
    }

    /// <summary>
    /// How long the loop may sleep while VPX runs: forever (until VPX exits, the plugin writes or a competition arrives)
    /// for a VPX without the plugin, as always; with it, a periodic look in case a notice was missed, plus the moments a
    /// game left in the editor counts as over and a wheel counts as quiet.
    /// </summary>
    TimeSpan? BridgeRecheck(DateTime now)
    {
        TimeSpan? next = null;
        void At(TimeSpan d) { if (next is null || d < next) next = d < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : d; }
        foreach (var s in _active.Values)
        {
            if (s.Bridge.Seq == 0 && _bridgeWatched) continue;
            At(BridgeFallback);
            if (s.Bridge.Game && s.Bridge.EndingUtc is { } ending) At(ending + BridgeRules.EditorGrace - now);
            if (s.Resting && s.RestingSinceUtc is { } since && now - since < QuietPeriod) At(since + QuietPeriod - now);
        }
        return next;
    }

    /// <summary>Tells the server when a game starts or none runs any more (a VPX sitting on its wheel plays nothing).</summary>
    async Task SyncPlayingAsync(CancellationToken ct)
    {
        var playing = Playing;
        if (_reportedPlaying == playing || (_reportedPlaying is null && !playing)) { _reportedPlaying = playing; return; }
        _reportedPlaying = playing;
        await ReportPlayingAsync(playing, ct);
    }

    /// <summary>Installs or updates PinBot's plugin in each VPX 10.9 setup once those VPX are closed (nothing for 10.8).</summary>
    void MaybeInstallPlugin()
    {
        if (!_pluginCheck) return;
        _pluginCheck = false;
        try
        {
            // a folder still in use is tried again after the next VPX closes
            VpxPlugin.EnsureAll(inst.Setups.Concat(_seenSetups));
        }
        catch (Exception ex) { Log.Warn($"[vpx] PinBot plugin not installed: {ex.Message}"); }
    }
}
