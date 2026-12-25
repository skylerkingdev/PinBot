using PinBot.Agent.Nvram;
using PinBot.Agent.Scoring;

namespace PinBot.Agent.Tests;

/// <summary>
/// NVRAM safety: competition NVRAM is prepared, kept and restored byte-for-byte, and every interruption either
/// recovers to the original or stops with both copies kept. Uses real afm_113b NVRAM in temp folders.
/// </summary>
public class CoordinatorTests
{
    sealed class Rig
    {
        public string NvDir = TestData.TempDir();
        public string Root = TestData.TempDir();
        public DateTime Now = new(2026, 10, 12, 12, 0, 0, DateTimeKind.Utc);
        public bool Idle = true;
        public byte[] Original;
        public string NvPath;
        public List<LocalCompetition> Comps = [];

        public Rig(string rom = "afm_113b", string fixture = "afm_113b")
        {
            NvPath = Path.Combine(NvDir, rom + ".nv");
            Original = TestData.Nv(fixture);
            File.WriteAllBytes(NvPath, Original);
        }

        public NvramCoordinator Coordinator(Action<string>? fault = null, Func<bool>? idle = null) =>
            new(Root, TestData.Maps, _ => (idle ?? (() => Idle))(), () => Now) { FaultInjection = fault };

        public LocalCompetition Start(string id = "c1", double hours = 24, string? rom = null, string? nvPath = null)
        {
            var c = new LocalCompetition(id, rom ?? "afm_113b", nvPath ?? NvPath, "AFM", Now, Now.AddHours(hours));
            Comps.Add(c);
            return c;
        }

        public void Tick(NvramCoordinator? c = null) => (c ?? Coordinator()).Tick(Comps);
        public byte[] Live => File.ReadAllBytes(NvPath);
        public string LiveSha => HighScoreReader.Sha256(Live);
        public JournalEntry Entry(string id = "c1") => Coordinator().LoadEntries().Last(e => e.CompetitionId == id);
        public string? CompetitionSha => TestData.Map("afm_113b").BuildCompetitionImage(Original).Bytes is { } b ? HighScoreReader.Sha256(b) : null;

        /// <summary>What PinMAME does when a player sets a new Grand Champion during the competition.</summary>
        public void PlayGame(string initials, long score)
        {
            var nv = Live;
            TestData.SetEntry(nv, TestData.Map("afm_113b"), 0, initials, score);
            File.WriteAllBytes(NvPath, nv);
        }
    }

    [Fact]
    public void Full_lifecycle_prepares_keeps_and_restores_byte_for_byte()
    {
        var r = new Rig();
        r.Start(hours: 24);
        r.Tick();

        var e = r.Entry();
        Assert.Equal(CompState.Ready, e.State);
        Assert.Equal(r.CompetitionSha, r.LiveSha);
        Assert.Equal(r.Original, File.ReadAllBytes(e.BackupPath));
        Assert.True(File.GetAttributes(e.BackupPath).HasFlag(FileAttributes.ReadOnly));
        var main = HighScoreReader.Extract(TestData.Maps, "afm_113b", r.Live).Entries.Where(x => x.IsHighScore).Select(x => x.Score);
        Assert.Equal([50_000L, 40_000, 30_000, 20_000, 10_000], main);

        // the competition file is kept across sessions: no reset between games
        r.PlayGame("SKY", 900_000_000);
        r.Now = r.Now.AddHours(1);
        r.Tick();
        var played = r.Live;
        Assert.Equal(CompState.Ready, r.Entry().State);

        r.Now = r.Now.AddHours(24);
        r.Tick();
        Assert.Equal(CompState.Restored, r.Entry().State);
        Assert.Equal(r.Original, r.Live);
        Assert.Equal(played, File.ReadAllBytes(Path.Combine(r.Entry().Dir, "competition-final.nv")));
    }

    [Fact]
    public void Every_replacement_of_the_live_file_is_reported()
    {
        // the session watcher uses this to tell a game's own NVRAM writes from PinBot's swaps while another table runs
        var r = new Rig();
        var replaced = new List<string>();
        var coordinator = new NvramCoordinator(r.Root, TestData.Maps, _ => true, () => r.Now) { Replaced = replaced.Add };
        r.Start(hours: 1);
        coordinator.Tick(r.Comps);
        Assert.Equal([r.NvPath], replaced); // swapped in

        r.Now = r.Now.AddHours(2);
        coordinator.Tick(r.Comps);
        Assert.Equal([r.NvPath, r.NvPath], replaced); // restored
        Assert.Equal(r.Original, r.Live);
    }

    [Fact]
    public void Nothing_is_touched_while_a_game_is_running()
    {
        var r = new Rig { Idle = false };
        r.Start();
        r.Tick();
        Assert.Empty(r.Coordinator().LoadEntries());
        Assert.Equal(r.Original, r.Live);

        r.Idle = true;
        r.Tick();
        Assert.Equal(CompState.Ready, r.Entry().State);

        // deadline passes while someone is still playing: restoration waits, never interrupts
        r.Idle = false;
        r.Now = r.Now.AddDays(2);
        r.Tick();
        Assert.Equal(CompState.PendingRestore, r.Entry().State);
        Assert.Equal(r.CompetitionSha, r.LiveSha);

        r.Idle = true;
        r.Tick();
        Assert.Equal(r.Original, r.Live);
    }

    [Fact]
    public void Game_starting_between_idle_check_and_swap_defers_the_swap()
    {
        var r = new Rig();
        r.Start();
        int calls = 0;
        r.Tick(r.Coordinator(idle: () => ++calls < 2)); // idle for Tick's check, busy just before the rename
        Assert.Equal(CompState.BackedUp, r.Entry().State);
        Assert.Equal(r.Original, r.Live);
        Assert.False(File.Exists(r.NvPath + ".pinbot-tmp"));

        r.Tick();
        Assert.Equal(CompState.Ready, r.Entry().State);
    }

    public static IEnumerable<object[]> CrashPoints() =>
        new[] { "prepare.journaled", "prepare.backup-written", "prepare.backed-up", "swap.tmp-written", "swap.moved",
                "restore.journaled", "restore.tmp-written", "restore.moved" }.Select(p => new object[] { p });

    /// <summary>The process dies at each step; a restarted agent always ends with the original byte-for-byte.</summary>
    [Theory]
    [MemberData(nameof(CrashPoints))]
    public void Crash_at_any_step_recovers_to_the_original(string point)
    {
        var r = new Rig();
        r.Start(hours: 24);
        var crashing = r.Coordinator(fault: p => { if (p == point) throw new SimulatedCrash(p); });

        if (point.StartsWith("restore"))
        {
            r.Tick();
            Assert.Equal(CompState.Ready, r.Entry().State);
            r.PlayGame("SKY", 900_000_000);
            r.Now = r.Now.AddDays(2);
        }
        Assert.Throws<SimulatedCrash>(() => r.Tick(crashing));

        // at the moment of the crash the live file is always one whole file, never a mix
        var live = r.Live;
        Assert.True(live.SequenceEqual(r.Original) || HighScoreReader.Sha256(live) == r.CompetitionSha
                    || (point.StartsWith("restore") && HighScoreReader.Extract(TestData.Maps, "afm_113b", live).Ok));

        // restart: keep ticking until the competition is over and everything settles
        for (int i = 0; i < 3; i++) r.Tick();
        r.Now = r.Now.AddDays(3);
        for (int i = 0; i < 3; i++) r.Tick();

        Assert.Equal(r.Original, r.Live);
        Assert.DoesNotContain(r.Coordinator().LoadEntries(), e => e.State == CompState.NeedsRecovery);
        Assert.False(File.Exists(r.NvPath + ".pinbot-tmp"));
    }

    [Fact]
    public void Absent_original_is_never_prepared()
    {
        var r = new Rig();
        File.Delete(r.NvPath);
        r.Start();
        r.Tick();
        Assert.Empty(r.Coordinator().LoadEntries());
        Assert.False(File.Exists(r.NvPath));
    }

    [Fact]
    public void Rom_without_verified_competition_file_is_refused_without_touching_anything()
    {
        var r = new Rig("xenon", "xenon"); // stores no initials
        r.Start(rom: "xenon");
        r.Tick();
        var e = r.Entry();
        Assert.Equal(CompState.Refused, e.State);
        Assert.Contains("no initials", e.Problem);
        Assert.False(File.Exists(e.BackupPath));
        Assert.Equal(r.Original, r.Live);

        r.Tick(); // refused once, not retried every tick
        Assert.Single(r.Coordinator().LoadEntries());
    }

    [Fact]
    public void Second_competition_on_the_same_file_waits_for_the_first_to_restore()
    {
        var r = new Rig();
        r.Start("c1", hours: 2);
        r.Tick();
        r.PlayGame("SKY", 900_000_000);
        r.Start("c2", hours: 48);   // overlapping competition for the same NVRAM file (e.g. a second table using the ROM)
        r.Tick();
        Assert.DoesNotContain(r.Coordinator().LoadEntries(), e => e.CompetitionId == "c2");

        r.Now = r.Now.AddHours(3);  // c1 ends; c1 restores, then c2 prepares from the restored original
        r.Tick();
        r.Tick();
        Assert.Equal(CompState.Restored, r.Entry("c1").State);
        var c2 = r.Entry("c2");
        Assert.Equal(CompState.Ready, c2.State);
        Assert.Equal(r.Original, File.ReadAllBytes(c2.BackupPath)); // the backup is the personal file, not c1's competition file
    }

