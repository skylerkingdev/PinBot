using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using PinBot.Contracts;
using PinBot.Server.Discord;
using static PinBot.Server.Tests.DiscordRequests;

namespace PinBot.Server.Tests;

public class DiscordInteractionTests
{
    static async Task<TestServer> SetupAsync()
    {
        var s = await TestServer.StartWithDiscordAsync();
        await s.PairCabinetAsync("VPin", TestServer.Table("afm_113b", "Attack from Mars (Bally 1995)"), TestServer.Table("tz_94h", "Twilight Zone (Bally 1993)"));
        return s;
    }

    [Fact]
    public async Task Ping_is_answered_and_unsigned_tampered_or_stale_requests_are_refused()
    {
        await using var s = await SetupAsync();
        var ping = new JsonObject { ["type"] = 1 };
        var ok = await SendAsync(s, ping);
        Assert.Equal(1, (await ok.Content.ReadFromJsonAsync<JsonObject>())!["type"]!.GetValue<int>());

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(s, Command("status"), tamper: true)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(s, Command("status"), signedAt: s.Clock.UtcNow.AddMinutes(-10))).StatusCode);
        var unsigned = await s.Client().PostAsync("/api/v1/discord/interactions", new StringContent("{\"type\":1}"));
        Assert.Equal(HttpStatusCode.Unauthorized, unsigned.StatusCode);

        var other = await AskAsync(s, Command("status", guild: "someone-elses-server"));
        Assert.Contains("not set up", other["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task Any_member_starts_a_competition_and_the_leaderboard_is_posted_once()
    {
        await using var s = await SetupAsync();
        var reply = await AskAsync(s, Command("start", [Opt("game", "afm_113b"), Opt("length", 72)], userId: "u7", nick: "Avery | [AVK]"));
        Assert.False(IsEphemeral(reply)); // started from another channel: announced there
        Assert.Contains("**Avery** started **Attack from Mars (Bally 1995)**", reply["content"]!.GetValue<string>());

        var publisher = s.Service<LeaderboardPublisher>();
        await publisher.RunOnceAsync();
        var (channel, message) = Assert.Single(s.Discord!.Messages.Values);
        Assert.Equal("chan1", channel);
        Assert.Contains("Attack from Mars", message["embeds"]![0]!["title"]!.GetValue<string>());
        Assert.Contains("No scores yet", FakeDiscord.Body(message));
        Assert.Empty(message["allowed_mentions"]!["parse"]!.AsArray());

        await publisher.RunOnceAsync(); // nothing changed: no edit
        Assert.Empty(s.Discord.Edits);

        var clash = await AskAsync(s, Command("start", [Opt("game", "afm_113b")], userId: "u8"));
        Assert.True(IsEphemeral(clash));
        Assert.Contains("already has competition", clash["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_challenge_started_at_the_VPin_is_its_members_own_and_the_VPin_gets_the_standings()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        InventoryTable afm = TestServer.Table("afm_113b", "Attack from Mars (Bally 1995)"), tz = TestServer.Table("tz_94h", "Twilight Zone (Bally 1993)");
        var (mine, me, _) = await s.PairCabinetAsync("Den", afm, tz, TestServer.Table("mm_109c", "Medieval Madness (Williams 1997)"));
        var (theirs, friend, _) = await s.PairCabinetAsync("Attic", afm, tz);
        async Task<ChallengeAnswer> Start(HttpClient who, string rom, int hours = 24, bool anyway = false) =>
            (await (await who.PostAsJsonAsync($"{ApiV1.Prefix}/agent/challenges", new ChallengeRequest(rom, hours, anyway))).Content.ReadFromJsonAsync<ChallengeAnswer>())!;
        async Task<ChallengeAnswer> End(HttpClient who, long id) =>
            (await (await who.PostAsJsonAsync($"{ApiV1.Prefix}/agent/challenges/{id}/end", new { })).Content.ReadFromJsonAsync<ChallengeAnswer>())!;
        async Task<List<AgentCompetition>> Running(HttpClient who) =>
            (await who.GetFromJsonAsync<AgentCompetitionsResponse>($"{ApiV1.Prefix}/agent/competitions"))!.Competitions.ToList();

        // a VPin paired without Discord belongs to nobody the challenge could be from
        Assert.Contains("Pair it again", (await Start(me, "afm_113b")).Message);
        await using (var conn = await s.Service<Db>().OpenAsync())
            await Dapper.SqlMapper.ExecuteAsync(conn, "UPDATE cabinet SET paired_by = CASE id WHEN @mine THEN 'u1' ELSE 'u2' END, paired_by_name = CASE id WHEN @mine THEN 'Avery | [AVK]' ELSE 'Bob [BOB]' END", new { mine });
        await s.SetMembersAsync(("u1", "Avery | [AVK,TLK]"), ("u2", "Bob [BOB]"));

        Assert.False((await Start(me, "afm_113b", hours: 5)).Ok);
        Assert.False((await Start(friend, "mm_109c")).Ok); // not on that VPin
        var ask = await Start(me, "mm_109c");
        Assert.Equal((false, true, "Only [AVK,TLK] has Medieval Madness (Williams 1997), so nobody else can play it. Start anyway?"), (ask.Ok, ask.Ask, ask.Message));
        Assert.True((await Start(me, "AFM_113b")).Ok);
        Assert.Contains("already has a competition running", (await Start(friend, "afm_113b")).Message);
        Assert.True((await Start(me, "mm_109c", anyway: true)).Ok);
        Assert.Contains("already have 2", (await Start(me, "tz_94h")).Message);

        var publisher = s.Service<LeaderboardPublisher>();
        await publisher.RunOnceAsync();
        Assert.Equal(2, s.Discord!.Messages.Count); // the same card as one started in Discord

        var id = (await Running(me)).Single(c => c.Title.StartsWith("Attack")).Id;
        s.Clock.Advance(TimeSpan.FromMinutes(5));
        await TestServer.SubmitAsync(friend, s.Event(id, "BOB", 900));
        await TestServer.SubmitAsync(me, s.Event(id, "AVK", 500), s.Event(id, "TLK", 400)); // two people on Avery's VPin
        var here = (await Running(me)).Single(c => c.Id == id).Standings!;
        Assert.Equal((false, true, 3, new Standing(2, "Avery (AVK)", 500, true)), (here.Weekly, here.Mine, here.Players, here.Me));
        Assert.Equal([new Standing(1, "Bob (BOB)", 900), new Standing(2, "Avery (AVK)", 500, true), new Standing(3, "Avery (TLK)", 400, true)], here.Top);
        var there = Assert.Single(await Running(friend)).Standings!;
        Assert.Equal((false, new Standing(1, "Bob (BOB)", 900, true)), (there.Mine, there.Me));

        // someone whose name PinBot no longer knows goes by their initials, never by their Discord id
        await s.SetMembersAsync(("u1", "Avery | [AVK]"));
        Assert.Equal(new Standing(1, "BOB", 900), (await Running(me)).Single(c => c.Id == id).Standings!.Top[0]);

        Assert.Contains("Only the member who started it", (await End(friend, id)).Message);
        Assert.True((await End(me, id)).Ok);
        Assert.Contains("not running", (await End(me, id)).Message);
        Assert.StartsWith("⏹ **Avery** ended **Attack from Mars (Bally 1995)** early. Games already finished still count;",
            Assert.Single(s.Discord.Notices, n => n.StartsWith("⏹"))); // the channel is told once, as after /pinbot end
        Assert.NotEqual("active", (await Running(me)).Single(c => c.Id == id).Status);

        // paired before pairing went through Discord: the owner is the member with the most scores there, as elsewhere
        await using (var conn = await s.Service<Db>().OpenAsync())
            await Dapper.SqlMapper.ExecuteAsync(conn, "UPDATE cabinet SET paired_by = NULL, paired_by_name = NULL WHERE id = @mine", new { mine });
        await s.SetMembersAsync(("u2", "Bob [BOB]")); // and goes by their initials when no name is known, never by their id
        Assert.True((await Start(me, "tz_94h")).Ok);
        await using (var conn = await s.Service<Db>().OpenAsync())
            Assert.Equal("AVK", await Dapper.SqlMapper.ExecuteScalarAsync<string>(conn, "SELECT created_by_name FROM competition WHERE created_by = 'u1' ORDER BY id DESC LIMIT 1"));
        var tzHere = (await Running(me)).Single(c => c.Title.StartsWith("Twilight"));
        Assert.True(tzHere.Standings!.Mine);
        Assert.False((await End(friend, tzHere.Id)).Ok);
        Assert.True((await End(me, tzHere.Id)).Ok);

        // for a day after the end a VPin is still told how it ended, apart from what it plays; not when nobody played
        async Task<AgentCompetitionsResponse> Told() => (await friend.GetFromJsonAsync<AgentCompetitionsResponse>($"{ApiV1.Prefix}/agent/competitions"))!;
        Assert.Contains(id, (await Told()).Competitions.Select(c => c.Id)); // late scores can still arrive
        Assert.Empty((await Told()).Ended!);
        s.Clock.Advance(TimeSpan.FromHours(1));
        Assert.DoesNotContain(id, (await Told()).Competitions.Select(c => c.Id));
        var over = Assert.Single((await Told()).Ended!);
        Assert.Equal((id, 3, new Standing(1, "Bob (BOB)", 900, true)), (over.Id, over.Standings!.Players, over.Standings.Me));
        Assert.True(over.EndsAtUtc <= s.Clock.GetUtcNow().UtcDateTime);
        s.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Empty((await Told()).Ended!);
    }

    /// <summary>10 minutes before the deadline: one reminder that games must be finished by then, without mentions.</summary>
    [Fact]
    public async Task A_last_call_is_posted_once_ten_minutes_before_the_end()
    {
        await using var s = await SetupAsync();
        await AskAsync(s, Command("start", [Opt("game", "afm_113b"), Opt("length", 1)]));
        var publisher = s.Service<LeaderboardPublisher>();
        await publisher.RunOnceAsync();
        Assert.Empty(s.Discord!.Notices);

        s.Clock.Advance(TimeSpan.FromMinutes(51)); // 9 minutes left
        await publisher.RunOnceAsync();
        await publisher.RunOnceAsync();
        var call = Assert.Single(s.Discord.Notices);
        Assert.StartsWith("⏰ **Attack from Mars (Bally 1995)** ends <t:", call);
        Assert.Contains("A game counts if you've exited the table by", call);
        Assert.Contains("No scores yet.", call);
        Assert.Empty(s.Discord.Messages.Values.Single(m => m.Message["embeds"] is null).Message["allowed_mentions"]!["parse"]!.AsArray());

        // a competition shorter than 30 minutes gets none
        await s.StartCompetitionAsync("tz_94h", hours: 0.25);
        s.Clock.Advance(TimeSpan.FromMinutes(6));
        await publisher.RunOnceAsync();
        Assert.DoesNotContain(s.Discord.Notices, n => n.Contains("Twilight Zone"));
    }

    /// <summary>Started in the leaderboard channel, the card's 📣 headline is the one notification members get.</summary>
    [Fact]
    public async Task A_start_in_the_leaderboard_channel_is_confirmed_only_to_the_starter()
    {
        await using var s = await SetupAsync();
        var start = Command("start", [Opt("game", "afm_113b")]);
        start["channel_id"] = "chan1";
        var reply = await AskAsync(s, start);
        Assert.True(IsEphemeral(reply));
        Assert.Contains("started **Attack from Mars", reply["content"]!.GetValue<string>());

        await s.Service<LeaderboardPublisher>().RunOnceAsync();
        Assert.Contains("📣 New challenge", Assert.Single(s.Discord!.Messages.Values).Message["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task One_member_cannot_flood_competitions()
    {
        await using var s = await SetupAsync();
        await s.PairCabinetAsync("Second", TestServer.Table("afm_113b", "Attack from Mars (Bally 1995)"),
            TestServer.Table("tz_94h", "Twilight Zone (Bally 1993)"), TestServer.Table("mm_109b", "Medieval Madness"));
        Assert.False(IsEphemeral(await AskAsync(s, Command("start", [Opt("game", "afm_113b")]))));
        Assert.False(IsEphemeral(await AskAsync(s, Command("start", [Opt("game", "tz_94h")]))));
        var third = await AskAsync(s, Command("start", [Opt("game", "mm_109b")]));
        Assert.True(IsEphemeral(third));
        Assert.Contains("already have 2", third["content"]!.GetValue<string>());

        // the same member as a server manager is not limited (Medieval Madness is on one cabinet: confirmed first)
        var asManager = await AskAsync(s, Command("start", [Opt("game", "mm_109b")], permissions: Manager));
        Assert.Contains("Only **Second** has **Medieval Madness**", asManager["content"]!.GetValue<string>());
        var started = await PressAsync(s, "start:mm_109b:72", permissions: Manager);
        Assert.Contains("started **Medieval Madness**", started["content"]!.GetValue<string>());
        Assert.Empty(started["components"]!.AsArray());
    }

    [Fact]
    public async Task A_game_only_one_cabinet_has_is_confirmed_before_it_starts()
    {
        await using var s = await SetupAsync();
        await s.PairCabinetAsync("Second", TestServer.Table("afm_113b", "Attack from Mars (Bally 1995)"));
        var ask = await AskAsync(s, Command("start", [Opt("game", "tz_94h")]));
        Assert.True(IsEphemeral(ask));
        Assert.Contains("Start anyway?", ask["content"]!.GetValue<string>());
        Assert.Equal("Not started.", (await PressAsync(s, "start:cancel"))["content"]!.GetValue<string>());
        Assert.Equal(0, await s.CountAsync("SELECT count(*) FROM competition"));
        Assert.False(IsEphemeral(await AskAsync(s, Command("start", [Opt("game", "afm_113b")])))); // on both: no question
    }

    static async Task<JsonObject> PressAsync(TestServer s, string customId, ulong permissions = 0)
    {
        var press = Command("start", permissions: permissions);
        press["type"] = 3;
        press["data"] = new JsonObject { ["custom_id"] = customId };
        var r = await SendAsync(s, press);
        r.EnsureSuccessStatusCode();
        var json = (await r.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(7, json["type"]!.GetValue<int>()); // the answer replaces the question
        return json["data"]!.AsObject();
    }

    [Fact]
    public async Task Game_search_lists_eligible_games_and_marks_running_ones()
    {
        await using var s = await SetupAsync();
        await AskAsync(s, Command("start", [Opt("game", "tz_94h")]));
        var all = await AskAsync(s, Command("start", [Opt("game", "", focused: true)], type: 4));
        var names = all["choices"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["Attack from Mars (Bally 1995)", "Twilight Zone (Bally 1993) (already running)"], names);

        var filtered = await AskAsync(s, Command("start", [Opt("game", "mars", focused: true)], type: 4));
        Assert.Equal("afm_113b", Assert.Single(filtered["choices"]!.AsArray())!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task Only_the_creator_or_a_manager_can_end_and_the_leaderboard_follows()
    {
        await using var s = await SetupAsync();
        await AskAsync(s, Command("start", [Opt("game", "afm_113b")], userId: "u1"));
        var publisher = s.Service<LeaderboardPublisher>();
        await publisher.RunOnceAsync();

        var denied = await AskAsync(s, Command("end", [Opt("competition", 1)], userId: "u2", nick: "Bob [BOB]"));
        Assert.True(IsEphemeral(denied));
        var byManager = await AskAsync(s, Command("end", [Opt("competition", 1)], userId: "u3", nick: "Mod", permissions: Manager));
        Assert.Contains("ended **Attack from Mars (Bally 1995)** early", byManager["content"]!.GetValue<string>());

        await publisher.RunOnceAsync(); // ended: games already finished can still arrive for a few minutes
        var message = Assert.Single(s.Discord!.Cards);
        Assert.Contains("Final standings in a few minutes", FakeDiscord.Body(message));
        Assert.Single(s.Discord.Edits);
        Assert.Empty(s.Discord.Notices);

        s.Clock.Advance(TimeSpan.FromMinutes(5)); // final: the card says so and the end message is posted, once
        await publisher.RunOnceAsync();
        Assert.Contains("Final standings", FakeDiscord.Body(Assert.Single(s.Discord.Cards)));
        Assert.StartsWith("🏁 **Attack from Mars (Bally 1995)** has ended with no scores.", Assert.Single(s.Discord.Notices));
        await publisher.RunOnceAsync();
        Assert.Single(s.Discord.Notices);
        Assert.Contains("is not running", (await AskAsync(s, Command("end", [Opt("competition", 1)], permissions: Manager)))["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task Standings_are_final_five_minutes_after_the_deadline()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (_, cab, _) = await s.PairCabinetAsync("A", TestServer.Table("afm_113b", "Attack from Mars"));
        await AskAsync(s, Command("start", [Opt("game", "afm_113b"), Opt("length", 1)], userId: "111"));
        s.Discord!.Members = [new("111", "Alex | [SKY]", false)];
        await s.Service<MemberSync>().RunOnceAsync();
        var publisher = s.Service<LeaderboardPublisher>();
        await publisher.RunOnceAsync();

        // a game that ended 10 s before the deadline, uploaded 40 s after it: counts
        s.Clock.Advance(TimeSpan.FromMinutes(60) + TimeSpan.FromSeconds(40));
        var lastSecond = s.Event(1, "SKY", 1000, exitedAgo: TimeSpan.FromSeconds(50));
        Assert.Equal(ResultStatus.Accepted, Assert.Single(await TestServer.SubmitAsync(cab, lastSecond)).Status);
        await publisher.RunOnceAsync();
        Assert.DoesNotContain(s.Discord.Notices, n => n.StartsWith("🏁")); // not final yet

        s.Clock.Advance(TimeSpan.FromMinutes(5)); // deadline + 5 min: final, end message with the podium
        await publisher.RunOnceAsync();
        Assert.Contains("These are the final standings.", Assert.Single(s.Discord.Notices, n => n.StartsWith("🏁")));
        var tooLate = s.Event(1, "SKY", 5000, exitedAgo: TimeSpan.FromMinutes(6)); // finished in time, arrived after: no
        Assert.Contains("became final", Assert.Single(await TestServer.SubmitAsync(cab, tooLate)).Reason);
    }

    [Fact]
    public async Task Any_member_gets_a_private_pairing_line_that_pairs_their_cabinet()
    {
        await using var s = await SetupAsync();
        var reply = await AskAsync(s, Press("setup:pair", userId: "777", nick: "Violet | [VW]"));
        Assert.True(IsEphemeral(reply));
        var content = reply["content"]!.GetValue<string>();
        var code = System.Text.RegularExpressions.Regex.Match(content, @"https://pinbot\.example\.ts\.net/pair/([A-Z0-9]{5}-[A-Z0-9]{5})\n").Groups[1].Value;
        Assert.NotEmpty(code);
        Assert.Contains("Double-click it and paste the line above", content);

        var r = await s.Client().PostAsJsonAsync($"{ApiV1.Prefix}/pair/redeem", new PairRedeemRequest(code, "Garage"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(1, await s.CountAsync("SELECT count(*) FROM cabinet WHERE name = 'Garage' AND paired_by = '777' AND paired_by_name = 'Violet | [VW]'"));

        // a few codes an hour per member; managers are not limited
        await AskAsync(s, Press("setup:pair", userId: "777"));
        await AskAsync(s, Press("setup:pair", userId: "777"));
        Assert.Contains("Try again later", (await AskAsync(s, Press("setup:pair", userId: "777")))["content"]!.GetValue<string>());
        Assert.Contains("/pair/", (await AskAsync(s, Press("setup:pair", userId: "777", permissions: Manager)))["content"]!.GetValue<string>());
        s.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Contains("/pair/", (await AskAsync(s, Press("setup:pair", userId: "777")))["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task Short_competitions_run_for_hours()
    {
        await using var s = await SetupAsync();
        await AskAsync(s, Command("start", [Opt("game", "afm_113b"), Opt("length", 2)]));
        Assert.Equal(1, await s.CountAsync("SELECT count(*) FROM competition WHERE ends_at_utc - starts_at_utc = interval '2 hours'"));
        Assert.Contains("Pick a length", (await AskAsync(s, Command("start", [Opt("game", "tz_94h"), Opt("length", 5)])))["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_typed_title_works_when_no_entry_was_picked()
    {
        await using var s = await SetupAsync();
        Assert.Contains("started **Twilight Zone", (await AskAsync(s, Command("start", [Opt("game", "twilight zone (bally 1993)")])))["content"]!.GetValue<string>());
        Assert.Contains("started **Attack from Mars", (await AskAsync(s, Command("start", [Opt("game", "mars")], userId: "u2")))["content"]!.GetValue<string>());
        var unknown = (await AskAsync(s, Command("start", [Opt("game", "Zaccaria")], userId: "u3")))["content"]!.GetValue<string>();
        Assert.Contains("No game on a connected VPin matches **Zaccaria**", unknown);
        Assert.Contains("/pinbot games", (await AskAsync(s, Command("start", [Opt("game", "?")], userId: "u3")))["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task Big_libraries_say_there_are_more_and_games_lists_them_all()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        await s.PairCabinetAsync("VPin", Enumerable.Range(1, 30).Select(i => TestServer.Table($"rom{i:00}", $"Game {i:00}")).ToArray());
        var choices = (await AskAsync(s, Command("start", [Opt("game", "", focused: true)], type: 4)))["choices"]!.AsArray();
        Assert.Equal(25, choices.Count);
        Assert.Equal("…6 more: type part of a name to narrow the list", choices[24]!["name"]!.GetValue<string>());
        Assert.Single((await AskAsync(s, Command("start", [Opt("game", "Game 30", focused: true)], type: 4)))["choices"]!.AsArray());

        var games = await AskAsync(s, Command("games"));
        Assert.True(IsEphemeral(games));
        var embed = games["embeds"]![0]!;
        Assert.Equal("30 games", embed["title"]!.GetValue<string>());
        Assert.Contains("• Game 30", embed["description"]!.GetValue<string>());
    }

    [Fact]
    public async Task Status_lists_running_competitions_with_leaders()
    {
        await using var s = await SetupAsync();
        Assert.Contains("No competitions running", FakeDiscord.Body(await AskAsync(s, Command("status"))));
        await AskAsync(s, Command("start", [Opt("game", "afm_113b")]));
        var status = FakeDiscord.Body(await AskAsync(s, Command("status")));
        Assert.Contains("#1 Attack from Mars", status);
        Assert.Contains("no scores yet", status);
    }

    /// <summary>Discord refuses an answer that is too long, and then the member gets none: whole lines are left out and counted.</summary>
    [Fact]
    public async Task Status_with_more_than_fits_a_message_is_cut_at_whole_lines()
    {
        await using var s = await SetupAsync();
        Assert.Equal(120, await s.CountAsync("""
            WITH added AS (INSERT INTO cabinet (id, name, credential_hash, paired_at_utc)
                           SELECT 'long-' || i, 'A cabinet with quite a long name ' || i, 'hash-' || i, now() FROM generate_series(1, 120) i RETURNING 1)
            SELECT count(*) FROM added
            """));
        var data = await AskAsync(s, Command("status"));
        Assert.True(IsEphemeral(data));
        var status = FakeDiscord.Body(data);
        Assert.InRange(status.Length, 2001, 4096);
        Assert.StartsWith("No competitions running", status);
        Assert.Matches(@"\n_…and \d+ more lines_$", status);
        Assert.All(status.Split('\n').Where(l => l.Contains("quite a long name")), l => Assert.Contains("version not reported yet", l));
    }
}

public class DiscordMembersAndLeaderboardTests
{
    [Fact]
    public async Task Nickname_tags_attribute_scores_and_late_tags_still_count_while_open()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (_, cab, _) = await s.PairCabinetAsync("VPin", TestServer.Table("afm_113b", "Attack from Mars"));
        await DiscordRequests.AskAsync(s, DiscordRequests.Command("start", [DiscordRequests.Opt("game", "afm_113b")]));
        s.Discord!.Members = [new("u1", "Alex | [SKY]", false), new("bot1", "VPin Studio [AVK]", true)];
        var sync = s.Service<MemberSync>();
        await sync.RunOnceAsync();

        s.Clock.Advance(TimeSpan.FromHours(1));
        var o = await TestServer.SubmitAsync(cab, s.Event(1, "SKY", 1_033_239_240), s.Event(1, "AVK", 900_000_000));
        Assert.Equal([ResultStatus.Accepted, ResultStatus.Unattributed], o.Select(x => x.Status)); // bots never claim initials

        // Avery adds a tag afterwards: the held score counts at the next sync, the competition still being open
        s.Discord.Members = [.. s.Discord.Members, new("u2", "Avery [AVK]", false)];
        await sync.RunOnceAsync();
        var board = await s.LeaderboardAsync(1);
        Assert.Equal(["u1", "u2"], board.Select(r => r.DiscordUserId));

        var publisher = s.Service<LeaderboardPublisher>();
        await publisher.RunOnceAsync();
        var body = FakeDiscord.Body(Assert.Single(s.Discord.Messages.Values).Message);
        Assert.Contains("🥇 **Alex (SKY)**: 1,033,239,240", body);
        Assert.Contains("🥈 **Avery (AVK)**: 900,000,000", body);

        // Avery leaves: the score stays, under the initials it was played with, and never as a bare Discord id
        s.Discord.Members = [.. s.Discord.Members.Where(m => m.UserId != "u2")];
        await sync.RunOnceAsync();
        Assert.Equal(["Alex | [SKY]", "AVK"], (await s.LeaderboardAsync(1)).Select(r => r.DisplayName));
        await publisher.RunOnceAsync();
        Assert.Contains("🥈 **AVK**: 900,000,000", FakeDiscord.Body(Assert.Single(s.Discord.Cards)));
    }

    [Fact]
    public async Task Passed_members_are_mentioned_and_a_new_leader_is_announced()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (_, cab, _) = await s.PairCabinetAsync("VPin", TestServer.Table("afm_113b", "Attack from Mars"));
        await DiscordRequests.AskAsync(s, DiscordRequests.Command("start", [DiscordRequests.Opt("game", "afm_113b")]));
        s.Discord!.Members = [new("111", "Alex | [SKY]", false), new("222", "Avery [AVK]", false), new("333", "Bob [BOB]", false)];
        await s.Service<MemberSync>().RunOnceAsync();
        var publisher = s.Service<LeaderboardPublisher>();
        await publisher.RunOnceAsync(); // card posted, nothing announced
        List<JsonObject> Notices() => s.Discord.Messages.Values.Where(m => m.Message["embeds"] is null).Select(m => m.Message).ToList();
        const string Link = " · [leaderboard](<https://discord.com/channels/guild1/chan1/1000>)"; // every message links to the card
        string Text(JsonObject m) { var t = m["content"]!.GetValue<string>(); Assert.EndsWith(Link, t); return t[..^Link.Length]; }
        string[] Pinged(JsonObject m) => m["allowed_mentions"]!["users"]!.AsArray().Select(u => u!.GetValue<string>()).ToArray();
        Assert.Empty(Notices());

        s.Clock.Advance(TimeSpan.FromMinutes(10));
        await TestServer.SubmitAsync(cab, s.Event(1, "AVK", 500), s.Event(1, "BOB", 300));
        await publisher.RunOnceAsync(); // first scores: Avery leads, Bob enters second; nobody had a score to be passed
        Assert.Equal(["👑 **Avery (AVK)** takes the lead on **Attack from Mars** with **500**.",
                      "⚡ **Bob (BOB)** takes **2nd place** on **Attack from Mars** with **300**."], Notices().Select(Text));
        Assert.All(Notices(), n => Assert.Empty(Pinged(n)));

        await TestServer.SubmitAsync(cab, s.Event(1, "SKY", 400)); // passes Bob only
        await publisher.RunOnceAsync();
        var passing = Notices()[2];
        Assert.Equal("⚡ **Alex (SKY)** takes **2nd place** on **Attack from Mars** with **400**, passing <@333>.", Text(passing));
        Assert.Equal(["333"], Pinged(passing));

        await TestServer.SubmitAsync(cab, s.Event(1, "SKY", 420)); // better, still second, gap 100 -> 80: quiet
        await publisher.RunOnceAsync();
        Assert.Equal(3, Notices().Count);

        await TestServer.SubmitAsync(cab, s.Event(1, "SKY", 450)); // gap 80 -> 50 is not half: quiet
        await publisher.RunOnceAsync();
        Assert.Equal(3, Notices().Count);

        await TestServer.SubmitAsync(cab, s.Event(1, "BOB", 320)); // third, gap to Alex 150 -> 130: quiet
        await publisher.RunOnceAsync();
        Assert.Equal(3, Notices().Count);

        await TestServer.SubmitAsync(cab, s.Event(1, "BOB", 400)); // gap 130 -> 50, at least halved: closes in, nobody pinged
        await publisher.RunOnceAsync();
        Assert.Equal("📈 **Bob (BOB)** closes in on **Alex (SKY)** on **Attack from Mars** with **400** (3rd).", Text(Notices()[3]));
        Assert.Empty(Pinged(Notices()[3]));

        await TestServer.SubmitAsync(cab, s.Event(1, "BOB", 900)); // from last to first
        await publisher.RunOnceAsync();
        var lead = Notices()[4];
        Assert.Equal("👑 **Bob (BOB)** takes the lead on **Attack from Mars** with **900**, passing <@222>, <@111>.", Text(lead));
        Assert.Equal(["222", "111"], Pinged(lead));
        Assert.Empty(lead["allowed_mentions"]!["parse"]!.AsArray()); // never @everyone or roles

        await TestServer.SubmitAsync(cab, s.Event(1, "BOB", 950)); // the leader beats their own top score
        await publisher.RunOnceAsync();
        Assert.Equal("👑 **Bob (BOB)** raises the top score on **Attack from Mars** to **950**.", Text(Notices()[5]));
        Assert.Empty(Pinged(Notices()[5]));

        await publisher.RunOnceAsync(); // nothing new: nothing repeated
        Assert.Equal(6, Notices().Count);

        s.Clock.Advance(TimeSpan.FromDays(3)); // the 3-day competition ends: podium, top three mentioned
        await publisher.RunOnceAsync();
        var end = Notices()[6];
        Assert.StartsWith("🏁 **Attack from Mars** has ended!\n🥇 <@333> 950\n🥈 <@222> 500\n🥉 <@111> 450\n", Text(end));
        Assert.Equal(["333", "222", "111"], Pinged(end));
    }

    /// <summary>People who share a VPin and one member's tag each have a line; standings saved per member announce nothing.</summary>
    [Fact]
    public async Task Each_set_of_initials_has_its_own_line_and_place()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (_, cab, _) = await s.PairCabinetAsync("VPin", TestServer.Table("afm_113b", "Attack from Mars"));
        await DiscordRequests.AskAsync(s, DiscordRequests.Command("start", [DiscordRequests.Opt("game", "afm_113b")]));
        s.Discord!.Members = [new("111", "Alex | [SKY,ALX]", false), new("222", "Avery [AVK]", false)];
        await s.Service<MemberSync>().RunOnceAsync();
        var publisher = s.Service<LeaderboardPublisher>();
        await publisher.RunOnceAsync();
        List<JsonObject> Notices() => s.Discord.Messages.Values.Where(m => m.Message["embeds"] is null).Select(m => m.Message).ToList();

        s.Clock.Advance(TimeSpan.FromMinutes(10));
        await TestServer.SubmitAsync(cab, s.Event(1, "SKY", 500), s.Event(1, "SKY", 450), s.Event(1, "AVK", 400), s.Event(1, "ALX", 300));
        await using var conn = new Npgsql.NpgsqlConnection(s.ConnectionString);
        await conn.OpenAsync();
        await using (var old = new Npgsql.NpgsqlCommand("""UPDATE competition SET announced_bests = '{"111": 500}'""", conn)) await old.ExecuteNonQueryAsync();
        await publisher.RunOnceAsync(); // saved by an earlier release: nothing announced
        Assert.Empty(Notices());
        var body = FakeDiscord.Body(Assert.Single(s.Discord.Cards));
        Assert.Contains("**Alex (SKY)**: 500", body);
        Assert.Contains("**Avery (AVK)**: 400", body);
        Assert.Contains("**Alex (ALX)**: 300", body);

        await TestServer.SubmitAsync(cab, s.Event(1, "ALX", 600)); // passes both, one of them on the same member's tag: not pinged
        await publisher.RunOnceAsync();
        var lead = Assert.Single(Notices());
        Assert.Contains("**Alex (ALX)** takes the lead on **Attack from Mars** with **600**, passing **Alex (SKY)**, <@222>.", lead["content"]!.GetValue<string>());
        Assert.Equal(["222"], lead["allowed_mentions"]!["users"]!.AsArray().Select(u => u!.GetValue<string>()));
    }

    [Fact]
    public void A_raise_that_halves_the_gap_ahead_closes_in_and_a_small_one_stays_quiet()
    {
        var comp = new CompetitionRow { Id = 1, Title = "TAF", Kind = "weekly", CreatedBy = "1", StartsAtUtc = DateTime.UtcNow.AddDays(-1), EndsAtUtc = DateTime.UtcNow.AddDays(1) };
        LeaderboardRow Row(int rank, string id, string name, long score) => new(rank, id, name, score, "AAA", "taf", DateTime.UtcNow);
        // Bking, still second, takes the gap to Skyler from 38.9M to 10.0M
        var before = new Dictionary<string, long> { ["1 AAA"] = 43_562_480, ["2 AAA"] = 4_629_370 };
        var rows = new[] { Row(1, "1", "Skyler", 43_562_480), Row(2, "2", "Bking", 33_564_690) };
        var notice = Assert.Single(LeaderboardPublisher.PassNotices(comp, rows, before));
        Assert.Equal("📈 **Bking (AAA)** closes in on **Skyler (AAA)** on **TAF** with **33,564,690** (2nd).", notice["content"]!.GetValue<string>());
        Assert.Empty(notice["allowed_mentions"]!["users"]!.AsArray());

        // Tech, still third, takes the gap to Bking only from 15.0M to 13.8M: quiet
        before = new Dictionary<string, long> { ["1 AAA"] = 43_562_480, ["2 AAA"] = 33_564_690, ["3 AAA"] = 18_582_060 };
        rows = [Row(1, "1", "Skyler", 43_562_480), Row(2, "2", "Bking", 33_564_690), Row(3, "3", "Tech", 19_731_540)];
        Assert.Empty(LeaderboardPublisher.PassNotices(comp, rows, before));
    }

    /// <summary>Two people on one nickname are one player: the initials say which of them set the best score.</summary>
    [Fact]
    public void Scores_show_the_initials_they_were_entered_with()
    {
        static LeaderboardRow Row(string name, string initials, string id = "111") => new(1, id, name, 900, initials, "taf", DateTime.UtcNow);
        Assert.Equal("Tehchoculator (EWK)", Players.Shown(Row("Tehchoculator | [EWK]", "EWK")));
        Assert.Equal("Blake (MAK)", Players.Shown(Row("Blake | [BLK,MAK]", "MAK")));
        Assert.Equal("MAK", Players.Shown(Row("MAK", "MAK")));     // no longer a member: known by the initials alone
        Assert.Equal("[MAK]", Players.Shown(Row("[MAK]", "MAK"))); // a nickname that is only the tag
        Assert.Equal("[BLK,MAK] (MAK)", Players.Shown(Row("[BLK,MAK]", "MAK")));
        Assert.Equal("Alex (JB's guest ABC)", Players.Shown(Row("Alex (JB's guest ABC)", "ABC", "guest:222:ABC")));

        // a mention shows the nickname with its tag: the initials follow unless that says it already
        var pings = new List<string>();
        Assert.Equal("<@111> (MAK)", LeaderboardPublisher.Named(Row("Blake | [BLK,MAK]", "MAK"), mention: true, pings));
        Assert.Equal("<@111>", LeaderboardPublisher.Named(Row("Tehchoculator | [EWK]", "EWK"), mention: true, pings));
        Assert.Equal("<@111> (EWK)", LeaderboardPublisher.Named(Row("Tehchoculator | [TCH]", "EWK"), mention: true, pings)); // changed since
        Assert.Equal(["111", "111", "111"], pings);
    }

    [Fact]
    public void Card_lists_every_participant_and_places_read_naturally()
    {
        var comp = new CompetitionRow { Id = 1, Title = "AFM", Kind = "oneoff", CreatedBy = "1", StartsAtUtc = DateTime.UtcNow.AddHours(-1), EndsAtUtc = DateTime.UtcNow.AddHours(1) };
        var rows = Enumerable.Range(1, 40).Select(i => new LeaderboardRow(i, i.ToString(), $"Player {i}", 1000 - i, "AAA", "afm", DateTime.UtcNow)).ToList();
        var body = FakeDiscord.Body(LeaderboardPublisher.Render(comp, rows, DateTime.UtcNow, TimeSpan.FromHours(24)));
        Assert.Contains("**Player 40 (AAA)**: 960", body);
        Assert.DoesNotContain("more_", body);
        // a crowd of unclaimed scores still fits Discord's limit, next to a crowd of players
        var crowd = Enumerable.Range(1, 400).Select(i => new LeaderboardRow(i, i.ToString(), $"Player {i}", 1000 - i, "AAA", "afm", DateTime.UtcNow)).ToList();
        var unclaimed = Enumerable.Range(100, 200).Select(i => new LeaderboardPublisher.UnclaimedScore(i.ToString(), 1000 - i)).ToList();
        var end = LeaderboardPublisher.EndNotice(comp, crowd);
        Assert.Contains("`10.` **Player 10 (AAA)** 990\nThese are", end["content"]!.GetValue<string>());
        Assert.Equal(["1", "2", "3"], end["allowed_mentions"]!["users"]!.AsArray().Select(u => u!.GetValue<string>()));
        body = FakeDiscord.Body(LeaderboardPublisher.Render(comp, crowd, DateTime.UtcNow, TimeSpan.FromHours(24), unclaimed: unclaimed));
        Assert.Contains("Not counted yet: **100** 900, **101** 899", body);
        Assert.InRange(body.Length, 3000, 4096);
        Assert.Equal(["1st", "2nd", "3rd", "4th", "11th", "12th", "13th", "21st", "22nd", "101st"],
            new[] { 1, 2, 3, 4, 11, 12, 13, 21, 22, 101 }.Select(LeaderboardPublisher.Ordinal));
    }

    [Fact]
    public async Task Card_is_pinned_while_running_repinned_after_a_repost_and_unpinned_when_final()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        await s.PairCabinetAsync("VPin", TestServer.Table("afm_113b", "Attack from Mars"), TestServer.Table("tz_94h", "Twilight Zone"));
        await DiscordRequests.AskAsync(s, DiscordRequests.Command("start", [DiscordRequests.Opt("game", "afm_113b"), DiscordRequests.Opt("length", 1)]));
        var publisher = s.Service<LeaderboardPublisher>();
        await publisher.RunOnceAsync();
        var card = Assert.Single(s.Discord!.Messages).Key;
        Assert.Equal([card], s.Discord.Pinned);

        s.Discord.Messages.Clear(); // someone deleted the card: the new one is pinned again
        s.Discord.Pinned.Clear();
        await DiscordRequests.AskAsync(s, DiscordRequests.Command("end", [DiscordRequests.Opt("competition", 1)]));
        await publisher.RunOnceAsync();
        var reposted = Assert.Single(s.Discord.Cards);
        Assert.Equal([s.Discord.Messages.Single(m => m.Value.Message == reposted).Key], s.Discord.Pinned);

        s.Clock.Advance(TimeSpan.FromHours(25)); // final: unpinned
        await publisher.RunOnceAsync();
        Assert.Empty(s.Discord.Pinned);

        s.Discord.RefusePins = true; // no permission in the channel: the card is posted anyway, pinning is not retried
        await DiscordRequests.AskAsync(s, DiscordRequests.Command("start", [DiscordRequests.Opt("game", "tz_94h")]));
        await publisher.RunOnceAsync();
        await publisher.RunOnceAsync();
        Assert.Equal(1, await s.CountAsync("SELECT count(*) FROM competition WHERE id = 2 AND pin_state = 'denied' AND discord_message_id IS NOT NULL"));
    }

    [Fact]
    public async Task Missing_members_permission_is_reported_not_fatal()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        s.Discord!.RefuseMembers = true;
        await s.Service<MemberSync>().RunOnceAsync(); // must not throw
    }

    [Fact]
    public async Task Deleted_leaderboard_message_is_reposted()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        await s.PairCabinetAsync("VPin", TestServer.Table("afm_113b", "Attack from Mars"));
        await DiscordRequests.AskAsync(s, DiscordRequests.Command("start", [DiscordRequests.Opt("game", "afm_113b")]));
        var publisher = s.Service<LeaderboardPublisher>();
        await publisher.RunOnceAsync();
        s.Discord!.Messages.Clear(); // someone deleted it
        await DiscordRequests.AskAsync(s, DiscordRequests.Command("end", [DiscordRequests.Opt("competition", 1)]));
        await publisher.RunOnceAsync();
        Assert.Single(s.Discord.Cards);
    }
}

public class DiscordRenderTests
{
    [Theory]
    [InlineData("Alex | [SKY]", "Alex")]
    [InlineData("[SKY,AVK] Alex", "Alex")]
    [InlineData("[SKY]", "[SKY]")]
    [InlineData("No tag", "No tag")]
    public void Display_names_lose_their_initials_tag(string nick, string expected) =>
        Assert.Equal(expected, Players.StripTag(nick));

    [Fact]
    public void Markdown_in_names_is_escaped() =>
        Assert.Equal(@"\*\*Bold\*\* \_x\_", Interactions.Md("**Bold** _x_"));
}
