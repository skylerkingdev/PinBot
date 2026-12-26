using PinBot.Contracts;
using PinBot.Server.Discord;
using static PinBot.Server.Tests.DiscordRequests;

namespace PinBot.Server.Tests;

public class GuestTests
{
    static async Task<(TestServer S, HttpClient Cab, long Comp)> SetupAsync()
    {
        var s = await TestServer.StartWithDiscordAsync();
        var (_, cab, _) = await s.PairCabinetAsync("VPin", TestServer.Table("afm_113b", "Attack from Mars"));
        await s.SetMembersAsync(("111", "Alex | [SKY]"), ("222", "JB | [JBJ]"));
        var comp = await s.StartCompetitionAsync("afm_113b");
        s.Clock.Advance(TimeSpan.FromHours(1));
        return (s, cab, comp.Id);
    }

    static Task<System.Text.Json.Nodes.JsonObject> Guest(TestServer s, string initials, string user = "222", string nick = "JB | [JBJ]", string? name = null) =>
        AskAsync(s, Command("guest", name is null ? [Opt("initials", initials)] : [Opt("initials", initials), Opt("name", name)], userId: user, nick: nick));

    /// <summary>A guest without Discord scores with their own initials, credited after the fact too; the host is pinged.</summary>
    [Fact]
    public async Task A_guest_scores_with_their_own_initials_and_the_host_hears_about_it()
    {
        var (s, cab, comp) = await SetupAsync();
        await using var _ = s;
        Assert.Equal(ResultStatus.Unattributed, Assert.Single(await TestServer.SubmitAsync(cab, s.Event(comp, "ABC", 5_000_000))).Status);

        await s.Service<LeaderboardPublisher>().RunOnceAsync(); // the card exists before the guest counts
        var reply = await Guest(s, "abc"); // the guest played first; JB adds them afterwards
        Assert.True(IsEphemeral(reply));
        Assert.Contains("count for **JB's guest ABC**", reply["content"]!.GetValue<string>());
        Assert.Contains("1 earlier score now counts", reply["content"]!.GetValue<string>());

        await using var conn = new Npgsql.NpgsqlConnection(s.ConnectionString);
        await conn.OpenAsync();
        var top = Assert.Single(await Competitions.LeaderboardAsync(conn, comp));
        Assert.Equal(("guest:222:ABC", "JB's guest ABC"), (top.DiscordUserId, top.DisplayName));

        await s.Service<LeaderboardPublisher>().RunOnceAsync();
        var lead = Assert.Single(s.Discord!.Messages.Values, m => m.Message["embeds"] is null).Message;
        Assert.StartsWith("👑 <@222>'s guest **ABC** takes the lead", lead["content"]!.GetValue<string>());
        Assert.Equal("222", lead["allowed_mentions"]!["users"]![0]!.GetValue<string>());

        // a named guest; the 24 hours run out and later games no longer count
        Assert.Contains("**Alex (JB's guest ABC)**", (await Guest(s, "ABC", name: "Alex"))["content"]!.GetValue<string>());
        s.Clock.Advance(TimeSpan.FromHours(25));
        var late = await s.StartCompetitionAsync("afm_113b"); // the first one has ended
        s.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(ResultStatus.Unattributed, Assert.Single(await TestServer.SubmitAsync(cab, s.Event(late.Id, "ABC", 10))).Status);
    }

    [Fact]
    public async Task Guest_initials_never_clash_with_a_member_or_another_hosts_guest()
    {
        var (s, _, _) = await SetupAsync();
        await using var _ = s;
        Assert.Contains("belong to **Alex**", (await Guest(s, "SKY"))["content"]!.GetValue<string>());
        Assert.Contains("your own initials", (await Guest(s, "JBJ"))["content"]!.GetValue<string>());
        await Guest(s, "ABC");
        Assert.Contains("in use by **JB's guest ABC**", (await Guest(s, "ABC", user: "111", nick: "Alex | [SKY]"))["content"]!.GetValue<string>());
        Assert.Contains("Until", (await Guest(s, "ABC"))["content"]!.GetValue<string>()); // the same host extends
    }