    [Fact]
    public void Different_roms_are_handled_independently()
    {
        var r = new Rig();
        var tz = Path.Combine(r.NvDir, "tz_92.nv");
        File.WriteAllBytes(tz, TestData.Nv("tz_92"));
        r.Start("afm");
        r.Start("tz", rom: "tz_92", nvPath: tz);
        r.Tick();
        Assert.Equal(CompState.Ready, r.Entry("afm").State);
        Assert.Equal(CompState.Ready, r.Entry("tz").State);
        r.Now = r.Now.AddDays(2);
        r.Tick();
        Assert.Equal(r.Original, r.Live);
        Assert.Equal(TestData.Nv("tz_92"), File.ReadAllBytes(tz));
    }

    [Fact]
    public void Game_played_between_backup_and_swap_restarts_preparation_from_the_new_file()
    {
        var r = new Rig();
        r.Start();
        Assert.Throws<SimulatedCrash>(() => r.Tick(r.Coordinator(fault: p => { if (p == "prepare.backed-up") throw new SimulatedCrash(p); })));
        r.PlayGame("NEW", 800_000_000); // agent was down; someone played on the personal file
        var personal = r.Live;

        r.Tick(); // stale backup detected -> abandoned (kept on disk)
        r.Tick(); // fresh preparation
        Assert.Equal(CompState.Ready, r.Entry().State);
        Assert.Equal(personal, File.ReadAllBytes(r.Entry().BackupPath));

        r.Now = r.Now.AddDays(2);
        r.Tick();
        Assert.Equal(personal, r.Live);
    }

    [Fact]
    public void Unjournaled_swap_followed_by_a_game_is_recognised_as_the_competition_file()
    {
        var r = new Rig();
        r.Start();
        Assert.Throws<SimulatedCrash>(() => r.Tick(r.Coordinator(fault: p => { if (p == "swap.moved") throw new SimulatedCrash(p); })));
        r.PlayGame("SKY", 900_000_000); // played on the competition file while the agent was down

        r.Tick();
        Assert.Equal(CompState.Ready, r.Entry().State);
        r.Now = r.Now.AddDays(2);
        r.Tick();
        Assert.Equal(r.Original, r.Live);
    }

    [Fact]
    public void Tampered_backup_stops_restoration_and_keeps_both_copies()
    {
        var r = new Rig();
        r.Start();
        r.Tick();
        r.PlayGame("SKY", 900_000_000);
        var competitionState = r.Live;
        var backup = r.Entry().BackupPath;
        File.SetAttributes(backup, FileAttributes.Normal);
        var bad = File.ReadAllBytes(backup);
        bad[100] ^= 0xFF;
        File.WriteAllBytes(backup, bad);

        r.Now = r.Now.AddDays(2);
        r.Tick();
        Assert.Equal(CompState.NeedsRecovery, r.Entry().State);
        Assert.Equal(competitionState, r.Live); // never overwritten with an unverified backup
        r.Tick();
        Assert.Equal(competitionState, r.Live);
    }

    [Fact]
    public void Corrupted_journal_is_reported_and_left_alone()
    {
        var r = new Rig();
        r.Start();
        r.Tick();
        var dir = r.Entry().Dir;
        File.WriteAllText(Path.Combine(dir, "entry.json"), "{ not json");

        r.Now = r.Now.AddDays(2);
        r.Tick(); // must not throw, must not restore from a journal it cannot read
        var (entries, unreadable) = r.Coordinator().LoadAll();
        Assert.Empty(entries);
        Assert.Single(unreadable);
        Assert.Equal(r.CompetitionSha, r.LiveSha);
        Assert.True(File.Exists(Path.Combine(dir, "original.nv")));
    }

    /// <summary>A score file that can't be replaced (read-only) waits by itself: the other files go on, and it is done once it can be.</summary>
    [Fact]
    public void A_score_file_that_can_not_be_replaced_holds_up_no_other_and_is_done_later()
    {
        var r = new Rig();
        var tz = Path.Combine(r.NvDir, "tz_92.nv");
        File.WriteAllBytes(tz, TestData.Nv("tz_92"));
        r.Start("afm");
        r.Start("tz", rom: "tz_92", nvPath: tz);
        var c = r.Coordinator();
        try
        {
            File.SetAttributes(r.NvPath, FileAttributes.ReadOnly);
            for (int i = 0; i < 3; i++) r.Tick(c);
            Assert.True(c.RetrySoon);
            Assert.Equal(CompState.Ready, r.Entry("tz").State);
            Assert.Equal(CompState.BackedUp, r.Entry("afm").State);
            Assert.Equal(r.Original, r.Live);
            Assert.Equal(2, c.LoadEntries().Count); // no new entry each time

            File.SetAttributes(r.NvPath, FileAttributes.Normal);
            r.Tick(c);
            Assert.False(c.RetrySoon);
            Assert.Equal(CompState.Ready, r.Entry("afm").State);

            // and the same when the competitions are over: the player's own scores wait in the backup
            r.PlayGame("SKY", 900_000_000);
            var played = r.Live;
            File.SetAttributes(r.NvPath, FileAttributes.ReadOnly);
            r.Now = r.Now.AddDays(2);
            r.Tick(c);
            var steps = r.Entry("afm").History.Count;
            for (int i = 0; i < 3; i++) r.Tick(c);
            Assert.True(c.RetrySoon);
            Assert.Equal(CompState.Restored, r.Entry("tz").State);
            Assert.Equal(TestData.Nv("tz_92"), File.ReadAllBytes(tz));
            Assert.Equal((CompState.PendingRestore, steps), (r.Entry("afm").State, r.Entry("afm").History.Count)); // tried again and again, noted once
            Assert.Equal(played, r.Live);
            Assert.Empty(Directory.GetFiles(r.NvDir, "*.pinbot-tmp"));
        }
        finally { File.SetAttributes(r.NvPath, FileAttributes.Normal); }
        r.Tick(c);
        Assert.Equal(CompState.Restored, r.Entry("afm").State);
        Assert.Equal(r.Original, r.Live);
    }

