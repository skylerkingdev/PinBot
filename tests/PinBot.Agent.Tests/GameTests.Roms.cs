using System.Diagnostics;
using PinBot.Agent.Discovery;
using PinBot.Agent.Nvram;
using PinBot.Agent.Scoring;
using PinBot.Agent.Sessions;

namespace PinBot.Agent.Tests;

/// <summary>A table without a score file: PinBot has its ROM make one while no VPX is open.</summary>
public sealed partial class GameTests
{
    static string RomStartFolder => Path.Combine(LocalState.Dir, "rom-start");

    static void Leave(string folder, byte[] file) => File.WriteAllBytes(Path.Combine(folder, "nvram", "afm_113b.nv"), file);

    [Fact]
    public async Task A_table_without_a_score_file_gets_one_and_then_competes_like_any_other()
    {
        var r = new Rig(withScoreFile: false, rom: true);
        int starts = 0;
        r.StartRom = (folder, _) =>
        {
            Leave(folder, ++starts == 1 ? new byte[8238] : r.Original); // factory settings first, a running game after
            return Task.FromResult(true);
        };
        r.Compete();
        Assert.True(r.Tables[0].Eligible, r.Tables[0].Problem);
        Assert.Equal(0, await r.Step());
        await r.Watcher.RomsStarting;
        Assert.False(File.Exists(r.NvPath)); // only the watch loop puts it in place
        Assert.Equal(0, await r.Step());
        Assert.Equal(2, starts);
        Assert.Equal(r.Original, r.Live);
        Assert.Null(r.Watcher.Tables[0].Start);
        Assert.False(Directory.Exists(RomStartFolder));

        r.Watcher.ScoreFileChanged(r.NvPath); // Windows says so: not a game, not a score
        Assert.Equal(0, await r.Step());
        Assert.Empty(r.Queued);
        Assert.Empty(LocalState.Load().RejectedRoms);
        Assert.True(r.HoldsCompetitionFile); // prepared for the competition that was waiting for it

        // its very first game counts, and only that game's score
        r.Open(1, r.Table);
        await r.Step();
        r.Skew += TimeSpan.FromMinutes(5);
        r.Save("SKY", 9_000_000_000);
        Assert.Equal(1, await r.Step());
        Assert.Equal([("SKY", 9_000_000_000L)], r.Queued);

        r.Close(1);
        await r.Step();
        r.Skew += TimeSpan.FromHours(2);
        await r.Step();
        Assert.Equal(r.Original, r.Live); // and the prepared file comes back at the end
        Assert.Equal(2, starts);
    }

    [Theory]
    [InlineData(2, true)]  // a slow PC: two starts ran, and neither came further than the factory settings
    [InlineData(4, false)] // it never gets further
    public async Task A_file_the_ROM_has_not_finished_is_never_put_in_place(int blank, bool made)
    {
        var r = new Rig(withScoreFile: false, rom: true);
        int starts = 0;
        r.StartRom = (folder, _) => { Leave(folder, ++starts <= blank ? new byte[8238] : r.Original); return Task.FromResult(true); };
        await r.Step();
        await r.Watcher.RomsStarting;
        await r.Step();
        Assert.Equal(made ? 3 : 4, starts);
        Assert.Equal(made, File.Exists(r.NvPath));
        if (made) Assert.Equal(r.Original, r.Live);
        Assert.Equal(made, r.Watcher.Tables[0].Eligible);
    }

    [Fact]
    public void A_file_is_finished_when_its_factory_scores_are_there()
    {
        var file = TestData.Nv("afm_113b");
        Assert.True(HighScoreReader.Finished(TestData.Maps, "afm_113b", file));
        Assert.False(HighScoreReader.Finished(TestData.Maps, "afm_113b", new byte[file.Length]));
        Assert.True(HighScoreReader.Finished(TestData.Maps, "a_rom_without_a_map", new byte[100]));
        Assert.True(HighScoreReader.Finished(TestData.Maps, "centaur", new byte[file.Length])); // no initials: its factory table is empty
        // System 3, blank: it decodes, and only the missing backup copies tell
        Assert.False(HighScoreReader.Finished(TestData.Maps, "clas1812", new byte[8192]));
    }

