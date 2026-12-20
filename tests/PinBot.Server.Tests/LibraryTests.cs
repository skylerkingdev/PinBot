using System.Net;
using System.Net.Http.Json;
using Npgsql;
using PinBot.Contracts;
using static PinBot.Server.Tests.DiscordRequests;

namespace PinBot.Server.Tests;

/// <summary>The Library on the server, build step 1 (docs/LIBRARY.md): the curator setting, the signed list, followers.</summary>
public class LibraryTests
{
    const string ListUrl = $"{ApiV1.Prefix}/agent/library/list";
    const string ReportUrl = $"{ApiV1.Prefix}/agent/library/report";
    static readonly string Sha = new('a', 64);

    static string List(params string[] tables) => new LibraryList(tables.Select(t =>
        new LibraryTable(t, [new LibraryFile(LibraryRoles.Table, t + ".vpx", 100, Sha)])).ToList()).ToJson();

    static Task<AgentCompetitionsResponse?> Poll(HttpClient cab) =>
        cab.GetFromJsonAsync<AgentCompetitionsResponse>($"{ApiV1.Prefix}/agent/competitions");

    static async Task<string> Say(TestServer s, string command, string userId, ulong permissions, params System.Text.Json.Nodes.JsonObject[] options) =>
        (await AskAsync(s, Command("library", new(options), userId: userId, permissions: permissions, command: command)))["content"]!.GetValue<string>();

    static async Task OwnAsync(TestServer s, string cabinet, string user)
    {
        await using var conn = new NpgsqlConnection(s.ConnectionString);
        await conn.OpenAsync();
        await Dapper.SqlMapper.ExecuteAsync(conn, "UPDATE cabinet SET paired_by = @user, paired_by_name = @user WHERE id = @cabinet", new { user, cabinet });
    }

    [Fact]
    public async Task Until_a_curator_is_set_the_library_does_not_exist()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (id, cab, _) = await s.PairCabinetAsync("VPin");
        await OwnAsync(s, id, "u1");
        var (priv, pub) = UpdateSigning.NewKey();

