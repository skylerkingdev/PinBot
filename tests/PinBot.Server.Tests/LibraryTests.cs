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
        Directory.GetFiles(s.LibraryDir!, "*", SearchOption.AllDirectories).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray();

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
        (await AskAsync(s, Command(command == "pinbot" ? "utils library" : "library", new(options), userId: userId, permissions: permissions, command: command)))["content"]!.GetValue<string>();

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

        // the follower's comparison shows on /pinbot utils library, with the key's short form
        Assert.Contains("not up to date with the newest list yet", await Say(s, "pinbot", "u2", 0));
        Assert.Equal(HttpStatusCode.NoContent, (await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(3, ToGet: 3, Differ: 2, Same: 1))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PutAsJsonAsync(ReportUrl, new LibraryReport(3, 1, 1, 1))).StatusCode);
        said = await Say(s, "pinbot", "u2", 0);
        Assert.Contains("**Garage** follows the library (automatic): 3 tables to get, 2 differ from the library, 1 already the same.", said);
        Assert.Contains($"List 3: 4 tables", said);
        Assert.DoesNotContain("ROM", said);
        // what the VPin could not do for ROMs is said there too, for as long as it is so
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(3, Same: 6, RomMissing: 2, RomKept: 1));
        said = await Say(s, "pinbot", "u2", 0);
        Assert.Contains("2 tables came without their ROM: PinBot is not sure where this VPin keeps ROMs. Add them yourself if they are missing.", said);
        Assert.Contains("1 table keeps a ROM or colour file of your own that differs from the library's. PinBot left it as it is.", said);
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(3, ToGet: 3, Differ: 2, Same: 1));
        said = await Say(s, "pinbot", "u2", 0);
        Assert.DoesNotContain("ROM", said);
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
        // a playlist file is one more file of the list: it must be here before the list is published, and followers get it
        // so is a table's score display layout, which the list names apart from the table's other files
        var withPlaylist = new LibraryList(LibraryList.Parse(List("A", "C"))!.Tables
                .Select(t => t.Name == "A" ? t with { Display = new LibraryFile(LibraryRoles.Display, "A.nix", Content("N").Length, ShaOf("N")) } : t).ToList(),
            [new LibraryFile(LibraryRoles.Playlist, "Lists/P.multiball-playlist.json", Content("P").Length, ShaOf("P"))]).ToJson();
        Assert.Equal(HttpStatusCode.Conflict, (await curator.PutAsJsonAsync(ListUrl, new LibraryPublishRequest(pub, UpdateSigning.SignLibrary(priv, 2, withPlaylist)))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, UpdateSigning.SignLibrary(priv, 2, withPlaylist), "A", "C", "P", "N"));
        Assert.Equal(new[] { ShaOf("A"), ShaOf("C"), ShaOf("P"), ShaOf("N") }.Order(StringComparer.Ordinal), Kept(s));
        Assert.Equal(Content("N"), await follower.GetByteArrayAsync($"{FileUrl}/{ShaOf("N")}"));
        Assert.Equal(Content("P"), await follower.GetByteArrayAsync($"{FileUrl}/{ShaOf("P")}"));
        Assert.Contains("List 2: 2 tables", await Say(s, "pinbot-admin", "u9", Manager)); // a playlist is no table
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

        // the limit counts what is really in the folder: the files of the list before stay until the new one is
        // published. A list of one other table fits the limit by itself (19 bytes of 30), but not next to the old one
        s.Settings["PinBot:Library:MinFreeGb"] = "0";
        s.Settings["PinBot:Library:MaxGb"] = (30.0 / (1L << 30)).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        await s.RestartAsync();
        var four = new LibraryPublishRequest(pub, UpdateSigning.SignLibrary(priv, 4, List("D")));
        full = await s.Client(cred).PostAsJsonAsync(UploadUrl, four);
        Assert.Equal(HttpStatusCode.InsufficientStorage, full.StatusCode);
        Assert.Contains("the files of the list before included", (await full.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>())!["why"]!.GetValue<string>());

        // parts of a list that was begun and never published do not stay (they counted, and nothing could finish them)
        s.Settings.Remove("PinBot:Library:MaxGb");
        await s.RestartAsync();
        var cab = s.Client(cred);
        Assert.Equal(HttpStatusCode.OK, (await cab.PostAsJsonAsync(UploadUrl, four)).StatusCode);
        (await PartAsync(cab, ShaOf("D"), 0, Content("D")[..5])).EnsureSuccessStatusCode();
        Assert.Contains(ShaOf("D") + ".part", Kept(s));
        var five = new LibraryPublishRequest(pub, UpdateSigning.SignLibrary(priv, 4, List("C", "E")));
        Assert.Equal(HttpStatusCode.OK, (await cab.PostAsJsonAsync(UploadUrl, five)).StatusCode);
        Assert.Equal([ShaOf("C")], Kept(s));

        // a disk that can't say how much room it has left takes nothing more
        s.Service<PinBot.Server.Library.LibraryService>().Storage.Free = () => null;
        full = await cab.PostAsJsonAsync(UploadUrl, five);
        Assert.Equal(HttpStatusCode.InsufficientStorage, full.StatusCode);
        Assert.Contains("can't tell how much room", (await full.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>())!["why"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_library_folder_that_can_not_be_used_turns_the_library_off_says_so_and_comes_back_by_itself()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var library = s.Service<PinBot.Server.Library.LibraryService>();
        var (curatorId, curator, _) = await s.PairCabinetAsync("Curator PC");
        var (followerId, _, _) = await s.PairCabinetAsync("Garage");
        await OwnAsync(s, curatorId, "u1");
        await OwnAsync(s, followerId, "u2");
        await Say(s, "pinbot-admin", "u9", Manager, Opt("curator", curatorId));
        Assert.True(library.Current.On);
        Assert.Equal(HttpStatusCode.OK, (await curator.GetAsync(ListUrl)).StatusCode);

        // the folder is gone for a while (a disk that fell asleep, a volume that was not there at start)
        var away = s.LibraryDir + "-away";
        Directory.Move(s.LibraryDir!, away);
        try
        {
            await Say(s, "pinbot", "u2", 0, Opt("follow", "auto")); // any change reads the state again
            Assert.False(library.Current.On);
            Assert.Equal(HttpStatusCode.NotFound, (await curator.GetAsync(ListUrl)).StatusCode);
            var said = await Say(s, "pinbot-admin", "u9", Manager);
            Assert.Contains("set up but **off** for now", said);
            Assert.Contains("does not exist", said);
            await library.RecoverAsync(); // what the service does every minute: still gone, still off
            Assert.False(library.Current.On);
        }
        finally { Directory.Move(away, s.LibraryDir!); }

        // no restart and no command: the next look finds the folder, and everything set up before is still so
        await library.RecoverAsync();
        Assert.True(library.Current.On);
        Assert.Null(library.StorageProblem);
        Assert.Equal(HttpStatusCode.OK, (await curator.GetAsync(ListUrl)).StatusCode);
        var back = await Say(s, "pinbot-admin", "u9", Manager);
        Assert.Contains("The library is **on**", back);
        Assert.Contains("1 VPin follows it", back);
    }

    [Fact]
    public void A_library_folder_inside_the_container_is_told_from_a_volume()
    {
        // the container's own mount table, as Docker writes it: the image's files are the mount "/"
        string[] mounts =
        [
            "1045 944 0:251 / / rw,relatime master:412 - overlay overlay rw,lowerdir=/var/lib/docker/overlay2/l/X,upperdir=/u,workdir=/w",
            "1046 1045 0:254 / /proc rw,nosuid,nodev,noexec,relatime - proc proc rw",
            "1052 1045 8:1 /var/lib/docker/volumes/pinbot_library/_data /library rw,relatime master:1 - ext4 /dev/sda1 rw",
            "1053 1045 8:1 /volume1/docker/pinbot/data/updater /updater ro,relatime master:1 - ext4 /dev/sda1 rw",
            "1054 1045 8:1 /volume1/my\\040tables /my\\040tables rw,relatime - ext4 /dev/sda1 rw",
            "1055 1045 8:1 /var/lib/docker/containers/abc/hosts /etc/hosts rw,relatime - ext4 /dev/sda1 rw",
        ];
        Assert.True(PinBot.Server.Library.LibraryStorage.OnVolume("/library", mounts));
        Assert.True(PinBot.Server.Library.LibraryStorage.OnVolume("/library/", mounts));
        Assert.True(PinBot.Server.Library.LibraryStorage.OnVolume("/library/sub", mounts));
        Assert.True(PinBot.Server.Library.LibraryStorage.OnVolume("/my tables", mounts));
        Assert.False(PinBot.Server.Library.LibraryStorage.OnVolume("/library2", mounts));    // only looks alike
        Assert.False(PinBot.Server.Library.LibraryStorage.OnVolume("/app/library", mounts)); // inside the image
        Assert.False(PinBot.Server.Library.LibraryStorage.OnVolume("/tmp", mounts));
        Assert.False(PinBot.Server.Library.LibraryStorage.OnVolume("/", mounts));
        Assert.False(PinBot.Server.Library.LibraryStorage.OnVolume("/library", mounts.Take(2))); // the compose file without the volume
    }

    [Fact]
    public async Task Only_the_button_of_the_held_list_publishes_it_and_a_VPin_can_not_fill_the_server_with_questions()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (curatorId, curator, _) = await s.PairCabinetAsync("Curator PC");
        var (followerId, follower, _) = await s.PairCabinetAsync("Garage");
        await OwnAsync(s, curatorId, "u1");
        await OwnAsync(s, followerId, "u2");
        await Say(s, "pinbot-admin", "u9", Manager, Opt("curator", curatorId));
        await Say(s, "pinbot", "u2", 0, Opt("follow", "auto"));
        var (priv, pub) = UpdateSigning.NewKey();
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, UpdateSigning.SignLibrary(priv, 1, List("A")), "A"));

        // the curator's VPin holds a list back: only a button that names that list confirms it
        var held = ShaOf("the held list");
        await curator.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Problem: "3 of 4 tables would be removed from everyone", Confirm: held));
        Assert.Contains("Nothing to publish", await PressAsync(s, "lib:publish:", "u1"));
        Assert.Contains("Nothing to publish", await PressAsync(s, "lib:publish:" + held[..8], "u1"));
        Assert.Null((await Poll(curator))!.LibraryNote);
        Assert.Contains("publishes the new list", await PressAsync(s, "lib:publish:" + held[..16], "u1"));
        Assert.Equal(held, (await Poll(curator))!.LibraryNote);

        // whatever a VPin reports, only its newest hundred questions are kept
        for (int i = 0; i < 130; i++)
            await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 1, Own: [new LibraryOwn("A.vpx", "A", ShaOf("version " + i))]));
        Assert.Equal(100, await s.CountAsync("SELECT count(*) FROM library_install"));
    }

    [Fact]
    public async Task A_VPin_with_several_table_folders_has_its_owner_choose_the_librarys_in_Discord()
    {
        const string FolderUrl = $"{ApiV1.Prefix}/agent/library/folder";
        await using var s = await TestServer.StartWithDiscordAsync();
        var library = s.Service<PinBot.Server.Library.LibraryService>();
        var (curatorId, curator, _) = await s.PairCabinetAsync("Curator PC");
        var (followerId, follower, _) = await s.PairCabinetAsync("Garage");
        var (_, other, _) = await s.PairCabinetAsync("Someone else");
        await OwnAsync(s, curatorId, "u1");
        await OwnAsync(s, followerId, "u2");
        Assert.Equal(HttpStatusCode.NotFound, (await follower.GetAsync(FolderUrl)).StatusCode); // off: it does not exist
        await Say(s, "pinbot-admin", "u9", Manager, Opt("curator", curatorId));
        await Say(s, "pinbot", "u2", 0, Opt("follow", "auto"));
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(FolderUrl)).StatusCode);
        var (priv, pub) = UpdateSigning.NewKey();
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, UpdateSigning.SignLibrary(priv, 1, List("A")), "A"));

        // the follower's VPin can't tell: its owner is asked once, with one button per folder
        string[] folders = [@"C:\vPinball\Tables 10.9", @"C:\vPinball\VisualPinball\Tables"];
        var unsure = new LibraryReport(1, Problem: "this VPin has 2 table folders, and PinBot can't tell which one is for the library", Folders: folders);
        await follower.PutAsJsonAsync(ReportUrl, unsure);
        await library.NotifyOnceAsync(default);
        await follower.PutAsJsonAsync(ReportUrl, unsure); // said again after a restart: the question stands
        await library.NotifyOnceAsync(default);
        var question = Assert.Single(s.Discord!.Messages.Values, m => m.Channel == "dm-u2").Message;
        Assert.Contains("**Garage** has 2 table folders", question["content"]!.GetValue<string>());
        Assert.Contains(@"2. `C:\vPinball\VisualPinball\Tables`", question["content"]!.GetValue<string>());
        var buttons = question["components"]![0]!["components"]!.AsArray().Select(c => (Id: c!["custom_id"]!.GetValue<string>(), Label: c["label"]!.GetValue<string>())).ToList();
        Assert.Equal(folders, buttons.Select(b => b.Label));
        Assert.Contains("can't tell which one", await Say(s, "pinbot", "u2", 0));
        Assert.Null((await follower.GetFromJsonAsync<LibraryFolderAnswer>(FolderUrl))!.Folder);
        Assert.Equal("auto:0", (await Poll(follower))!.LibraryNote);

        // only the VPin's owner answers, and only with one of the folders the VPin named
        Assert.Contains("can't be answered", await PressAsync(s, buttons[1].Id, "u1"));
        Assert.Contains("can't be answered", await PressAsync(s, buttons[1].Id[..^1] + "7", "u2"));
        Assert.Null((await follower.GetFromJsonAsync<LibraryFolderAnswer>(FolderUrl))!.Folder);
        Assert.Contains(@"**Garage** uses `C:\vPinball\VisualPinball\Tables` for the library", await PressAsync(s, buttons[1].Id, "u2"));
        Assert.Contains("already answered", await PressAsync(s, buttons[0].Id, "u2"));

        // the VPin hears of it at once (its note changed) and is given the folder; no other VPin is
        Assert.StartsWith("auto:0:folder:", (await Poll(follower))!.LibraryNote);
        Assert.Null((await Poll(curator))!.LibraryNote);
        Assert.Equal(folders[1], (await follower.GetFromJsonAsync<LibraryFolderAnswer>(FolderUrl))!.Folder);
        Assert.Null((await curator.GetFromJsonAsync<LibraryFolderAnswer>(FolderUrl))!.Folder);

        // it has its folder now and reports as always: the question is gone
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Same: 1));
        Assert.Equal(0, await s.CountAsync("SELECT count(*) FROM library_folder"));
        Assert.Equal("auto:0", (await Poll(follower))!.LibraryNote);

        // other folders are another question; a long folder keeps its end on the button
        var deep = @"D:\" + new string('x', 90) + @"\Tables";
        await follower.PutAsJsonAsync(ReportUrl, unsure with { Folders = [folders[0], deep] });
        await library.NotifyOnceAsync(default);
        var second = s.Discord.Messages.Values.Where(m => m.Channel == "dm-u2").Select(m => m.Message).Last();
        var label = second["components"]![0]!["components"]![1]!["label"]!.GetValue<string>();
        Assert.Equal(80, label.Length);
        Assert.EndsWith(@"\Tables", label);
        Assert.Contains("can't be answered", await PressAsync(s, buttons[1].Id, "u2")); // the first question's button names nothing now

        // the curator's VPin asks the same way; publishing a list settles it
        await curator.PutAsJsonAsync(ReportUrl, unsure);
        await library.NotifyOnceAsync(default);
        var asked = Assert.Single(s.Discord.Messages.Values, m => m.Channel == "dm-u1").Message;
        Assert.Contains("become the library", asked["content"]!.GetValue<string>());
        Assert.Contains("Held back on the curator's VPin", await Say(s, "pinbot-admin", "u9", Manager));
        var first = asked["components"]![0]!["components"]![0]!["custom_id"]!.GetValue<string>();
        Assert.Contains(@"uses `C:\vPinball\Tables 10.9`", await PressAsync(s, first, "u1"));
        Assert.StartsWith("folder:", (await Poll(curator))!.LibraryNote);
        Assert.Equal(folders[0], (await curator.GetFromJsonAsync<LibraryFolderAnswer>(FolderUrl))!.Folder);
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, UpdateSigning.SignLibrary(priv, 2, List("A", "B")), "A", "B"));
        Assert.Null((await Poll(curator))!.LibraryNote);
        Assert.Equal(1, await s.CountAsync("SELECT count(*) FROM library_folder")); // the follower's second question is still open

        // a VPin nobody paired through Discord has no certain owner: nobody is shown its folders, and nobody may choose
        // (the member with scores on it is only a guess; the folder is then chosen on the VPin itself)
        await using (var conn = new NpgsqlConnection(s.ConnectionString))
        {
            await conn.OpenAsync();
            await Dapper.SqlMapper.ExecuteAsync(conn, "UPDATE cabinet SET paired_by = NULL WHERE id = @followerId", new { followerId });
        }
        var open = second["components"]![0]!["components"]![0]!["custom_id"]!.GetValue<string>();
        Assert.Contains("can't be answered", await PressAsync(s, open, "u2"));
        int dms = s.Discord.Messages.Values.Count(m => m.Channel == "dm-u2");
        await follower.PutAsJsonAsync(ReportUrl, unsure with { Folders = [@"D:\One", @"D:\Two"] });
        await library.NotifyOnceAsync(default);
        Assert.Equal(dms, s.Discord.Messages.Values.Count(m => m.Channel == "dm-u2"));
        Assert.Null((await follower.GetFromJsonAsync<LibraryFolderAnswer>(FolderUrl))!.Folder);

        // Library off: nothing is left to ask
        await Say(s, "pinbot-admin", "u9", Manager, Opt("off", true));
        Assert.Equal(0, await s.CountAsync("SELECT count(*) FROM library_folder"));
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
    public async Task A_member_is_asked_before_their_own_table_is_replaced_and_in_manual_mode_before_anything_is()
    {
        const string InstallsUrl = $"{ApiV1.Prefix}/agent/library/installs";
        await using var s = await TestServer.StartWithDiscordAsync();
        var library = s.Service<PinBot.Server.Library.LibraryService>();
        var (curatorId, curator, _) = await s.PairCabinetAsync("Curator PC");
        var (followerId, follower, _) = await s.PairCabinetAsync("Garage");
        await OwnAsync(s, curatorId, "u1");
        await OwnAsync(s, followerId, "u2");
        await Say(s, "pinbot-admin", "u9", Manager, Opt("curator", curatorId));
        await Say(s, "pinbot", "u2", 0, Opt("follow", "manual"));
        var (priv, pub) = UpdateSigning.NewKey();
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, UpdateSigning.SignLibrary(priv, 1, List("A", "B")), "A", "B"));

        async Task<List<LibraryInstall>> InstallsAsync() => (await follower.GetFromJsonAsync<LibraryInstallsResponse>(InstallsUrl))!.Installs.ToList();
        (string Content, List<string> Buttons) Last()
        {
            var m = s.Discord!.Messages.Where(m => m.Value.Channel == "dm-u2").OrderBy(m => int.Parse(m.Key)).Last().Value.Message;
            return (m["content"]!.GetValue<string>(),
                m["components"] is { } rows ? rows[0]!["components"]!.AsArray().Select(c => c!["custom_id"]!.GetValue<string>()).ToList() : []);
        }

        // manual mode: the VPin says what waits, and the member is asked once for that list
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(1, ToGet: 2, Waiting: 2));
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(1, ToGet: 2, Waiting: 2));
        await library.NotifyOnceAsync(default);
        await library.NotifyOnceAsync(default);
        Assert.Single(s.Discord!.DirectMessages("u2"));
        var (asked, buttons) = Last();
        Assert.Contains("**Garage**: the library changed. 2 tables would be added, updated or removed", asked);
        Assert.Equal(2, buttons.Count);
        Assert.StartsWith("lib:go:", buttons[0]);
        Assert.StartsWith("lib:no:", buttons[1]);
        Assert.Empty(await InstallsAsync()); // nothing for the VPin to do before the yes
        Assert.Equal(HttpStatusCode.Forbidden, (await curator.GetAsync(InstallsUrl)).StatusCode);

        // only the VPin's own member answers; the yes reaches the VPin through its waiting request
        Assert.Contains("can't be answered", await PressAsync(s, buttons[0], "u1"));
        Assert.Equal("manual:0", (await Poll(follower))!.LibraryNote);
        Assert.Contains("installs it the next time no table is running", await PressAsync(s, buttons[0], "u2"));
        Assert.Contains("already answered", await PressAsync(s, buttons[1], "u2"));
        Assert.Equal("manual:1", (await Poll(follower))!.LibraryNote);
        var todo = Assert.Single(await InstallsAsync());
        Assert.Equal((LibraryInstallModes.Changes, 1L), (todo.Mode, todo.Number));
        Assert.Equal(HttpStatusCode.Forbidden, (await curator.PutAsJsonAsync($"{InstallsUrl}/{todo.Id}", new LibraryInstallResult(true))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await follower.PutAsJsonAsync($"{InstallsUrl}/{todo.Id}", new LibraryInstallResult(true))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await follower.PutAsJsonAsync($"{InstallsUrl}/{todo.Id}", new LibraryInstallResult(true))).StatusCode);
        Assert.Empty(await InstallsAsync());
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Same: 2, Added: 2));
        await library.NotifyOnceAsync(default);
        Assert.Equal("📚 **Garage**: added 2 tables from the library.", Last().Content); // and nothing else about that install
        Assert.Equal(2, s.Discord.DirectMessages("u2").Count);

        // a table the member changed: the curator's version is offered, once for each version of it
        var own = new LibraryOwn("Williams/B.vpx", "B", ShaOf("B"));
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 1, Same: 1, Own: [own]));
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 1, Same: 1, Own: [own]));
        await library.NotifyOnceAsync(default);
        await library.NotifyOnceAsync(default);
        Assert.Equal(3, s.Discord.DirectMessages("u2").Count);
        (asked, buttons) = Last();
        Assert.Contains("the library has another version of **B**", asked);
        Assert.Contains("installs it", await PressAsync(s, buttons[0], "u2"));
        todo = Assert.Single(await InstallsAsync());
        Assert.Equal((LibraryInstallModes.Own, "Williams/B.vpx"), (todo.Mode, Assert.Single(todo.Places)));
        await follower.PutAsJsonAsync($"{InstallsUrl}/{todo.Id}", new LibraryInstallResult(true));
        await library.NotifyOnceAsync(default);
        await library.NotifyOnceAsync(default);
        (asked, buttons) = Last();
        Assert.Contains("installed the curator's version of **B**", asked);
        Assert.Equal($"lib:undo:{todo.Id}", Assert.Single(buttons));

        // Undo goes to the VPin the same way, and the same version is not offered again afterwards
        Assert.Contains("puts your own version back", await PressAsync(s, buttons[0], "u2"));
        var undo = Assert.Single(await InstallsAsync());
        Assert.Equal((todo.Id, LibraryInstallModes.Undo, "Williams/B.vpx"), (undo.Id, undo.Mode, Assert.Single(undo.Places)));
        await follower.PutAsJsonAsync($"{InstallsUrl}/{undo.Id}", new LibraryInstallResult(true));
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 1, Same: 1, Own: [own]));
        await library.NotifyOnceAsync(default);
        await library.NotifyOnceAsync(default);
        Assert.Contains("your own version of **B** is back", Last().Content);
        Assert.Equal(5, s.Discord.DirectMessages("u2").Count);

        // another version of it is a new question; "Not now" leaves it; a VPin that could not do it says why
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 2, Own: [own with { Sha256 = ShaOf("B2") }, new LibraryOwn("A.vpx", "A", ShaOf("A"))]));
        await library.NotifyOnceAsync(default);
        (asked, buttons) = Last();
        Assert.Contains("another version of 2 tables: **B**, **A**", asked);
        Assert.Contains("Left as it is", await PressAsync(s, buttons[1], "u2"));
        Assert.Contains("already answered", await PressAsync(s, buttons[0], "u2"));
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 1, Own: [own with { Sha256 = ShaOf("B3") }]));
        await library.NotifyOnceAsync(default);
        await PressAsync(s, Last().Buttons[0], "u2");
        todo = Assert.Single(await InstallsAsync());
        await follower.PutAsJsonAsync($"{InstallsUrl}/{todo.Id}", new LibraryInstallResult(false, "B: not enough free space on D:\\"));
        await library.NotifyOnceAsync(default);
        Assert.Contains("that could not be done: B: not enough free space", Last().Content);

        // a question nobody answers is closed after two weeks; a newer list replaces a question about an older one
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 1, Own: [own with { Sha256 = ShaOf("B4") }]));
        await library.NotifyOnceAsync(default);
        var old = Last().Buttons[0];
        s.Clock.Advance(TimeSpan.FromDays(15));
        await library.NotifyOnceAsync(default);
        Assert.Contains("already answered", await PressAsync(s, old, "u2"));
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, UpdateSigning.SignLibrary(priv, 2, List("A", "B", "C")), "A", "B", "C"));
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(2, ToGet: 1, Same: 2, Waiting: 1));
        await library.NotifyOnceAsync(default);
        var two = Last().Buttons[0];
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, UpdateSigning.SignLibrary(priv, 3, List("A", "B", "C", "D")), "A", "B", "C", "D"));
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(3, ToGet: 2, Same: 2, Waiting: 2));
        Assert.Contains("already answered", await PressAsync(s, two, "u2"));

        // an automatic VPin says that something waits only when a list would replace or remove much there: it is asked
        // the same way. Unfollowing drops every question
        await Say(s, "pinbot", "u2", 0, Opt("follow", "auto"));
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(4, Differ: 9, Same: 20));
        Assert.Equal(0, await s.CountAsync("SELECT count(*) FROM library_install WHERE kind = 'changes' AND number = 4"));
        await follower.PutAsJsonAsync(ReportUrl, new LibraryReport(4, Differ: 9, Same: 20, Waiting: 9));
        Assert.Equal(1, await s.CountAsync("SELECT count(*) FROM library_install WHERE kind = 'changes' AND number = 4 AND state = 'new'"));
        await library.NotifyOnceAsync(default);
        Assert.Contains("9 tables would be added, updated or removed", Last().Content);
        await Say(s, "pinbot", "u2", 0, Opt("follow", "stop"));
        Assert.Equal(0, await s.CountAsync("SELECT count(*) FROM library_install"));
    }

    [Fact]
    public async Task A_table_kept_after_Not_now_can_still_be_taken_from_the_members_own_status()
    {
        const string InstallsUrl = $"{ApiV1.Prefix}/agent/library/installs";
        await using var s = await TestServer.StartWithDiscordAsync();
        var library = s.Service<PinBot.Server.Library.LibraryService>();
        var (curatorId, curator, _) = await s.PairCabinetAsync("Curator PC");
        var (garageId, garage, _) = await s.PairCabinetAsync("Garage");
        var (denId, den, _) = await s.PairCabinetAsync("Den");
        await OwnAsync(s, curatorId, "u1");
        await OwnAsync(s, garageId, "u2");
        await OwnAsync(s, denId, "u3");
        await Say(s, "pinbot-admin", "u9", Manager, Opt("curator", curatorId));
        await Say(s, "pinbot", "u2", 0, Opt("follow", "auto"));
        await Say(s, "pinbot", "u3", 0, Opt("follow", "manual"));
        var (priv, pub) = UpdateSigning.NewKey();
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, UpdateSigning.SignLibrary(priv, 1, List("A", "B", "C")), "A", "B", "C"));

        static (string Content, List<(string Label, string Id)> Buttons) Shown(System.Text.Json.Nodes.JsonObject data) => (data["content"]!.GetValue<string>(),
            data["components"] is System.Text.Json.Nodes.JsonArray rows
                ? rows.SelectMany(r => r!["components"]!.AsArray()).Select(b => (b!["label"]!.GetValue<string>(), b["custom_id"]!.GetValue<string>())).ToList()
                : []);
        async Task<(string Content, List<(string Label, string Id)> Buttons)> StatusAsync(string user)
        {
            var data = await AskAsync(s, Command("utils library", new(), userId: user, permissions: 0, command: "pinbot"));
            Assert.True(IsEphemeral(data)); // only the member sees it
            return Shown(data);
        }
        async Task<(string Content, List<(string Label, string Id)> Buttons)> TakeAsync(string id, string user)
        {
            var r = await SendAsync(s, Press(id, user));
            r.EnsureSuccessStatusCode();
            var json = (await r.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>())!;
            Assert.Equal(7, json["type"]!.GetValue<int>()); // the private answer itself changes: nothing new is posted
            Assert.Empty(json["data"]!["allowed_mentions"]!["parse"]!.AsArray());
            return Shown(json["data"]!.AsObject());
        }
        async Task<List<LibraryInstall>> InstallsAsync() => (await garage.GetFromJsonAsync<LibraryInstallsResponse>(InstallsUrl))!.Installs.ToList();
        // the newest question to a member: its text, and its Install and Not now buttons
        (string Content, List<string> Buttons) Question(string user, string about)
        {
            var m = s.Discord!.Messages.Where(m => m.Value.Channel == "dm-" + user && m.Value.Message["content"]!.GetValue<string>().Contains(about))
                .OrderBy(m => int.Parse(m.Key)).Last().Value.Message;
            return (m["content"]!.GetValue<string>(), m["components"]![0]!["components"]!.AsArray().Select(c => c!["custom_id"]!.GetValue<string>()).ToList());
        }
        var (a, b) = (new LibraryOwn("A.vpx", "A", ShaOf("A")), new LibraryOwn("B.vpx", "B", ShaOf("B")));

        // two tables of the member's own, asked about in one message: nothing is offered while that question is open
        await garage.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 2, Same: 1, Own: [a, b]));
        await library.NotifyOnceAsync(default);
        var question = Question("u2", "has another version");
        Assert.Contains("another version of 2 tables: **A**, **B**", question.Content);
        var (text, buttons) = await StatusAsync("u2");
        Assert.DoesNotContain("keeps your own version", text);
        Assert.Empty(buttons);

        // after "Not now" the status names them, with a button for each
        Assert.Equal("Left as it is. `/pinbot utils library` shows how your VPin compares with the library, and has a button to take the library's version later.",
            await PressAsync(s, question.Buttons[1], "u2"));
        (text, buttons) = await StatusAsync("u2");
        Assert.Contains("**Garage** keeps your own version of 2 tables.", text);
        Assert.Contains("A button below installs the library's version of the table it names. Your version goes to the backups on your VPin; " +
                        "PinBot sends a DM with Undo when it is done.", text);
        Assert.Equal(["A", "B"], buttons.Select(x => x.Label));
        Assert.All(buttons, x => Assert.StartsWith("lib:take:", x.Id));
        var (takeA, takeB) = (buttons[0].Id, buttons[1].Id);
        Assert.Empty(await InstallsAsync());

        // only the VPin's own member gets anywhere with it: someone else sees their own status and nothing is asked for
        var other = await TakeAsync(takeA, "u3");
        Assert.StartsWith("Nothing to do for that table", other.Content);
        Assert.Contains("**Den** follows the library", other.Content);
        Assert.DoesNotContain("Garage", other.Content);
        Assert.StartsWith("Nothing to do for that table", (await TakeAsync(takeA, "u7")).Content); // no VPin at all
        Assert.Empty(await InstallsAsync());

        // the member takes one: that table alone goes to the VPin, and the answer shows what is left
        (text, buttons) = await TakeAsync(takeA, "u2");
        Assert.StartsWith("✅ **Garage** installs the library's version of **A** the next time no table is running.", text);
        Assert.Contains("**Garage** keeps your own version of 1 table.", text);
        Assert.Equal(("B", takeB), Assert.Single(buttons));
        var todo = Assert.Single(await InstallsAsync());
        Assert.Equal((LibraryInstallModes.Own, "A.vpx"), (todo.Mode, Assert.Single(todo.Places)));

        // a second press does nothing more
        Assert.StartsWith("Nothing to do for that table", (await TakeAsync(takeA, "u2")).Content);
        Assert.Single(await InstallsAsync());

        // the VPin did it: the usual message with Undo follows, and only B is still offered
        s.Clock.Advance(TimeSpan.FromMinutes(1));
        await garage.PutAsJsonAsync($"{InstallsUrl}/{todo.Id}", new LibraryInstallResult(true));
        // the report from before the install still names A as the member's own: it is not offered again because of that
        Assert.Equal(("B", takeB), Assert.Single((await StatusAsync("u2")).Buttons));
        await garage.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 1, Same: 2, Own: [b]));
        await library.NotifyOnceAsync(default);
        await library.NotifyOnceAsync(default);
        Assert.Contains(s.Discord!.DirectMessages("u2"), m => m.Contains("installed the curator's version of **A**."));
        (text, buttons) = await StatusAsync("u2");
        Assert.Contains("keeps your own version of 1 table.", text);
        Assert.Equal(takeB, Assert.Single(buttons).Id);

        // the member changes the installed table once more: a report from after the install names it, so it is offered
        // again, without a new question; and no longer when the VPin stops naming it
        s.Clock.Advance(TimeSpan.FromMinutes(1));
        await garage.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 2, Same: 1, Own: [a, b]));
        await library.NotifyOnceAsync(default);
        Assert.Single(s.Discord.DirectMessages("u2"), m => m.Contains("the library has another version of"));
        Assert.Equal(["B", "A"], (await StatusAsync("u2")).Buttons.Select(x => x.Label));
        await garage.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 1, Same: 2, Own: [b]));
        Assert.Equal(takeB, Assert.Single((await StatusAsync("u2")).Buttons).Id);

        // after Undo the table is the member's own again: no new question, and it is offered again
        Assert.Contains("puts your own version back", await PressAsync(s, $"lib:undo:{todo.Id}", "u2"));
        await garage.PutAsJsonAsync($"{InstallsUrl}/{todo.Id}", new LibraryInstallResult(true));
        Assert.Single((await StatusAsync("u2")).Buttons); // the VPin has not said yet that A is the member's own again
        await garage.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 2, Same: 1, Own: [a, b]));
        await library.NotifyOnceAsync(default);
        await library.NotifyOnceAsync(default);
        Assert.Single(s.Discord.DirectMessages("u2"), m => m.Contains("the library has another version of"));
        (text, buttons) = await StatusAsync("u2");
        Assert.Equal(["B", "A"], buttons.Select(x => x.Label));
        var takeA2 = buttons[1].Id;
        Assert.NotEqual(takeA, takeA2);
        Assert.StartsWith("Nothing to do for that table", (await TakeAsync(takeA, "u2")).Content); // the old button is spent

        // a table the member has since made the library's by hand is not offered, and its old button does nothing
        await garage.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 1, Same: 2, Own: [a]));
        (text, buttons) = await StatusAsync("u2");
        Assert.Contains("keeps your own version of 1 table.", text);
        Assert.Equal(("A", takeA2), Assert.Single(buttons));
        Assert.StartsWith("Nothing to do for that table", (await TakeAsync(takeB, "u2")).Content);
        Assert.Empty(await InstallsAsync());

        // another version of it in the library is a new question: the older one is not offered while that is open,
        // and when nobody answers for two weeks the new one is
        await garage.PutAsJsonAsync(ReportUrl, new LibraryReport(1, Differ: 1, Same: 2, Own: [a with { Sha256 = ShaOf("A2") }]));
        await library.NotifyOnceAsync(default);
        Assert.Empty((await StatusAsync("u2")).Buttons);
        Assert.StartsWith("Nothing to do for that table", (await TakeAsync(takeA2, "u2")).Content);
        s.Clock.Advance(TimeSpan.FromDays(15));
        await library.NotifyOnceAsync(default);
        var takeA3 = Assert.Single((await StatusAsync("u2")).Buttons).Id;
        Assert.NotEqual(takeA2, takeA3);

        // a newer list: nothing is offered until the VPin has compared with it, and not a table that left the list
        Assert.Equal(HttpStatusCode.NoContent, await PublishAsync(curator, pub, UpdateSigning.SignLibrary(priv, 2, List("B", "C")), "B", "C"));
        (text, buttons) = await StatusAsync("u2");
        Assert.Contains("not up to date with the newest list yet", text);
        Assert.Empty(buttons);
        Assert.StartsWith("Nothing to do for that table", (await TakeAsync(takeA3, "u2")).Content);
        await garage.PutAsJsonAsync(ReportUrl, new LibraryReport(2, Same: 2));
        Assert.Empty((await StatusAsync("u2")).Buttons);
        Assert.StartsWith("Nothing to do for that table", (await TakeAsync(takeA3, "u2")).Content);
        Assert.Empty(await InstallsAsync());

        // a VPin that reports a problem is offered nothing either, whatever it named before
        await garage.PutAsJsonAsync(ReportUrl, new LibraryReport(2, Differ: 1, Same: 1, Own: [b with { Sha256 = ShaOf("B2") }]));
        await library.NotifyOnceAsync(default);
        await PressAsync(s, Question("u2", "another version of **B**").Buttons[1], "u2");
        var takeB2 = Assert.Single((await StatusAsync("u2")).Buttons).Id;
        await garage.PutAsJsonAsync(ReportUrl, new LibraryReport(2, Problem: "the library's folder is gone"));
        Assert.Empty((await StatusAsync("u2")).Buttons);
        await garage.PutAsJsonAsync(ReportUrl, new LibraryReport(2, Differ: 1, Same: 1, Own: [b with { Sha256 = ShaOf("B2") }]));
        Assert.Equal(takeB2, Assert.Single((await StatusAsync("u2")).Buttons).Id);

        // a VPin that stopped following has nothing to take
        await Say(s, "pinbot", "u2", 0, Opt("follow", "stop"));
        (text, buttons) = await TakeAsync(takeB2, "u2");
        Assert.StartsWith("Nothing to do for that table", text);
        Assert.Contains("**Garage** doesn't follow the library", text);
        Assert.Empty(buttons);
        Assert.Equal(0, await s.CountAsync("SELECT count(*) FROM library_install"));

        // a list's changes (manual mode) are not taken later this way: after "Not now" its Install does nothing
        await den.PutAsJsonAsync(ReportUrl, new LibraryReport(2, ToGet: 2, Waiting: 2));
        await library.NotifyOnceAsync(default);
        var changes = Question("u3", "the library changed").Buttons;
        Assert.Equal("Left as it is. `/pinbot utils library` shows how your VPin compares with the library.", await PressAsync(s, changes[1], "u3"));
        Assert.Contains("already answered", await PressAsync(s, changes[0], "u3"));
        Assert.Empty((await StatusAsync("u3")).Buttons);
        Assert.Empty((await den.GetFromJsonAsync<LibraryInstallsResponse>(InstallsUrl))!.Installs);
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
