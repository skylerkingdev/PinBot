using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Contracts;
using static PinBot.Server.Tests.DiscordRequests;

namespace PinBot.Server.Tests;

/// <summary>/pinbot setup (Volume): what the member is told, and what their VPins and an automatic follower's are sent.</summary>
public class VolumeTests
{
    static async Task<string> Say(TestServer s, string user, string level, string? table = null)
    {
        var data = await AskAsync(s, table is null ? Form("setup:volume:all", user, ("level", level)) : Form("setup:volume:one", user, ("table", table), ("level", level)));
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
        Assert.Equal("ask", Entries(await AskAsync(s, Press("setup:sharing", "u1")), "setup:share:table").Single(e => e.Picked).Value); // their other choices are as before
    }

    [Fact]
    public async Task One_table_is_set_once_and_changes_nothing_else()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (id, cab, _) = await s.PairCabinetAsync("Garage", Table("Attack from Mars", "afm_113b", true), Table("The Addams Family", "taf_l7", true), Table("Black Knight 2000", "bk2k_l4", false));
        await OwnAsync(s, id, "u1");
        // part of a name is enough; one that fits several is asked back with those, and nothing is set yet
        var several = await AskAsync(s, Form("setup:volume:one", "u1", ("table", "a"), ("level", "35")));
        Assert.Equal(["Attack from Mars", "The Addams Family"], Entries(several, "setup:volume:pick:35").Select(e => e.Value));
        Assert.Empty((await Poll(cab)).Changes);
        Assert.Contains("**The Addams Family** gets volume **35**", (await AskAsync(s, Press("setup:volume:pick:35", "u1", "The Addams Family")))["content"]!.GetValue<string>());
        Assert.Contains("**The Addams Family** gets volume **25**", await Say(s, "u1", "25", "addams"));
        await SqlAsync(s, "DELETE FROM volume_change");
        Assert.Contains("No VPin is linked", await Say(s, "u2", "30", "addams"));
        // "k" is in Attack from Mars and in Black Knight 2000, which can't be set: asked too, it may be the other one that was meant
        var mixed = await AskAsync(s, Form("setup:volume:one", "u1", ("table", "k"), ("level", "35")));
        Assert.Equal("Attack from Mars", Assert.Single(Entries(mixed, "setup:volume:pick:35")).Value);
        Assert.Contains("1 more table with that in the name can't be set", mixed["content"]!.GetValue<string>());
        Assert.Contains("None of your tables", await Say(s, "u1", "30", "No such table"));
        Assert.Contains("can't set the volume", await Say(s, "u1", "30", "Black Knight 2000"));
        Assert.Contains("from **0** to **100**", await Say(s, "u1", "off", "Attack from Mars"));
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
    public async Task Off_takes_the_place_of_what_the_VPin_has_not_noted_and_tells_it_to_drop_the_rest()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (id, cab, _) = await s.PairCabinetAsync("Garage", Table("Attack from Mars", "afm_113b", true));
        await OwnAsync(s, id, "u1");
        await Say(s, "u1", "60");
        await Say(s, "u1", "30", "Attack from Mars");
        Assert.Contains("still waiting", await Say(s, "u1", "off"));
        var got = await Poll(cab);
        var cancel = Assert.Single(got.Changes);
        Assert.Equal((null, null, null), (got.Level, cancel.Table, cancel.Level));
        Assert.Empty((await Poll(cab, cancel.Id)).Changes);
    }

    [Fact]
    public async Task A_change_after_the_database_was_put_back_from_a_backup_is_above_what_a_VPin_has_noted()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (id, cab, _) = await s.PairCabinetAsync("Garage", Table("Attack from Mars", "afm_113b", true));
        var (id2, cab2, _) = await s.PairCabinetAsync("Den", Table("Attack from Mars", "afm_113b", true));
        await OwnAsync(s, id, "u1");
        await OwnAsync(s, id2, "u1");
        await Say(s, "u1", "60"); // one statement, a row for each
        long first = (await Poll(cab)).Changes.Single().Id, second = (await Poll(cab2)).Changes.Single().Id;
        Assert.NotEqual(first, second);
        await SqlAsync(s, "SELECT setval('volume_change_id_seq', 1, false)");
        await Say(s, "u1", "40");
        await Say(s, "u1", "30", "Attack from Mars");
        var got = (await Poll(cab, Math.Max(first, second))).Changes;
        Assert.Equal([40, 30], got.OrderBy(c => c.Id).Select(c => c.Level));
    }

    [Fact]
    public async Task What_a_VPin_has_noted_is_let_go_before_its_request_is_held()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (id, cab, _) = await s.PairCabinetAsync("Garage", Table("Attack from Mars", "afm_113b", true));
        await OwnAsync(s, id, "u1");
        await Say(s, "u1", "60");
        var first = (await cab.GetFromJsonAsync<AgentCompetitionsResponse>($"{ApiV1.Prefix}/agent/competitions"))!;
        var held = cab.GetAsync($"{ApiV1.Prefix}/agent/competitions?known={first.Version}&wait=25&volume={first.Volume!.Changes.Single().Id}");
        for (int i = 0; i < 100 && await s.CountAsync("SELECT count(*) FROM volume_change") > 0; i++) await Task.Delay(50);
        Assert.Equal(0, await s.CountAsync("SELECT count(*) FROM volume_change"));
        Assert.False(held.IsCompleted);
        await Say(s, "u1", "off"); // wakes it
        (await held).EnsureSuccessStatusCode();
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

        // one table, on that VPin and on one that is up to date
        var (id2, cab2, _) = await s.PairCabinetAsync("Den", Table("Attack from Mars", "afm_113b", true));
        await OwnAsync(s, id2, "u1");
        var said = await Say(s, "u1", "30", "Attack from Mars");
        Assert.Contains("gets volume **30**", said);
        Assert.Contains("On **Garage**: once its PinBot has updated itself.", said);
        Assert.DoesNotContain("Den", said);
        Assert.Equal(30, (await Poll(cab)).Changes[^1].Level);
        Assert.Equal(30, Assert.Single((await Poll(cab2)).Changes).Level);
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

        async Task<string> Follow(string how) => (await AskAsync(s, Press("setup:follow", "u2", how)))["content"]!.GetValue<string>();
        Assert.DoesNotContain("**Volume**", await Follow("auto"));
        var got = await Poll(cab);
        Assert.Equal(70, got.Level);
        Assert.Empty(got.Changes);

        Assert.Contains("under **Volume**", await Follow("manual"));
        Assert.Null((await Poll(cab)).Level);

        await Follow("auto");
        await Say(s, "u2", "off"); // their own choice counts, also this one
        Assert.Null((await Poll(cab)).Level);
        await Say(s, "u2", "20");
        Assert.Equal(20, (await Poll(cab)).Level);
    }
}
