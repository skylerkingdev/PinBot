using PinBot.Agent.Discovery;
using PinBot.Agent.Nvram;
using PinBot.Agent.Scoring;
using PinBot.Agent.Sessions;

namespace PinBot.Agent.Tests;

/// <summary>Gottlieb System 3: its first start in PinMAME leaves every setting at 0, and no game can be started (RomMap.NeverSetUp).</summary>
public sealed partial class GameTests
{
    static byte[] StreetFighter => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cabinet", "sfight2.nv"));

    /// <summary>As the ROM does: it goes on with copies that agree, else loads its factory settings and leaves the part it does not use.</summary>
    static byte[] System3Start(byte[]? nv)
    {
        nv ??= new byte[8238];
        if (Enumerable.Range(0xD00, 0x80).All(o => nv[o] == nv[o + 0x100] && nv[o] == nv[o + 0x200])) return nv;
        foreach (var copy in new[] { 0xD00, 0xE00, 0xF00 }) StreetFighter.AsSpan(0xD00, 0x80).CopyTo(nv.AsSpan(copy));
        return nv;
    }

    static Func<string, CancellationToken, Task<bool>> System3(Action? started = null) => (folder, _) =>
    {
        started?.Invoke();
        var nv = Path.Combine(folder, "nvram", "sfight2.nv");
        File.WriteAllBytes(nv, System3Start(File.Exists(nv) ? File.ReadAllBytes(nv) : null));
        return Task.FromResult(true);
    };

    [Fact]
    public void Every_System_3_map_has_its_settings_in_a_known_place()
    {
        var maps = Directory.GetFiles(Path.Combine(MemoryMaps.DefaultRoot, "maps", "gottlieb", "system3"), "*.map.json").Select(f => Path.GetFileName(f).Split('.')[0]).ToList();
        Assert.True(maps.Count >= 29);
        foreach (var map in maps.Select(TestData.Map))
        {
            var blank = new byte[8238];
            Assert.True(map.NeverSetUp(blank), map.MapFile);
            var seeded = map.ForNextStart(blank)!;
            Assert.False(map.NeverSetUp(seeded));
            Assert.Equal(blank, map.ForNextStart(seeded)); // what the ROM did not write is blanked again
        }
        var played = StreetFighter;
        Assert.False(TestData.Map("sfight2").NeverSetUp(played));
        Assert.Null(TestData.Map("sfight2").ForNextStart(played));
        Assert.False(TestData.Map("afm_113b").NeverSetUp(new byte[12288])); // another platform is never judged by this
        Assert.Null(TestData.Map("afm_113b").ForNextStart(new byte[12288]));
        // one score or one letter in one copy is enough to leave the file alone
        foreach (var at in new[] { 0xD0C, 0xE25, 0xF3D }) { var one = new byte[8238]; one[at] = 1; Assert.False(TestData.Map("sfight2").NeverSetUp(one)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // its table was opened by hand first: the friends' Wipe Out
    public async Task A_System_3_game_gets_its_factory_settings_and_competes(bool blankFile)
    {
        var r = new Rig(withScoreFile: false, rom: true, name: "sfight2", original: StreetFighter);
        if (blankFile)
        {
            File.WriteAllBytes(r.NvPath, new byte[8238]);
            r.Tables = [Inventory.Describe(r.Table, r.Inst, TestData.Maps, LocalState.Load())];
            // what an earlier PinBot decided about it
            var old = Directory.CreateDirectory(Path.Combine(r.Root, "journal", "old")).FullName;
            File.WriteAllText(Path.Combine(old, "entry.json"), System.Text.Json.JsonSerializer.Serialize(new { CompetitionId = "7", Rom = "sfight2", r.NvPath, State = "Refused", Problem = "no verified competition file" }));
            r.Restart();
            Assert.Equal(CompState.Refused, r.Entry.State);
        }
        r.Compete();
        Assert.True(r.Tables[0].Eligible, r.Tables[0].Problem);
        Assert.NotNull(r.Tables[0].Start);
        int starts = 0;
        r.StartRom = System3(() => starts++);
        for (int i = 0; i < 4; i++) { await r.Step(); await r.Watcher.RomsStarting; }

        Assert.Equal(3, starts);
        var map = TestData.Map("sfight2");
        Assert.Equal(CompState.Ready, r.Nvram.Owner(r.NvPath)?.State);
        Assert.Equal([50_000L, 40_000, 30_000, 20_000, 10_000], HighScoreReader.Extract(map, r.Live).Entries.Where(e => e.IsHighScore).Select(e => e.Score!.Value));
        Assert.Equal(StreetFighter[0xD3E..0xD80], r.Live[0xD3E..0xD80]); // its settings, balls per game among them
        Assert.Empty(r.Queued);
        Assert.Equal(blankFile ? 1 : 0, Directory.Exists(r.Nvram.KeptDir) ? Directory.GetFiles(r.Nvram.KeptDir).Length : 0);

        r.Skew += TimeSpan.FromHours(2);
        await r.Step();
        Assert.Equal(StreetFighter[0xD00..0xD80], r.Live[0xD00..0xD80]); // the factory file comes back
        for (int i = 0; i < 3; i++) { await r.Step(); await r.Watcher.RomsStarting; }
        Assert.Equal(3, starts);
    }

    [Fact]
    public async Task A_blank_file_that_is_in_use_or_gets_a_score_meanwhile_is_not_replaced()
    {
        var r = new Rig(withScoreFile: false, rom: true, name: "sfight2", original: StreetFighter);
        File.WriteAllBytes(r.NvPath, new byte[8238]);
        r.Tables = [Inventory.Describe(r.Table, r.Inst, TestData.Maps, LocalState.Load())];
        r.Restart();
        int starts = 0;
        r.StartRom = System3(() => starts++);
        async Task Steps() { for (int i = 0; i < 4; i++) { await r.Step(); await r.Watcher.RomsStarting; } }
        using (new FileStream(r.NvPath, FileMode.Open, FileAccess.Read, FileShare.Read)) await Steps();
        Assert.Equal(3, starts); // not over and over
        Assert.All(r.Live, b => Assert.Equal(0, b));

        var theirs = StreetFighter;
        TestData.SetEntry(theirs, TestData.Map("sfight2"), 0, "SKY", 123_456_780);
        r.StartRom = (folder, ct) => { File.WriteAllBytes(r.NvPath, theirs); return System3()(folder, ct); };
        r.Skew += TimeSpan.FromMinutes(61);
        await Steps();
        Assert.Equal(theirs, r.Live);
    }
}
