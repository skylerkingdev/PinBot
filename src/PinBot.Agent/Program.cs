using PinBot.Agent;
using PinBot.Agent.Discovery;
using PinBot.Agent.Scoring;
using PinBot.Agent.Sessions;

const string Usage = """
    PinBot for your VPin - automatic pinball competitions for your Discord server

      pinbot                                       set up: paste the pairing line from Discord; PinBot installs itself,
                                                   starts with Windows (minimized) and runs. Run again to see its status.
      pinbot status                                pairing, whether it runs and starts with Windows, its release, competitions
      pinbot report                                logs and state in one zip on the desktop, to attach to a bug report
      pinbot uninstall                             put back your own high scores, unpair, stop starting with Windows

      pinbot scan                                  find VPX and your tables, and show which can be used in competitions
      pinbot watch                                 run in this window and show each game's new high scores (Ctrl+C
                                                   stops; close the minimized PinBot first: only one runs at a time)
      pinbot pair  LINE | URL CODE [--name NAME]   pair with a PinBot server (competitions come from it)
      pinbot read  FILE.nv [--rom ROM]             decode one NVRAM file
      pinbot diff  BEFORE.nv AFTER.nv [--rom ROM]  compare two NVRAM files of the same ROM
      pinbot challenge start TABLE.vpx HOURS       start a challenge on a table, as the member who paired this VPin
      pinbot challenge end ID                      end one they started (both for other programs: they answer in JSON)
      pinbot controls                              set up your buttons, plunger and nudge in VPX 10.9, step by step
      pinbot notice                                third-party licences

    --library DIR (with scan) chooses the table folder a community's library uses, when this VPin has several and
                  PinBot can't tell which. A running PinBot acts on it within a minute.
    --maps DIR overrides the built-in memory maps (Pinball Memory Maps, ODbL 1.0 / DbCL 1.0; see 'pinbot notice').
    Program, logs, state and NVRAM backups: %LOCALAPPDATA%\PinBot (override with PINBOT_HOME).
    NVRAM is only changed for a competition: original backed up and verified first, restored byte-for-byte after.
    A table without a score file gets one, made by its own ROM. A file that is there is never replaced by it.
    """;

if (args.Length > 0 && args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(Usage);
    return 0;
}

if (args.Length > 0 && args[0] == PinBot.Agent.Nvram.RomStart.Command) return PinBot.Agent.Nvram.RomStart.Run(args); // PinBot starts itself with this
if (args.Length > 0 && args[0] == PinBot.Agent.Library.RomParents.Command) return PinBot.Agent.Library.RomParents.Run(args); // and with this

if (args.Length > 0 && args[0] == PinBot.Agent.Sync.CabinetStatus.Command) // for another program: one line of JSON, nothing else
{
    Console.OutputEncoding = new System.Text.UTF8Encoding(false);
    var answer = Console.Out;
    Console.SetOut(Console.Error); // a warning in the log's words must not come between
    return await PinBot.Agent.Sync.CabinetStatus.RunAsync(args, answer);
}

Log.Init();
Console.Title = "PinBot";
var cmd = args.Length == 0 ? "setup" : args[0].ToLowerInvariant();
var positional = new List<string>();
var opts = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
for (int i = 1; i < args.Length; i++)
{
    if (args[i].StartsWith("--") && i + 1 < args.Length)
    {
        var key = args[i][2..];
        if (!opts.TryGetValue(key, out var list)) opts[key] = list = [];
        list.Add(args[++i]);
        continue;
    }
    positional.Add(args[i]);
}
string? Opt(string name) => opts.TryGetValue(name, out var v) ? v[^1] : null;
async Task<int> Pair(string url, string code)
{
    if (!await Setup.PairAsync(url, code, Opt("name") ?? Environment.MachineName)) return 1;
    Setup.RestartRunning();
    return 0;
}

MemoryMaps maps;
try
{
    maps = Opt("maps") is { } mapsDir ? new MemoryMaps(mapsDir) : MemoryMaps.Default();
}
catch (FileNotFoundException ex)
{
    Log.Error(ex.Message);
    return 2;
}
var commands = new Commands(maps, opts);

