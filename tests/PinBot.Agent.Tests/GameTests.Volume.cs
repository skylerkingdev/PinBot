using System.Net.Http.Json;
using PinBot.Agent.Scoring;
using PinBot.Agent.Sync;
using PinBot.Contracts;

namespace PinBot.Agent.Tests;

/// <summary>/pinbot setup (Volume) on the VPin: what is written, where, and when it waits.</summary>
public sealed partial class GameTests
{
    /// <summary>A server that hands out what the member asked for, until the VPin says it has noted it.</summary>
    sealed class VolumeServer : HttpMessageHandler
    {
        public int? Level;
        public List<VolumeChange> Changes = [];
        public bool Old;
        public FrameWish? Frame;
        public List<FrameReport?> Frames = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/inventory")) Frames.Add((await request.Content!.ReadFromJsonAsync<InventoryRequest>(ct))!.Frame);
            string body = "[]";
            if (request.RequestUri!.AbsolutePath.EndsWith("/competitions"))
            {
                var taken = long.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["volume"]!);
                Changes.RemoveAll(c => c.Id <= taken);
                // the competitions this VPin knows stay as they are
                var comps = LocalState.Load().Competitions.Select(c => new AgentCompetition(long.Parse(c.Id), c.Rom, c.Table, [c.Rom], c.StartsUtc, c.EndsUtc, "active")).ToList();
                body = System.Text.Json.JsonSerializer.Serialize(new AgentCompetitionsResponse(DateTime.UtcNow, comps, Volume: Old ? null : new(Level, [.. Changes]), Frame: Frame),
                    System.Text.Json.JsonSerializerOptions.Web);
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    static VolumeServer Connect(Rig r)
    {
        var server = new VolumeServer();
        LocalState.Update(s => { s.Server = new("http://pinbot.test", "cab-1", "credential"); });
        StartAgain(r, server);
        return server;
    }

    /// <summary>PinBot starts again: nothing it had in memory is left, only what is on disk.</summary>
    static void StartAgain(Rig r, VolumeServer server)
    {
        r.Sync = new AgentSync(new HttpClient(server) { BaseAddress = new Uri("http://pinbot.test/") }, r.Outbox);
        r.Restart();
    }

    /// <summary>The server is asked at the end of a step and what it said is done in the next.</summary>
    static async Task AskAndDo(Rig r, VolumeServer server) { StartAgain(r, server); await r.Step(); await r.Step(); }

    static readonly VolumePlace Afm = TestData.Maps.Volume("afm_113b")!;
    static string[] Copies(Rig r) => Directory.Exists(r.Nvram.KeptDir) ? Directory.GetFiles(r.Nvram.KeptDir) : [];

    /// <summary>One ROM of each place in the list that was used on real cabinets before (found apart from the maps).</summary>
    [Theory]
    [InlineData(31, "7300 gi_l4 7303 pz_l3 7304 hurr_l2 7312 taf_l4 7317 fh_l2 7324 taf_l7 7325 tom_13 7329 sttng_l7 7330 jm_12r 7333 nbaf_23 7334 fh_906h 7336 br_l4 7344 tafg_lx3 " +
                    "7365 mb_10 7369 dm_h6 7375 mb_106b 7384 ww_lh6 7396 cftbl_l4 7414 bop_l8 7428 ngg_13 7445 cc_13 7450 wd_12 7460 afm_11 7469 wcs_l2 7470 nf_23x 7485 mm_05 7500 afm_113b " +
                    "7505 sc_091 7506 drac_l1 7510 cp_16 7514 ts_lx5 7517 mm_10 7520 corv_21 7521 i500_11r 7525 mm_109c 7535 ss_01 7539 corv_lx2 7554 tz_l4 7561 tz_92 7569 ss_12 7571 ss_15 " +
                    "7584 totan_14 7587 tz_94h 7595 ss_03 7603 ij_l7 7615 cv_14 7624 ij_p2 7631 cv_20h")]
    [InlineData(63, "66052 mtl_180h 66120 acd_170h 66124 twenty4_150 66128 trn_174h")]
    public void The_maps_say_where_the_volume_is(int max, string places)
    {
        foreach (var pair in places.Split(' ').Chunk(2))
        {
            var place = TestData.Maps.Volume(pair[1]);
            Assert.True(place is not null, pair[1]);
            Assert.Equal((int.Parse(pair[0]), max, max == 31 ? 16 : 8), (place.At, place.Max, place.Check.Bits));
        }
        Assert.Null(TestData.Maps.Volume("bk2k_l4")); // a knob on the real machine
        Assert.Null(TestData.Maps.Volume("no_such_rom"));
    }

