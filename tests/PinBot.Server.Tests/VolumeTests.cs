using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Contracts;
using static PinBot.Server.Tests.DiscordRequests;

namespace PinBot.Server.Tests;

/// <summary>/pinbot volume: what the member is told, and what their VPins and an automatic follower's are sent.</summary>
public class VolumeTests
{
    static async Task<string> Say(TestServer s, string user, string level, string? table = null)
    {
        var options = new JsonArray(Opt("level", level));
        if (table is not null) options.Add(Opt("table", table));
        var data = await AskAsync(s, Command("volume", options, userId: user));
        Assert.True(IsEphemeral(data));
        return data["content"]!.GetValue<string>();
    }

    static async Task<VolumeSettings> Poll(HttpClient cab, long taken = 0) =>
        (await cab.GetFromJsonAsync<AgentCompetitionsResponse>($"{ApiV1.Prefix}/agent/competitions?volume={taken}"))!.Volume!;

    static async Task SqlAsync(TestServer s, string sql, object? args = null)
    {
        await using var conn = new NpgsqlConnection(s.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync(sql, args);
    }

    static Task OwnAsync(TestServer s, string cabinet, string user) =>
        SqlAsync(s, "UPDATE cabinet SET paired_by = @user, paired_by_name = @user WHERE id = @cabinet", new { user, cabinet });

    static InventoryTable Table(string name, string rom, bool? volume) => new(name, rom, true, null, volume);

    [Fact]
    public async Task A_level_goes_to_all_tables_once_and_stays_for_new_ones()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (id, cab, _) = await s.PairCabinetAsync("Garage", Table("Attack from Mars", "afm_113b", true), Table("The Addams Family", "taf_l7", true), Table("Black Knight 2000", "bk2k_l4", false));
        var (otherId, other, _) = await s.PairCabinetAsync("Den", Table("Attack from Mars", "afm_113b", true));
        await OwnAsync(s, id, "u1");
        await OwnAsync(s, otherId, "u2");
        Assert.Null((await Poll(cab)).Level);
        Assert.Contains("pair yours", await Say(s, "u7", "50"));
        foreach (var bad in new[] { "101", "-1", "loud", "" }) Assert.Contains("from **0** to **100**", await Say(s, "u1", bad));

        var said = await Say(s, "u1", "60%");
        Assert.Contains("volume **60**", said);
        Assert.Contains("**Garage**: 2 tables. 1 more keeps its own volume", said);
        Assert.DoesNotContain("Den", said);
        var got = await Poll(cab);
        var change = Assert.Single(got.Changes);
        Assert.Equal((60, null, 60), (got.Level, change.Table, change.Level));
        Assert.Equal(change, Assert.Single((await Poll(cab)).Changes)); // until the VPin has noted it
        Assert.Empty((await Poll(cab, change.Id)).Changes);
        Assert.Equal(60, (await Poll(cab)).Level);
        var theirs = await Poll(other, 1000);
        Assert.Null(theirs.Level);
        Assert.Empty(theirs.Changes);

        Assert.Contains("own volume from now on", await Say(s, "u1", "OFF"));
        Assert.Null((await Poll(cab)).Level);
        Assert.Empty((await Poll(cab)).Changes);
        Assert.Contains("asked each time", (await AskAsync(s, Command("updates", userId: "u1")))["content"]!.GetValue<string>()); // their other choices are as before
    }

    [Fact]
    public async Task One_table_is_set_once_and_changes_nothing_else()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (id, cab, _) = await s.PairCabinetAsync("Garage", Table("Attack from Mars", "afm_113b", true), Table("The Addams Family", "taf_l7", true), Table("Black Knight 2000", "bk2k_l4", false));
        await OwnAsync(s, id, "u1");
        async Task<string[]> Choices(string typed, string user) =>
            (await AskAsync(s, Command("volume", [Opt("table", typed, focused: true)], userId: user, type: 4)))["choices"]!.AsArray().Select(c => c!["value"]!.GetValue<string>()).ToArray();
        Assert.Equal(["Attack from Mars", "The Addams Family"], await Choices("", "u1"));
        Assert.Equal(["The Addams Family"], await Choices("addams", "u1"));
        Assert.Empty(await Choices("", "u2"));

        Assert.Contains("from the list", await Say(s, "u1", "30", "No such table"));
        Assert.Contains("can't set the volume", await Say(s, "u1", "30", "Black Knight 2000"));
        Assert.Contains("for all new tables", await Say(s, "u1", "off", "Attack from Mars"));
        Assert.Empty((await Poll(cab)).Changes);

        await Say(s, "u1", "20", "attack from mars");
        Assert.Contains("**Attack from Mars** gets volume **30**", await Say(s, "u1", "30", "Attack from Mars"));
        await Say(s, "u1", "40", "The Addams Family");
        var got = await Poll(cab);
        Assert.Null(got.Level);
        Assert.Equal([("Attack from Mars", 30), ("The Addams Family", 40)], got.Changes.Select(c => (c.Table, c.Level)));
        await Say(s, "u1", "50"); // all of them: what was asked before is covered
        Assert.Equal([(null, 50)], (await Poll(cab)).Changes.Select(c => (c.Table, c.Level)));
    }

    [Fact]
    public async Task A_PinBot_from_before_the_command_gets_it_after_its_update()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (id, cab, _) = await s.PairCabinetAsync("Garage", Table("Attack from Mars", "afm_113b", null));
        await OwnAsync(s, id, "u1");
        Assert.Contains("**Garage**: once its PinBot has updated itself.", await Say(s, "u1", "50"));
        Assert.True((await cab.GetAsync($"{ApiV1.Prefix}/agent/competitions")).IsSuccessStatusCode); // as it asks
        Assert.Single((await Poll(cab)).Changes);
    }

    [Fact]
    public async Task An_automatic_follower_without_a_level_gets_the_curators_for_new_tables_only()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (curator, _, _) = await s.PairCabinetAsync("Curator PC");
        var (id, cab, _) = await s.PairCabinetAsync("Garage", Table("Attack from Mars", "afm_113b", true));
        await OwnAsync(s, curator, "u1");
        await OwnAsync(s, id, "u2");
        await AskAsync(s, Command("library", [Opt("curator", curator)], userId: "u9", permissions: Manager, command: "pinbot-admin"));
        await Say(s, "u1", "70");
        Assert.Null((await Poll(cab)).Level); // not following

        async Task<string> Follow(string how) => (await AskAsync(s, Command("library", [Opt("follow", how)], userId: "u2")))["content"]!.GetValue<string>();
        Assert.DoesNotContain("/pinbot volume", await Follow("auto"));
        var got = await Poll(cab);
        Assert.Equal(70, got.Level);
        Assert.Empty(got.Changes);

        Assert.Contains("`/pinbot volume`", await Follow("manual"));
        Assert.Null((await Poll(cab)).Level);

        await Follow("auto");
        await Say(s, "u2", "off"); // their own choice counts, also this one
        Assert.Null((await Poll(cab)).Level);
        await Say(s, "u2", "20");
        Assert.Equal(20, (await Poll(cab)).Level);
    }
}
