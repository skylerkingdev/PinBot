using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PinBot.Contracts;
using PinBot.Server.Discord;
using static PinBot.Server.Tests.DiscordRequests;

namespace PinBot.Server.Tests;

public class InfoTests
{
    /// <summary>Pairs a cabinet the way a member does: Pair on /pinbot setup, then the agent redeems the line and reports its tables.</summary>
    static async Task PairFromDiscordAsync(TestServer s, string userId, string nick, string cabinet, params InventoryTable[] tables)
    {
        var reply = (await AskAsync(s, Press("setup:pair", userId, nick: nick)))["content"]!.GetValue<string>();
        var code = Regex.Match(reply, @"/pair/([A-Z0-9]{5}-[A-Z0-9]{5})").Groups[1].Value;
        var paired = await (await s.Client().PostAsJsonAsync($"{ApiV1.Prefix}/pair/redeem", new PairRedeemRequest(code, cabinet))).Content.ReadFromJsonAsync<PairRedeemResponse>();
        (await s.Client(paired!.Credential).PutAsJsonAsync($"{ApiV1.Prefix}/agent/inventory", new InventoryRequest(tables, "test"))).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_new_cabinet_is_announced_once_with_the_games_it_adds()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        await s.PairCabinetAsync("Mine", TestServer.Table("afm_113b", "Attack from Mars")); // paired by hand: never announced
        await PairFromDiscordAsync(s, "222", "Violet | [VW]", "GAMEROOM-PC",
            TestServer.Table("afm_113b", "Attack from Mars"), TestServer.Table("tz_94h", "Twilight Zone"), TestServer.Table("mm_109b", "Medieval Madness"));
        var info = s.Service<InfoPublisher>();
        await info.RunOnceAsync();
        await info.RunOnceAsync();

        // no info channel yet: announced in the one-off channel, once
        var (channel, message) = Assert.Single(s.Discord!.Messages.Values);
        Assert.Equal("chan1", channel);
        Assert.Equal("🎰 **Violet** connected a VPin (**GAMEROOM-PC**): **3** games ready for competitions, **2** of them new here: " +
                     "Medieval Madness, Twilight Zone. See them all with `/pinbot games`.", message["content"]!.GetValue<string>());
        Assert.Empty(message["allowed_mentions"]!["parse"]!.AsArray());
    }

    [Fact]
    public async Task A_public_address_that_stays_down_is_said_once_and_once_more_when_it_is_back()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var info = s.Service<InfoPublisher>();
        var upkeep = s.Service<UpkeepNotices>();
        bool up = true;
        int asked = 0;
        upkeep.Probe = (url, _) => { asked++; Assert.Equal("https://pinbot.example.ts.net", url); return Task.FromResult(up); };
        await info.RunOnceAsync();
        await info.RunOnceAsync();
        Assert.Equal(1, asked); // every few minutes, not at every pass
        Assert.Empty(s.Discord!.Notices);

        up = false; // a short outage (the NAS restarts) is not worth a word
        s.Clock.Advance(TimeSpan.FromMinutes(6));
        await info.RunOnceAsync();
        s.Clock.Advance(TimeSpan.FromMinutes(20));
        await info.RunOnceAsync();
        Assert.Empty(s.Discord.Notices);

        for (int i = 0; i < 4; i++) { s.Clock.Advance(TimeSpan.FromMinutes(6)); await info.RunOnceAsync(); }
        Assert.Contains("public address can't be reached", Assert.Single(s.Discord.Notices)); // once, however long it lasts

