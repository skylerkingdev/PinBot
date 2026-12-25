using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Contracts;
using PinBot.Server.Discord;
using static PinBot.Server.Tests.DiscordRequests;

namespace PinBot.Server.Tests;

/// <summary>/pinbot utils frame: whose VPins, what they are sent, and the one message when it is done.</summary>
public class FrameTests
{
    static (string Text, List<(string Label, string Id)> Buttons) Read(JsonObject data) => (data["content"]!.GetValue<string>(),
        (data["components"] as JsonArray ?? []).SelectMany(r => r!["components"]!.AsArray())
            .Select(b => (b!["label"]!.GetValue<string>(), b["custom_id"]!.GetValue<string>())).ToList());

    static async Task<(string Text, List<(string Label, string Id)> Buttons)> PressAsync(TestServer s, string id, string user)
    {
        var press = Command("utils frame", userId: user, type: 3);
        press["data"] = new JsonObject { ["custom_id"] = id };
        press["message"] = new JsonObject { ["id"] = "1" };
        return Read(await AskAsync(s, press));
    }

    static async Task<FrameWish?> WishAsync(HttpClient cab) => (await cab.GetFromJsonAsync<AgentCompetitionsResponse>($"{ApiV1.Prefix}/agent/competitions"))!.Frame;

    static async Task SayAsync(HttpClient cab, FrameReport? frame) => (await cab.PutAsJsonAsync($"{ApiV1.Prefix}/agent/inventory",
        new InventoryRequest([TestServer.Table("twenty4_150", "24 (Stern 2009)")], "test", Frame: frame))).EnsureSuccessStatusCode();

    [Fact]
    public async Task On_and_off_reach_the_VPin_and_are_told_once()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (id, cab, _) = await s.PairCabinetAsync("Garage");
        await using (var conn = new NpgsqlConnection(s.ConnectionString))
            await conn.ExecuteAsync("UPDATE cabinet SET paired_by = '222', paired_by_name = 'x' WHERE id = @id", new { id });
        var publisher = s.Service<TableUpdatePublisher>();

        Assert.Contains("No VPin is linked", Read(await AskAsync(s, Command("utils frame", userId: "333"))).Text);
        var (text, buttons) = Read(await AskAsync(s, Command("utils frame", userId: "222")));
        Assert.Contains("**Garage**: off.", text);
        Assert.Equal(("On", $"frame:on:{id}"), Assert.Single(buttons));
        Assert.Null(await WishAsync(cab));
        await PressAsync(s, $"frame:on:{id}", "333"); // not theirs
        Assert.Null(await WishAsync(cab));

        var asked = await PressAsync(s, $"frame:on:{id}", "222");
        Assert.Contains("⏳ **Garage**: turned on when no table is running", asked.Text);
        Assert.Equal("Off", Assert.Single(asked.Buttons).Label);
        var on = (await WishAsync(cab))!;
        Assert.True(on.On);
        await PressAsync(s, $"frame:on:{id}", "222"); // twice is once
        Assert.Equal(on, await WishAsync(cab));

        await SayAsync(cab, new(on.Id - 1, "off")); // about an earlier press
        await publisher.RunOnceAsync(default);
        Assert.Empty(s.Discord!.DirectMessages("222"));
        await SayAsync(cab, new(on.Id, "on"));
        await publisher.RunOnceAsync(default);
        await SayAsync(cab, new(on.Id, "on"));
        await publisher.RunOnceAsync(default);
        Assert.Contains("now has a frame", Assert.Single(s.Discord.DirectMessages("222")));
        Assert.Contains("✅ **Garage**: on.", Read(await AskAsync(s, Command("utils frame", userId: "222"))).Text);

        await PressAsync(s, $"frame:off:{id}", "222");
        var off = (await WishAsync(cab))!;
        Assert.False(off.On);
        Assert.True(off.Id > on.Id);
        await SayAsync(cab, new(off.Id, "a file is in use"));
        await publisher.RunOnceAsync(default);
        Assert.Contains("not turned off, because a file is in use", s.Discord.DirectMessages("222").Last());
        // a frame of their own: asked, in the DM too, and each answer counts once
        await PressAsync(s, $"frame:on:{id}", "222");
        await SayAsync(cab, new((await WishAsync(cab))!.Id, FrameReport.Own));
        await publisher.RunOnceAsync(default);
        Assert.Contains("already has a frame", s.Discord.DirectMessages("222").Last());
        var ask = Read(await AskAsync(s, Command("utils frame", userId: "222")));
        Assert.Equal([("Use PinBot's frame", $"frame:replace:{id}"), ("Keep mine", $"frame:keep:{id}")], ask.Buttons);
        int told = s.Discord.DirectMessages("222").Count();
        Assert.Contains("**Garage**: off.", (await PressAsync(s, $"frame:keep:{id}", "222")).Text);
        Assert.Equal((false, false), ((await WishAsync(cab))!.On, (await WishAsync(cab))!.Replace));
        Assert.Contains("**Garage**: off.", (await PressAsync(s, $"frame:replace:{id}", "222")).Text); // an old message's button
        await publisher.RunOnceAsync(default);
        Assert.Equal(told, s.Discord.DirectMessages("222").Count()); // nothing changed, nothing to tell
        await PressAsync(s, $"frame:on:{id}", "222");
        await SayAsync(cab, new((await WishAsync(cab))!.Id, FrameReport.Own));
        Assert.Contains("⏳", (await PressAsync(s, $"frame:replace:{id}", "222")).Text);
        Assert.Equal((true, true), ((await WishAsync(cab))!.On, (await WishAsync(cab))!.Replace));
        await SayAsync(cab, new((await WishAsync(cab))!.Id, "a file is in use"));
        Assert.Equal(["On", "Off"], Read(await AskAsync(s, Command("utils frame", userId: "222"))).Buttons.Select(b => b.Label)); // either can be tried again
    }
}