    /// <summary>
    /// The player's own file is back, but the journal could not say so (PinBot died, or entry.json was in use), and the
    /// table was played before the next look: those games stay. Known by the file itself, not by what is in it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Games_played_after_a_restore_the_journal_missed_are_never_overwritten(bool died)
    {
        var r = new Rig();
        r.Start(hours: 1);
        r.Tick();
        r.PlayGame("AVK", 800_000_000);
        r.Now = r.Now.AddHours(2);
        FileStream? busy = null;
        var c = r.Coordinator(p =>
        {
            if (p != "restore.moved") return;
            if (died) throw new SimulatedCrash(p);
            busy = new FileStream(Path.Combine(r.Entry().Dir, "entry.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        });
        if (died) Assert.Throws<SimulatedCrash>(() => r.Tick(c));
        else using (busy) r.Tick(c);
        busy?.Dispose();
        Assert.Equal(CompState.Restoring, r.Entry().State);
        Assert.Equal(r.Original, r.Live);

        r.PlayGame("SKY", 900_000_000);
        var played = r.Live;
        r.Tick();
        r.Tick();
        Assert.Equal(CompState.Restored, r.Entry().State);
        Assert.Equal(played, r.Live);
    }

    /// <summary>The other two ways it can look after a restore that was cut short: the scores there are the competition's, and the player's own go back.</summary>
    [Theory]
    [InlineData("restore.tmp-written")] // the original never got there
    [InlineData("restore.moved")]       // it did, and a game that was already running saved the competition's scores over it
    public void A_restore_that_was_cut_short_is_done_again_when_competition_scores_are_there(string point)
    {
        var r = new Rig();
        r.Start(hours: 1);
        r.Tick();
        r.PlayGame("AVK", 800_000_000);
        var competition = r.Live;
        r.Now = r.Now.AddHours(2);
        Assert.Throws<SimulatedCrash>(() => r.Tick(r.Coordinator(p => { if (p == point) throw new SimulatedCrash(p); })));
        File.WriteAllBytes(r.NvPath, competition);
        r.Tick();
        Assert.Equal(CompState.Restored, r.Entry().State);
        Assert.Equal(r.Original, r.Live);
    }

    /// <summary>Another program has the score file open and lets nobody replace it: nothing counts as put back, and it is done once it can be.</summary>
    [Fact]
    public void A_score_file_another_program_holds_is_restored_when_it_lets_go()
    {
        var r = new Rig();
        r.Start(hours: 1);
        var c = r.Coordinator();
        r.Tick(c);
        r.PlayGame("AVK", 800_000_000);
        var played = r.Live;
        r.Now = r.Now.AddHours(2);
        using (new FileStream(r.NvPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            for (int i = 0; i < 2; i++)
            {
                r.Tick(c);
                Assert.True(c.RetrySoon);
                Assert.Equal((CompState.PendingRestore, (string?)null), (r.Entry().State, r.Entry().PutBackKey));
                Assert.Empty(Directory.GetFiles(r.NvDir, "*.pinbot-tmp"));
            }
        Assert.Equal(played, r.Live);
        r.Tick(c);
        Assert.Equal(CompState.Restored, r.Entry().State);
        Assert.Equal(r.Original, r.Live);
    }

    /// <summary>Something reads entry.json for a moment: the step waits for it and is written down at once.</summary>
    [Fact]
    public async Task A_journal_in_use_for_a_moment_is_waited_for()
    {
        var r = new Rig();
        r.Start(hours: 1);
        r.Tick();
        r.Now = r.Now.AddHours(2);
        Task? reader = null;
        var c = r.Coordinator(p =>
        {
            if (p != "restore.moved") return;
            var busy = new FileStream(Path.Combine(r.Entry().Dir, "entry.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
            reader = Task.Run(async () => { await Task.Delay(150); busy.Dispose(); });
        });
        r.Tick(c);
        await reader!;
        Assert.False(c.RetrySoon);
        Assert.Equal(CompState.Restored, r.Entry().State);
    }

    /// <summary>The journal can't be written: nothing is done to that file, and no other competition takes it for free.</summary>
    [Fact]
    public void A_journal_that_can_not_be_written_changes_no_score_file()
    {
        var r = new Rig();
        r.Start("c1", hours: 1);
        var c = r.Coordinator();
        r.Tick(c);
        r.PlayGame("SKY", 900_000_000);
        var played = r.Live;
        r.Now = r.Now.AddHours(2);
        r.Start("c2");
        var journal = Path.Combine(r.Entry("c1").Dir, "entry.json");
        File.SetAttributes(journal, FileAttributes.ReadOnly);
        try
        {
            r.Tick(c);
            Assert.True(c.RetrySoon);
            Assert.Equal(CompState.Ready, Assert.Single(c.LoadEntries()).State); // as the journal has it, and c2 waits
            Assert.Equal(played, r.Live);
        }
        finally { File.SetAttributes(journal, FileAttributes.Normal); }
        r.Tick(c);
        r.Tick(c);
        Assert.Equal((CompState.Restored, CompState.Ready), (r.Entry("c1").State, r.Entry("c2").State));
        Assert.Equal(r.Original, File.ReadAllBytes(r.Entry("c2").BackupPath));
    }

    [Fact]
    public void Locked_file_defers_restoration()
    {
        var r = new Rig();
        r.Start();
        r.Tick();
        r.Now = r.Now.AddDays(2);
        using (new FileStream(r.NvPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            r.Tick();
            Assert.Equal(CompState.PendingRestore, r.Entry().State);
        }
        r.Tick();
        Assert.Equal(CompState.Restored, r.Entry().State);
        Assert.Equal(r.Original, r.Live);
    }

    [Fact]
    public void Competition_that_ended_while_the_cabinet_was_off_is_never_prepared()
    {
        var r = new Rig();
        r.Start(hours: 1);
        r.Now = r.Now.AddDays(7);
        r.Tick();
        Assert.Empty(r.Coordinator().LoadEntries());
        Assert.Equal(r.Original, r.Live);
    }

    [Fact]
    public void Late_join_and_early_end_work()
    {
        var r = new Rig();
        var c = r.Start(hours: 24 * 7);
        r.Now = r.Now.AddDays(3); // table installed / agent started mid-competition
        r.Tick();
        Assert.Equal(CompState.Ready, r.Entry().State);

        r.Comps[0] = c with { EndedEarlyUtc = r.Now };
        r.Now = r.Now.AddMinutes(1);
        r.Tick();
        Assert.Equal(r.Original, r.Live);
    }

    /// <summary>
    /// A competition file is in place, and then PinBot stops supporting what the PC has (only a VPX older than it needs):
    /// the player's own file goes back once when the competition ends, and nothing is prepared after that.
    /// </summary>
    [Fact]
    public void A_file_prepared_before_the_setup_stopped_being_supported_is_restored_once_and_nothing_new_is_prepared()
    {
        var r = new Rig();
        r.Start(hours: 24);
        r.Tick();
        Assert.Equal(CompState.Ready, r.Entry().State);

        var replaced = new List<string>();
        var refusing = new NvramCoordinator(r.Root, TestData.Maps, _ => true, () => r.Now)
            { Replaced = replaced.Add, TargetCheck = _ => "PinBot needs VPX 10.9 or newer" };
        refusing.Recover();
        refusing.Tick(r.Comps);
        Assert.Equal(CompState.Ready, r.Entry().State); // still running: left in place, as the journal says
        Assert.Empty(replaced);

        r.Now = r.Now.AddHours(25);
        for (int i = 0; i < 4; i++) refusing.Tick(r.Comps);
        Assert.Equal(CompState.Restored, r.Entry().State);
        Assert.Equal(r.Original, r.Live);
        Assert.Equal([r.NvPath], replaced); // put back once, not again and again

        // a new competition on that file is not prepared, and the file stays the player's own
        r.Start("c2", hours: 24);
        for (int i = 0; i < 3; i++) refusing.Tick(r.Comps);
        Assert.DoesNotContain(refusing.LoadEntries(), e => e.CompetitionId == "c2");
        Assert.Equal(r.Original, r.Live);
        Assert.Equal([r.NvPath], replaced);

        // ended early by uninstall while a file is in place: the same restore, whatever VPX is there
        var u = new Rig();
        u.Start(hours: 24);
        u.Tick();
        var ended = u.Comps.Select(c => c with { EndedEarlyUtc = u.Now }).ToList();
        new NvramCoordinator(u.Root, TestData.Maps, _ => true, () => u.Now) { TargetCheck = _ => "PinBot needs VPX 10.9 or newer" }.Tick(ended);
        Assert.Equal(u.Original, u.Live);
    }

    // ---------------- a table that moves while its competition file is in place ----------------

    /// <summary>The table's folder (with its own pinmame folder) is moved or renamed; PinBot then maps the competition to the new place.</summary>
    static void Move(Rig r, string? to = null, bool remap = true)
    {
        to ??= Path.Combine(TestData.TempDir(), "moved");
        Directory.Move(r.NvDir, to);
        r.NvDir = to;
        r.NvPath = Path.Combine(to, Path.GetFileName(r.NvPath));
        if (remap) r.Comps = r.Comps.Select(c => c with { NvPath = r.NvPath }).ToList();
    }

    [Fact]
    public void A_table_moved_during_its_competition_gets_the_players_own_scores_back_where_it_now_is()
    {
        var r = new Rig();
        string first = r.NvDir;
        r.Start(hours: 24);
        r.Tick();
        r.PlayGame("SKY", 900_000_000);
        var played = r.Live;

        Move(r);
        for (int i = 0; i < 3; i++) r.Tick();
        var e = Assert.Single(r.Coordinator().LoadEntries()); // no second entry, no second "original"
        Assert.Equal((CompState.Ready, r.NvPath), (e.State, e.NvPath));
        Assert.Equal(played, r.Live);
        Assert.Equal(r.Original, File.ReadAllBytes(e.BackupPath));

        // moved back, and away again to a folder with another name: followed each time
        Move(r, first);
        r.Tick();
        Assert.Equal(r.NvPath, Assert.Single(r.Coordinator().LoadEntries()).NvPath);
        Move(r);
        r.Tick();

        r.Now = r.Now.AddHours(25);
        r.Tick();
        e = Assert.Single(r.Coordinator().LoadEntries());
        Assert.Equal((CompState.Restored, r.NvPath), (e.State, e.NvPath));
        Assert.Equal(r.Original, r.Live);
        Assert.False(Directory.Exists(first));
    }

    [Theory]
    [InlineData("swap.moved")]        // died right after the competition file went in
    [InlineData("restore.journaled")] // died as the restore began
    [InlineData("restore.moved")]     // died right after the original went back
    public void A_table_moved_after_a_crash_is_still_restored_to_the_players_own_scores(string point)
    {
        var r = new Rig();
        r.Start(hours: 24);
        bool restoring = point.StartsWith("restore");
        if (restoring) { r.Tick(); r.Now = r.Now.AddHours(25); }
        Assert.Throws<SimulatedCrash>(() => r.Tick(r.Coordinator(p => { if (p == point) throw new SimulatedCrash(p); })));

        Move(r);
        var fresh = r.Coordinator(); // PinBot starts again
        fresh.Recover();
        fresh.Tick(r.Comps);
        if (!restoring)
        {
            Assert.Equal((CompState.Ready, r.NvPath), (r.Entry().State, r.Entry().NvPath));
            r.Now = r.Now.AddHours(25);
            fresh.Tick(r.Comps);
        }
        var e = Assert.Single(r.Coordinator().LoadEntries(), x => x.State != CompState.Abandoned);
        Assert.Equal((CompState.Restored, r.NvPath), (e.State, e.NvPath));
        Assert.Equal(r.Original, r.Live);
    }

    [Fact]
    public void A_moved_file_PinBot_has_not_been_told_about_waits_and_is_never_overwritten_or_backed_up_again()
    {
        // the competition ends (or PinBot is being removed) while its file is gone and nothing says where it went
        var r = new Rig();
        string first = r.NvDir;
        r.Start(hours: 24);
        r.Tick();
        var competitionFile = r.Live;
        Move(r, remap: false);
        r.Now = r.Now.AddHours(25);
        for (int i = 0; i < 3; i++) r.Tick();
        Assert.Equal(CompState.PendingRestore, r.Entry().State); // waits; nothing was written anywhere
        Assert.False(Directory.Exists(first));
        Assert.Equal(competitionFile, r.Live);

        // moved back: restored as if nothing had happened
        Move(r, first, remap: false);
        r.Tick();
        Assert.Equal(CompState.Restored, r.Entry().State);
        Assert.Equal(r.Original, r.Live);
    }

    [Fact]
    public void A_file_at_the_new_place_that_is_not_the_competition_file_is_left_alone_and_said_plainly()
    {
        var r = new Rig();
        r.Start(hours: 24);
        r.Tick();
        // the table's folder is gone, and a file of the same ROM with someone's own scores is where the table now is
        Directory.Delete(r.NvDir, recursive: true);
        r.NvDir = TestData.TempDir();
        r.NvPath = Path.Combine(r.NvDir, "afm_113b.nv");
        var other = (byte[])r.Original.Clone();
        TestData.SetEntry(other, TestData.Map("afm_113b"), 0, "ZZZ", 123_456_789);
        File.WriteAllBytes(r.NvPath, other);
        r.Comps = r.Comps.Select(c => c with { NvPath = r.NvPath }).ToList();

        for (int i = 0; i < 3; i++) r.Tick();
        var e = Assert.Single(r.Coordinator().LoadEntries()); // never a second "original"
        Assert.Equal(CompState.NeedsRecovery, e.State);
        Assert.Contains("not certainly", e.Problem);
        Assert.Contains(e.BackupPath, e.Problem);
        Assert.Equal(other, r.Live);
        Assert.Equal(r.Original, File.ReadAllBytes(e.BackupPath));
        r.Now = r.Now.AddHours(25);
        r.Tick();
        Assert.Equal(other, r.Live);
    }

    /// <summary>
    /// The table's folder is renamed on the competition's last day and the table is not played again: the competition
    /// ends and is no longer listed before PinBot hears where the file went, and the next competition on that ROM is
    /// mapped to the new place, where the old competition's file lies.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_table_moved_on_the_last_day_never_gives_the_next_competition_the_old_competition_file_as_the_original(bool found)
    {
        var r = new Rig();
        r.Start("c1", hours: 24);
        r.Tick();
        r.PlayGame("SKY", 900_000_000);
        var competitionFile = r.Live;
        Move(r, remap: false);
        r.Now = r.Now.AddHours(25);
        r.Comps.Clear();          // c1 is over and no longer listed
        r.Start("c2", hours: 24); // the next one, at the table's new place

        // PinBot is still reading its tables again: nothing is decided, and c2 does not take the file
        var c = r.Coordinator();
        c.WhereNow = _ => null;
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        var e = Assert.Single(c.LoadEntries());
        Assert.Equal(("c1", CompState.Ready), (e.CompetitionId, e.State));
        Assert.Equal(competitionFile, r.Live);

        if (found)
        {
            // the tables are read: the file is recognised where its table now is, the player's own scores go back
            // there, and only then is the next competition prepared, from those
            c.WhereNow = _ => [r.NvPath];
            c.Tick(r.Comps);
            var entries = c.LoadEntries();
            Assert.Equal([("c1", CompState.Restored), ("c2", CompState.Ready)], entries.Select(x => (x.CompetitionId, x.State)));
            Assert.All(entries, x => Assert.Equal(r.NvPath, x.NvPath));
            Assert.All(entries, x => Assert.Equal(r.Original, File.ReadAllBytes(x.BackupPath)));
            r.Now = r.Now.AddHours(25);
            c.Tick(r.Comps);
            Assert.Equal(r.Original, r.Live);
        }
        else
        {
            // the tables are read and the table is not among them (what PinBot knows is out of date): the entry is
            // closed with the player's scores kept by name, and the file is still never taken as anyone's original
            c.WhereNow = _ => [];
            for (int i = 0; i < 3; i++) c.Tick(r.Comps);
            e = Assert.Single(c.LoadEntries());
            Assert.Equal(CompState.Kept, e.State);
            Assert.False(e.Blocking);
            Assert.StartsWith(c.KeptDir, e.KeptCopy);
            Assert.Contains("afm_113b", Path.GetFileName(e.KeptCopy));
            Assert.Equal(r.Original, File.ReadAllBytes(e.KeptCopy!));
            Assert.Equal(competitionFile, r.Live);
            Assert.Equal(r.Original, File.ReadAllBytes(e.BackupPath));

            // PinBot starts again and finds the table: the closed entry is taken up, the scores go back, c2 is prepared
            var fresh = r.Coordinator();
            fresh.WhereNow = _ => [r.NvPath];
            fresh.Recover();
            fresh.Tick(r.Comps);
            Assert.Equal([("c1", CompState.Restored), ("c2", CompState.Ready)], fresh.LoadEntries().Select(x => (x.CompetitionId, x.State)));
            Assert.Equal(r.Original, File.ReadAllBytes(r.Entry("c2").BackupPath));
        }
    }

    [Fact]
    public void A_table_moved_away_and_back_after_the_end_still_gets_the_players_own_scores_back()
    {
        var r = new Rig();
        string first = r.NvDir;
        r.Start(hours: 24);
        r.Tick();
        Move(r, remap: false);
        r.Now = r.Now.AddHours(25);
        r.Comps.Clear();
        var c = r.Coordinator();
        c.WhereNow = _ => [];
        c.Tick(r.Comps);
        Assert.Equal(CompState.Kept, r.Entry().State);

        Move(r, first, remap: false); // back where it was, days later
        r.Now = r.Now.AddDays(3);
        c.Tick(r.Comps);
        c.Tick(r.Comps);
        Assert.Equal(CompState.Restored, r.Entry().State);
        Assert.Equal(r.Original, r.Live);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_copy_or_second_name_of_the_competition_file_is_never_backed_up_as_a_players_own(bool hardLink, bool played)
    {
        var r = new Rig();
        r.Start(hours: 24);
        r.Tick();
        if (played) r.PlayGame("SKY", 900_000_000);
        var copy = Path.Combine(TestData.TempDir(), "afm_113b.nv");
        // the table's folder is copied (or the score file has a second name, a hard link); the competition is mapped there too
        if (hardLink) Assert.True(CreateHardLinkW(copy, r.NvPath, IntPtr.Zero)); else File.Copy(r.NvPath, copy);
        r.Start(hours: 24, nvPath: copy);
        var before = File.ReadAllBytes(copy);
        for (int i = 0; i < 3; i++) r.Tick();
        Assert.Equal(CompState.Ready, Assert.Single(r.Coordinator().LoadEntries()).State); // no entry for it
        Assert.Equal(before, File.ReadAllBytes(copy));

        // the competition ends: its own file gets the original (a hard link then is a file of its own, competition
        // scores still in it), and nothing knows of the other file any more. The next competition is mapped to it.
        r.Now = r.Now.AddHours(25);
        r.Comps.Clear();
        r.Start("c2", hours: 24, nvPath: copy);
        for (int i = 0; i < 3; i++) r.Tick();
        Assert.Equal(r.Original, r.Live);
        var entries = r.Coordinator().LoadEntries();
        if (!played)
        {
            // byte for byte PinBot's unplayed competition file: it gets the player's own scores, and c2 starts from those
            Assert.Equal([("c1", CompState.Restored), ("c2", CompState.Ready)], entries.Select(x => (x.CompetitionId, x.State)));
            Assert.Equal(r.Original, File.ReadAllBytes(entries[1].BackupPath));
            return;
        }
        // played on: not certainly PinBot's, so it is not written, and never kept as anyone's own scores
        Assert.Equal(("c1", CompState.Restored), Assert.Single(entries.Select(x => (x.CompetitionId, x.State))));
        Assert.Equal(before, File.ReadAllBytes(copy));
        // the way out the message names loses nothing: the file is renamed, the kept scores take its name
        var kept = r.Entry("c1").KeptCopy;
        Assert.NotNull(kept);
        File.Move(copy, copy + ".mine");
        File.Copy(kept, copy);
        for (int i = 0; i < 2; i++) r.Tick();
        entries = r.Coordinator().LoadEntries();
        Assert.Equal([("c1", CompState.Restored), ("c2", CompState.Ready)], entries.Select(x => (x.CompetitionId, x.State)));
        Assert.Equal(r.Original, File.ReadAllBytes(entries[1].BackupPath));
        Assert.Equal(before, File.ReadAllBytes(copy + ".mine"));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool CreateHardLinkW(string newName, string existing, IntPtr security);

    /// <summary>
    /// The score file leaves a folder that stays (a shared VPinMAME\nvram folder): moved to another drive, or copied
    /// and the old one deleted. It is another file there, so PinBot is not certain. It must not take the empty place
    /// for "the player deleted it", restore there, and then back up the competition file as the player's own.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_score_file_moved_out_of_a_folder_that_stays_is_never_backed_up_as_a_players_own(bool playedOut)
    {
        var r = new Rig();
        string first = r.NvPath;
        var q = Path.Combine(TestData.TempDir(), "afm_113b.nv");
        r.Start("c1", hours: 24);
        var c = r.Coordinator();
        c.WhereNow = _ => new[] { first, q }.Where(File.Exists).ToList();
        c.Tick(r.Comps);
        if (playedOut)
        {
            // enough games that none of PinBot's scores is left: the content says nothing any more
            var nv = r.Live;
            for (int i = 0; i < 5; i++) TestData.SetEntry(nv, TestData.Map("afm_113b"), i, "SK" + (char)('A' + i), 900_000_000 - i * 1_000_000);
            File.WriteAllBytes(r.NvPath, nv);
        }
        else r.PlayGame("SKY", 900_000_000);
        var played = r.Live;
        File.Copy(first, q); // as a move to another drive does it: a new file there, the old one gone, its folder still there
        File.Delete(first);
        r.Comps = [r.Comps[0] with { NvPath = q }];
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        var e = Assert.Single(c.LoadEntries()); // not restored into the empty place, and no entry with the file as its original
        Assert.Equal(CompState.NeedsRecovery, e.State);
        Assert.True(e.Lost);
        Assert.False(File.Exists(first));
        Assert.Equal(played, File.ReadAllBytes(q));

        r.Now = r.Now.AddHours(25);
        r.Comps.Clear();
        r.Start("c2", hours: 24, nvPath: q);
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        e = Assert.Single(c.LoadEntries()); // closed, the scores kept; the file still nobody's original
        Assert.Equal(CompState.Kept, e.State);
        Assert.Equal(r.Original, File.ReadAllBytes(e.KeptCopy!));
        Assert.Equal(played, File.ReadAllBytes(q));

        File.Move(q, q + ".mine"); // the way out: nothing is overwritten
        File.Copy(e.KeptCopy!, q);
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        var entries = c.LoadEntries();
        Assert.Contains(entries, x => x.CompetitionId == "c2" && x.State == CompState.Ready && SamePathForTest(x.NvPath, q));
        Assert.Equal(r.Original, File.ReadAllBytes(entries.Last().BackupPath));
    }

    /// <summary>
    /// A journal from a released version can hold a finished entry whose "original" is itself an unplayed competition
    /// file. It owns nothing to give back: it is passed over (the true owner is taken), and with no true owner nothing
    /// is written, pass after pass.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_entry_whose_original_is_a_competition_file_never_gives_it_out_as_a_players_own(bool trueOwnerToo)
    {
        var r = new Rig();
        r.Start("c1", hours: 24);
        var c = r.Coordinator();
        c.Tick(r.Comps);
        var competitionFile = r.Live;
        r.Now = r.Now.AddHours(25);
        r.Comps.Clear();
        c.Tick(r.Comps);
        var first = r.Entry("c1");
        Assert.Equal(CompState.Restored, first.State);

        // the entry an earlier version could leave: its backup is the competition file
        string bad = first.Dir;
        if (trueOwnerToo)
        {
            bad = first.Dir + "-later";
            Directory.CreateDirectory(bad);
            foreach (var file in Directory.GetFiles(first.Dir)) File.Copy(file, Path.Combine(bad, Path.GetFileName(file)));
        }
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(bad, "entry.json")))!.AsObject();
        json["CompetitionId"] = "c0";
        json["OriginalSha256"] = json["CompetitionSha256"]!.GetValue<string>();
        File.WriteAllText(Path.Combine(bad, "entry.json"), json.ToJsonString());
        File.SetAttributes(Path.Combine(bad, "original.nv"), FileAttributes.Normal);
        File.WriteAllBytes(Path.Combine(bad, "original.nv"), competitionFile);

        var q = Path.Combine(TestData.TempDir(), "afm_113b.nv");
        File.WriteAllBytes(q, competitionFile); // a copy of the table made back then, never played
        r.Start("c2", hours: 24, nvPath: q);
        c.Tick(r.Comps);
        if (trueOwnerToo)
        {
            Assert.Equal(r.Original, File.ReadAllBytes(q));
            Assert.True(c.RetrySoon); // the next pass is asked for, not left to an event
            c.Tick(r.Comps);
            Assert.False(c.RetrySoon);
            var second = r.Entry("c2");
            Assert.Equal(CompState.Ready, second.State);
            Assert.Equal(r.Original, File.ReadAllBytes(second.BackupPath));
            return;
        }
        int history = c.LoadEntries().Sum(e => e.History.Count);
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        Assert.Equal(competitionFile, File.ReadAllBytes(q));
        Assert.DoesNotContain(c.LoadEntries(), e => e.CompetitionId == "c2");
        Assert.Equal(history, c.LoadEntries().Sum(e => e.History.Count));
        Assert.False(c.RetrySoon);
    }

    /// <summary>A copy made during the competition with a single one of PinBot's scores left: too little for the gate, still refused while that competition is unfinished.</summary>
    [Fact]
    public void A_copy_with_one_ladder_score_left_is_refused_while_its_competition_runs()
    {
        var r = new Rig();
        var map = TestData.Map("afm_113b");
        var genuine = Path.Combine(TestData.TempDir(), "afm_113b.nv"); // another install's own file, there from the start
        var own = (byte[])r.Original.Clone();
        TestData.SetEntry(own, map, 0, "OWN", 600_000_000);
        File.WriteAllBytes(genuine, own);
        r.Start(hours: 24);
        var c = r.Coordinator();
        c.WhereNow = _ => new[] { r.NvPath, genuine }.ToList();
        c.Tick(r.Comps);
        c.Tick(r.Comps);
        var nv = r.Live;
        for (int i = 0; i < 4; i++) TestData.SetEntry(nv, map, i, "SK" + (char)('A' + i), 900_000_000 - i * 1_000_000);
        TestData.SetEntry(nv, map, 4, "AAA", 50_000);
        File.WriteAllBytes(r.NvPath, nv);
        Assert.False(map.HoldsCompetitionScores(nv));
        var copy = Path.Combine(TestData.TempDir(), "afm_113b.nv");
        File.Copy(r.NvPath, copy);
        r.Start(hours: 24, nvPath: copy);
        r.Start(hours: 24, nvPath: genuine);
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        var entries = c.LoadEntries();
        Assert.Equal(2, entries.Count); // the file that was there before takes part; the copy does not
        Assert.DoesNotContain(entries, e => SamePathForTest(e.NvPath, copy));
        Assert.Contains(entries, e => SamePathForTest(e.NvPath, genuine) && e.State == CompState.Ready);
        Assert.Equal(nv, File.ReadAllBytes(copy));
        Assert.DoesNotContain(r.Entry().Others, p => SamePathForTest(p, copy));
    }

    /// <summary>An entry from the released version has no file number. The file at its place is noted, also when none of PinBot's scores are left in it, so a later move is followed.</summary>
    [Fact]
    public void An_entry_from_an_earlier_version_gets_the_number_of_the_file_at_its_place()
    {
        var r = new Rig();
        r.Start(hours: 24);
        var c = r.Coordinator();
        c.WhereNow = _ => File.Exists(r.NvPath) ? [r.NvPath] : [];
        c.Tick(r.Comps);
        var nv = r.Live;
        for (int i = 0; i < 5; i++) TestData.SetEntry(nv, TestData.Map("afm_113b"), i, "SK" + (char)('A' + i), 900_000_000 - i * 1_000_000);
        File.WriteAllBytes(r.NvPath, nv);
        var file = Path.Combine(r.Entry().Dir, "entry.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        json.Remove("FileKey");
        File.WriteAllText(file, json.ToJsonString());
        Assert.Null(r.Entry().FileKey);
        c.Tick(r.Comps);
        Assert.Equal(FileIdentity.Of(r.NvPath), r.Entry().FileKey);

        Move(r);
        c.Tick(r.Comps);
        Assert.Equal(CompState.Ready, r.Entry().State);
        Assert.True(SamePathForTest(r.Entry().NvPath, r.NvPath));
        r.Now = r.Now.AddHours(25);
        c.Tick(r.Comps);
        Assert.Equal(r.Original, r.Live);
    }

    /// <summary>An entry that lost its file never takes a path another unfinished entry holds, whatever it thinks is there.</summary>
    [Fact]
    public void A_lost_entry_never_takes_a_path_another_unfinished_entry_holds()
    {
        var r = new Rig();
        r.Start("c1", hours: 24);
        var c = r.Coordinator();
        c.WhereNow = _ => File.Exists(r.NvPath) ? [r.NvPath] : [];
        c.Tick(r.Comps);
        Directory.Delete(r.NvDir, recursive: true);
        r.Now = r.Now.AddHours(25);
        r.Comps.Clear();
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        Directory.CreateDirectory(r.NvDir);
        var returned = (byte[])r.Original.Clone();
        TestData.SetEntry(returned, TestData.Map("afm_113b"), 0, "NEW", 800_000_000);
        File.WriteAllBytes(r.NvPath, returned);
        r.Start("c2", hours: 24);
        for (int i = 0; i < 2; i++) c.Tick(r.Comps);
        Assert.Equal(CompState.Ready, r.Entry("c2").State);
        var competitionFile = r.Live;

        // as a journal could be after an earlier version, or damaged: c1 still open, and sure that the file there is its own
        var first = r.Entry("c1");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(first.Dir, "entry.json")))!.AsObject();
        json["LostFrom"] = "PendingRestore";
        json["FileKey"] = FileIdentity.Of(r.NvPath);
        File.WriteAllText(Path.Combine(first.Dir, "entry.json"), json.ToJsonString());
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        Assert.Equal([("c1", CompState.Kept), ("c2", CompState.Ready)], c.LoadEntries().Select(x => (x.CompetitionId, x.State)));
        Assert.Equal(competitionFile, r.Live);
    }

    /// <summary>A file someone put at the entry's place is not taken for the entry's file, and so never followed as it.</summary>
    [Fact]
    public void A_stranger_at_the_entrys_place_is_not_noted_as_its_file()
    {
        var r = new Rig();
        r.Start(hours: 24);
        r.Tick();
        string noted = r.Entry().FileKey!;
        Assert.Equal(noted, FileIdentity.Of(r.NvPath));
        r.PlayGame("SKY", 900_000_000); // PinMAME saves into the same file
        r.Tick();
        Assert.Equal(noted, r.Entry().FileKey);

        File.Delete(r.NvPath);
        var stranger = (byte[])r.Original.Clone();
        for (int i = 0; i < 5; i++) TestData.SetEntry(stranger, TestData.Map("afm_113b"), i, "ZZ" + (char)('A' + i), 700_000_000 - i * 1_000_000);
        File.WriteAllBytes(r.NvPath, stranger);
        Assert.NotEqual(noted, FileIdentity.Of(r.NvPath));
        for (int i = 0; i < 2; i++) r.Tick();
        Assert.Equal(noted, r.Entry().FileKey);
    }

    [Fact]
    public void A_file_is_known_by_its_number_only_where_the_number_is_for_good()
    {
        var dir = TestData.TempDir();
        var a = Path.Combine(dir, "a.nv");
        File.WriteAllBytes(a, [1, 2, 3]);
        var key = FileIdentity.Of(a);
        Assert.NotNull(key); // the tests' own folder is on a local NTFS drive
        File.WriteAllBytes(a, [4, 5, 6, 7]); // written anew in place, as PinMAME saves
        Assert.Equal(key, FileIdentity.Of(a));
        var b = Path.Combine(dir, "b.nv");
        File.Move(a, b);
        Assert.Equal(key, FileIdentity.Of(b));
        var moved = Path.Combine(TestData.TempDir(), "sub");
        Directory.Move(dir, moved);
        b = Path.Combine(moved, "b.nv");
        Assert.Equal(key, FileIdentity.Of(b));
        var copy = Path.Combine(moved, "copy.nv");
        File.Copy(b, copy);
        Assert.NotEqual(key, FileIdentity.Of(copy));
        var link = Path.Combine(moved, "link.nv");
        Assert.True(CreateHardLinkW(link, b, IntPtr.Zero));
        Assert.Equal(key, FileIdentity.Of(link)); // a second name of the same file
        File.Delete(link);
        File.Delete(b);
        File.WriteAllBytes(b, [4, 5, 6, 7]); // a new file of the same name and content
        Assert.NotEqual(key, FileIdentity.Of(b));
        Assert.Null(FileIdentity.Of(Path.Combine(moved, "missing.nv")));
        Assert.Null(FileIdentity.Of(moved)); // a folder

        // NTFS only, and never over the network; the number holds the count of how often its place was used anew
        Assert.NotNull(FileIdentity.Key("NTFS", false, 0xABCD1234, 0x0015_0000_0002_4D64));
        Assert.NotEqual(FileIdentity.Key("NTFS", false, 0xABCD1234, 0x0015_0000_0002_4D64), FileIdentity.Key("NTFS", false, 0xABCD1234, 0x0016_0000_0002_4D64));
        Assert.NotEqual(FileIdentity.Key("NTFS", false, 0xABCD1234, 0x0015_0000_0002_4D64), FileIdentity.Key("NTFS", false, 0xABCD1235, 0x0015_0000_0002_4D64));
        foreach (var other in new[] { "exFAT", "FAT32", "FAT", "ReFS", "" })
            Assert.Null(FileIdentity.Key(other, false, 0xABCD1234, 0x0015_0000_0002_4D64));
        Assert.Null(FileIdentity.Key("NTFS", true, 0xABCD1234, 0x0015_0000_0002_4D64));
        Assert.Null(FileIdentity.Key("NTFS", false, 0xABCD1234, 0));
    }

    [Fact]
    public void Competition_scores_are_recognised_in_the_file_alone_and_one_coincidence_is_not_enough()
    {
        var map = TestData.Map("afm_113b");
        var original = TestData.Nv("afm_113b");
        Assert.False(map.HoldsCompetitionScores(original));
        var image = map.BuildCompetitionImage(original).Bytes!;
        Assert.True(map.HoldsCompetitionScores(image));
        // games played on it: scores come in at the top, the ladder moves down and out
        long[] ladder = [50_000, 40_000, 30_000, 20_000, 10_000];
        for (int games = 1; games <= 5; games++)
        {
            var nv = (byte[])image.Clone();
            for (int i = 0; i < 5; i++)
                TestData.SetEntry(nv, map, i, "SK" + (char)('A' + i), i < games ? 900_000_000 - i * 1_000_000 : ladder[i - games]);
            Assert.Equal(games <= 3, map.HoldsCompetitionScores(nv)); // two of PinBot's scores left, next to each other: yes; one or none: no
        }
        // a player's own file in which one score happens to be a ladder value
        var own = (byte[])original.Clone();
        TestData.SetEntry(own, map, 4, "AAA", 30_000);
        Assert.False(map.HoldsCompetitionScores(own));
        // where the top score stays the player's own, the ladder below it still shows
        var de = TestData.Map("tmnt_104");
        Assert.False(de.HoldsCompetitionScores(TestData.Nv("tmnt_104")));
        Assert.True(de.HoldsCompetitionScores(de.BuildCompetitionImage(TestData.Nv("tmnt_104")).Bytes!));
    }
    [Fact]
    public void One_install_deleted_during_a_competition_closes_its_entry_and_the_other_install_goes_on()
    {
        var r = new Rig();
        var second = Path.Combine(TestData.TempDir(), "afm_113b.nv");
        var others = (byte[])r.Original.Clone(); // the other install has scores of its own, none of them the first one's
        for (int i = 0; i < 5; i++) TestData.SetEntry(others, TestData.Map("afm_113b"), i, "ZZ" + (char)('A' + i), 700_000_000 - i * 1_000_000);
        File.WriteAllBytes(second, others);
        r.Start(hours: 24);
        r.Start(hours: 24, nvPath: second);
        var c = r.Coordinator();
        c.WhereNow = _ => new[] { r.NvPath, second }.Where(File.Exists).ToList();
        c.Tick(r.Comps);
        c.Tick(r.Comps);
        Assert.Equal([CompState.Ready, CompState.Ready], c.LoadEntries().Select(e => e.State));

        Directory.Delete(r.NvDir, recursive: true); // the player removes the first install's table
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        Assert.Equal([CompState.Ready, CompState.Ready], c.LoadEntries().Select(e => e.State)); // it waits while the competition runs

        r.Now = r.Now.AddHours(25);
        r.Comps.Clear();
        r.Start("c2", hours: 24, nvPath: second);
        c.Tick(r.Comps);
        c.Tick(r.Comps);
        var entries = c.LoadEntries();
        Assert.Equal([("c1", CompState.Kept), ("c1", CompState.Restored), ("c2", CompState.Ready)], entries.Select(x => (x.CompetitionId, x.State)));
        Assert.Equal(r.Original, File.ReadAllBytes(entries[0].KeptCopy!));
        Assert.Equal(others, File.ReadAllBytes(entries[2].BackupPath));
        Assert.DoesNotContain(entries, e => e.Blocking && e.CompetitionId == "c1"); // nothing holds an uninstall, or the ROM

        // the table is put back later with a file PinBot can't tell from the lost one: that one table is refused, plainly
        Directory.CreateDirectory(r.NvDir);
        var again = (byte[])r.Original.Clone();
        for (int i = 0; i < 5; i++) TestData.SetEntry(again, TestData.Map("afm_113b"), i, "NEW", 300_000_000 - i * 1_000_000);
        File.WriteAllBytes(r.NvPath, again);
        r.Start("c2", hours: 24, nvPath: r.NvPath);
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        Assert.Equal(3, c.LoadEntries().Count);
        Assert.Equal(again, r.Live);
        // the owner copies the kept scores over it, as the message says: it takes part again
        File.Copy(entries[0].KeptCopy!, r.NvPath, overwrite: true);
        c.Tick(r.Comps);
        c.Tick(r.Comps);
        Assert.Contains(c.LoadEntries(), e => e.CompetitionId == "c2" && e.State == CompState.Ready && SamePathForTest(e.NvPath, r.NvPath));
    }

    /// <summary>
    /// The table is gone, its entry is closed with the scores kept. It comes back at the same place with a file that
    /// looks like a player's own, and the next competition is prepared there. The closed entry must never wake up on
    /// that competition's file (every competition of a ROM starts with the same scores) and put its old original over it.
    /// </summary>
    [Fact]
    public void A_closed_entry_never_wakes_up_on_a_later_competitions_file_at_the_same_place()
    {
        var r = new Rig();
        r.Start("c1", hours: 24);
        var c = r.Coordinator();
        c.WhereNow = _ => File.Exists(r.NvPath) ? [r.NvPath] : [];
        c.Tick(r.Comps);
        r.PlayGame("SKY", 900_000_000);
        Directory.Delete(r.NvDir, recursive: true);
        r.Now = r.Now.AddHours(25);
        r.Comps.Clear();
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        var kept = Assert.Single(c.LoadEntries());
        Assert.Equal(CompState.Kept, kept.State);

        // back from a backup of the folder, one game played since: shares scores with the old original, but is not it
        Directory.CreateDirectory(r.NvDir);
        var returned = (byte[])r.Original.Clone();
        TestData.SetEntry(returned, TestData.Map("afm_113b"), 0, "NEW", 800_000_000);
        File.WriteAllBytes(r.NvPath, returned);
        r.Start("c2", hours: 24);
        for (int i = 0; i < 4; i++) c.Tick(r.Comps);
        var entries = c.LoadEntries();
        Assert.Equal([("c1", CompState.Kept), ("c2", CompState.Ready)], entries.Select(x => (x.CompetitionId, x.State)));
        Assert.Equal(entries[1].CompetitionSha256, r.LiveSha); // c2's file, untouched
        Assert.Equal(returned, File.ReadAllBytes(entries[1].BackupPath));
        Assert.False(entries[0].Lost); // closed for good
        Assert.Equal(r.Original, File.ReadAllBytes(entries[0].KeptCopy!)); // its kept file stays

        // also across a restart, and through c2's games and its end
        r.PlayGame("SKY", 950_000_000);
        var fresh = r.Coordinator();
        fresh.WhereNow = _ => [r.NvPath];
        fresh.Recover();
        for (int i = 0; i < 3; i++) fresh.Tick(r.Comps);
        Assert.Equal(CompState.Ready, r.Entry("c2").State);
        r.Now = r.Now.AddHours(25);
        for (int i = 0; i < 3; i++) fresh.Tick(r.Comps);
        Assert.Equal([("c1", CompState.Kept), ("c2", CompState.Restored)], fresh.LoadEntries().Select(x => (x.CompetitionId, x.State)));
        Assert.Equal(returned, r.Live);
    }

    /// <summary>The same, with an entry that was stopped (not yet closed) when the file came back: it must not hold or take the path.</summary>
    [Fact]
    public void A_copy_of_the_competition_file_never_wakes_a_lost_entry()
    {
        var r = new Rig();
        r.Start("c1", hours: 24);
        var c = r.Coordinator();
        c.WhereNow = _ => File.Exists(r.NvPath) ? [r.NvPath] : [];
        c.Tick(r.Comps);
        r.PlayGame("SKY", 900_000_000);
        var played = r.Live;
        var aside = Path.Combine(TestData.TempDir(), "afm_113b.nv");
        File.Copy(r.NvPath, aside);
        Directory.Delete(r.NvDir, recursive: true);
        r.Now = r.Now.AddHours(25);
        r.Comps.Clear();
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        Assert.Equal(CompState.Kept, r.Entry().State);

        // the folder is put back from a copy: the same bytes as the competition file, but another file
        Directory.CreateDirectory(r.NvDir);
        File.Copy(aside, r.NvPath);
        r.Start("c2", hours: 24);
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        var e = Assert.Single(c.LoadEntries()); // not taken up, not backed up as anyone's own
        Assert.Equal(CompState.Kept, e.State);
        Assert.Equal(played, r.Live);
        File.Copy(e.KeptCopy!, r.NvPath, overwrite: true); // the way out the message names
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        Assert.Contains(c.LoadEntries(), x => x.CompetitionId == "c2" && x.State == CompState.Ready);
        Assert.Equal(r.Original, File.ReadAllBytes(r.Entry("c2").BackupPath));
    }

    /// <summary>An entry an earlier PinBot stopped on for good because its file was gone: looked at again, and closed or healed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_entry_an_earlier_version_gave_up_on_is_looked_at_again(bool folderBack)
    {
        var r = new Rig();
        r.Start("c1", hours: 24);
        r.Tick();
        r.PlayGame("SKY", 900_000_000);
        Directory.Delete(r.NvDir, recursive: true);
        // as the earlier version left it: stopped, with nothing written down about a lost file or which file it was
        var first = r.Entry();
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(first.Dir, "entry.json")))!.AsObject();
        json["State"] = "NeedsRecovery";
        json["Problem"] = "the score file is no longer at its place";
        json.Remove("FileKey");
        json.Remove("LostFrom");
        json["History"]!.AsArray().Add($"{r.Now:O} Ready -> NeedsRecovery: the score file is no longer at its place");
        File.WriteAllText(Path.Combine(first.Dir, "entry.json"), json.ToJsonString());
        Assert.True(r.Entry().Blocking);

        r.Now = r.Now.AddHours(25);
        r.Comps.Clear();
        var c = r.Coordinator();
        c.WhereNow = _ => [];
        if (folderBack) Directory.CreateDirectory(r.NvDir); // the table's folder is there again, without a score file
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        var e = Assert.Single(c.LoadEntries());
        Assert.False(e.Blocking);
        if (folderBack)
        {
            Assert.Equal(CompState.Restored, e.State);
            Assert.Equal(r.Original, r.Live);
        }
        else
        {
            Assert.Equal(CompState.Kept, e.State);
            Assert.Equal(r.Original, File.ReadAllBytes(e.KeptCopy!));
        }
    }

    /// <summary>
    /// Where the top score stays the player's own (Data East), a played competition file holds the player's score and
    /// PinBot's: its content says nothing certain. The file itself does: it is followed when its table moves, and a
    /// copy of it is never taken as a player's own.
    /// </summary>
    [Fact]
    public void Where_the_top_score_stays_the_players_own_the_file_is_still_followed_and_a_copy_still_refused()
    {
        var r = new Rig("tmnt_104", "tmnt_104");
        var map = TestData.Map("tmnt_104");
        r.Start(hours: 24, rom: "tmnt_104");
        var c = r.Coordinator();
        c.WhereNow = _ => [r.NvPath];
        c.Tick(r.Comps);
        Assert.Equal(CompState.Ready, r.Entry().State);
        var nv = r.Live;
        TestData.SetEntry(nv, map, 1, "SKY", 123_456_780); // a game: the player's top score and PinBot's scores stay beside it
        File.WriteAllBytes(r.NvPath, nv);
        var played = r.Live;

        var copy = Path.Combine(TestData.TempDir(), "tmnt_104.nv");
        File.Copy(r.NvPath, copy);
        Move(r);
        r.Comps.Add(r.Comps[0] with { NvPath = copy });
        c.WhereNow = _ => [r.NvPath, copy];
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        var e = Assert.Single(c.LoadEntries()); // followed, and no entry for the copy
        Assert.Equal((CompState.Ready, r.NvPath), (e.State, e.NvPath));
        Assert.Equal(played, File.ReadAllBytes(copy));

        r.Now = r.Now.AddHours(25);
        r.Comps.Clear();
        r.Start("c2", hours: 24, rom: "tmnt_104", nvPath: copy);
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        e = Assert.Single(c.LoadEntries());
        Assert.Equal(CompState.Restored, e.State);
        Assert.Equal(r.Original, r.Live);
        Assert.Equal(played, File.ReadAllBytes(copy)); // not certainly the competition file: nothing written, still refused
        File.Copy(e.BackupPath, copy, overwrite: true);
        File.SetAttributes(copy, FileAttributes.Normal);
        for (int i = 0; i < 2; i++) c.Tick(r.Comps);
        Assert.Contains(c.LoadEntries(), x => x.CompetitionId == "c2" && x.State == CompState.Ready);
    }

    static bool SamePathForTest(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void A_score_file_the_player_deleted_is_put_back_at_the_end_even_when_the_ROM_has_a_second_file()
    {
        var r = new Rig();
        r.Start(hours: 24);
        r.Tick();
        File.Delete(r.NvPath); // the player resets the scores; the folder stays
        var second = Path.Combine(TestData.TempDir(), "afm_113b.nv");
        File.WriteAllBytes(second, r.Original);
        r.Start(hours: 24, nvPath: second); // the same competition, on a copy of the table in another install
        var c = r.Coordinator();
        c.WhereNow = _ => [r.NvPath, second];
        for (int i = 0; i < 3; i++) c.Tick(r.Comps);
        Assert.Equal([CompState.Ready, CompState.Ready], c.LoadEntries().Select(e => e.State)); // nothing "moved"; both take part

        r.Now = r.Now.AddHours(25);
        c.Tick(r.Comps);
        Assert.All(c.LoadEntries(), e => Assert.Equal(CompState.Restored, e.State));
        Assert.Equal(r.Original, r.Live);
        Assert.Equal(r.Original, File.ReadAllBytes(second));
    }

    [Fact]
    public void One_competition_on_two_files_of_the_same_ROM_still_prepares_both()
    {
        // copies of a table in two VPX installs: neither is the other one "moved"
        var r = new Rig();
        var second = Path.Combine(TestData.TempDir(), "afm_113b.nv");
        File.WriteAllBytes(second, r.Original);
        r.Start(hours: 24);
        r.Start(hours: 24, nvPath: second);
        r.Tick();
        Assert.Equal([CompState.Ready, CompState.Ready], r.Coordinator().LoadEntries().Select(e => e.State));
        r.Now = r.Now.AddHours(25);
        r.Tick();
        Assert.Equal(r.Original, r.Live);
        Assert.Equal(r.Original, File.ReadAllBytes(second));
    }

    [Fact]
    public void Deleted_competition_is_treated_as_cancelled_and_restored()
    {
        var r = new Rig();
        r.Start();
        r.Tick();
        r.Comps.Clear();
        r.Tick();
        Assert.Equal(r.Original, r.Live);
    }
}

public class CompetitionImageTests
{
    public static IEnumerable<object[]> Fixtures() =>
        Directory.GetFiles(TestData.FixtureDir, "*.nv").Select(f => new object[] { Path.GetFileName(f) });

    /// <summary>Every fixture ROM either yields a verified ladder image or is refused with a reason.</summary>
    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Image_is_verified_or_refused(string file)
    {
        var map = TestData.Map(TestData.RomOf(file));
        var original = File.ReadAllBytes(Path.Combine(TestData.FixtureDir, file));
        var img = map.BuildCompetitionImage(original);
        if (!map.HasInitials || map.CompetitionBlocker != null)
        {
            Assert.False(img.Ok);
            return;
        }
        if (HighScoreReader.Extract(map, original).Status != ExtractStatus.Ok)
        {
            Assert.False(img.Ok);
            return;
        }
        Assert.True(img.Ok, img.Problem);
        Assert.True(img.Ladder.Zip(img.Ladder.Skip(1)).All(p => p.First > p.Second) && img.Ladder[^1] > 0);
        Assert.Equal(original.Length, img.Bytes!.Length);
        Assert.True(HighScoreReader.Extract(map, img.Bytes).Ok);
    }

    /// <summary>
    /// AC/DC (Stern SAM) reset its high scores to factory defaults when given a ladder without entry checksums: the
    /// map lists none. Every entry (36 bytes apart from 0x37FC) ends with 0xFFFF minus the sum of its first 32 bytes.
    /// </summary>
    [Fact]
    public void Sam_competition_image_carries_the_entry_checksums_the_rom_checks()
    {
        var map = TestData.Map("acd_170h");
        var original = TestData.Nv("acd_170h");
        var img = map.BuildCompetitionImage(original);
        Assert.True(img.Ok, img.Problem);
        static bool EntryOk(byte[] nv, int k)
        {
            var s = 0x37FC + 36 * k;
            var sum = nv.Skip(s).Take(32).Sum(b => b);
            return (ushort)(0xFFFF - (sum & 0xFFFF)) == (ushort)(nv[s + 32] | nv[s + 33] << 8);
        }
        for (var k = 0; k < 5; k++)
        {
            Assert.True(EntryOk(original, k), $"original entry {k}");
            Assert.True(EntryOk(img.Bytes!, k), $"competition entry {k}");
        }
        Assert.NotEqual(original.Skip(0x37FC).Take(36 * 5), img.Bytes!.Skip(0x37FC).Take(36 * 5)); // the scores did change
    }

    /// <summary>
    /// Big Bang Bar (Capcom) reset its table to factory values when only the main copy held the ladder: Capcom keeps
    /// two backup copies of the 77-byte high-score block (here at 0xBBA and 0x1684) and the ladder must be in all three.
    /// </summary>
    [Fact]
    public void Capcom_competition_image_updates_both_backup_copies_of_the_table()
    {
        var map = TestData.Map("bbb109");
        var original = TestData.Nv("bbb109");
        var img = map.BuildCompetitionImage(original);
        Assert.True(img.Ok, img.Problem);
        var table = img.Bytes!.AsSpan(0xF0, 77).ToArray();
        Assert.NotEqual(original.AsSpan(0xF0, 77).ToArray(), table);                 // the ladder is in the table
        Assert.Equal(table, img.Bytes!.AsSpan(0xBBA, 77).ToArray());                 // ...and in both copies
        Assert.Equal(table, img.Bytes!.AsSpan(0x1684, 77).ToArray());
        var changed = Enumerable.Range(0, original.Length).Where(i => original[i] != img.Bytes![i]).ToList();
        Assert.All(changed, i => Assert.True(i is >= 0xF0 and < 0xF0 + 77 or >= 0xBBA and < 0xBBA + 77 or >= 0x1684 and < 0x1684 + 77, $"offset {i:X}"));

        // copies that cannot be found (e.g. already damaged) mean no competition image rather than a reset
        var damaged = (byte[])original.Clone();
        damaged[0xBBA] ^= 0xFF;
        damaged[0x1684] ^= 0xFF;
        Assert.False(map.BuildCompetitionImage(damaged).Ok);
    }

    /// <summary>
    /// The emulator self-test showed Street Fighter II restoring the player's own table from its two untouched backup
    /// copies: Gottlieb System 3 keeps the 48-byte table (initials and scores, 0xD0C) three times, 256 bytes apart.
    /// </summary>
    [Fact]
    public void System3_competition_image_updates_both_backup_copies_of_the_table()
    {
        var map = TestData.Map("sfight2");
        var original = File.ReadAllBytes(Path.Combine(TestData.FixtureDir, "..", "cabinet", "sfight2.nv"));
        var img = map.BuildCompetitionImage(original);
        Assert.True(img.Ok, img.Problem);
        var table = img.Bytes!.AsSpan(0xD0C, 48).ToArray();
        Assert.NotEqual(original.AsSpan(0xD0C, 48).ToArray(), table);
        Assert.Equal(table, img.Bytes!.AsSpan(0xD0C + 256, 48).ToArray());
        Assert.Equal(table, img.Bytes!.AsSpan(0xD0C + 512, 48).ToArray());

        var damaged = (byte[])original.Clone(); // a copy that cannot be found: no competition file rather than a reset
        damaged[0xD0C + 512 + 30] ^= 0xFF;
        Assert.Contains("backup copies", map.BuildCompetitionImage(damaged).Problem);
    }

    /// <summary>Dr. Dude and Whirlwind raised a laddered Champion in the emulator: it stays the player's own.</summary>
    [Fact]
    public void System11_champion_is_kept_and_the_ladder_fills_the_places_below()
    {
        var map = TestData.Map("whirl_l3");
        var original = TestData.Nv("whirl_l3");
        var img = map.BuildCompetitionImage(original);
        Assert.True(img.Ok, img.Problem);
        var before = HighScoreReader.Extract(map, original).Entries.Where(e => e.IsHighScore).ToList();
        var after = HighScoreReader.Extract(map, img.Bytes!).Entries.Where(e => e.IsHighScore).ToList();
        Assert.Equal("Champion", after[0].Label);
        Assert.Equal(before[0].Score, after[0].Score);
        Assert.Equal([40_000L, 30_000, 20_000, 10_000], after.Skip(1).Select(e => e.Score!.Value));
    }

    [Fact]
    public void Ladder_new_score_shows_up_as_exactly_one_new_entry()
    {
        var map = TestData.Map("afm_113b");
        var img = map.BuildCompetitionImage(TestData.Nv("afm_113b")).Bytes!;
        var after = (byte[])img.Clone();
        TestData.SetEntry(after, map, 0, "SKY", 1_000_000);
        var d = ScoreDiff.Compare(HighScoreReader.Extract(map, img).Entries, HighScoreReader.Extract(map, after).Entries);
        Assert.Equal(["SKY"], d.NewEntries.Select(e => e.Initials));
        Assert.False(d.SuspectedReset);
    }
}

public class CompetitionBlockerTests
{
    /// <summary>System 80B layouts whose per-score checksum is not confirmed stay readable but are not offered.</summary>
    [Fact]
    public void Unconfirmed_System80B_layouts_are_readable_but_not_offered_for_competitions()
    {
        var map = TestData.Map("robowars");
        Assert.StartsWith("gottlieb-system80b", map.Platform);
        Assert.Contains("Gottlieb System 80B", map.CompetitionBlocker);
        Assert.Equal(ExtractStatus.Ok, HighScoreReader.Extract(map, TestData.Nv("robowars")).Status);
        Assert.False(map.BuildCompetitionImage(TestData.Nv("robowars")).Ok);
        Assert.Null(TestData.Map("bbb109").CompetitionBlocker);
    }

    /// <summary>Hook and Star Wars reset a table whose top score was below their floor; the ladder goes below it.</summary>
    [Fact]
    public void Data_East_top_score_is_kept_and_the_ladder_fills_the_places_below()
    {
        var map = TestData.Map("tmnt_104");
        var original = TestData.Nv("tmnt_104");
        var img = map.BuildCompetitionImage(original);
        Assert.True(img.Ok, img.Problem);
        var before = HighScoreReader.Extract(map, original).Entries.Where(e => e.IsHighScore).ToList();
        var after = HighScoreReader.Extract(map, img.Bytes!).Entries.Where(e => e.IsHighScore).ToList();
        Assert.Equal(before[0].Score, after[0].Score);
        Assert.Equal(Enumerable.Range(1, after.Count - 1).Reverse().Select(i => i * 10_000L), after.Skip(1).Select(e => e.Score!.Value));
        Assert.Null(TestData.Map("hook_501").CompetitionBlocker); // once blocked by name
        Assert.Null(TestData.Map("stwr_107").CompetitionBlocker);
    }

    static int NibbleSum(byte[] nv, EntryDef e) =>
        e.Initials!.FileOffsets.Concat(e.Score!.FileOffsets).Sum(o => nv[o] & 0xF) & 0xF;

    /// <summary>
    /// Genesis (same layout as Hollywood Heat) rejected a ladder written without its per-score checksums at 242-246:
    /// the low-nibble sum of the entry's initials and score, mod 16 (derived from the cabinet's own before/after files).
    /// </summary>
    [Fact]
    public void System80B_competition_image_carries_the_per_score_nibble_checksums()
    {
        var map = TestData.Map("hlywoodh");
        Assert.Null(map.CompetitionBlocker);
        Assert.Null(TestData.Map("genesis").CompetitionBlocker);
        var original = TestData.Nv("hlywoodh");
        var main = map.HighScores.Where(e => e.Section == "high_scores").ToList();
        for (int i = 0; i < main.Count; i++) Assert.Equal(NibbleSum(original, main[i]), original[242 + i] & 0xF); // the rule holds on the sample

        var img = map.BuildCompetitionImage(original);
        Assert.True(img.Ok, img.Problem);
        for (int i = 0; i < main.Count; i++) Assert.Equal(NibbleSum(img.Bytes!, main[i]), img.Bytes![242 + i] & 0xF);
        Assert.Contains(Enumerable.Range(242, main.Count), i => img.Bytes![i] != original[i]); // the checksums did change

        // the top entry is also kept in the triplicate data (offsets 0, 59, 118): all three copies carry the ladder's top
        var top = main[0].Initials!.FileOffsets.Concat(main[0].Score!.FileOffsets).ToList();
        int start = top.Min(), len = top.Max() - start + 1;
        var topNibbles = img.Bytes!.Skip(start).Take(len).Select(b => b & 0xF).ToArray();
        var copies = Enumerable.Range(0, 177 - len).Where(o => img.Bytes!.Skip(o).Take(len).Select(b => b & 0xF).SequenceEqual(topNibbles)).ToList();
        Assert.Equal(3, copies.Count);
        Assert.Equal([59, 59], new[] { copies[1] - copies[0], copies[2] - copies[1] });

        var broken = (byte[])original.Clone();
        broken[242] ^= 0x01; // a file whose checksums do not follow the rule gets no image
        Assert.False(map.BuildCompetitionImage(broken).Ok);
    }
}
