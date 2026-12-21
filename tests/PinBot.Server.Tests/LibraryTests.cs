using System.Net;
using System.Net.Http.Json;
using Npgsql;
using PinBot.Contracts;
using static PinBot.Server.Tests.DiscordRequests;

namespace PinBot.Server.Tests;

/// <summary>The Library on the server (docs/LIBRARY.md): the curator setting, the signed list, its files, followers, its messages.</summary>
public class LibraryTests
{
    const string ListUrl = $"{ApiV1.Prefix}/agent/library/list";
    const string ReportUrl = $"{ApiV1.Prefix}/agent/library/report";
    const string UploadUrl = $"{ApiV1.Prefix}/agent/library/upload";
    const string FileUrl = $"{ApiV1.Prefix}/agent/library/file";

    /// <summary>A table's file in these tests: its content follows from its name.</summary>
    static byte[] Content(string table) => System.Text.Encoding.UTF8.GetBytes("the table file of " + table);
    static string ShaOf(byte[] content) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();
    static string ShaOf(string table) => ShaOf(Content(table));

    static string List(params string[] tables) => new LibraryList(tables.Select(t =>
        new LibraryTable(t, [new LibraryFile(LibraryRoles.Table, t + ".vpx", Content(t).Length, ShaOf(t))])).ToList()).ToJson();

    static Task<HttpResponseMessage> PartAsync(HttpClient cab, string sha, long offset, byte[] part) =>
        cab.PutAsync($"{UploadUrl}/{sha}?offset={offset}", new ByteArrayContent(part));

    /// <summary>As the curator's VPin does: ask what the server needs, send it, then publish the list.</summary>
    static async Task<HttpStatusCode> PublishAsync(HttpClient cab, string pub, SignedLibraryList signed, params string[] tables)
    {
        var req = new LibraryPublishRequest(pub, signed);
        var asked = await cab.PostAsJsonAsync(UploadUrl, req);
        if (!asked.IsSuccessStatusCode) return asked.StatusCode;
        foreach (var need in (await asked.Content.ReadFromJsonAsync<LibraryUploadPlan>())!.Files)
        {
            var content = Content(tables.Single(t => ShaOf(t) == need.Sha256));
            (await PartAsync(cab, need.Sha256, need.Have, content[(int)need.Have..])).EnsureSuccessStatusCode();
        }
        return (await cab.PutAsJsonAsync(ListUrl, req)).StatusCode;
    }

    static string[] Kept(TestServer s) =>
        Directory.GetFiles(s.LibraryDir!, "*", SearchOption.AllDirectories).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray();

    static System.Text.Json.Nodes.JsonObject Press(string customId, string userId) => new()
    {
        ["type"] = 3,
        ["user"] = new System.Text.Json.Nodes.JsonObject { ["id"] = userId, ["username"] = "someone" }, // a DM: no guild, no member
        ["message"] = new System.Text.Json.Nodes.JsonObject { ["id"] = "1" },
        ["data"] = new System.Text.Json.Nodes.JsonObject { ["custom_id"] = customId },
    };

    static async Task<string> PressAsync(TestServer s, string customId, string userId)
    {
        var r = await SendAsync(s, Press(customId, userId));
        r.EnsureSuccessStatusCode();
        var json = (await r.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>())!;
        Assert.Equal(7, json["type"]!.GetValue<int>());
        return json["data"]!["content"]!.GetValue<string>();
    }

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
        Assert.Equal(HttpStatusCode.NotFound, (await cab.PostAsJsonAsync(UploadUrl, new LibraryPublishRequest(pub, UpdateSigning.SignLibrary(priv, 1, List("A"))))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PartAsync(cab, ShaOf("A"), 0, Content("A"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cab.GetAsync($"{FileUrl}/{ShaOf("A")}")).StatusCode);
        Assert.Empty(Kept(s));
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.Client().GetAsync(ListUrl)).StatusCode); // a VPin's credential, like every agent call

