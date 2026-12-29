using PinBot.Agent.Discovery;
using PinBot.Agent.Nvram;
using PinBot.Agent.Scoring;
using PinBot.Agent.Sessions;
using PinBot.Agent.Sync;

namespace PinBot.Agent.Tests;

/// <summary>
/// A game ends when PinMAME saves the table's score file. One temp VPin per test: a table, its score file, the
/// competition journal and PinBot's own folder, with VPX processes and PinMAME's saves played by the test.
/// </summary>
[Collection(PinBotHomeCollection.Name)]
public sealed partial class GameTests : IDisposable
{
    readonly string? _homeBefore = Environment.GetEnvironmentVariable("PINBOT_HOME");

    public GameTests() => Environment.SetEnvironmentVariable("PINBOT_HOME", TestData.TempDir());

    public void Dispose() => Environment.SetEnvironmentVariable("PINBOT_HOME", _homeBefore);

    sealed class Rig
    {
        public readonly string Root = TestData.TempDir();
        public readonly string NvDir, NvPath, Table;
        public readonly string Rom;
        public readonly byte[] Original;
        public readonly List<int> Running = [];
        public readonly Dictionary<int, string?> CommandLines = [];
        readonly Dictionary<int, DateTime> _started = [];
        public TimeSpan Skew = TimeSpan.Zero;
        /// <summary>The server, for a test that needs one (then <see cref="Restart"/>).</summary>
        public AgentSync? Sync;
        /// <summary>VPX's GitHub page, for a test that updates VPX.</summary>
        public HttpClient? GitHub;
        public NvramCoordinator Nvram = null!;
        public Outbox Outbox = null!;
        public SessionWatcher Watcher = null!;
        public Installations Inst;
        public List<TableInfo> Tables = [];

        // a clock of its own: time passes only where a test says so, however slow the machine that runs it
        readonly DateTime _t0 = DateTime.UtcNow;
        public DateTime Now => _t0 + Skew;

        /// <summary>One start of a ROM, in place of PinMAME: gets the folder to leave the score file in, and says whether it ran.</summary>
        public Func<string, CancellationToken, Task<bool>> StartRom = (_, _) => throw new InvalidOperationException("no ROM is to be started here");
        public string RomZip => Path.Combine(Root, "PinMAME", "roms", Rom + ".zip");