    [Fact]
    public async Task What_could_not_be_put_in_place_says_so_and_is_tried_again_after_a_while()
    {
        var r = new Rig(withScoreFile: false, rom: true);
        var server = new StatesServer();
        r.Sync = new Sync.AgentSync(new HttpClient(server) { BaseAddress = new Uri("http://pinbot.test/") }, r.Outbox);
        r.Restart();
        r.Compete();
        int starts = 0;
        r.StartRom = (folder, _) => { starts++; Leave(folder, r.Original); return Task.FromResult(true); };
        // a folder with the name of the file PinBot writes first
        var blocked = Directory.CreateDirectory(r.NvPath + ".pinbot-tmp").FullName;
        async Task Steps() { for (int i = 0; i < 4; i++) { await r.Step(); await r.Watcher.RomsStarting; } }
        await Steps();
        Assert.Equal(2, starts);
        Assert.False(File.Exists(r.NvPath));
        Assert.Contains("preparing", server.States[0]);
        Assert.Contains("start the table once", server.States[^1]);
        Directory.Delete(blocked);
        await Steps();
        Assert.Equal(2, starts);
        r.Skew += TimeSpan.FromMinutes(61);
        await Steps();
        Assert.Equal(4, starts);
        Assert.True(r.HoldsCompetitionFile || File.Exists(r.NvPath));
    }