        // the long poll says so: no number, no part in it; and a VPin from before the library reads the answer as before
        var poll = (await Poll(cab))!;
        Assert.Equal((0, null, null), (poll.Library, poll.LibraryRole, poll.LibraryNote));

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
        // and only once the server has every file the list names
        Assert.Equal(HttpStatusCode.Conflict, (await curator.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, one))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, one, "A", "B", "C"));

        // the follower hears the new number on its long poll and gets the list exactly as it was signed
        Assert.Equal(1, (await Poll(follower))!.Library);
        var got = (await follower.GetFromJsonAsync<LibraryListResponse>(ListUrl))!;
        Assert.Equal((pub, one), (got.PublicKey, got.List));
        Assert.True(UpdateSigning.VerifyLibrary(got.List!, got.PublicKey!));

        // the same or a lower number is never stored again
        Assert.Equal(HttpStatusCode.Conflict, (await curator.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, UpdateSigning.SignLibrary(priv, 1, List("A"))))).StatusCode);
        var three = UpdateSigning.SignLibrary(priv, 3, List("A", "B", "C", "D"));
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, three, "A", "B", "C", "D"));
        Assert.Equal(HttpStatusCode.Conflict, (await curator.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, UpdateSigning.SignLibrary(priv, 2, List("A"))))).StatusCode);
        Assert.Equal(three, (await follower.GetFromJsonAsync<LibraryListResponse>(ListUrl))!.List);

        // the follower's comparison shows on /pinbot library, with the key's short form
        Assert.Contains("not up to date with the newest list yet", await Say(s, "pinbot", "u2", 0));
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
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, UpdateSigning.SignLibrary(priv, 4, List("A", "B", "C")), "A", "B", "C"));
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
        Assert.Empty(Kept(s)); // and its files are gone from the server
    }

    [Fact]
    public async Task A_server_without_a_library_folder_says_what_to_do_and_stays_off()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        s.LibraryDir = null; // as every server set up before the library
        await s.RestartAsync();
        var (id, cab, _) = await s.PairCabinetAsync("Curator PC");
        var said = await Say(s, "pinbot-admin", "u9", Manager, Opt("curator", id));
        Assert.Contains("stays **off**", said);
        Assert.Contains("docs/DEPLOY-NAS.md", said);
        Assert.Null((await Poll(cab))!.LibraryRole);
        Assert.Equal(HttpStatusCode.NotFound, (await cab.GetAsync(ListUrl)).StatusCode);

        // a library that was on, on a server whose folder is taken away: off, and nothing else is touched
        var cred = cab.DefaultRequestHeaders.Authorization!.Parameter;
        s.LibraryDir = Directory.CreateTempSubdirectory("pinbot-library-").FullName;
        await s.RestartAsync();
        Assert.Contains("**on**", await Say(s, "pinbot-admin", "u9", Manager, Opt("curator", id)));
        Assert.Equal(LibraryVPin.Curator, (await Poll(s.Client(cred)))!.LibraryRole);
        var dir = s.LibraryDir;
        s.LibraryDir = null;
        await s.RestartAsync();
        var poll = (await Poll(s.Client(cred)))!;
        Assert.Equal((0, null), (poll.Library, poll.LibraryRole));
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public async Task Files_come_from_the_curators_VPin_in_parts_are_checked_and_go_to_followers()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (curatorId, curator, _) = await s.PairCabinetAsync("Curator PC");
        var (followerId, follower, _) = await s.PairCabinetAsync("Garage");
        var (_, other, _) = await s.PairCabinetAsync("Someone else");
        await OwnAsync(s, curatorId, "u1");
        await OwnAsync(s, followerId, "u2");
        await Say(s, "pinbot-admin", "u9", Manager, Opt("curator", curatorId));
        await Say(s, "pinbot", "u2", 0, Opt("follow", "auto"));
        var (priv, pub) = UpdateSigning.NewKey();
        var one = new LibraryPublishRequest(pub, UpdateSigning.SignLibrary(priv, 1, List("A", "B")));
        var (a, b) = (Content("A"), Content("B"));

        // nothing is taken before the server has seen the signed list that names it, and only from the curator's VPin
        Assert.Equal(HttpStatusCode.Conflict, (await PartAsync(curator, ShaOf("A"), 0, a)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.PostAsJsonAsync(UploadUrl, one)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await curator.PostAsJsonAsync(UploadUrl, one with { PublicKey = UpdateSigning.NewKey().PublicBase64 })).StatusCode);
        var plan = (await (await curator.PostAsJsonAsync(UploadUrl, one)).Content.ReadFromJsonAsync<LibraryUploadPlan>())!;
        Assert.Equal(new[] { (ShaOf("A"), (long)a.Length, 0L), (ShaOf("B"), (long)b.Length, 0L) }, plan.Files.Select(f => (f.Sha256, f.Size, f.Have)));
        Assert.Equal(HttpStatusCode.Forbidden, (await PartAsync(follower, ShaOf("A"), 0, a)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PartAsync(curator, ShaOf("C"), 0, Content("C"))).StatusCode); // not in the list

        // B goes up in two parts; a part that does not continue where the file stops is refused with that place
        var first = await PartAsync(curator, ShaOf("B"), 0, b[..5]);
        Assert.Equal((HttpStatusCode.OK, 5L), (first.StatusCode, (await first.Content.ReadFromJsonAsync<LibraryPartResult>())!.Have));
        var again = await PartAsync(curator, ShaOf("B"), 0, b[..5]);
        Assert.Equal((HttpStatusCode.Conflict, 5L), (again.StatusCode, (await again.Content.ReadFromJsonAsync<LibraryPartResult>())!.Have));
        // asked again after an interruption, the server says how much it has
        plan = (await (await curator.PostAsJsonAsync(UploadUrl, one)).Content.ReadFromJsonAsync<LibraryUploadPlan>())!;
        Assert.Equal(5, plan.Files.Single(f => f.Sha256 == ShaOf("B")).Have);
        Assert.Equal(HttpStatusCode.Conflict, (await PartAsync(curator, ShaOf("B"), 5, [.. b[5..], 1, 2, 3])).StatusCode); // more than the list names
        var rest = await PartAsync(curator, ShaOf("B"), 5, b[5..]);
        Assert.Equal((HttpStatusCode.OK, (long)b.Length), (rest.StatusCode, (await rest.Content.ReadFromJsonAsync<LibraryPartResult>())!.Have));

        // content that does not match its hash is thrown away, and the list can't be published without it
        var wrong = a.ToArray();
        wrong[0] ^= 1;
        var refused = await PartAsync(curator, ShaOf("A"), 0, wrong);
        Assert.Equal((HttpStatusCode.Conflict, 0L), (refused.StatusCode, (await refused.Content.ReadFromJsonAsync<LibraryPartResult>())!.Have));
        Assert.Equal(HttpStatusCode.Conflict, (await curator.PutAsJsonAsync(ListUrl, one)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await follower.GetAsync($"{FileUrl}/{ShaOf("B")}")).StatusCode); // not part of a published list yet
        Assert.Equal(HttpStatusCode.OK, (await PartAsync(curator, ShaOf("A"), 0, a)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await curator.PutAsJsonAsync(ListUrl, one)).StatusCode);
        Assert.Equal(new[] { ShaOf("A"), ShaOf("B") }.Order(StringComparer.Ordinal), Kept(s));

        // followers and the curator's VPin get the files, whole or from where a download stopped; nobody else does
        Assert.Equal(b, await follower.GetByteArrayAsync($"{FileUrl}/{ShaOf("B")}"));
        var ranged = new HttpRequestMessage(HttpMethod.Get, $"{FileUrl}/{ShaOf("B")}");
        ranged.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(5, b.Length - 1);
        var piece = await follower.SendAsync(ranged);
        Assert.Equal(HttpStatusCode.PartialContent, piece.StatusCode);
        Assert.Equal(b[5..], await piece.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync($"{FileUrl}/{ShaOf("B")}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.Client().GetAsync($"{FileUrl}/{ShaOf("B")}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await follower.GetAsync($"{FileUrl}/{ShaOf("C")}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await follower.GetAsync($"{FileUrl}/not-a-hash")).StatusCode);
        Assert.Contains("0 GB on this server", await Say(s, "pinbot-admin", "u9", Manager));

        // a new list: only its files stay on the server
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, UpdateSigning.SignLibrary(priv, 2, List("A", "C")), "A", "C"));
        Assert.Equal(new[] { ShaOf("A"), ShaOf("C") }.Order(StringComparer.Ordinal), Kept(s));
        Assert.Equal(HttpStatusCode.NotFound, (await follower.GetAsync($"{FileUrl}/{ShaOf("B")}")).StatusCode);

        // the size limit and the free space the disk must keep: refused before a byte is sent, with the reason
        var cred = curator.DefaultRequestHeaders.Authorization!.Parameter;
        var three = new LibraryPublishRequest(pub, UpdateSigning.SignLibrary(priv, 3, List("A", "C", "D")));
        s.Settings["PinBot:Library:MaxGb"] = "0.00000001"; // about ten bytes
        await s.RestartAsync();
        var full = await s.Client(cred).PostAsJsonAsync(UploadUrl, three);
        Assert.Equal(HttpStatusCode.InsufficientStorage, full.StatusCode);
        Assert.Contains("its limit is", (await full.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>())!["why"]!.GetValue<string>());
        s.Settings.Remove("PinBot:Library:MaxGb");
        s.Settings["PinBot:Library:MinFreeGb"] = "100000000";
        await s.RestartAsync();
        full = await s.Client(cred).PostAsJsonAsync(UploadUrl, three);
        Assert.Equal(HttpStatusCode.InsufficientStorage, full.StatusCode);
        Assert.Contains("keeps free", (await full.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>())!["why"]!.GetValue<string>());
        // a list whose files are all here needs no room: it still publishes
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(s.Client(cred), pub, UpdateSigning.SignLibrary(priv, 3, List("C")), "C"));
        Assert.Equal([ShaOf("C")], Kept(s));
    }

    [Fact]
    public async Task The_curator_is_asked_before_a_list_that_lost_much_is_published_and_followers_are_told_what_changed()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var library = s.Service<PinBot.Server.Library.LibraryService>();
        var (curatorId, curator, _) = await s.PairCabinetAsync("Curator PC");
        var (followerId, follower, _) = await s.PairCabinetAsync("Garage");
        await OwnAsync(s, curatorId, "u1");
        await OwnAsync(s, followerId, "u2");
        await Say(s, "pinbot-admin", "u9", Manager, Opt("curator", curatorId));
        await Say(s, "pinbot", "u2", 0, Opt("follow", "manual"));
        Assert.Equal("manual:0", (await Poll(follower))!.LibraryNote);
        await Say(s, "pinbot", "u2", 0, Opt("follow", "auto"));
        Assert.Equal("auto:0", (await Poll(follower))!.LibraryNote);
        Assert.Null((await Poll(curator))!.LibraryNote);
        var (priv, pub) = UpdateSigning.NewKey();
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, UpdateSigning.SignLibrary(priv, 1, List("A", "B", "C")), "A", "B", "C"));
        await library.NotifyOnceAsync(default);
        Assert.Empty(s.Discord!.Messages);

        // the curator's VPin holds a list back and names it: the curator is asked once, with two buttons
        var held = UpdateSigning.Sha256Hex(List("A"));
        await curator.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Problem: "2 of 3 tables would be removed from everyone: the list was not published", Confirm: held));
        await library.NotifyOnceAsync(default);
        await library.NotifyOnceAsync(default);
        var question = Assert.Single(s.Discord.Messages.Values, m => m.Channel == "dm-u1").Message;
        Assert.Contains("2 of 3 tables would be removed", question["content"]!.GetValue<string>());
        var buttons = question["components"]![0]!["components"]!.AsArray().Select(c => c!["custom_id"]!.GetValue<string>()).ToList();
        Assert.Equal([$"lib:publish:{held[..16]}", "lib:keep"], buttons);

        // only the curator decides; "keep" changes nothing; "publish" tells their VPin which list they meant
        Assert.Contains("Only the curator", await PressAsync(s, buttons[0], "u2"));
        Assert.Contains("stays as it is", await PressAsync(s, buttons[1], "u1"));
        Assert.Null((await Poll(curator))!.LibraryNote);
        Assert.Contains("Nothing to publish", await PressAsync(s, $"lib:publish:{new string('0', 16)}", "u1"));
        Assert.Contains("publishes the new list", await PressAsync(s, buttons[0], "u1"));
        Assert.Equal(held, (await Poll(curator))!.LibraryNote);
        Assert.Equal("auto:0", (await Poll(follower))!.LibraryNote); // nobody else hears of it

        // the VPin publishes it: the question is settled
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, UpdateSigning.SignLibrary(priv, 2, List("A")), "A"));
        Assert.Null((await Poll(curator))!.LibraryNote);
        Assert.DoesNotContain("Held back", await Say(s, "pinbot-admin", "u9", Manager));

        // what a follower's VPin did is told to its member once, added up while Discord can't be reached
        s.Discord.FailDmsTo.Add("u2");
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(2, Same: 1, Added: 2, Updated: 1));
        await library.NotifyOnceAsync(default);
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(2, Same: 1, Removed: 2));
        s.Discord.FailDmsTo.Clear();
        await library.NotifyOnceAsync(default);
        await library.NotifyOnceAsync(default);
        Assert.Equal(["📚 **Garage**: added 2 tables, updated 1, removed 2 from the library."], s.Discord.DirectMessages("u2"));

        // the curator's VPin was set up again (a new key): every follower's member is told, once
        var (priv2, pub2) = UpdateSigning.NewKey();
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub2, UpdateSigning.SignLibrary(priv2, 1, List("A")), "A"));
        await library.NotifyOnceAsync(default);
        await library.NotifyOnceAsync(default);
        Assert.Equal(2, s.Discord.DirectMessages("u2").Count);
        Assert.Contains($"curator key changed to `{UpdateSigning.ShortKey(pub2)}`", s.Discord.DirectMessages("u2")[^1]);
        Assert.Single(s.Discord.DirectMessages("u1")); // the curator was only ever asked the one question
    }

    [Fact]
    public async Task A_table_file_the_library_placed_starts_no_question_about_it()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (id, cab, _) = await s.PairCabinetAsync("Garage");
        await OwnAsync(s, id, "u2");
        static TableFile File(string table, string version, bool fromLibrary = false) => // each table has a ROM of its own
            new(table, table switch { "24" => "twenty4_150", "Mine" => "mm_109c", _ => "afm_113b" }, table, version, "someone", new string('a', 64), FromLibrary: fromLibrary);
        async Task ReportAsync(params TableFile[] files) =>
            (await cab.PutAsJsonAsync($"{ApiV1.Prefix}/agent/inventory", new InventoryRequest([TestServer.Table("twenty4_150", "24")], "test", files))).EnsureSuccessStatusCode();

        await ReportAsync(File("24", "1.0"), File("Mine", "1.0")); // the first report: silent
        // the library updates one table and adds another; the member updates their own
        await ReportAsync(File("24", "2.0", fromLibrary: true), File("New from the library", "1.0", fromLibrary: true), File("Mine", "1.1"));
        Assert.Equal(1, await s.CountAsync("SELECT count(*) FROM table_update"));
        Assert.Equal(1, await s.CountAsync("SELECT count(*) FROM table_update WHERE table_name = 'Mine'"));
        // and what the library placed is the known state: the same files again are no change either
        await ReportAsync(File("24", "2.0"), File("New from the library", "1.0"), File("Mine", "1.1"));
        Assert.Equal(1, await s.CountAsync("SELECT count(*) FROM table_update"));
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