    [Theory]
    [InlineData("\"start\": 7500", "\"start\": \"0x9999\"")] // outside the file
    [InlineData("\"max\": 31", "\"max\": \"loud\"")]
    [InlineData("\"start\": 7500", "\"start\": 7501")] // not where its check value is
    public void A_volume_entry_that_makes_no_sense_costs_the_volume_and_not_the_map(string was, string now)
    {
        var root = TestData.TempDir();
        var rel = TestData.Map("afm_113b").MapFile;
        foreach (var f in Directory.GetFiles(Path.Combine(MemoryMaps.DefaultRoot, "platforms")).Append(Path.Combine(MemoryMaps.DefaultRoot, "index.json")).Append(Path.Combine(MemoryMaps.DefaultRoot, rel)))
        {
            var to = Path.Combine(root, Path.GetRelativePath(MemoryMaps.DefaultRoot, f));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(f, to);
        }
        Assert.NotNull(new MemoryMaps(root).Volume("afm_113b"));
        var map = Path.Combine(root, rel);
        var text = File.ReadAllText(map);
        int at = text.IndexOf("\"volume\"", StringComparison.Ordinal), end = text.IndexOf('}', at);
        Assert.Contains(was, text[at..end]);
        File.WriteAllText(map, text[..at] + text[at..end].Replace(was, now) + text[end..]);
        Assert.Null(new MemoryMaps(root).Volume("afm_113b"));
        Assert.NotNull(new MemoryMaps(root).TryLoad("afm_113b", out _));
    }

    [Theory]
    [InlineData("afm_113b")]
    [InlineData("cv_20h")]
    [InlineData("tz_92")]
    [InlineData("acd_170h")]
    [InlineData("avs_170c")]
    public void Only_the_volume_and_its_check_value_change(string rom)
    {
        var place = TestData.Maps.Volume(rom)!;
        var nv = TestData.Nv(rom);
        Assert.NotNull(place.Read(nv));
        foreach (var (percent, level) in new[] { (0, 0), (100, place.Max), (50, (place.Max + 1) / 2) })
        {
            var changed = place.With(nv, percent) ?? nv;
            Assert.Equal(level, place.Read(changed));
            Assert.All(Enumerable.Range(0, nv.Length).Where(i => nv[i] != changed[i]), i => Assert.InRange(i, place.At, place.Check.StoredBytes.Max()));
            Assert.Null(place.With(changed, percent)); // nothing left to do
        }
        nv[place.Check.StoredAt] ^= 0x55; // not a valid volume: nothing is read or written there
        Assert.Null(place.With(nv, 40));
        Assert.Null(place.With(nv[..place.At], 40));
    }

    [Fact]
    public async Task The_tables_here_are_set_once_and_the_file_as_it_was_is_kept()
    {
        var r = new Rig();
        var server = Connect(r);
        Assert.True(Assert.Single(AgentSync.Inventory(r.Tables)).Volume);
        server.Level = 40;
        server.Changes = [new(5, null, 40)];
        r.Open(1);
        await r.Step();
        r.Close(1);
        await r.Step(); // the quiet period after a VPX closed
        Assert.Equal(r.Original, r.Live);
        r.Skew += TimeSpan.FromMinutes(5);
        await r.Step(); // the server is asked at the end of this step
        await r.Step();
        Assert.Equal(12, Afm.Read(r.Live)); // 40% of 31
        Assert.Equal(r.Original, File.ReadAllBytes(Assert.Single(Copies(r))));
        Assert.Empty(LocalState.Load().VolumesToSet);
        Assert.Equal(5, r.Sync!.VolumeTaken);

        r.Watcher.ScoreFileChanged(r.NvPath); // not a game
        Assert.Equal(0, await r.Step());
        Assert.Empty(r.Queued);

        // the player turns it up on the table itself: that stays, also when PinBot starts again before the server heard
        // that the change was noted, and sends it once more
        var louder = Afm.With(r.Live, 100)!;
        File.WriteAllBytes(r.NvPath, louder);
        Assert.Single(server.Changes);
        StartAgain(r, server);
        await r.Step();
        await r.Step();
        Assert.Equal(louder, r.Live);
        await r.Sync!.PullCompetitionsAsync(r.Tables);
        Assert.Empty(server.Changes); // now it heard
    }