try
{
    switch (cmd)
    {
        case "read" when positional.Count == 1:
            return commands.Read(positional[0], Opt("rom"));
        case "diff" when positional.Count == 2:
            return commands.Diff(positional[0], positional[1], Opt("rom"));
        case "scan":
        {
            var (inst, tables, _) = commands.Discover();
            commands.PrintInventory(inst, tables);
            return 0;
        }
        case "setup":
            return await commands.SetUp();
        case "update":
            return commands.InstallUpdate();
        case "status":
            return commands.Status();
        case "report":
            return commands.Report();
        case "controls":
            return ControlSetup.Open(Installations.Discover(LocalState.Load().VpxLaunches).Setups);
        case "uninstall":
            return args.Contains("--ask") ? commands.UninstallAsked(Console.In) : commands.Uninstall();
        case "notice":
        {
            using var notice = typeof(MemoryMaps).Assembly.GetManifestResourceStream("NOTICE.md")!;
            Console.WriteLine(new StreamReader(notice).ReadToEnd());
            return 0;
        }
        case "watch":
        {
            if (args.Contains("--minimized")) Setup.MinimizeConsole();
            Log.ConsoleInBackground(); // selecting text in the window must never pause the watcher
            Native.RunAsBackground(); // below-normal priority, efficiency mode: never competes with VPX
            // after a crash or an update, the previous watcher may still be exiting: wait for it rather than give up
            using var watcher = Setup.ClaimWatcher(args.Contains("--after-crash") ? TimeSpan.FromSeconds(60) : TimeSpan.Zero);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => { Log.Error($"unexpected failure: {e.ExceptionObject}"); Setup.RestartAfterCrash(); };
            if (watcher is null)
            {
                Log.Error("PinBot is already running on this PC (see 'pinbot status').");
                return 1;
            }
            // an update of VPX that was cut off: put back before VPX is looked for, or it (and its tables) would not be found
            using (var none = new HttpClient())
                try { new PinBot.Agent.Sync.VpxUpdater(none, () => !SessionWatcher.VpxRunning()).Recover(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn($"[vpx] {ex.Message}"); }
            var (inst, tables, state) = commands.Discover();
            commands.PrintInventory(inst, tables);
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            using var stopRequests = Setup.ListenForStop(cts);
            PinBot.Agent.Sync.AgentSync? sync = null;
            PinBot.Agent.Sync.AutoUpdate? updater = null;
            PinBot.Agent.Library.LibraryWorker? library = null;
            SessionWatcher? running = null;
            Task? libraryTask = null;
            var outbox = new PinBot.Agent.Sync.Outbox(Setup.OutboxDir);
            if (state.Server is { } link)
            {
                sync = new PinBot.Agent.Sync.AgentSync(link.CreateClient(), outbox);
                Log.Info($"paired with {link.Url} as {link.CabinetId}: competitions come from the server; results are uploaded");
                if (PinBot.Agent.Sync.AutoUpdate.Enabled)
                {
                    var updates = link.CreateClient();
                    updates.Timeout = TimeSpan.FromMinutes(5); // the exe is ~35 MB
                    updater = new PinBot.Agent.Sync.AutoUpdate(updates);
                }
                // the Library (docs/LIBRARY.md): its own task and connection; it does nothing until the server names this
                // VPin the curator's or a follower, and nothing it does can hold up the loop below
                var libraryHttp = link.CreateClient();
                libraryHttp.Timeout = TimeSpan.FromMinutes(2);
                var worker = library = new PinBot.Agent.Library.LibraryWorker(libraryHttp, () => running?.Installed ?? inst, () => running?.Tables ?? tables);
                libraryTask = Task.Run(() => worker.RunAsync(cts.Token));
            }
            else PinBot.Agent.Sync.CabinetStatus.Remove();
            if (sync is null) Log.Info("not paired with a server: high scores are read, competitions start once paired (run pinbot)");
            Log.Info(PinBot.Agent.Sync.AutoUpdate.Enabled
                ? $"release {PinBot.Agent.Sync.AutoUpdate.Version}; installs newer signed releases from the server by itself"
                : "development build: does not update itself");
            // a score file is swapped while no VPX is open, or right after its own save (SessionWatcher.MayTouch)
            var coordinator = new PinBot.Agent.Nvram.NvramCoordinator(Path.Combine(LocalState.Dir, "nvram"), maps,
                nv => running?.MayTouch(nv) ?? !SessionWatcher.VpxRunning(), () => running?.ServerNow ?? state.ServerNow());
            running = new SessionWatcher(maps, inst, tables, state, coordinator, sync, sync is null ? null : outbox, updater, PinBot.Agent.Discovery.TableScriptCache.Default, library);
            await running.RunAsync(cts.Token);
            if (libraryTask is not null) await libraryTask;
            Log.Info("stopped");
            return 0;
        }
        case "pair" when positional is [var line] && Setup.ParsePairingLine(line) is { } p:
            return await Pair(p.Url, p.Code);
        case "pair" when positional is [var url, var code]:
            return await Pair(url, code);
        default:
            Console.WriteLine(Usage);
            return 1;
    }
}
catch (Exception ex)
{
    Log.Error($"unexpected failure: {ex}");
    if (cmd == "watch") Setup.RestartAfterCrash(); // scores keep being read: a fresh watcher takes over
    return 3;
}