        Assert.Equal(HttpStatusCode.NotFound, (await cab.GetAsync(ListUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cab.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, UpdateSigning.SignLibrary(priv, 1, List("A"))))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cab.PutAsJsonAsync(ReportUrl, new LibraryReport(1, 1, 2, 3))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.Client().GetAsync(ListUrl)).StatusCode); // a VPin's credential, like every agent call

        // the long poll says so: no number, no part in it; and a VPin from before the library reads the answer as before
        var poll = (await Poll(cab))!;
        Assert.Equal((0, null), (poll.Library, poll.LibraryRole));

        Assert.Contains("off", await Say(s, "pinbot", "u1", 0));
        Assert.Contains("off", await Say(s, "pinbot", "u1", 0, Opt("follow", "auto")));
        Assert.Contains("off", await Say(s, "pinbot-admin", "u9", Manager));
        Assert.Equal(0, await s.CountAsync("SELECT (SELECT count(*) FROM library_list) + (SELECT count(*) FROM library_follow)"));
    }

    [Fact]
    public async Task A_manager_sets_the_curators_VPin_members_follow_and_the_list_goes_from_one_to_the_others()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (curatorId, curator, _) = await s.PairCabinetAsync("Curator PC");
        var (followerId, follower, _) = await s.PairCabinetAsync("Garage");
        var (_, other, _) = await s.PairCabinetAsync("Someone else");
        await OwnAsync(s, curatorId, "u1");
        await OwnAsync(s, followerId, "u2");

        // only a manager, and only a VPin from the list
        Assert.Contains("Only server managers", await Say(s, "pinbot-admin", "u2", 0, Opt("curator", curatorId)));
        Assert.Contains("from the list", await Say(s, "pinbot-admin", "u9", Manager, Opt("curator", "no-such-vpin")));
        var choices = (await AskAsync(s, Command("library", [Opt("curator", "curator", focused: true)], userId: "u9", permissions: Manager, type: 4, command: "pinbot-admin")))["choices"]!.AsArray();
        Assert.Equal(curatorId, Assert.Single(choices)!["value"]!.GetValue<string>());
        Assert.Contains("**on**", await Say(s, "pinbot-admin", "u9", Manager, Opt("curator", curatorId)));

        Assert.Equal((0, LibraryVPin.Curator), ((await Poll(curator))!.Library, (await Poll(curator))!.LibraryRole));
        Assert.Null((await Poll(follower))!.LibraryRole); // not following yet
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync(ListUrl)).StatusCode);

        // a member follows: the mode is kept, nothing more yet
        Assert.Contains("No VPin is linked to you", await Say(s, "pinbot", "u7", 0, Opt("follow", "auto")));
        Assert.Contains("nothing to follow", await Say(s, "pinbot", "u1", 0, Opt("follow", "auto"))); // the curator's own VPin
        var said = await Say(s, "pinbot", "u2", 0, Opt("follow", "manual"));
        Assert.Contains("Following", said);
        Assert.Contains("**Garage** follows the library (manual): the curator's VPin has not published a list yet", said);
        Assert.Equal(1, await s.CountAsync($"SELECT count(*) FROM library_follow WHERE cabinet_id = '{followerId}' AND mode = 'manual' AND followed_by = 'u2'"));
        await Say(s, "pinbot", "u2", 0, Opt("follow", "auto"));
        Assert.Equal(1, await s.CountAsync("SELECT count(*) FROM library_follow WHERE mode = 'auto'"));
        Assert.Equal(LibraryVPin.Follower, (await Poll(follower))!.LibraryRole);
        Assert.Null((await follower.GetFromJsonAsync<LibraryListResponse>(ListUrl))!.List); // nothing published yet

        // only the curator's VPin publishes, and only a list its key signed
        var (priv, pub) = UpdateSigning.NewKey();
        var one = UpdateSigning.SignLibrary(priv, 1, List("A", "B", "C"));
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, one))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, one))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await curator.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, one with { Number = 2 }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await curator.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, one with { List = List("A", "B") }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await curator.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(UpdateSigning.NewKey().PublicBase64, one))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await curator.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, UpdateSigning.SignLibrary(priv, 1, "not a list")))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await curator.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, one))).StatusCode);

        // the follower hears the new number on its long poll and gets the list exactly as it was signed
        Assert.Equal(1, (await Poll(follower))!.Library);
        var got = (await follower.GetFromJsonAsync<LibraryListResponse>(ListUrl))!;
        Assert.Equal((pub, one), (got.PublicKey, got.List));
        Assert.True(UpdateSigning.VerifyLibrary(got.List!, got.PublicKey!));

        // the same or a lower number is never stored again
        Assert.Equal(HttpStatusCode.Conflict, (await curator.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, UpdateSigning.SignLibrary(priv, 1, List("A"))))).StatusCode);
        var three = UpdateSigning.SignLibrary(priv, 3, List("A", "B", "C", "D"));
        Assert.Equal(HttpStatusCode.NoContent, (await curator.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, three))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await curator.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, UpdateSigning.SignLibrary(priv, 2, List("A"))))).StatusCode);
        Assert.Equal(three, (await follower.GetFromJsonAsync<LibraryListResponse>(ListUrl))!.List);

        // the follower's comparison shows on /pinbot library, with the key's short form
        Assert.Contains("not compared with the newest list yet", await Say(s, "pinbot", "u2", 0));
        Assert.Equal(HttpStatusCode.NoContent, (await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(3, ToGet: 3, Differ: 2, Same: 1))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PutAsJsonAsync(ReportUrl, new LibraryReport(3, 1, 1, 1))).StatusCode);
        said = await Say(s, "pinbot", "u2", 0);
        Assert.Contains("**Garage** follows the library (automatic): 3 tables to get, 2 differ from the library, 1 already the same.", said);
        Assert.Contains($"List 3: 4 tables", said);
        Assert.Contains($"Curator key `{UpdateSigning.ShortKey(pub)}`", said);
        Assert.Contains("1 VPin follows it", said);
        Assert.Contains("is the curator's VPin", await Say(s, "pinbot", "u1", 0));

        // a list held back on the curator's VPin (lost much) shows too, and goes with the next published list
        await curator.PutAsJsonAsync(ReportUrl, new LibraryReport(3, Problem: "3 of 4 tables would be removed from everyone: the list was not published"));
        Assert.Contains("Held back on the curator's VPin: 3 of 4 tables", await Say(s, "pinbot-admin", "u9", Manager));
        await curator.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, UpdateSigning.SignLibrary(priv, 4, List("A", "B", "C"))));
        Assert.DoesNotContain("Held back", await Say(s, "pinbot-admin", "u9", Manager));

        // what is in memory comes back from the database after a restart
        await s.RestartAsync();
        var cred = follower.DefaultRequestHeaders.Authorization!.Parameter;
        var poll = (await Poll(s.Client(cred)))!;
        Assert.Equal((4, LibraryVPin.Follower), (poll.Library, poll.LibraryRole));

        // unfollow: no part in it any more; the member's tables are not the server's business
        Assert.Contains("No longer following", await Say(s, "pinbot", "u2", 0, Opt("follow", "stop")));
        poll = (await Poll(s.Client(cred)))!;
        Assert.Equal((0, null), (poll.Library, poll.LibraryRole));
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Client(cred).GetAsync(ListUrl)).StatusCode);
        await Say(s, "pinbot", "u2", 0, Opt("follow", "auto"));

        // off: everything answers as if the library never existed
        Assert.Contains("**off**", await Say(s, "pinbot-admin", "u9", Manager, Opt("off", true)));
        Assert.Equal(HttpStatusCode.NotFound, (await s.Client(cred).GetAsync(ListUrl)).StatusCode);
        poll = (await Poll(s.Client(cred)))!;
        Assert.Equal((0, null), (poll.Library, poll.LibraryRole));
        Assert.Equal(0, await s.CountAsync("SELECT count(*) FROM library_list"));
    }

    [Fact]
    public void Comparisons_read_as_plain_sentences()
    {
        Assert.Equal("3 tables to get, 2 differ from the library, 40 already the same", PinBot.Server.Library.LibraryCommands.Comparison(3, 2, 40));
        Assert.Equal("1 table to get", PinBot.Server.Library.LibraryCommands.Comparison(1, 0, 0));
        Assert.Equal("1 table differs from the library, 5 already the same", PinBot.Server.Library.LibraryCommands.Comparison(0, 1, 5));
        Assert.Equal("up to date, all 12 tables the same", PinBot.Server.Library.LibraryCommands.Comparison(0, 0, 12));
    }
}