        /// <param name="rom">the ROM is installed, and a VPX 10.9 with its PinMAME</param>
        public Rig(bool withScoreFile = true, int tables = 1, bool rom = false, string name = "afm_113b", byte[]? original = null)
        {
            (Rom, Original) = (name, original ?? TestData.Nv(name));
            NvDir = Directory.CreateDirectory(Path.Combine(Root, "PinMAME", "nvram")).FullName;
            NvPath = Path.Combine(NvDir, Rom + ".nv");
            if (withScoreFile)
            {
                File.WriteAllBytes(NvPath, Original);
                File.SetLastWriteTimeUtc(NvPath, DateTime.UtcNow.AddHours(-1));
            }
            var tableDir = Directory.CreateDirectory(Path.Combine(Root, "Tables")).FullName;
            Inst = new Installations([], [tableDir], [NvDir], []);
            if (rom)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RomZip)!);
                File.WriteAllText(RomZip, "a ROM");
                var vpxDir = Path.Combine(Root, "vpx");
                Directory.CreateDirectory(Path.Combine(vpxDir, "plugins", "pinmame"));
                File.WriteAllText(Path.Combine(vpxDir, "plugins", "pinmame", "pinmame64.dll"), "");
                var ini = Path.Combine(vpxDir, "VPinballX.ini");
                File.WriteAllText(ini, $"[Frontend]\nTableFolders = {tableDir}\n[Plugin.PinMAME]\nPinMAMEPath = {Path.Combine(Root, "PinMAME")}\n");
                Inst = Inst with { SetupList = [VpxSetups.Resolve(new VpxLaunch(Path.Combine(vpxDir, "VPinballX64.exe"), Ini: ini), new Version(10, 9), new PinMameRegistration(null), "")] };
            }
            Table = Path.Combine(tableDir, "Attack from Mars.vpx");
            for (int i = 0; i < tables; i++)
            {
                var vpx = i == 0 ? Table : Path.Combine(tableDir, $"Attack from Mars (copy {i}).vpx");
                File.WriteAllText(vpx, "");
                File.WriteAllText(Path.ChangeExtension(vpx, ".vbs"), $"Const cGameName = \"{Rom}\"");
                Tables.Add(Inventory.Describe(vpx, Inst, TestData.Maps, new LocalState()));
            }
            if (withScoreFile) Assert.True(Tables[0].Eligible, Tables[0].Problem);
            Restart();
        }

        /// <summary>PinBot starts (again): a new coordinator and watcher over the same folders.</summary>
        public void Restart()
        {
            Nvram = new NvramCoordinator(Path.Combine(Root, "journal"), TestData.Maps, nv => Watcher.MayTouch(nv), () => Watcher.ServerNow);
            Outbox = new Outbox(Path.Combine(Root, "outbox"));
            Watcher = new SessionWatcher(TestData.Maps, Inst, Tables, LocalState.Load(), Nvram, Sync, Outbox, github: GitHub)
            {
                VpxBuildOf = FakeVpx.BuildOf,
                RunningVpx = () => [.. Running],
                OpenVpx = pid => new SessionWatcher.Vpx { Pid = pid, StartedUtc = _started[pid], CommandLine = CommandLines.GetValueOrDefault(pid), Exe = Path.Combine(Root, "vpx", "VPinballX64.exe") },
                Now = () => Now,
                SettleStep = TimeSpan.FromMilliseconds(5),
                AppData = Path.Combine(Root, "AppData"),
                StartRom = (_, folder, ct) => StartRom(folder, ct),
            };
            Watcher.Attach();
            Nvram.Recover();
        }

        /// <summary>A VPX starts: on its own wheel, or (as a frontend or a double-click does) with one table.</summary>
        public void Open(int pid, string? table = null)
        {
            _started[pid] = Now;
            if (table is not null) CommandLines[pid] = $"\"{Path.Combine(Root, "vpx", "VPinballX64.exe")}\" -PrefPath \"{Path.Combine(Root, "prefs")}\" -play \"{table}\"";
            Running.Add(pid);
            Skew += TimeSpan.FromSeconds(1);
        }

        public void Close(int pid) => Running.Remove(pid);

        public LocalCompetition Compete(double hours = 1)
        {
            var c = new LocalCompetition("7", Rom, NvPath, "Attack from Mars", Now.AddMinutes(-1), Now.AddHours(hours));
            LocalState.Update(s => s.Competitions.Add(c));
            return c;
        }

        /// <summary>One wake of the watch loop, with the competition files looked at whatever the clock says.</summary>
        public async Task<int> Step()
        {
            Watcher.TickSoon();
            return await Watcher.StepAsync(default);
        }

        public byte[] Live => File.ReadAllBytes(NvPath);

        /// <summary>What PinMAME does when a table stops: it saves the score file, here with a new Grand Champion.</summary>
        public void Save(string? initials = null, long score = 0, byte[]? over = null, bool notice = true)
        {
            var nv = over ?? Live;
            if (initials is not null) TestData.SetEntry(nv, TestData.Map("afm_113b"), 0, initials, score);
            File.WriteAllBytes(NvPath, nv);
            File.SetLastWriteTimeUtc(NvPath, Now);
            if (notice) Watcher.ScoreFileChanged(NvPath);
        }

        public JournalEntry Entry => Nvram.LoadEntries().Last(e => e.CompetitionId == "7");
        public List<(string Initials, long Score)> Queued => Outbox.Pending().Select(p => (p.Initials, p.Score)).OrderBy(p => p.Score).ToList();
        public bool HoldsCompetitionFile => Nvram.Owner(NvPath) is { State: CompState.Ready } && !Live.SequenceEqual(Original);
    }

    /// <summary>A VPX that closed this instant, before PinBot noted when: no score file is swapped on the strength of an older exit.</summary>
    [Fact]
    public async Task A_VPX_that_just_closed_is_not_taken_for_one_that_closed_long_ago()
    {
        var r = new Rig();
        r.Open(1);
        await r.Step();
        r.Skew += TimeSpan.FromMinutes(5);
        r.Close(1);
        Assert.False(r.Watcher.MayTouch(r.NvPath));
        await r.Step();
        Assert.False(r.Watcher.MayTouch(r.NvPath)); // noted now: the quiet period begins here
        r.Skew += SessionWatcher.QuietPeriod;
        Assert.True(r.Watcher.MayTouch(r.NvPath));
    }

    /// <summary>
    /// A PC whose clock is 10 s slow: a competition that starts now is prepared at once, not when that clock gets
    /// there. A game begun in between was played on the table's own high scores, and a low score got no initials.
    /// </summary>
    [Fact]
    public async Task A_competition_starts_and_ends_by_the_servers_clock()
    {
        var r = new Rig();
        r.Watcher.NoteClock(TimeSpan.FromSeconds(10));
        var c = new LocalCompetition("7", r.Rom, r.NvPath, "Attack from Mars", r.Now.AddSeconds(10), r.Now.AddMinutes(10));
        LocalState.Update(s => s.Competitions.Add(c));
        await r.Step();
        Assert.True(r.HoldsCompetitionFile);

        r.Skew += TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(11); // a second before its end by the server's clock
        await r.Step();
        Assert.True(r.HoldsCompetitionFile);
        r.Skew += TimeSpan.FromSeconds(1);
        await r.Step();
        Assert.Equal(CompState.Restored, r.Entry.State);
        Assert.Equal(r.Original, r.Live);
    }

    /// <summary>
    /// Windows sets a slow clock right: until the server's next answer PinBot is ahead, and takes a competition near
    /// its end to be over. That answer brings its file back, without waiting for anything else to happen.
    /// </summary>
    [Fact]
    public async Task A_competition_that_only_seemed_over_when_the_clock_was_set_is_prepared_again()
    {
        var r = new Rig();
        r.Watcher.NoteClock(TimeSpan.FromMinutes(10));
        LocalState.Update(s => s.Competitions.Add(new LocalCompetition("7", r.Rom, r.NvPath, "Attack from Mars", r.Now, r.Now.AddMinutes(15))));
        await r.Watcher.StepAsync(default);
        Assert.True(r.HoldsCompetitionFile);

        r.Skew += TimeSpan.FromMinutes(10); // the clock is right now, and the difference is not known yet
        await r.Watcher.StepAsync(default);
        Assert.Equal(r.Original, r.Live);
        r.Watcher.NoteClock(TimeSpan.Zero);
        await r.Watcher.StepAsync(default);
        Assert.True(r.HoldsCompetitionFile);
    }

    /// <summary>An answer that took a while makes the clock look slower than it is: only a clock that was really set counts.</summary>
    [Fact]
    public void A_slow_answer_does_not_turn_the_servers_clock_back()
    {
        var r = new Rig();
        r.Watcher.NoteClock(TimeSpan.FromSeconds(10));
        r.Watcher.NoteClock(TimeSpan.FromSeconds(8.5));
        Assert.Equal(r.Now.AddSeconds(10), r.Watcher.ServerNow);
        r.Watcher.NoteClock(TimeSpan.FromSeconds(0.1)); // Windows set the clock right
        Assert.Equal(r.Now.AddSeconds(0.1), r.Watcher.ServerNow);
        Assert.Equal(0.1, LocalState.Load().ServerOffsetSeconds);
        r.Watcher.NoteClock(TimeSpan.FromSeconds(-90)); // a clock that is ahead
        Assert.Equal(r.Now.AddSeconds(-90), r.Watcher.ServerNow);
    }

    // ---------------- the table list ----------------

    /// <summary>A server that only counts how often the table list arrives.</summary>
    sealed class CountingServer : HttpMessageHandler
    {
        public int Inventories;
        public TimeSpan Ahead;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/inventory")) Inventories++;
            var body = path.EndsWith("/competitions") ? $$"""{"serverTimeUtc":"{{DateTime.UtcNow + Ahead:O}}","competitions":[]}""" : "[]";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task Every_answer_of_the_server_tells_its_clock()
    {
        var r = new Rig();
        r.Sync = new AgentSync(new HttpClient(new CountingServer { Ahead = TimeSpan.FromSeconds(10) }) { BaseAddress = new Uri("http://pinbot.test/") }, r.Outbox);
        r.Restart();
        await r.Sync.WaitForCompetitionsAsync(r.Tables, 0);
        Assert.InRange((r.Watcher.ServerNow - r.Now).TotalSeconds, 5, 10);
    }

    /// <summary>
    /// The library places table after table: the list goes to the server at most once a minute meanwhile, not once
    /// per table. A change after a quiet stretch goes at once.
    /// </summary>
    [Fact]
    public async Task While_tables_keep_changing_the_table_list_goes_to_the_server_at_most_once_a_minute()
    {
        var r = new Rig();
        var server = new CountingServer();
        r.Sync = new AgentSync(new HttpClient(server) { BaseAddress = new Uri("http://pinbot.test/") }, r.Outbox);
        r.Restart();
        var folder = Path.GetDirectoryName(r.Table)!;
        int n = 0;
        void Place()
        {
            var vpx = Path.Combine(folder, $"Placed {++n}.vpx");
            File.WriteAllText(vpx, "");
            File.WriteAllText(Path.ChangeExtension(vpx, ".vbs"), "Const cGameName = \"afm_113b\"");
            r.Watcher.TableFolderChanged(folder);
        }

        await r.Step();
        Assert.Equal(1, server.Inventories); // at start

        for (int i = 0; i < 5; i++)
        {
            Place();
            r.Skew += TimeSpan.FromSeconds(5);
            await r.Step();
        }
        Assert.Equal(1, server.Inventories); // five tables in 25 s: not yet
        r.Skew += SessionWatcher.InventoryPause;
        await r.Step();
        Assert.Equal(2, server.Inventories); // all five at once
        await r.Step();
        Assert.Equal(2, server.Inventories);

        r.Skew += TimeSpan.FromMinutes(10);
        Place();
        await r.Step();
        Assert.Equal(3, server.Inventories); // after a quiet stretch: at once
    }

    /// <summary>Whatever goes wrong with the competition files: the rest of the loop's work has its turn, and they are not tried again at once.</summary>
    [Fact]
    public async Task A_failing_look_at_the_competition_files_does_not_keep_the_loop_from_its_other_work()
    {
        var r = new Rig();
        var server = new CountingServer();
        r.Sync = new AgentSync(new HttpClient(server) { BaseAddress = new Uri("http://pinbot.test/") }, r.Outbox);
        r.Restart();
        r.Compete();
        r.Nvram.TargetCheck = _ => throw new InvalidOperationException("a failure nobody thought of");
        await Assert.ThrowsAsync<InvalidOperationException>(() => r.Watcher.StepAsync(default));
        Assert.Equal(0, server.Inventories);
        await r.Watcher.StepAsync(default);
        Assert.Equal(1, server.Inventories);
    }

    /// <summary>A server with one shared setup for this VPin, that can lose the VPin's report of it.</summary>
    sealed class SetupServer(PinBot.Contracts.SetupInstall setup) : HttpMessageHandler
    {
        public bool LosesReports = true;
        public int Tries;
        public List<PinBot.Contracts.SetupInstallResult> Reports = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            static HttpResponseMessage Ok(string json) => new(System.Net.HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/competitions")) return Ok($$"""{"serverTimeUtc":"{{DateTime.UtcNow:O}}","competitions":[],"setups":{{(Reports.Count == 0 ? 1 : 0)}}}""");
            if (path.EndsWith("/agent/setups"))
                return Ok(System.Text.Json.JsonSerializer.Serialize(Reports.Count == 0 ? [setup] : Array.Empty<PinBot.Contracts.SetupInstall>(), System.Text.Json.JsonSerializerOptions.Web));
            if (!path.EndsWith($"/setups/{setup.Id}")) return Ok("[]");
            Tries++;
            if (LosesReports) throw new HttpRequestException("network down");
            Reports.Add((await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<PinBot.Contracts.SetupInstallResult>(request.Content!, ct))!);
            return Ok("{}");
        }
    }

    /// <summary>
    /// The report of an install did not get through: it is sent again, also after a restart, and nothing is installed
    /// again. The member's own values are in that report, for Undo; a second install would name the shared ones.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_install_whose_report_was_lost_is_reported_again_and_not_done_again(bool restart)
    {
        const string Shared = PinBot.Contracts.TableSettings.Backglass + " = 70", Own = PinBot.Contracts.TableSettings.Backglass + " = 40";
        var r = new Rig();
        var ini = Path.ChangeExtension(r.Table, ".ini");
        File.WriteAllText(ini, "[Player]\r\nMusicVolume = 40\r\n");
        var server = new SetupServer(new(5, "settings", r.Tables[0].Name, null, Shared));
        r.Sync = new AgentSync(new HttpClient(server) { BaseAddress = new Uri("http://pinbot.test/") }, r.Outbox);
        r.Restart();
        await r.Step();
        Assert.Equal(1, server.Tries);
        Assert.Contains("MusicVolume = 70", File.ReadAllText(ini));

        if (restart) r.Restart();
        server.LosesReports = false;
        await r.Step();
        var report = Assert.Single(server.Reports);
        Assert.Equal(("installed", Own, Shared), (report.State, report.Previous, report.Now));
        Assert.Empty(LocalState.Load().SetupsDone); // the server has it
        await r.Step();
        Assert.Single(server.Reports);
    }

    /// <summary>The disk does not take the result at once: it is kept and written later, once, whatever happens meanwhile.</summary>
    [Fact]
    public async Task A_result_the_disk_does_not_take_is_kept_and_queued_once()
    {
        var r = new Rig();
        r.Compete();
        await r.Step();
        r.Open(1, r.Table);
        await r.Step();
        var outbox = Path.Combine(r.Root, "outbox");
        File.WriteAllText(outbox, "in the way");
        r.Save("SKY", 9_000_000_000);
        Assert.Equal(1, await r.Step());
        r.Skew += TimeSpan.FromMinutes(5);
        r.Save("AVK", 9_500_000_000);
        Assert.Equal(1, await r.Step());
        r.Close(1);
        await r.Step();
        Assert.Empty(r.Queued);

        File.Delete(outbox);
        await r.Step();
        await r.Step();
        Assert.Equal([("SKY", 9_000_000_000L), ("AVK", 9_500_000_000L)], r.Queued);
    }

    /// <summary>The player's own file is back, and only the journal could not say so: that is settled at the next wake, not a minute later.</summary>
    [Fact]
    public async Task A_restore_the_journal_missed_is_settled_at_the_next_wake()
    {
        var r = new Rig();
        r.Compete(hours: 1);
        await r.Step();
        r.Skew += TimeSpan.FromHours(2);
        FileStream? busy = null;
        var replaced = r.Nvram.Replaced;
        r.Nvram.Replaced = p => { replaced?.Invoke(p); busy = new FileStream(Path.Combine(r.Entry.Dir, "entry.json"), FileMode.Open, FileAccess.Read, FileShare.Read); };
        await r.Step();
        busy!.Dispose();
        Assert.Equal(r.Original, r.Live);
        Assert.Equal(CompState.Restoring, r.Entry.State);
        r.Nvram.Replaced = replaced;
        r.Skew += SessionWatcher.PollInterval;
        await r.Watcher.StepAsync(default);
        Assert.Equal(CompState.Restored, r.Entry.State);
    }

    /// <summary>
    /// The last game before VPX closes can't be read then: it is not dropped with what was kept to compare, its file is
    /// not replaced unread, and it counts once when it can be read, also with a VPX open again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_last_game_before_VPX_closes_is_read_later_when_it_can_not_be_read_then(bool openAgain)
    {
        var r = new Rig();
        r.Compete();
        await r.Step();
        r.Open(1);
        await r.Step();
        r.Save("SKY", 9_000_000_000);
        r.Close(1);
        using (new FileStream(Path.Combine(LocalState.Dir, "state.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal((0, true), await r.Watcher.PassAsync(default));
        Assert.Empty(r.Queued);
        r.Skew += TimeSpan.FromMinutes(1);
        Assert.False(r.Watcher.MayTouch(r.NvPath)); // not read yet
        if (openAgain) r.Open(2);
        Assert.Equal(1, await r.Step());
        await r.Step();
        Assert.Equal([("SKY", 9_000_000_000L)], r.Queued);
        Assert.Equal(!openAgain, r.Watcher.MayTouch(r.NvPath));
    }

    /// <summary>A game read late, with the next VPX open: it is judged by the VPX it was played in, which was open before the competition began.</summary>
    [Fact]
    public async Task A_game_read_late_is_not_counted_by_when_the_next_VPX_opened()
    {
        var r = new Rig();
        r.Open(1);
        await r.Step();
        r.Skew += TimeSpan.FromMinutes(5);
        r.Compete(); // began a minute ago
        await r.Step();
        r.Open(2);
        await r.Step();
        r.Save("SKY", 9_000_000_000);
        r.Close(1);
        using (new FileStream(Path.Combine(LocalState.Dir, "state.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await r.Watcher.PassAsync(default);
        Assert.Equal(1, await r.Step());
        Assert.Empty(r.Queued);
    }

    /// <summary>A game read late teaches nothing about the table of the next VPX, opened before that save or after it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_game_read_late_is_not_taken_for_one_of_the_next_VPXs_table(bool openedBefore)
    {
        var r = new Rig();
        r.Compete();
        await r.Step();
        r.Open(1);
        await r.Step();
        var other = Path.Combine(Path.GetDirectoryName(r.Table)!, "Other.vpx"); // PinBot can't read a ROM from it
        File.WriteAllText(other, "");
        if (openedBefore) { r.Open(2, other); await r.Step(); }
        r.Save("SKY", 9_000_000_000);
        r.Skew += TimeSpan.FromSeconds(1);
        if (!openedBefore) r.Open(2, other);
        r.Close(1);
        using (new FileStream(Path.Combine(LocalState.Dir, "state.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await r.Watcher.PassAsync(default);
        Assert.Equal(1, await r.Step());
        Assert.Equal([("SKY", 9_000_000_000L)], r.Queued);
        Assert.DoesNotContain(other, LocalState.Load().Observed.Keys);
    }

    /// <summary>PinBot's own state can't be written while a game ends: what the game taught is lost, its score is not.</summary>
    [Fact]
    public async Task A_state_file_that_can_not_be_written_costs_no_score()
    {
        var r = new Rig();
        r.Compete();
        await r.Step();
        r.Open(1, r.Table);
        await r.Step();
        var state = Path.Combine(LocalState.Dir, "state.json");
        File.SetAttributes(state, FileAttributes.ReadOnly);
        try
        {
            r.Save("SKY", 9_000_000_000);
            Assert.Equal(1, await r.Step());
        }
        finally { File.SetAttributes(state, FileAttributes.Normal); }
        Assert.Equal([("SKY", 9_000_000_000L)], r.Queued);
        await r.Step();
        Assert.Single(r.Queued);
    }

    /// <summary>A game that can't be read is tried a few times and does not take the loop down. What it left counts at the table's next save, once.</summary>
    [Fact]
    public async Task A_game_that_can_not_be_read_ends_no_pass_and_its_score_is_found_at_the_next_save()
    {
        var r = new Rig();
        r.Compete();
        await r.Step();
        r.Open(1);
        await r.Step();
        r.Save("SKY", 9_000_000_000);
        using (new FileStream(Path.Combine(LocalState.Dir, "state.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await r.Watcher.PassAsync(default); // which competitions there are can't be read now
        Assert.Empty(r.Queued);
        r.Skew += TimeSpan.FromMinutes(5);
        r.Save();
        await r.Step();
        await r.Step();
        Assert.Equal([("SKY", 9_000_000_000L)], r.Queued);
    }

    // ---------------- however VPX is started ----------------

    [Fact]
    public async Task One_VPX_per_table_its_game_is_read_when_the_score_file_is_saved()
    {
        var r = new Rig();
        r.Compete();
        await r.Step();
        Assert.True(r.HoldsCompetitionFile);

        r.Open(1, r.Table);
        Assert.Equal(0, await r.Step());
        r.Skew += TimeSpan.FromMinutes(5);
        // VPX saves as it closes, and Windows says nothing of it: the folders are looked at when a VPX closes
        r.Save("SKY", 9_000_000_000, notice: false);
        r.Close(1);
        Assert.Equal(1, await r.Step());

        Assert.Equal([("SKY", 9_000_000_000L)], r.Queued);
        Assert.Equal("7", r.Outbox.Pending().Single().CompetitionId.ToString());
        // and the game showed which table uses this ROM, and where its score file is
        var seen = LocalState.Load().Observed[r.Table];
        Assert.Equal(("afm_113b", r.NvPath), (seen.Rom, seen.NvPath));
        // nothing happens twice
        Assert.Equal(0, await r.Step());
        Assert.Single(r.Queued);
    }

    [Fact]
    public async Task On_VPXs_own_wheel_each_save_is_one_game_while_the_same_VPX_stays_open()
    {
        var r = new Rig();
        r.Compete();
        await r.Step();
        r.Open(1);
        await r.Step();

        r.Skew += TimeSpan.FromMinutes(5);
        r.Save("SKY", 9_000_000_000);
        Assert.Equal(1, await r.Step());
        Assert.Equal([("SKY", 9_000_000_000L)], r.Queued);

        r.Skew += TimeSpan.FromMinutes(5);
        r.Save("AVK", 9_500_000_000);
        Assert.Equal(1, await r.Step());
        Assert.Equal([("SKY", 9_000_000_000L), ("AVK", 9_500_000_000L)], r.Queued); // only its own score, not SKY's again

        // a game without a new high score: PinMAME saves all the same, and nothing is reported
        r.Skew += TimeSpan.FromMinutes(5);
        r.Save();
        Assert.Equal(1, await r.Step());
        Assert.Equal(2, r.Queued.Count);
        Assert.True(r.HoldsCompetitionFile); // and the competition file stays where it is

        // the wheel names no table, and one table here uses this ROM: it is the one
        Assert.Equal("afm_113b", LocalState.Load().Observed[r.Table].Rom);
    }

    [Fact]
    public async Task With_two_tables_for_one_ROM_a_game_on_the_wheel_teaches_nothing_about_either()
    {
        var r = new Rig(tables: 2);
        r.Open(1);
        await r.Step();
        r.Save("SKY", 9_000_000_000);
        Assert.Equal(1, await r.Step());
        Assert.Empty(LocalState.Load().Observed);

        // started with one of them named (a frontend, a double-click): that one
        r.Close(1);
        r.Skew += TimeSpan.FromSeconds(10);
        await r.Step();
        r.Open(2, r.Tables[1].TablePath);
        await r.Step();
        r.Save("AVK", 9_500_000_000);
        await r.Step();
        Assert.Equal([r.Tables[1].TablePath], LocalState.Load().Observed.Keys);
    }

    [Fact]
    public async Task A_VPX_that_closes_without_a_save_leaves_no_game_and_the_file_is_restored_once_it_is_closed()
    {
        var r = new Rig();
        r.Compete();
        await r.Step();
        r.Open(1, r.Table);
        await r.Step();
        r.Skew += TimeSpan.FromHours(2); // the competition ended while the table ran
        Assert.Equal(0, await r.Step());
        Assert.False(r.Live.SequenceEqual(r.Original)); // a game may be running on the file: not touched

        r.Close(1); // crashed, or closed from Windows: PinMAME saved nothing
        Assert.Equal(0, await r.Step());
        Assert.Empty(r.Queued);
        Assert.False(r.Live.SequenceEqual(r.Original)); // closed a moment ago: a frontend may be starting the next table

        r.Skew += SessionWatcher.QuietPeriod;
        await r.Step();
        Assert.Equal(r.Original, r.Live);
        Assert.Equal(CompState.Restored, r.Entry.State);
    }

    [Fact]
    public async Task A_table_s_first_game_creates_its_score_file_and_reports_nothing()
    {
        var r = new Rig(withScoreFile: false);
        r.Open(1, r.Table);
        await r.Step();
        r.Save(over: r.Original);
        Assert.Equal(1, await r.Step());
        Assert.Empty(r.Queued);
        // the next game starts from that file
        r.Skew += TimeSpan.FromMinutes(3);
        r.Save("SKY", 9_000_000_000);
        Assert.Equal(1, await r.Step());
    }

    [Fact]
    public async Task A_save_is_read_before_its_file_may_be_swapped()
    {
        var r = new Rig();
        r.Compete();
        await r.Step();
        r.Open(1);
        await r.Step();
        r.Save("SKY", 9_000_000_000, notice: false); // Windows has not said so yet
        Assert.False(r.Watcher.MayTouch(r.NvPath));
        Assert.Equal(1, await r.Step());             // asking was enough to have it read
        Assert.Equal([("SKY", 9_000_000_000L)], r.Queued);
        Assert.True(r.Watcher.MayTouch(r.NvPath));   // read, and saved a moment ago by the only VPX
        r.Skew += SessionWatcher.AfterSave + TimeSpan.FromSeconds(1);
        Assert.False(r.Watcher.MayTouch(r.NvPath));  // its next game may have loaded the file by now
    }

    // ---------------- a competition ends while VPX is open ----------------

    [Fact]
    public async Task A_competition_that_ends_while_VPX_stays_open_is_restored_right_after_the_tables_next_save()
    {
        var r = new Rig();
        r.Compete(hours: 1);
        await r.Step();
        r.Open(1);
        await r.Step();
        r.Save("SKY", 9_000_000_000);
        await r.Step();
        var competitionFile = r.Live;

        r.Skew += TimeSpan.FromHours(2);
        await r.Step();
        Assert.Equal(competitionFile, r.Live); // untouched: with the wheel open, until the table is played or VPX closes
        Assert.Equal(CompState.PendingRestore, r.Entry.State);

        // the accepted cost: a game played on it now runs on the competition file. It does not count, and its entry
        // goes when the player's own file is put back right after it
        r.Skew += TimeSpan.FromMinutes(10);
        r.Save("LAT", 9_900_000_000);
        Assert.Equal(1, await r.Step());
        Assert.Equal([("SKY", 9_000_000_000L)], r.Queued);
        Assert.Equal(r.Original, r.Live); // byte for byte
        Assert.Equal(CompState.Restored, r.Entry.State);

        // the next game runs on the player's own scores, and is nobody's competition result
        r.Skew += TimeSpan.FromMinutes(10);
        r.Save("OWN", 9_800_000_000);
        Assert.Equal(1, await r.Step());
        Assert.Single(r.Queued);
        Assert.Equal(CompState.Restored, r.Entry.State);
    }

    [Fact]
    public async Task With_two_VPX_open_games_are_read_and_no_file_is_swapped_until_it_is_certain_who_saved()
    {
        var r = new Rig();
        r.Compete(hours: 1);
        await r.Step();
        r.Open(1);
        r.Open(2);
        await r.Step();
        r.Save("SKY", 9_000_000_000);
        Assert.Equal(1, await r.Step());
        Assert.Equal([("SKY", 9_000_000_000L)], r.Queued); // the competition file was in place: it counts

        r.Skew += TimeSpan.FromHours(2);
        r.Save("LAT", 9_900_000_000); // after the deadline
        await r.Step();
        Assert.Single(r.Queued);
        Assert.NotEqual(r.Original, r.Live); // two VPX: which of them saved is not known

        // one closes; a save a second later may be its own, on its way out
        r.Close(2);
        await r.Step();
        r.Skew += TimeSpan.FromSeconds(1);
        r.Save();
        await r.Step();
        Assert.NotEqual(r.Original, r.Live);

        // later, the only VPX open saves: now it is certain
        r.Skew += TimeSpan.FromSeconds(30);
        r.Save();
        await r.Step();
        Assert.Equal(r.Original, r.Live);
    }

    // ---------------- an update in the middle of a competition ----------------

    [Fact]
    public async Task A_PinBot_that_restarts_mid_competition_counts_the_next_game_and_restores_at_the_end()
    {
        var r = new Rig();
        r.Compete(hours: 1);
        await r.Step();
        Assert.True(r.HoldsCompetitionFile);

        r.Restart(); // the update: a new program over the same journal and files
        Assert.Equal(CompState.Ready, r.Entry.State);
        r.Open(1, r.Table);
        await r.Step();
        r.Save("SKY", 9_000_000_000, notice: false);
        r.Close(1);
        await r.Step();
        Assert.Equal([("SKY", 9_000_000_000L)], r.Queued);

        r.Skew += TimeSpan.FromHours(2);
        r.Restart(); // and once more, after the end
        await r.Step();
        Assert.Equal(r.Original, r.Live);
        Assert.Equal(CompState.Restored, r.Entry.State);
    }

    // ---------------- the two moments a VPX could slip in ----------------

    [Fact]
    public async Task A_VPX_that_started_while_the_competition_file_was_written_is_checked_at_its_next_save()
    {
        var r = new Rig();
        r.Compete();
        // no VPX when PinBot looked; one is there right after the write, and its game had loaded the player's own file
        var replaced = r.Nvram.Replaced!;
        bool once = false;
        r.Nvram.Replaced = path => { if (!once) { once = true; r.Open(1); } replaced(path); };
        await r.Step();
        Assert.True(r.HoldsCompetitionFile);
        await r.Step();

        // that game ends: PinMAME saves what it had in memory, the player's own scores, over the competition file
        r.Skew += TimeSpan.FromMinutes(5);
        r.Save("OWN", 9_800_000_000, over: r.Original);
        var own = r.Live;
        Assert.Equal(1, await r.Step());
        Assert.Empty(r.Queued); // played on the player's own scores: not a competition result

        // nothing was lost: the competition is prepared again from the file as the game left it, right after that save
        Assert.True(r.HoldsCompetitionFile);
        Assert.Equal(own, File.ReadAllBytes(r.Entry.BackupPath));

        // and the game after that counts
        r.Skew += TimeSpan.FromMinutes(5);
        r.Save("SKY", 9_900_000_000);
        await r.Step();
        Assert.Equal([("SKY", 9_900_000_000L)], r.Queued);
    }

    [Fact]
    public async Task Competition_scores_saved_over_a_restored_file_are_taken_away_again()
    {
        var r = new Rig();
        r.Compete(hours: 1);
        await r.Step();
        r.Open(1);
        await r.Step();
        r.Save("SKY", 9_000_000_000);
        await r.Step();
        var competitionFile = r.Live;
        r.Skew += TimeSpan.FromHours(2);
        r.Save();
        await r.Step();
        Assert.Equal(r.Original, r.Live); // restored right after the save, with the VPX still open

        // a game that had loaded the competition file all the same saves it back
        r.Skew += TimeSpan.FromMinutes(5);
        r.Save(over: competitionFile);
        Assert.Equal(1, await r.Step());
        Assert.Single(r.Queued);
        Assert.Equal(r.Original, r.Live);
        Assert.Equal(CompState.Restored, r.Entry.State);
    }

    // ---------------- the loop itself, with Windows reporting the save ----------------

    [Fact]
    public async Task The_running_loop_reads_a_game_when_Windows_reports_the_save()
    {
        var r = new Rig();
        r.Compete();
        await r.Step();
        r.Open(1);
        using var stop = new CancellationTokenSource();
        var loop = r.Watcher.RunAsync(stop.Token);
        try
        {
            await Task.Delay(500); // the folder is watched, the open VPX seen
            // as PinMAME writes: the file is emptied first, then written
            var nv = r.Live;
            TestData.SetEntry(nv, TestData.Map("afm_113b"), 0, "SKY", 9_000_000_000);
            using (var fs = new FileStream(r.NvPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await Task.Delay(100);
                fs.Write(nv);
            }
            for (int i = 0; i < 300 && r.Queued.Count == 0; i++) await Task.Delay(100);
            Assert.Equal([("SKY", 9_000_000_000L)], r.Queued);
        }
        finally
        {
            stop.Cancel();
            await loop;
        }
    }
}

/// <summary>What PinBot's former VPX plugin left on a VPin is taken away once, and nothing else is touched.</summary>
[Collection(PinBotHomeCollection.Name)]
public sealed class PluginLeftoverTests : IDisposable
{
    readonly string? _homeBefore = Environment.GetEnvironmentVariable("PINBOT_HOME");
    readonly string _home = TestData.TempDir();

    public PluginLeftoverTests() => Environment.SetEnvironmentVariable("PINBOT_HOME", _home);

    public void Dispose() => Environment.SetEnvironmentVariable("PINBOT_HOME", _homeBefore);

    const string Ini = "[Player]\r\nBGSet = 1\r\n\r\n[Plugin.PinBot]\r\nEnable = 0\r\n\r\n[Plugin.PinMAME]\r\nEnable = 1\r\n";

    static string Plugin(string vpxDir, string id = "PinBot")
    {
        var dir = Directory.CreateDirectory(Path.Combine(vpxDir, "plugins", "pinbot")).FullName;
        File.WriteAllText(Path.Combine(dir, "plugin.cfg"), $"[configuration]\nid = \"{id}\"\n");
        File.WriteAllBytes(Path.Combine(dir, "plugin-pinbot64.dll"), [1, 2, 3]);
        return dir;
    }

    [Fact]
    public void Everything_the_plugin_left_is_removed_once_and_nothing_else()
    {
        var root = TestData.TempDir();
        var appData = Path.Combine(root, "AppData");
        // a VPX PinBot knows, with its own settings folder
        var known = Directory.CreateDirectory(Path.Combine(root, "VPX")).FullName;
        var prefs = Directory.CreateDirectory(Path.Combine(root, "prefs")).FullName;
        File.WriteAllText(Path.Combine(prefs, "VPinballX.ini"), Ini);
        var setup = VpxSetups.Resolve(new VpxLaunch(Path.Combine(known, "VPinballX64.exe"), PrefPath: prefs), new Version(10, 9, 0), new PinMameRegistration(null), appData);
        // a VPX only its own log names, with the default settings file
        var other = Directory.CreateDirectory(Path.Combine(root, "VPX from the log")).FullName;
        var defaults = Directory.CreateDirectory(Path.Combine(appData, "VPinballX", "10.9")).FullName;
        File.WriteAllText(Path.Combine(defaults, "VPinballX.ini"), Ini, new System.Text.UTF8Encoding(true));
        var extra = Path.Combine(root, "extra.ini");
        File.WriteAllText(extra, Ini);
        File.WriteAllText(Path.Combine(defaults, "vpinball.log"),
            $"2026-12-20 10:00:00.000 INFO  [1] [VPApp::InitInstance@355] Settings file was loaded from {extra}\r\n" +
            $"2026-12-20 10:00:00.000 INFO  [1] [Settings::Load@1] Settings file was loaded from '{Path.Combine(root, "table.ini")}'\r\n" +
            $"2026-12-20 10:00:00.000 INFO  [1] [x] Application path: {other}\\\r\n");
        var mine = Plugin(known);
        var fromLog = Plugin(other);
        // somebody else's plugin of the same folder name, in a third VPX the log names too
        var third = Directory.CreateDirectory(Path.Combine(root, "third")).FullName;
        File.AppendAllText(Path.Combine(defaults, "vpinball.log"), $"x Application path: {third}\\\r\n");
        var theirs = Plugin(third, "SomethingElse");
        // PinBot's own folder
        var bridge = Directory.CreateDirectory(Path.Combine(_home, "bridge")).FullName;
        File.WriteAllText(Path.Combine(bridge, "vpx-1234.json"), "{}");
        File.WriteAllText(Path.Combine(_home, "sessions.jsonl"), "{}\n");
        Assert.True(PluginLeftovers.MayBeHere);

        // a VPX is open: nothing is touched
        Assert.False(PluginLeftovers.Remove([setup], () => false, appData));
        Assert.True(Directory.Exists(mine));
        Assert.Equal(Ini, File.ReadAllText(Path.Combine(prefs, "VPinballX.ini")));

        Assert.True(PluginLeftovers.Remove([setup], () => true, appData));
        Assert.False(Directory.Exists(mine));
        Assert.False(Directory.Exists(fromLog));
        Assert.True(Directory.Exists(theirs)); // not PinBot's: left as it is
        const string without = "[Player]\r\nBGSet = 1\r\n\r\n[Plugin.PinMAME]\r\nEnable = 1\r\n";
        // the section goes whole, also with the Enable the owner had set to 0; every other line stays as it was
        Assert.Equal(without, File.ReadAllText(Path.Combine(prefs, "VPinballX.ini")));
        Assert.Equal(without, File.ReadAllText(extra));
        var bytes = File.ReadAllBytes(Path.Combine(defaults, "VPinballX.ini"));
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]); // its byte order mark too
        Assert.Equal(without, new System.Text.UTF8Encoding(false).GetString(bytes[3..]));
        Assert.False(Directory.Exists(bridge));
        Assert.False(File.Exists(Path.Combine(_home, "sessions.jsonl")));
        Assert.False(PluginLeftovers.MayBeHere); // so the running PinBot does not look again

        // again (as uninstall does, whatever ran before): nothing to do, nothing changed
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(prefs, "VPinballX.ini"));
        Assert.True(PluginLeftovers.Remove([setup], () => true, appData));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(prefs, "VPinballX.ini")));
    }

    /// <summary>One settings file that can't be read as text, and one that can't be written: the cleanup still finishes.</summary>
    [Fact]
    public void A_settings_file_that_cannot_be_changed_does_not_keep_the_cleanup_from_finishing()
    {
        var root = TestData.TempDir();
        var appData = Path.Combine(root, "AppData");
        var known = Directory.CreateDirectory(Path.Combine(root, "VPX")).FullName;
        var prefs = Directory.CreateDirectory(Path.Combine(root, "prefs")).FullName;
        // read-only, with the section
        var locked = Path.Combine(prefs, "VPinballX.ini");
        File.WriteAllText(locked, Ini);
        File.SetAttributes(locked, FileAttributes.ReadOnly);
        var setup = VpxSetups.Resolve(new VpxLaunch(Path.Combine(known, "VPinballX64.exe"), PrefPath: prefs), new Version(10, 9, 0), new PinMameRegistration(null), appData);
        // not UTF-8 (a name in Windows-1252), without the section
        var defaults = Directory.CreateDirectory(Path.Combine(appData, "VPinballX", "10.9")).FullName;
        byte[] latin = [.. "[Player]\r\nName = Ren"u8, 0xE9, .. "\r\n"u8];
        File.WriteAllBytes(Path.Combine(defaults, "VPinballX.ini"), latin);
        // not UTF-8, with the section: left as it is too
        var both = Directory.CreateDirectory(Path.Combine(appData, "VPinballX", "10.8")).FullName;
        byte[] latinWith = [.. latin, .. "[plugin.pinbot]\r\nEnable = 1\r\n"u8];
        File.WriteAllBytes(Path.Combine(both, "VPinballX.ini"), latinWith);
        var mine = Plugin(known);
        var bridge = Directory.CreateDirectory(Path.Combine(_home, "bridge")).FullName;
        try
        {
            Assert.True(PluginLeftovers.Remove([setup], () => true, appData));
            Assert.False(Directory.Exists(mine));
            Assert.False(Directory.Exists(bridge));
            Assert.False(PluginLeftovers.MayBeHere); // done: the running PinBot does not look again
            Assert.Equal(Ini, File.ReadAllText(locked));
            Assert.Equal(latin, File.ReadAllBytes(Path.Combine(defaults, "VPinballX.ini")));
            Assert.Equal(latinWith, File.ReadAllBytes(Path.Combine(both, "VPinballX.ini")));
            Assert.Empty(Directory.GetFiles(prefs, "*.pinbot-new"));
        }
        finally { File.SetAttributes(locked, FileAttributes.Normal); }
    }

    [Theory]
    [InlineData("[A]\nx = 1\n[Plugin.PinBot]\nEnable = 1\n", "[A]\nx = 1\n")]
    [InlineData("[ plugin.pinbot ]\r\nEnable = 1\r\n[B]\r\ny = 2\r\n", "[B]\r\ny = 2\r\n")]
    [InlineData("[Plugin.PinBot]\nEnable = 1", "")]
    [InlineData("[A]\nx = 1\n", null)]
    [InlineData("[Plugin.PinBotter]\nEnable = 1\n", null)]
    public void Only_the_section_itself_is_taken_out(string text, string? expected) => Assert.Equal(expected, PluginLeftovers.WithoutSection(text));
}
