using PinBot.Agent.Discovery;
using PinBot.Agent.Nvram;
using PinBot.Agent.Sessions;

namespace PinBot.Agent.Tests;

public class FootprintTests
{
    /// <summary>
    /// The one rule for swapping a score file (docs/NVRAM-SAFETY.md, rule 4): while no VPX is open, or right after the
    /// file's own save when the VPX that saved it is certainly the only one. Never otherwise.
    /// </summary>
    [Fact]
    public void A_score_file_is_swapped_only_with_no_VPX_open_or_right_after_its_own_save()
    {
        var t = new DateTime(2026, 12, 21, 20, 0, 0, DateTimeKind.Utc);
        DateTime S(double seconds) => t.AddSeconds(seconds);
        var never = DateTime.MinValue;
        var ms = TimeSpan.FromMilliseconds(1);

        // no VPX open: yes, once the last one has been closed for the quiet period (a frontend starting the next table)
        Assert.True(SessionWatcher.SwapAllowed(t, 0, null, never, null));
        Assert.False(SessionWatcher.SwapAllowed(t, 0, null, S(-1), null));
        Assert.True(SessionWatcher.SwapAllowed(t, 0, null, t - SessionWatcher.QuietPeriod, null));

        // one VPX open (its own wheel): only a file it saved a moment ago
        Assert.False(SessionWatcher.SwapAllowed(t, 1, S(-600), never, null));        // not saved: a game may be running on it
        Assert.True(SessionWatcher.SwapAllowed(t, 1, S(-600), never, S(-1)));         // saved a second ago
        Assert.True(SessionWatcher.SwapAllowed(t, 1, S(-600), never, t - SessionWatcher.AfterSave));
        Assert.False(SessionWatcher.SwapAllowed(t, 1, S(-600), never, t - SessionWatcher.AfterSave - ms)); // the next game may have loaded it
        Assert.False(SessionWatcher.SwapAllowed(t, 1, null, never, S(-1)));           // when this VPX started is not known
        Assert.False(SessionWatcher.SwapAllowed(t, 1, S(-0.5), never, S(-1)));        // it opened after the save: another VPX saved

        // another VPX closed around the save: the one still open is not certainly the one that saved
        Assert.False(SessionWatcher.SwapAllowed(t, 1, S(-600), S(-1.5), S(-1)));     // closed half a second before the save
        Assert.False(SessionWatcher.SwapAllowed(t, 1, S(-600), S(-0.5), S(-1)));     // closed after the save
        Assert.False(SessionWatcher.SwapAllowed(t, 1, S(-600), S(-1) - SessionWatcher.ExitMargin, S(-1)));
        Assert.True(SessionWatcher.SwapAllowed(t, 1, S(-600), S(-1) - SessionWatcher.ExitMargin - ms, S(-1)));

        // two VPX open: never
        Assert.False(SessionWatcher.SwapAllowed(t, 2, S(-600), never, S(-1)));
        Assert.False(SessionWatcher.SwapAllowed(t, 2, null, never, null));
    }

    [Theory]
    [InlineData("afm_113b", "afm_113b", true)]
    [InlineData("afm_113b", "AFM_113B v2", true)]   // NVRAM offset variant
    [InlineData("afm_113b", "afm_113", false)]
    [InlineData("afm_113", "afm_113b", false)]
    public void A_ROM_saves_under_its_own_name(string rom, string file, bool uses) => Assert.Equal(uses, SessionWatcher.UsesFile(rom, file));

    [Fact]
    public void Competition_files_need_attention_only_at_a_start_an_end_or_a_retry()
    {
        var now = new DateTime(2026, 10, 14, 1, 0, 0, DateTimeKind.Utc);
        var comp = new LocalCompetition("24", "swrds_l2", @"C:\nv\swrds_l2.nv", "Swords of Fury", now.AddMinutes(-5), now.AddHours(1));
        Assert.Equal(now.AddHours(1), SessionWatcher.NextTick([comp], [], now));                       // its end
        Assert.Equal(DateTime.MaxValue, SessionWatcher.NextTick([], [], now));                          // nothing to do
        var stuck = new JournalEntry { State = CompState.PendingRestore };
        Assert.Equal(now.AddMinutes(1), SessionWatcher.NextTick([comp], [stuck], now));                 // retry soon
        Assert.Equal(now.AddMinutes(1), SessionWatcher.NextTick([], [new JournalEntry { State = CompState.BackedUp }], now));
        Assert.Equal(DateTime.MaxValue, SessionWatcher.NextTick([], [new JournalEntry { State = CompState.Ready }], now));
    }