        up = true;
        for (int i = 0; i < 3; i++) { s.Clock.Advance(TimeSpan.FromMinutes(6)); await info.RunOnceAsync(); }
        Assert.Equal(2, s.Discord.Notices.Count);
        Assert.Contains("reachable again", s.Discord.Notices[1]);
    }

    [Fact]
    public async Task A_nightly_backup_that_stopped_is_said_once_and_once_more_when_it_works_again()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var info = s.Service<InfoPublisher>();
        var upkeep = s.Service<UpkeepNotices>();
        await info.RunOnceAsync(); // no updater here: nobody looked, nothing to say
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "pinbot-updater-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // what the updater notes every hour: when it looked, and the newest dump it saw
            void Note(DateTime seen, DateTime? newest) => File.WriteAllText(upkeep.UpdaterStatePath = Path.Combine(dir, "updater.json"),
                new JsonObject { ["installed"] = 1, ["backupSeenUtc"] = seen, ["backupNewestUtc"] = newest }.ToJsonString());
            var dumped = s.Clock.UtcNow.AddHours(-20);
            Note(s.Clock.UtcNow, dumped);
            await info.RunOnceAsync();
            Assert.Empty(s.Discord!.Notices);

            s.Clock.Advance(TimeSpan.FromHours(40)); // two nights without a new dump
            await info.RunOnceAsync(); // the updater's note is 40 hours old: an updater that stopped proves nothing
            Assert.Empty(s.Discord.Notices);
            Note(s.Clock.UtcNow, dumped);
            await info.RunOnceAsync();
            await info.RunOnceAsync();
            Assert.Contains("nightly database backup has stopped", Assert.Single(s.Discord.Notices));

            Note(s.Clock.UtcNow, s.Clock.UtcNow.AddHours(-1));
            await info.RunOnceAsync();
            await info.RunOnceAsync();
            Assert.Equal(2, s.Discord.Notices.Count);
            Assert.Contains("works again", s.Discord.Notices[1]);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task The_info_channel_gets_a_pinned_guide_kept_current()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        Assert.Contains("Only server managers", (await AskAsync(s, Command("channels", [Opt("info", "chanI")], command: "pinbot-admin")))["content"]!.GetValue<string>());
        Assert.Contains("<#chanI>", (await AskAsync(s, Command("channels", [Opt("info", "chanI")], permissions: Manager, command: "pinbot-admin")))["content"]!.GetValue<string>());

        var info = s.Service<InfoPublisher>();
        await info.RunOnceAsync();
        var (guideId, (channel, guide)) = Assert.Single(s.Discord!.Messages);
        Assert.Equal("chanI", channel);
        Assert.Equal([guideId], s.Discord.Pinned);
        Assert.Contains("Weekly competitions are off", FakeDiscord.Body(guide));

        await info.RunOnceAsync(); // unchanged: left alone
        Assert.Empty(s.Discord.Edits);

        // the weekly schedule is part of the guide: setting it edits the same message
        await AskAsync(s, Command("weekly", [Opt("enabled", true), Opt("day", "Monday"), Opt("time", "19:00"), Opt("timezone", "America/New_York")], permissions: Manager, command: "pinbot-admin"));
        await info.RunOnceAsync();
        Assert.Equal([guideId], s.Discord.Edits);
        Assert.Contains("every **Monday at 19:00** New York time", FakeDiscord.Body(s.Discord.Messages[guideId].Message));

        // Help on the card shows the same guide privately, pointing at the channel
        var help = await AskAsync(s, Press("setup:help"));
        Assert.True(IsEphemeral(help));
        Assert.Equal("Also pinned in <#chanI>.", help["content"]!.GetValue<string>());
        Assert.Equal("🎯 How PinBot works", help["embeds"]![0]!["title"]!.GetValue<string>());
        Assert.DoesNotContain("Share your setup", FakeDiscord.Body(s.Discord.Messages[guideId].Message));

        // sharing setups appears once an updates channel is set
        await AskAsync(s, Command("channels", [Opt("updates", "chanU")], permissions: Manager, command: "pinbot-admin"));
        await info.RunOnceAsync();
        var body = FakeDiscord.Body(s.Discord.Messages[guideId].Message);
        Assert.Contains("**Share your setup**", body);
        Assert.Contains("tables in <#chanU>", body);
        Assert.Contains("`/pinbot setup`, under **Sharing**", FakeDiscord.Body((await AskAsync(s, Press("setup:help")))));
    }
}