    /// <summary>
    /// A shared VPin needs no setup: initials nobody claims count under its owner's name, a member's own count for that
    /// member there too, and a guest who puts the initials in a nickname takes their score along.
    /// </summary>
    [Fact]
    public async Task Anyone_on_a_members_VPin_scores_under_the_owners_name_and_members_keep_their_own()
    {
        var (s, cab, comp) = await SetupAsync();
        await using var _ = s;
        Assert.Equal(1, await s.CountAsync("WITH u AS (UPDATE cabinet SET paired_by = '222', paired_by_name = 'JB | [JBJ]' RETURNING 1) SELECT count(*) FROM u"));
        var publisher = s.Service<LeaderboardPublisher>();
        await publisher.RunOnceAsync();
        string Card() => FakeDiscord.Body(Assert.Single(s.Discord!.Cards));
        List<System.Text.Json.Nodes.JsonObject> Notices() => s.Discord!.Messages.Values.Where(m => m.Message["embeds"] is null).Select(m => m.Message).ToList();

        var o = await TestServer.SubmitAsync(cab, s.Event(comp, "EWK", 300), s.Event(comp, "JBJ", 200), s.Event(comp, "SKY", 100));
        Assert.All(o, x => Assert.Equal(ResultStatus.Accepted, x.Status));
        Assert.Equal(["guest:222:EWK", "222", "111"], (await s.LeaderboardAsync(comp)).Select(r => r.DiscordUserId));
        await publisher.RunOnceAsync();
        Assert.Contains("🥇 **JB (EWK)**: 300", Card());
        Assert.Contains("🥈 **JB (JBJ)**: 200", Card());
        Assert.Contains("🥉 **Alex (SKY)**: 100", Card()); // playing on JB's VPin
        Assert.All(Notices(), n => Assert.Empty(n["allowed_mentions"]!["users"]!.AsArray())); // JB is not pinged for what happens at home

        // passed: the owner is told whose score it was
        await TestServer.SubmitAsync(cab, s.Event(comp, "SKY", 400));
        await publisher.RunOnceAsync();
        Assert.Contains("**Alex (SKY)** takes the lead", Notices()[^1]["content"]!.GetValue<string>());
        Assert.Contains("passing <@222> (EWK), <@222>.", Notices()[^1]["content"]!.GetValue<string>());

        // naming the guest from another member's account does not take the score away from JB's VPin
        await Guest(s, "EWK", user: "111", nick: "Alex | [SKY]", name: "Eve");
        Assert.Contains("guest:222:EWK", (await s.LeaderboardAsync(comp)).Select(r => r.DiscordUserId));

        // the guest joins Discord: the score is theirs
        s.Discord!.Members = [new("111", "Alex | [SKY]", false), new("222", "JB | [JBJ]", false), new("333", "Eve | [EWK]", false)];
        await s.Service<MemberSync>().RunOnceAsync();
        Assert.Equal(["111", "333", "222"], (await s.LeaderboardAsync(comp)).Select(r => r.DiscordUserId));
        await publisher.RunOnceAsync();
        Assert.Contains("🥈 **Eve (EWK)**: 300", Card());
    }

    /// <summary>Initials two members use count for nobody: the nickname sync tells both right away, once; others hear nothing.</summary>
    [Fact]
    public async Task Members_sharing_initials_are_told_privately_as_soon_as_the_sync_sees_it()
    {
        var (s, _, _) = await SetupAsync();
        await using var _ = s;
        s.Discord!.Members = [new("111", "Alex | [SKY,DUP]", false), new("222", "JB | [JBJ]", false), new("333", "Dan | [DUP]", false)];
        var sync = s.Service<MemberSync>();
        await sync.RunOnceAsync();
        await sync.RunOnceAsync(); // still clashing: not told again
        Assert.StartsWith("⚠️ Your tag **[DUP]** is also used by **Dan**", Assert.Single(s.Discord.DirectMessages("111")));
        Assert.Contains("is also used by **Alex**", Assert.Single(s.Discord.DirectMessages("333")));
        Assert.Empty(s.Discord.DirectMessages("222"));
    }
}

public class AdminCommandTests
{
    [Fact]
    public void Manager_settings_are_a_separate_command_Discord_shows_only_to_managers()
    {
        var commands = Interactions.CommandDefinitions();
        var admin = commands.Single(c => c!["name"]!.GetValue<string>() == "pinbot-admin")!;
        Assert.Equal("32", admin["default_member_permissions"]!.GetValue<string>()); // Manage Server
        var member = commands.Single(c => c!["name"]!.GetValue<string>() == "pinbot")!["options"]!.AsArray().Select(o => o!["name"]!.GetValue<string>());
        Assert.DoesNotContain("weekly", member);
        Assert.DoesNotContain("info-channel", member);
    }

    [Fact]
    public void Discord_lists_six_commands_for_members()
    {
        // every command and subcommand is a line of its own in Discord: a new part of a VPin's setup is a button on /pinbot setup
        var options = Interactions.CommandDefinitions().Single(c => c!["name"]!.GetValue<string>() == "pinbot")!["options"]!.AsArray();
        Assert.Equal(["start", "status", "games", "guest", "end", "setup"], options.Select(o => o!["name"]!.GetValue<string>()));
        Assert.All(options, o => Assert.Equal(1, o!["type"]!.GetValue<int>()));
    }

    /// <summary>Channels are set from Discord, apply to new competitions at once, and survive a restart.</summary>
    [Fact]
    public async Task Channels_are_set_from_Discord_and_kept()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        await s.PairCabinetAsync("VPin", TestServer.Table("afm_113b", "Attack from Mars"));
        Assert.Contains("Only server managers", (await AskAsync(s, Command("channels", [Opt("challenges", "chanNew")], command: "pinbot-admin")))["content"]!.GetValue<string>());

        var saved = await AskAsync(s, Command("channels", [Opt("challenges", "chanNew"), Opt("info", "chanI")], permissions: Manager, command: "pinbot-admin"));
        Assert.Contains("• Challenges: <#chanNew>", saved["content"]!.GetValue<string>());
        Assert.Contains("• Guide and new VPins: <#chanI>", saved["content"]!.GetValue<string>());

        await AskAsync(s, Command("start", [Opt("game", "afm_113b")]));
        await s.Service<LeaderboardPublisher>().RunOnceAsync();
        Assert.Equal("chanNew", Assert.Single(s.Discord!.Messages.Values, m => m.Message["embeds"] is not null && m.Channel != "chanI").Channel);

        var fresh = DiscordOptions.From(s.Service<Microsoft.Extensions.Configuration.IConfiguration>()); // what a restarted server starts from
        Assert.Equal("chan1", fresh.ChannelId);
        await using var conn = new Npgsql.NpgsqlConnection(s.ConnectionString);
        await conn.OpenAsync();
        await Settings.ApplyChannelsAsync(conn, fresh);
        Assert.Equal("chanNew", fresh.ChannelId);
    }
}