    /// <summary>Remembers what was said about competitions; nothing else is asked of it.</summary>
    sealed class StatesServer : HttpMessageHandler
    {
        public readonly List<string> States = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null && await request.Content.ReadAsStringAsync(ct) is var sent && sent.Contains("\"detail\"")) States.Add(sent);
            // the competitions stay as the test made them
            return new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
        }
    }

    [Fact]
    public async Task The_file_PinBot_put_there_is_not_a_game_also_when_it_is_reported_after_a_VPX_opened()
    {
        var r = new Rig(withScoreFile: false, rom: true);
        r.StartRom = (folder, _) => { Leave(folder, r.Original); return Task.FromResult(true); };
        await r.Step();
        await r.Watcher.RomsStarting;
        await r.Step();
        r.Watcher.ScoreFileChanged(r.NvPath);
        r.Open(1, r.Table);
        Assert.Equal(0, await r.Step());
        r.Save("SKY", 9_000_000_000);
        Assert.Equal(1, await r.Step());
        Assert.Empty(LocalState.Load().RejectedRoms);
    }

    [Fact]
    public async Task A_score_file_that_appears_while_its_ROM_is_started_is_never_replaced()
    {
        var r = new Rig(withScoreFile: false, rom: true);
        byte[] theirs = [1, 2, 3];
        r.StartRom = (folder, _) => { Leave(folder, r.Original); File.WriteAllBytes(r.NvPath, theirs); return Task.FromResult(true); };
        await r.Step();
        await r.Watcher.RomsStarting;
        await r.Step();
        Assert.Equal(theirs, r.Live);

        // also when it appears in the instant before the move
        File.Delete(r.NvPath);
        NvramCoordinator Coordinator(Func<bool> mayTouch, Action between) =>
            new(Path.Combine(r.Root, "journal"), TestData.Maps, _ => mayTouch(), () => r.Now) { FaultInjection = _ => between() };
        Assert.False(Coordinator(() => true, () => File.WriteAllBytes(r.NvPath, theirs)).Create("afm_113b", r.NvPath, r.Original));
        Assert.Equal([r.NvPath], Directory.GetFiles(r.NvDir)); // nothing of PinBot's left beside it
        Assert.Equal(theirs, r.Live);

        // or when a VPX starts in that instant
        File.Delete(r.NvPath);
        bool open = false;
        Assert.False(Coordinator(() => !open, () => open = true).Create("afm_113b", r.NvPath, r.Original));
        Assert.Empty(Directory.GetFiles(r.NvDir));
    }

    [Fact]
    public async Task A_VPX_that_opens_ends_the_starting_and_it_goes_on_once_VPX_is_closed()
    {
        var r = new Rig(withScoreFile: false, rom: true);
        bool ended = false;
        r.StartRom = async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { ended = true; }
            return true;
        };
        await r.Step();
        Assert.False(r.Watcher.RomsStarting.IsCompleted);
        r.Open(1);
        await r.Watcher.RomsStarting.WaitAsync(TimeSpan.FromSeconds(20)); // without a step: the loop may be busy
        Assert.True(ended);
        Assert.False(Directory.Exists(RomStartFolder));

        r.StartRom = (folder, _) => { Leave(folder, r.Original); return Task.FromResult(true); };
        await r.Step();
        Assert.True(r.Watcher.RomsStarting.IsCompleted);
        Assert.False(File.Exists(r.NvPath));
        Assert.Empty(LocalState.Load().RomsNotStarted); // cut short is not failed

        r.Close(1);
        await r.Step();
        r.Skew += SessionWatcher.QuietPeriod;
        await r.Step();
        await r.Watcher.RomsStarting;
        await r.Step();
        Assert.Equal(r.Original, r.Live);
    }

    [Fact]
    public async Task A_ROM_that_does_not_start_is_left_until_its_files_change()
    {
        var r = new Rig(withScoreFile: false, rom: true);
        int starts = 0;
        r.StartRom = (_, _) => { starts++; return Task.FromResult(false); };
        async Task Steps() { for (int i = 0; i < 3; i++) { await r.Step(); await r.Watcher.RomsStarting; } }
        await Steps();
        Assert.Equal(4, starts);
        var t = r.Watcher.Tables[0];
        Assert.False(t.Eligible);
        Assert.Equal("no score file yet, and PinBot could not make it: start the table once", t.Problem);
        Assert.False(File.Exists(r.NvPath));

        void Again() { r.Tables = [Inventory.Describe(r.Table, r.Inst, TestData.Maps, LocalState.Load())]; r.Restart(); }
        Again(); // PinBot starts again: remembered
        await Steps();
        Assert.Equal(4, starts);

        File.WriteAllText(Path.Combine(Path.GetDirectoryName(r.RomZip)!, "afm_11.zip"), "the parent it lacked");
        r.StartRom = (folder, _) => { Leave(folder, r.Original); return Task.FromResult(true); };
        await Steps();
        Assert.False(File.Exists(r.NvPath));
        r.Skew += TimeSpan.FromMinutes(61); // nothing reports a repaired ROM: it is looked for now and then
        await Steps();
        Assert.Equal(r.Original, r.Live);
    }

    [Fact]
    public void A_failed_start_is_remembered_for_its_ROM_folder_PinMAME_and_release()
    {
        var r = new Rig(withScoreFile: false, rom: true);
        var job = r.Tables[0].Start!;
        var other = job with { PinMame = Path.Combine(r.Root, "other", "pinmame64.dll") };
        Assert.NotEqual(job.Key, other.Key);
        Assert.StartsWith($"{Sync.AutoUpdate.Version} ", job.Files());
        TableInfo Read(string key, string files)
        {
            var s = new LocalState();
            s.RomsNotStarted[key] = files;
            return Inventory.Describe(r.Table, r.Inst, TestData.Maps, s);
        }
        Assert.Null(Read(job.Key, job.Files()).Start);
        Assert.NotNull(Read(other.Key, job.Files()).Start);
        Assert.NotNull(Read(job.Key, "1" + job.Files()).Start); // another release

        // without VPX's PinMAME nothing was tried
        File.Delete(job.PinMame);
        Assert.Equal("no score file yet: start the table once", Read(job.Key, "").Problem);
        // a folder with the ROM's own zip comes before one with only its family's
        File.Move(r.RomZip, Path.Combine(Path.GetDirectoryName(r.RomZip)!, "afm.zip"));
        File.WriteAllText(job.PinMame, "");
        var own = Directory.CreateDirectory(Path.Combine(r.Root, "registered", "roms")).FullName;
        File.WriteAllText(Path.Combine(own, "afm_113b.zip"), "its own");
        var inst = r.Inst with { SetupList = [.. r.Inst.Setups, r.Inst.Setups[0] with { RomsDir = own }] };
        Assert.Equal(own, Inventory.Describe(r.Table, inst, TestData.Maps, new()).Start!.RomDir);
    }

    [Fact]
    public async Task A_table_stays_in_its_competition_when_its_score_file_and_its_ROM_are_gone()
    {
        var r = new Rig(rom: true);
        r.Compete();
        await r.Step();
        Assert.True(r.HoldsCompetitionFile);
        File.Delete(r.RomZip);
        File.Delete(r.NvPath);
        r.Watcher.TableFileChanged(r.Table);
        await r.Step();
        var t = r.Watcher.Tables[0];
        Assert.Null(t.Start);
        Assert.True(t.Eligible);
        var now = DateTime.UtcNow;
        Assert.Single(Sync.AgentSync.Map([new(7, "afm_113b", "Attack from Mars", ["afm_113b"], now, now.AddHours(1), "active")], r.Watcher.Tables));

        LocalState.Update(s => { s.Competitions = []; });
        r.Watcher.TableFileChanged(r.Table);
        await r.Step();
        Assert.False(r.Watcher.Tables[0].Eligible);
    }

    [Fact]
    public async Task A_table_is_read_again_when_its_score_file_appears_without_a_VPX()
    {
        var r = new Rig(withScoreFile: false);
        Assert.False(r.Tables[0].Eligible);
        await r.Step();
        File.WriteAllBytes(r.NvPath, r.Original);
        r.Watcher.ScoreFileChanged(r.NvPath);
        await r.Step();
        Assert.True(r.Watcher.Tables[0].Eligible, r.Watcher.Tables[0].Problem);
    }

    [Fact]
    public async Task A_start_that_ran_out_of_time_is_not_held_against_its_ROM()
    {
        var r = new Rig(withScoreFile: false, rom: true);
        var c = r.Compete();
        Assert.Contains("start the table once", Commands.NotPrepared(c));
        int starts = 0;
        r.StartRom = (_, _) => { starts++; throw new TimeoutException(); };
        async Task Steps() { for (int i = 0; i < 3; i++) { await r.Step(); await r.Watcher.RomsStarting; } }
        await Steps();
        Assert.Equal(1, starts); // one try, then the others' turn
        Assert.Empty(LocalState.Load().RomsNotStarted);
        Assert.True(r.Watcher.Tables[0].Eligible);
        r.StartRom = (folder, _) => { Leave(folder, r.Original); return Task.FromResult(true); };
        r.Skew += TimeSpan.FromMinutes(59);
        await Steps();
        Assert.False(File.Exists(r.NvPath));
        r.Skew = TimeSpan.FromMinutes(61);
        c = r.Compete(3);
        await Steps();
        Assert.True(File.Exists(r.NvPath));
        Assert.Equal("waiting for an idle moment", Commands.NotPrepared(c));
    }

    /// <summary>Real processes that end badly, never end, or are cut short: each is gone when the call returns.</summary>
    [Fact]
    public async Task A_start_that_crashes_hangs_or_is_cut_short_ends_with_its_process()
    {
        static ProcessStartInfo Cmd(string line) => new("cmd.exe", "/c " + line);
        var limit = TimeSpan.FromSeconds(30);
        Assert.True(await RomStart.RunAsync(Cmd("exit 0"), limit, default));
        Assert.False(await RomStart.RunAsync(Cmd("exit -1073741819"), limit, default)); // 0xC0000005
        var hangs = new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1");
        var clock = Stopwatch.StartNew();
        var before = Pings();
        static HashSet<int> Pings() => [.. Process.GetProcessesByName("ping").Select(p => p.Id)];
        await Assert.ThrowsAsync<TimeoutException>(() => RomStart.RunAsync(hangs, TimeSpan.FromMilliseconds(300), default));
        await Assert.ThrowsAsync<TimeoutException>(() => RomStart.RunAsync(Cmd("exit 3"), limit, default)); // PinMAME stood still
        Assert.Empty(Pings().Except(before));
        using var vpx = new CancellationTokenSource(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RomStart.RunAsync(hangs, limit, vpx.Token));
        Assert.Empty(Pings().Except(before));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_score_file_deleted_during_its_competition_is_not_made_again_before_the_players_own_is_back()
    {
        var r = new Rig(rom: true); // starting its ROM would throw
        r.Compete();
        await r.Step();
        Assert.True(r.HoldsCompetitionFile);
        File.Delete(r.NvPath);
        r.Watcher.TableFileChanged(r.Table);
        await r.Step();
        Assert.NotNull(r.Watcher.Tables[0].Start);
        await r.Step();
        Assert.True(r.Watcher.RomsStarting.IsCompleted);
        Assert.False(File.Exists(r.NvPath));
        r.Skew += TimeSpan.FromHours(2);
        await r.Step();
        Assert.Equal(r.Original, r.Live);
    }
}
