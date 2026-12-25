using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using static PinBot.Server.Tests.DiscordRequests;

namespace PinBot.Server.Tests;

/// <summary>/pinbot setup: one private card, a page for each part, and Back.</summary>
public class SetupCardTests
{
    static async Task OwnAsync(TestServer s, string cabinet, string user)
    {
        await using var conn = new NpgsqlConnection(s.ConnectionString);
        await conn.ExecuteAsync("UPDATE cabinet SET paired_by = @user, paired_by_name = @user WHERE id = @cabinet", new { user, cabinet });
    }

    static async Task<(int Type, JsonObject Data)> AnswerAsync(TestServer s, JsonObject press)
    {
        var r = await SendAsync(s, press);
        r.EnsureSuccessStatusCode();
        var json = (await r.Content.ReadFromJsonAsync<JsonObject>())!;
        return (json["type"]!.GetValue<int>(), json["data"]!.AsObject());
    }

    static bool HasBack(JsonObject data, string to = "setup:home") => data["components"]!.AsArray()[^1]!["components"]![0]!["custom_id"]!.GetValue<string>() == to;

    [Fact]
    public async Task The_card_says_how_things_stand_and_every_page_leads_back()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (id, _, _) = await s.PairCabinetAsync("Garage");
        var (curator, _, _) = await s.PairCabinetAsync("Curator PC");
        await OwnAsync(s, id, "u1");
        await OwnAsync(s, curator, "u5");

        var card = await AskAsync(s, Command("setup"));
        Assert.True(IsEphemeral(card));
        var (text, buttons) = Read(card);
        Assert.Equal("""
            **Your VPin, Garage**
            📚 Library: off on this server
            🔊 Volume: not set
            🖼️ Score display frame: off
            🎱 Visual Pinball: not known
            📤 Sharing: tables ask first, POVs ask first, fixes ask first
            """.Replace("\r\n", "\n"), text.Replace("\r\n", "\n"));
        Assert.Equal(["Volume", "Frame", "Visual Pinball", "Sharing", "Pair another VPin", "Help"], buttons.Select(b => b.Label));

        await AskAsync(s, Command("library", [Opt("curator", curator)], userId: "u9", permissions: Manager, command: "pinbot-admin"));
        buttons = Read(await AskAsync(s, Command("setup"))).Buttons;
        Assert.Equal("Library", buttons[0].Label);
        foreach (var (_, page) in buttons.Take(5))
        {
            var (type, data) = await AnswerAsync(s, Press(page));
            Assert.Equal(7, type); // the card itself changes
            Assert.True(HasBack(data));
            Read(data); // within Discord's limits
        }
        Assert.StartsWith("**Your VPin, Garage**", Read(await AskAsync(s, Press("setup:home"))).Text);

        // these two are private answers of their own: the card stays
        foreach (var own in new[] { "setup:help", "setup:pair" })
        {
            var (type, data) = await AnswerAsync(s, Press(own));
            Assert.Equal(4, type);
            Assert.True(IsEphemeral(data));
        }
        Assert.Equal("setup:help", (await AskAsync(s, Command("status")))["components"]![0]!["components"]![0]!["custom_id"]!.GetValue<string>());

        // what was changed shows on the card
        await AskAsync(s, Press("setup:follow", picked: "manual"));
        await AskAsync(s, Press("setup:share:pov", picked: "always"));
        await AskAsync(s, Press("setup:share:fix", picked: "nonsense"));
        await AskAsync(s, Form("setup:volume:all", "u1", ("level", "80")));
        var frame = await AskAsync(s, Press($"frame:on:{id}"));
        Assert.True(HasBack(frame));
        text = Read(await AskAsync(s, Command("setup"))).Text;
        Assert.Contains("Library: following, asks you first", text);
        Assert.Contains("Volume: 80", text);
        Assert.Contains("frame: being turned on", text);
        Assert.Contains("tables ask first, POVs always, fixes ask first", text);
        Assert.Equal("manual", Entries(await AskAsync(s, Press("setup:library")), "setup:follow").Single(e => e.Picked).Value);
        Assert.Empty(Entries(await AskAsync(s, Press("setup:library", "u5")), "setup:follow")); // the curator has nothing to follow

        // two VPins that differ are named
        var (second, _, _) = await s.PairCabinetAsync("Den");
        await OwnAsync(s, second, "u1");
        text = Read(await AskAsync(s, Command("setup"))).Text;
        Assert.StartsWith("**Your VPins**", text);
        Assert.Contains("Library: Den: not following · Garage: following, asks you first", text);
        Assert.DoesNotContain(Entries(await AskAsync(s, Press("setup:library")), "setup:follow"), e => e.Picked);
        Assert.Contains("can't be answered any more", Read(await AskAsync(s, Press("setup:gone"))).Text);
    }

    [Fact]
    public async Task Without_a_VPin_it_starts_with_pairing()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (text, buttons) = Read(await AskAsync(s, Command("setup", userId: "u7")));
        Assert.StartsWith("No VPin is linked to you yet", text);
        Assert.Equal(("Pair your VPin", "setup:pair"), buttons[0]);
        Assert.Contains("/pair/", Read(await AskAsync(s, Press("setup:pair", "u7"))).Text);
        foreach (var page in new[] { "setup:library", "setup:volume", "setup:frame", "setup:vpx", "setup:sharing" }) Read(await AskAsync(s, Press(page, "u7")));
    }

    [Fact]
    public async Task The_volume_is_typed_in_a_form()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (id, _, _) = await s.PairCabinetAsync("Garage");
        await OwnAsync(s, id, "u1");
        await AskAsync(s, Form("setup:volume:all", "u1", ("level", "70")));
        var (type, form) = await AnswerAsync(s, Press("setup:volume:all"));
        Assert.Equal(9, type);
        Assert.Equal("setup:volume:all", form["custom_id"]!.GetValue<string>());
        Assert.InRange(form["title"]!.GetValue<string>().Length, 1, 45);
        var field = Assert.Single(form["components"]!.AsArray())!;
        Assert.Equal((18, 4, "level", "70"), (field["type"]!.GetValue<int>(), field["component"]!["type"]!.GetValue<int>(),
            field["component"]!["custom_id"]!.GetValue<string>(), field["component"]!["value"]!.GetValue<string>()));
        (_, form) = await AnswerAsync(s, Press("setup:volume:one"));
        Assert.Equal(["table", "level"], form["components"]!.AsArray().Select(c => c!["component"]!["custom_id"]!.GetValue<string>()));

        Assert.Contains("own volume from now on", Read(await AskAsync(s, Press("setup:volume:off"))).Text);
        // a shared post that is gone: said on the card, with a way back
        var gone = await AskAsync(s, Press("tu:fixpost", picked: "12345"));
        Assert.Contains("can't be changed any more", Read(gone).Text);
        Assert.True(HasBack(gone, "setup:sharing"));
    }
}