    [Fact]
    public async Task A_table_in_a_competition_gets_its_volume_when_the_players_own_file_is_back()
    {
        var r = new Rig();
        r.Compete();
        await r.Step();
        Assert.True(r.HoldsCompetitionFile);
        var competition = r.Live;
        LocalState.Update(s => { s.VolumesToSet[r.NvPath] = 40; });
        r.Restart(); // also when PinBot starts again meanwhile
        await r.Step();
        await r.Step();
        Assert.Equal(competition, r.Live);
        Assert.Equal(Nvram.VolumeResult.Waits, r.Nvram.SetVolume("afm_113b", r.NvPath, 40, [])); // the journal alone is enough to wait
        r.Skew += TimeSpan.FromHours(2);
        await r.Step();
        Assert.Equal(Afm.With(r.Original, 40), r.Live);
        Assert.Equal(Nvram.CompState.Restored, r.Entry.State);
    }

    [Fact]
    public async Task A_competition_that_is_still_to_begin_is_waited_for_too()
    {
        var r = new Rig();
        LocalState.Update(s =>
        {
            s.Competitions.Add(new("7", "afm_113b", r.NvPath, "Attack from Mars", r.Now.AddMinutes(10), r.Now.AddHours(1)));
            s.VolumesToSet[r.NvPath] = 40;
        });
        await r.Step();
        Assert.Equal(r.Original, r.Live);
    }

    [Fact]
    public async Task Off_cancels_what_still_waits_on_the_server_and_on_the_VPin()
    {
        var r = new Rig();
        var server = Connect(r);
        server.Changes = [new(1, "Attack from Mars", 40), new(2, null, null)]; // not noted yet
        await AskAndDo(r, server);
        Assert.Equal(r.Original, r.Live);
        Assert.Equal(2, LocalState.Load().Server!.VolumeTaken);

        r.Compete(); // noted, and waiting for a competition
        await r.Step();
        server.Changes = [new(3, null, 40)];
        await AskAndDo(r, server);
        Assert.Equal(40, Assert.Single(LocalState.Load().VolumesToSet).Value);
        server.Changes = [new(4, null, null)];
        await AskAndDo(r, server);
        Assert.Empty(LocalState.Load().VolumesToSet);
        r.Skew += TimeSpan.FromHours(2);
        await r.Step();
        Assert.Equal(r.Original, r.Live);
    }

    [Fact]
    public async Task A_newer_level_takes_the_place_of_one_that_waits()
    {
        var r = new Rig();
        var server = Connect(r);
        r.Compete();
        await r.Step();
        server.Changes = [new(1, "Attack from Mars ", 40)]; // the server trims names, a file's may end in a space
        await AskAndDo(r, server);
        Assert.Equal(40, Assert.Single(LocalState.Load().VolumesToSet).Value);
        server.Changes = [new(2, null, 70)];
        await AskAndDo(r, server);
        r.Skew += TimeSpan.FromHours(2);
        await r.Step();
        Assert.Equal(Afm.With(r.Original, 70), r.Live);
    }

    [Fact]
    public async Task An_answer_for_the_pairing_before_is_not_noted()
    {
        var r = new Rig();
        var server = Connect(r);
        server.Level = 40;
        server.Changes = [new(1, null, 40)];
        LocalState.Update(s => { s.Server = new("http://other.test", "cab-2", "another"); });
        await r.Step();
        await r.Step();
        Assert.Equal(r.Original, r.Live);
        var state = LocalState.Load();
        Assert.Equal((null, 0, 0L), (state.Volume, state.VolumesToSet.Count, state.Server!.VolumeTaken));
    }

    [Fact]
    public async Task A_read_only_file_is_left_alone_and_leaves_no_copies()
    {
        var r = new Rig();
        LocalState.Update(s => { s.VolumesToSet[r.NvPath] = 40; });
        File.SetAttributes(r.NvPath, FileAttributes.ReadOnly);
        await r.Step();
        Assert.Empty(LocalState.Load().VolumesToSet); // an old level must not come back months later
        File.SetAttributes(r.NvPath, FileAttributes.Normal);
        r.Restart();
        await r.Step();
        Assert.Equal(r.Original, r.Live);
        Assert.Empty(Copies(r));
        Assert.Equal([r.NvPath], Directory.GetFiles(r.NvDir));
    }

