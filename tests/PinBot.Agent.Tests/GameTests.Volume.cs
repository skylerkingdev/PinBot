using PinBot.Agent.Scoring;
using PinBot.Agent.Sync;
using PinBot.Contracts;

namespace PinBot.Agent.Tests;

/// <summary>/pinbot volume on the VPin: what is written, where, and when it waits.</summary>
public sealed partial class GameTests
{
    /// <summary>A server that hands out what the member asked for, until the VPin says it has noted it.</summary>
    sealed class VolumeServer : HttpMessageHandler
    {
        public int? Level;
        public List<VolumeChange> Changes = [];
        public bool Old;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = "[]";
            if (request.RequestUri!.AbsolutePath.EndsWith("/competitions"))
            {
                var taken = long.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["volume"]!);
                Changes.RemoveAll(c => c.Id <= taken);
                // the competitions this VPin knows stay as they are
                var comps = LocalState.Load().Competitions.Select(c => new AgentCompetition(long.Parse(c.Id), c.Rom, c.Table, [c.Rom], c.StartsUtc, c.EndsUtc, "active")).ToList();
                body = System.Text.Json.JsonSerializer.Serialize(new AgentCompetitionsResponse(DateTime.UtcNow, comps, Volume: Old ? null : new(Level, [.. Changes])),
                    System.Text.Json.JsonSerializerOptions.Web);
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    static VolumeServer Connect(Rig r)
    {
        var server = new VolumeServer();
        r.Sync = new AgentSync(new HttpClient(server) { BaseAddress = new Uri("http://pinbot.test/") }, r.Outbox);
        r.Restart();
        return server;
    }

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

        // the player turns it up on the table itself: that stays
        var louder = Afm.With(r.Live, 100)!;
        File.WriteAllBytes(r.NvPath, louder);
        await r.Watcher.StepAsync(default);
        r.Restart();
        await r.Step();
        await r.Step();
        Assert.Equal(louder, r.Live);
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
        Assert.False(r.Nvram.SetVolume("afm_113b", r.NvPath, 40, [])); // the journal alone is enough to wait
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
        Assert.False(nvram.SetVolume("afm_113b", r.NvPath, 40, []));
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
