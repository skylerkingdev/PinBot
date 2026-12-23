using System.Diagnostics;
using PinBot.Agent.Discovery;
using PinBot.Agent.Nvram;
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
        Assert.Equal("no score file yet, and PinBot could not start its ROM: start the table once", t.Problem);
        Assert.False(File.Exists(r.NvPath));

        void Again() { r.Tables = [Inventory.Describe(r.Table, r.Inst, TestData.Maps, LocalState.Load())]; r.Restart(); }
        Again(); // PinBot starts again: remembered
        await Steps();
        Assert.Equal(4, starts);

        File.WriteAllText(Path.Combine(Path.GetDirectoryName(r.RomZip)!, "afm_11.zip"), "the parent it lacked");
        r.StartRom = (folder, _) => { Leave(folder, r.Original); return Task.FromResult(true); };
        Again();
        Assert.True(r.Watcher.Tables[0].Eligible);
        await Steps();
        Assert.Equal(r.Original, r.Live);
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
        Assert.False(await RomStart.RunAsync(hangs, TimeSpan.FromMilliseconds(300), default));
        using var vpx = new CancellationTokenSource(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RomStart.RunAsync(hangs, limit, vpx.Token));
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