    [Theory]
    [InlineData(FileShare.None)]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.ReadWrite)] // read and written, but not renamed over
    public async Task A_file_another_program_has_open_is_tried_again_by_the_clock(FileShare share)
    {
        var r = new Rig();
        LocalState.Update(s => { s.VolumesToSet[r.NvPath] = 40; });
        using (new FileStream(r.NvPath, FileMode.Open, FileAccess.Read, share)) await r.Step();
        Assert.Equal(r.Original, r.Live);
        Assert.Empty(Copies(r));
        await r.Watcher.StepAsync(default);
        Assert.Equal(r.Original, r.Live); // not at every look
        r.Skew += TimeSpan.FromSeconds(61);
        await r.Watcher.StepAsync(default);
        Assert.Equal(Afm.With(r.Original, 40), r.Live);
    }

    [Fact]
    public async Task A_folder_that_is_away_for_a_moment_is_tried_again_by_the_clock()
    {
        var r = new Rig();
        LocalState.Update(s => { s.VolumesToSet[r.NvPath] = 40; });
        Directory.Move(r.NvDir, r.NvDir + "-away");
        await r.Step();
        Directory.Move(r.NvDir + "-away", r.NvDir);
        r.Skew += TimeSpan.FromSeconds(61);
        await r.Watcher.StepAsync(default);
        Assert.Equal(Afm.With(r.Original, 40), r.Live);
    }

    [Fact]
    public async Task A_table_that_is_gone_is_not_waited_for()
    {
        var r = new Rig();
        LocalState.Update(s => { s.VolumesToSet[Path.Combine(r.NvDir, "gone.nv")] = 40; });
        await r.Step();
        Assert.Empty(LocalState.Load().VolumesToSet);
    }

    [Fact]
    public void A_new_file_that_does_not_read_back_as_written_is_not_used()
    {
        var r = new Rig();
        var nvram = new Nvram.NvramCoordinator(Path.Combine(r.Root, "journal"), TestData.Maps, _ => true, () => r.Now)
        {
            FaultInjection = _ => File.WriteAllBytes(Directory.GetFiles(r.NvDir, "*.pinbot-tmp").Single(), [1, 2, 3]),
        };
        Assert.Equal(Nvram.VolumeResult.Retry, nvram.SetVolume("afm_113b", r.NvPath, 40, []));
        Assert.Equal(r.Original, r.Live);
        Assert.Equal([r.NvPath], Directory.GetFiles(r.NvDir));
        Assert.Empty(Copies(r));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_VPX_that_starts_or_a_save_in_the_instant_before_the_move_leaves_the_file_alone(bool vpx)
    {
        var r = new Rig();
        bool open = false;
        byte[] saved = Afm.With(r.Original, 90)!;
        var nvram = new Nvram.NvramCoordinator(Path.Combine(r.Root, "journal"), TestData.Maps, _ => !open, () => r.Now)
        {
            FaultInjection = _ => { if (vpx) open = true; else File.WriteAllBytes(r.NvPath, saved); },
        };
        Assert.Equal(vpx ? Nvram.VolumeResult.Waits : Nvram.VolumeResult.Retry, nvram.SetVolume("afm_113b", r.NvPath, 40, []));
        Assert.Equal(vpx ? r.Original : saved, r.Live);
        Assert.Equal([r.NvPath], Directory.GetFiles(r.NvDir));
        Assert.Empty(Copies(r));
    }

    [Fact]
    public async Task A_new_table_gets_the_volume_for_new_tables_and_off_leaves_it_as_its_ROM_made_it()
    {
        async Task<byte[]> Prepared(int? level, int? once)
        {
            var r = new Rig(withScoreFile: false, rom: true) { StartRom = null! };
            r.StartRom = (folder, _) => { Leave(folder, r.Original); return Task.FromResult(true); };
            var server = Connect(r);
            server.Level = level;
            if (once is { } o) server.Changes = [new(1, "attack from mars", o), new(2, "another table", 1)];
            LocalState.Update(s => { s.VolumesToSet.Clear(); });
            await r.Step();
            await r.Watcher.RomsStarting;
            await r.Step();
            await r.Step();
            Assert.Empty(Copies(r)); // it was made so: nothing of the player's was changed
            Assert.Empty(LocalState.Load().VolumesToSet);
            return r.Live;
        }
        var original = TestData.Nv("afm_113b");
        Assert.Equal(Afm.With(original, 40), await Prepared(40, null));
        Assert.Equal(Afm.With(original, 90), await Prepared(40, 90));
        Assert.Equal(original, await Prepared(null, null));
    }

    [Fact]
    public async Task A_server_without_the_command_changes_nothing()
    {
        var r = new Rig();
        LocalState.Update(s => { s.Volume = 40; });
        Connect(r).Old = true;
        await r.Step();
        await r.Step();
        Assert.Equal(r.Original, r.Live);
        Assert.Equal(40, LocalState.Load().Volume);
    }
}