    /// <summary>The coordinator prepares a competition whose file is free while another file is in use.</summary>
    [Fact]
    public void A_competition_is_prepared_while_another_table_is_played()
    {
        var nvDir = TestData.TempDir();
        var now = new DateTime(2026, 10, 14, 1, 37, 0, DateTimeKind.Utc);
        var afm = Path.Combine(nvDir, "afm_113b.nv");
        File.WriteAllBytes(afm, TestData.Nv("afm_113b"));
        var playing = Path.Combine(nvDir, "tz_94h.nv"); // Twilight Zone is being played
        var comp = new LocalCompetition("c1", "afm_113b", afm, "AFM", now, now.AddHours(1));

        var whilePlaying = new NvramCoordinator(TestData.TempDir(), TestData.Maps, nv => !nv.Equals(playing, StringComparison.OrdinalIgnoreCase), () => now);
        whilePlaying.Tick([comp]);
        Assert.Equal(CompState.Ready, whilePlaying.Owner(afm)!.State);

        var ownTable = new NvramCoordinator(TestData.TempDir(), TestData.Maps, nv => !nv.Equals(afm, StringComparison.OrdinalIgnoreCase), () => now);
        File.WriteAllBytes(afm, TestData.Nv("afm_113b"));
        ownTable.Tick([comp]); // Attack from Mars itself is being played: its file waits
        Assert.Null(ownTable.Owner(afm));
        Assert.Equal(TestData.Nv("afm_113b"), File.ReadAllBytes(afm));
    }

    [Fact]
    public void Table_scripts_are_read_once_and_again_only_when_the_file_changes()
    {
        var dir = Directory.CreateTempSubdirectory("pinbot-cache-").FullName;
        try
        {
            var vpx = Path.Combine(dir, "t.vpx");
            File.WriteAllText(vpx, "x");
            var cachePath = Path.Combine(dir, "cache.json");
            int reads = 0;
            ScriptFacts Read() { reads++; return new(["afm_113b"], 0, "test"); }

            var cache = new TableScriptCache(cachePath);
            Assert.Equal(["afm_113b"], cache.Get(vpx, Read).Roms);
            cache.Get(vpx, Read);
            Assert.Equal(1, reads);
            cache.Save();

            var reloaded = new TableScriptCache(cachePath); // the next PinBot start reads no table
            Assert.Equal("test", reloaded.Get(vpx, Read).Source);
            Assert.Equal(1, reads);

            File.WriteAllText(vpx, "changed");
            File.SetLastWriteTimeUtc(vpx, DateTime.UtcNow.AddMinutes(1));
            reloaded.Get(vpx, Read);
            Assert.Equal(2, reads);

            File.WriteAllText(Path.ChangeExtension(vpx, ".vbs"), "sidecar"); // a sidecar script counts too
            reloaded.Get(vpx, Read);
            Assert.Equal(3, reads);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Looking_for_VPX_finds_none_on_a_build_machine()
    {
        Assert.Empty(Native.VpxProcessIds());
        Assert.False(SessionWatcher.VpxRunning());
    }
}

public class RestartTests
{
    /// <summary>A watcher restarted after a crash waits for the old one, and takes over even if it died holding the slot.</summary>
    [Fact]
    public void A_restarted_watcher_takes_over_from_one_that_died()
    {
        var holder = new Thread(() => Setup.ClaimWatcher()); // claims and "dies" (the thread ends) without releasing
        holder.Start();
        holder.Join();
        using var next = Setup.ClaimWatcher(TimeSpan.FromSeconds(5));
        Assert.NotNull(next);

        IDisposable? second = null;
        var other = new Thread(() => second = Setup.ClaimWatcher()); // a second PinBot while one runs: refused at once
        other.Start();
        other.Join();
        Assert.Null(second);
    }
}
