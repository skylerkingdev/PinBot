using System.Net;
using System.Net.Http.Json;
using PinBot.Agent.Library;
using PinBot.Contracts;

namespace PinBot.Agent.Tests;

/// <summary>The Library, build step 1 (docs/LIBRARY.md): signing, what a follower refuses, the library folder, comparing.</summary>
public class LibraryListTests
{
    static readonly string Sha = new('a', 64);

    static LibraryList List(params string[] tables) => new(tables.Select(t =>
        new LibraryTable(Path.GetFileNameWithoutExtension(t), [new LibraryFile(LibraryRoles.Table, t, 100, Sha)])).ToList());

    [Fact]
    public void A_list_verifies_only_with_the_curators_key_and_only_as_it_was_signed()
    {
        var (priv, pub) = UpdateSigning.NewKey();
        var (_, otherPub) = UpdateSigning.NewKey();
        var json = List("Attack from Mars.vpx", "Sub/Twilight Zone.vpx").ToJson();
        var signed = UpdateSigning.SignLibrary(priv, 7, json);

        Assert.True(UpdateSigning.VerifyLibrary(signed, pub));
        Assert.Equal("pinbot-library|7|" + UpdateSigning.Sha256Hex(json), System.Text.Encoding.UTF8.GetString(UpdateSigning.LibraryPayload(7, signed.ListSha256)));
        Assert.Equal(2, LibraryList.Parse(signed.List)!.Tables.Count); // the signed text is the list
        Assert.Null(LibraryCheck.Refusal(signed, pub, 0, null));

        Assert.False(UpdateSigning.VerifyLibrary(signed, otherPub));                                    // another key
        Assert.False(UpdateSigning.VerifyLibrary(signed with { Number = 8 }, pub));                     // number changed after signing
        Assert.False(UpdateSigning.VerifyLibrary(signed with { List = json.Replace("Mars", "Marz") }, pub)); // a table swapped in
        Assert.False(UpdateSigning.VerifyLibrary(signed with { Signature = "not base64!" }, pub));
        Assert.Contains("signature", LibraryCheck.Refusal(signed with { List = json + " " }, pub, 0, null));
        Assert.Contains("signature", LibraryCheck.Refusal(signed, otherPub, 0, null));
        Assert.Matches("^[0-9a-f]{4}-[0-9a-f]{4}$", UpdateSigning.ShortKey(pub));
        Assert.NotEqual(UpdateSigning.ShortKey(pub), UpdateSigning.ShortKey(otherPub));
    }

    /// <summary>A server can't bring back an older list, or pass another list off under a number already seen.</summary>
    [Fact]
    public void A_replayed_or_lower_numbered_list_is_refused()
    {
        var (priv, pub) = UpdateSigning.NewKey();
        var five = UpdateSigning.SignLibrary(priv, 5, List("a.vpx", "b.vpx").ToJson());
        var three = UpdateSigning.SignLibrary(priv, 3, List("a.vpx", "b.vpx", "removed-since.vpx").ToJson());
        var otherFive = UpdateSigning.SignLibrary(priv, 5, List("a.vpx").ToJson());
        var six = UpdateSigning.SignLibrary(priv, 6, List("a.vpx").ToJson());

        Assert.Null(LibraryCheck.Refusal(five, pub, 0, null));                                // first list seen
        Assert.Null(LibraryCheck.Refusal(five, pub, 5, five.ListSha256));                     // the same list again (after a restart)
        Assert.Null(LibraryCheck.Refusal(six, pub, 5, five.ListSha256));                      // a newer one
        Assert.Contains("older", LibraryCheck.Refusal(three, pub, 5, five.ListSha256));       // an old list replayed
        Assert.Contains("already seen", LibraryCheck.Refusal(otherFive, pub, 5, five.ListSha256)); // same number, other content
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../outside.vpx")]
    [InlineData("Sub/../../outside.vpx")]
    [InlineData("/rooted.vpx")]
    [InlineData("//server/share/t.vpx")]
    [InlineData("C:/Windows/t.vpx")]
    [InlineData("C:t.vpx")]
    [InlineData("t.vpx:stream")]
    [InlineData("Sub:hidden/t.vpx")]
    [InlineData(@"Sub\t.vpx")]
    [InlineData(@"..\t.vpx")]
    [InlineData("Sub//t.vpx")]
    [InlineData("Sub/./t.vpx")]
    [InlineData("Sub./t.vpx")]
    [InlineData("Sub /t.vpx")]
    [InlineData("NUL.vpx")]
    [InlineData("com1/t.vpx")]
    [InlineData("t?.vpx")]
    [InlineData("")]
    public void A_place_that_could_leave_the_library_folder_refuses_the_whole_list(string place)
    {
        Assert.NotNull(LibraryCheck.PlaceProblem(place));
        Assert.NotNull(LibraryCheck.ListProblem(List("Fine.vpx", place)));
    }

    [Theory]
    [InlineData("Attack from Mars (Bally 1995).vpx")]
    [InlineData("VPX 10.8/Williams/Medieval Madness v1.2.vpx")]
    [InlineData("_kept out on the curator's side only/t.vpx")]
    public void Ordinary_places_are_fine(string place)
    {
        Assert.Null(LibraryCheck.PlaceProblem(place));
        Assert.Null(LibraryCheck.ListProblem(List(place)));
    }

    [Fact]
    public void Each_kind_of_file_allows_only_its_own_extensions_next_to_its_table()
    {
        static LibraryList One(params (string Role, string Place)[] files) =>
            new([new LibraryTable("T", files.Select(f => new LibraryFile(f.Role, f.Place, 1, Sha)).ToList())]);

        Assert.Null(LibraryCheck.ListProblem(One((LibraryRoles.Table, "S/T.vpx"), (LibraryRoles.Sidecar, "S/T.directb2s"),
            (LibraryRoles.Sidecar, "S/T.vbs"), (LibraryRoles.Ini, "S/T.ini"))));

        Assert.Contains("can't be", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.exe"))));
        Assert.Contains("can't be", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vbs"))));
        Assert.Contains("can't be", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), (LibraryRoles.Sidecar, "T.dll"))));
        Assert.Contains("can't be", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), (LibraryRoles.Ini, "T.vbs"))));
        Assert.Contains("can't be", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), (LibraryRoles.Sidecar, "T.vpx.bat"))));
        Assert.Contains("unknown kind", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), ("rom", "afm_113b.zip"))));
        Assert.Contains("not next to its table", LibraryCheck.ListProblem(One((LibraryRoles.Table, "S/T.vpx"), (LibraryRoles.Sidecar, "Other/T.vbs"))));
        Assert.Contains("not next to its table", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), (LibraryRoles.Sidecar, "VPinballX.vbs"))));
        Assert.Contains("not exactly one table", LibraryCheck.ListProblem(One((LibraryRoles.Sidecar, "T.vbs"))));
        Assert.Contains("not exactly one table", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), (LibraryRoles.Table, "T.VPX"))));
        Assert.Contains("twice", LibraryCheck.ListProblem(List("Same.vpx", "same.VPX")));
        Assert.Contains("size or hash", LibraryCheck.ListProblem(new([new LibraryTable("T", [new LibraryFile(LibraryRoles.Table, "T.vpx", 1, "abc")])])));
        Assert.Contains("size or hash", LibraryCheck.ListProblem(new([new LibraryTable("T", [new LibraryFile(LibraryRoles.Table, "T.vpx", -1, Sha)])])));
        Assert.NotNull(LibraryCheck.ListProblem(null));
        Assert.NotNull(LibraryCheck.ListProblem(LibraryList.Parse("""{"tables":[{"name":"T","files":null}]}""")));
        Assert.Null(LibraryList.Parse("not json"));
    }

    [Fact]
    public void The_library_folder_is_the_only_table_folder_or_the_one_chosen()
    {
        Assert.Equal((@"C:\vPinball\Tables", null), LibraryFolder.Pick([@"C:\vPinball\Tables"], null));
        // a folder inside another known table folder is not a second candidate
        Assert.Equal(@"C:\vPinball\Tables", LibraryFolder.Pick([@"C:\vPinball\Tables\New", @"C:\vPinball\Tables", @"c:\vpinball\tables\"], null).Dir);

        var several = LibraryFolder.Pick([@"C:\vPinball\Tables", @"D:\More tables"], null);
        Assert.Null(several.Dir);
        Assert.Contains("--library", several.Problem);
        Assert.Null(LibraryFolder.Pick([], null).Dir);
        Assert.Equal(@"D:\More tables", LibraryFolder.Pick([@"C:\vPinball\Tables", @"D:\More tables"], @"D:\More tables").Dir);
    }

    [Fact]
    public void Folders_starting_with_an_underscore_or_holding_nosync_stay_out_with_everything_under_them()
    {
        var root = TestData.TempDir();
        void Table(string place) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, place))!); File.WriteAllText(Path.Combine(root, place), place); }
        Table("In.vpx");
        Table(@"Williams\Also in.vpx");
        Table(@"Williams\Also in.directb2s");
        Table(@"Williams\Also in.vbs");
        Table(@"Williams\Also in.ini");
        Table(@"Williams\Also in.txt");               // not a part of a table
        Table(@"Williams\Someone else.directb2s");    // no table with this name
        Table(@"_testing\Out.vpx");
        Table(@"_testing\Deeper\Out too.vpx");
        Table(@"Williams\_wip\Out.vpx");
        Table(@"Private\Out.vpx");
        Table(@"Private\Deeper\Out too.vpx");
        File.WriteAllText(Path.Combine(root, "Private", LibraryFolder.NoSyncFile), "");
        Table(@"Not_hidden\In as well.vpx");          // only a leading underscore counts

        Assert.Equal(["In.vpx", "Not_hidden/In as well.vpx", "Williams/Also in.vpx"], LibraryFolder.Tables(root).Select(t => LibraryFolder.PlaceOf(root, t)));

        var list = LibraryFolder.Build(root, new HashCache(Path.Combine(TestData.TempDir(), "cache.json")), () => true);
        Assert.Null(LibraryCheck.ListProblem(list));
        var williams = list.Tables.Single(t => t.Name == "Also in");
        Assert.Equal([(LibraryRoles.Table, "Williams/Also in.vpx"), (LibraryRoles.Sidecar, "Williams/Also in.directb2s"),
            (LibraryRoles.Sidecar, "Williams/Also in.vbs"), (LibraryRoles.Ini, "Williams/Also in.ini")], williams.Files.Select(f => (f.Role, f.Place)));
        var vpx = williams.Files[0];
        Assert.Equal((@"Williams\Also in.vpx".Length, UpdateSigning.Sha256Hex(@"Williams\Also in.vpx")), (vpx.Size, vpx.Sha256));

        // a nosync file in the library folder itself is not a way to empty the library by accident: it only covers subfolders
        File.WriteAllText(Path.Combine(root, LibraryFolder.NoSyncFile), "");
        Assert.Equal(3, LibraryFolder.Tables(root).Count);
    }

    [Fact]
    public void Files_are_hashed_once_and_again_only_when_they_change_and_never_while_a_table_runs()
    {
        var dir = TestData.TempDir();
        var file = Path.Combine(dir, "t.vpx");
        File.WriteAllText(file, "one");
        var cachePath = Path.Combine(dir, "cache.json");

        var cache = new HashCache(cachePath);
        Assert.Equal((3, UpdateSigning.Sha256Hex("one")), cache.Get(file, () => true));
        cache.Get(file, () => true);
        Assert.Equal(1, cache.Reads);
        cache.Save();

        var next = new HashCache(cachePath); // the next start reads nothing, even when asked while a table runs
        Assert.Equal(UpdateSigning.Sha256Hex("one"), next.Get(file, () => false).Sha256);
        Assert.Equal(0, next.Reads);

        File.WriteAllText(file, "two!");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));
        Assert.Throws<LibraryPausedException>(() => next.Get(file, () => false)); // a table runs: the changed file waits
        Assert.Equal(UpdateSigning.Sha256Hex("two!"), next.Get(file, () => true).Sha256);
        Assert.Equal(1, next.Reads);
    }

    [Fact]
    public void A_list_that_lost_more_than_a_fifth_of_its_tables_is_not_published_by_itself()
    {
        var ten = Enumerable.Range(1, 10).Select(i => $"Table {i}.vpx").ToList();
        Assert.Null(LibraryWorker.LostMuch([], ten));                                   // the first list
        Assert.Null(LibraryWorker.LostMuch(ten, ten));
        Assert.Null(LibraryWorker.LostMuch(ten, ten.Skip(2).Append("New.vpx").ToList())); // a fifth gone: still fine
        Assert.Null(LibraryWorker.LostMuch(ten, ten.Select(t => t.ToUpperInvariant()).ToList()));
        Assert.Contains("3 of 10 tables would be removed", LibraryWorker.LostMuch(ten, ten.Skip(3).ToList()));
        Assert.Contains("10 of 10", LibraryWorker.LostMuch(ten, []));                   // an unplugged drive, an emptied folder
        Assert.Contains("1 of 4", LibraryWorker.LostMuch(ten.Take(4).ToList(), ten.Take(3).ToList()));
    }

    /// <summary>What a follower would get, what differs, and what it already has (adopted without a download).</summary>
    [Fact]
    public void A_follower_counts_tables_to_get_tables_that_differ_and_tables_already_the_same()
    {
        var curator = TestData.TempDir();
        var follower = TestData.TempDir();
        void Put(string root, string place, string content) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, place))!); File.WriteAllText(Path.Combine(root, place), content); }

        foreach (var (place, content) in new[]
                 {
                     ("Same.vpx", "same table"), ("Same.directb2s", "same backglass"), ("Same.ini", "curator's view"),
                     (@"Sub\Same too.vpx", "same in a folder"),
                     ("To get.vpx", "only the curator has it"), ("To get.vbs", "its script"),
                     ("Changed.vpx", "the curator's version"),
                     ("Same size.vpx", "content A"),
                     ("No backglass here.vpx", "table"), ("No backglass here.directb2s", "backglass"),
                     ("Other script.vpx", "table"), ("Other script.vbs", "the curator's fix"),
                 }) Put(curator, place, content);
        foreach (var (place, content) in new[]
                 {
                     ("Same.vpx", "same table"), ("Same.directb2s", "same backglass"), ("Same.ini", "the follower's own view"),
                     (@"Sub\Same too.vpx", "same in a folder"),
                     ("Changed.vpx", "the member's own version"),
                     ("Same size.vpx", "content B"),
                     ("No backglass here.vpx", "table"),
                     ("Other script.vpx", "table"), ("Other script.vbs", "the member's own script"),
                     ("Mine only.vpx", "not in the library"),
                 }) Put(follower, place, content);

        var list = LibraryFolder.Build(curator, new HashCache(Path.Combine(TestData.TempDir(), "c.json")), () => true);
        var before = Directory.GetFiles(follower, "*", SearchOption.AllDirectories).ToDictionary(f => f, f => (File.GetLastWriteTimeUtc(f), File.ReadAllText(f)));

        var (counts, problem) = LibraryCheck.Compare(list, follower, new HashCache(Path.Combine(TestData.TempDir(), "f.json")), () => true);
        Assert.Null(problem);
        // the .ini is the follower's own: a different one doesn't make the table differ
        Assert.Equal(new LibraryComparison(ToGet: 1, Differ: 4, Same: 2), counts);

        // nothing was written to the follower's table folder
        Assert.Equal(before, Directory.GetFiles(follower, "*", SearchOption.AllDirectories).ToDictionary(f => f, f => (File.GetLastWriteTimeUtc(f), File.ReadAllText(f))));

        // the curator compared with itself has everything
        Assert.Equal(new LibraryComparison(0, 0, 7), LibraryCheck.Compare(list, curator, new HashCache(Path.Combine(TestData.TempDir(), "s.json")), () => true).Counts);
    }

    [Fact]
    public void A_place_through_a_link_out_of_the_library_folder_refuses_the_list()
    {
        var root = TestData.TempDir();
        var outside = TestData.TempDir();
        File.WriteAllText(Path.Combine(outside, "t.vpx"), "elsewhere");
        Directory.CreateDirectory(Path.Combine(root, "Real"));
        // a junction needs no special rights (a symbolic link does)
        using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(root, "Linked")}\" \"{outside}\"")
               { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
            mk.WaitForExit();
        Assert.True(Directory.Exists(Path.Combine(root, "Linked")), "the junction could not be made");
        try
        {
            Assert.Null(LibraryCheck.LinkProblem(root, "Real/t.vpx"));
            Assert.Null(LibraryCheck.LinkProblem(root, "Not there yet/t.vpx"));
            Assert.Contains("link out of the library folder", LibraryCheck.LinkProblem(root, "Linked/t.vpx"));
            var (counts, problem) = LibraryCheck.Compare(List("Real/t.vpx", "Linked/t.vpx"), root, new HashCache(Path.Combine(TestData.TempDir(), "c.json")), () => true);
            Assert.Null(counts);
            Assert.Contains("Linked/t.vpx", problem);
            // and the curator's side never walks into one
            Assert.Empty(LibraryFolder.Tables(root));
        }
        finally { Directory.Delete(Path.Combine(root, "Linked")); } // removes the junction, not what it points at
        Assert.True(File.Exists(Path.Combine(outside, "t.vpx")));
    }
}

/// <summary>The library's own task on a VPin, against a stand-in for the server.</summary>
[Collection(PinBotHomeCollection.Name)]
public class LibraryWorkerTests
{
    /// <summary>Keeps what a real server would: the published list, and what VPins report.</summary>
    sealed class FakeServer : HttpMessageHandler
    {
        public LibraryPublishRequest? Published;
        public LibraryListResponse? Serve; // what followers are given instead of the published list
        public List<LibraryReport> Reports = [];
        public int Requests;

        public HttpClient Client() => new(this, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            switch (request.Method.Method, request.RequestUri!.AbsolutePath)
            {
                case ("PUT", "/api/v1/agent/library/list"):
                    Published = await request.Content!.ReadFromJsonAsync<LibraryPublishRequest>(ct);
                    return new(HttpStatusCode.NoContent);
                case ("GET", "/api/v1/agent/library/list"):
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(Serve ?? new LibraryListResponse(Published?.PublicKey, Published?.List)) };
                case ("PUT", "/api/v1/agent/library/report"):
                    Reports.Add((await request.Content!.ReadFromJsonAsync<LibraryReport>(ct))!);
                    return new(HttpStatusCode.NoContent);
                default:
                    return new(HttpStatusCode.NotFound);
            }
        }
    }

    /// <summary>One VPin: its own PinBot folder (PINBOT_HOME) and table folder.</summary>
    sealed class VPin(FakeServer server)
    {
        public string Home { get; } = TestData.TempDir();
        public string Tables { get; } = TestData.TempDir();
        public LibraryWorker Worker => _worker ??= Idle(new LibraryWorker(server.Client(), [Tables]));
        LibraryWorker? _worker;

        static LibraryWorker Idle(LibraryWorker w) { w.SetIdle(true, int.MaxValue); return w; } // whatever runs on the test machine

        public void Put(string place, string content) => File.WriteAllText(Path.Combine(Tables, place), content);

        public async Task<LibraryStore> PassAsync(string role, long number)
        {
            var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
            Environment.SetEnvironmentVariable("PINBOT_HOME", Home);
            try
            {
                Worker.Notify(number, role);
                if (role == LibraryVPin.Curator) await Worker.CuratorPassAsync(default);
                else await Worker.FollowerPassAsync(default);
                return LibraryStore.Load();
            }
            finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
        }
    }

    [Fact]
    public async Task The_curators_VPin_signs_and_publishes_its_list_and_a_follower_checks_and_compares_it()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        foreach (var t in new[] { "A", "B", "C", "D", "E" }) curator.Put(t + ".vpx", "table " + t);
        follower.Put("A.vpx", "table A");
        follower.Put("B.vpx", "the member's own B");

        // the curator key is made on first use, kept encrypted, and signs list 1
        var store = await curator.PassAsync(LibraryVPin.Curator, 0);
        var published = server.Published!;
        Assert.Equal((1, 1), (published.List.Number, store.Number));
        Assert.Equal(store.PublicKey, published.PublicKey);
        Assert.True(UpdateSigning.VerifyLibrary(published.List, published.PublicKey));
        Assert.DoesNotContain("PRIVATE KEY", File.ReadAllText(Path.Combine(curator.Home, "library.json")));
        Assert.Equal(curator.Tables, store.Folder);
        Assert.Equal(5, LibraryList.Parse(published.List.List)!.Tables.Count);

        // nothing changed: nothing is published again
        await curator.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal(1, server.Published!.List.Number);

        // the follower takes the curator's key from the server, checks the list and reports what it found
        var seen = await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal((published.PublicKey, 1), (seen.CuratorKey, seen.SeenNumber));
        Assert.Equal(new LibraryReport(1, ToGet: 3, Differ: 1, Same: 1), server.Reports[^1]);
        Assert.Equal(["A.vpx", "B.vpx"], Directory.GetFiles(follower.Tables).Select(Path.GetFileName)); // nothing was copied

        // a change on the curator's VPin: list 2, with the same key
        curator.Put("F.vpx", "table F");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal((2, published.PublicKey), (server.Published!.List.Number, server.Published.PublicKey));
        seen = await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal(new LibraryReport(2, ToGet: 4, Differ: 1, Same: 1), server.Reports[^1]);

        // the server replays list 1: refused, and list 2 stays the newest this VPin has seen
        server.Serve = new LibraryListResponse(published.PublicKey, published.List);
        seen = await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal(2, seen.SeenNumber);
        Assert.Contains("older than list 2", server.Reports[^1].Problem);

        // a list changed on the server after it was signed: refused
        var two = server.Published.List;
        server.Serve = new LibraryListResponse(published.PublicKey, two with { List = two.List.Replace("F.vpx", "G.vpx") });
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Contains("signature", server.Reports[^1].Problem);

        // a correctly signed list with a place outside the folder: refused whole
        var evil = new LibraryList([new LibraryTable("x", [new LibraryFile(LibraryRoles.Table, "../x.vpx", 1, new string('0', 64))])]);
        var (evilKey, evilPub) = UpdateSigning.NewKey();
        server.Serve = new LibraryListResponse(evilPub, UpdateSigning.SignLibrary(evilKey, 9, evil.ToJson()));
        seen = await follower.PassAsync(LibraryVPin.Follower, 9);
        Assert.Contains("refused", server.Reports[^1].Problem);
        Assert.Equal(0, seen.SeenNumber); // the key came from the server (as designed), but the list was never accepted
    }

    [Fact]
    public async Task A_list_that_lost_much_is_held_back_and_reported_instead_of_published()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        for (int i = 1; i <= 10; i++) curator.Put($"Table {i}.vpx", "table " + i);
        await curator.PassAsync(LibraryVPin.Curator, 0);
        Assert.Equal(1, server.Published!.List.Number);
        Assert.Empty(server.Reports); // nothing held, nothing to say

        // three of ten tables gone: not published, and the server is told why
        foreach (var i in new[] { 1, 2, 3 }) File.Delete(Path.Combine(curator.Tables, $"Table {i}.vpx"));
        var store = await curator.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal((1, 1), (server.Published.List.Number, store.Number));
        Assert.Contains("3 of 10 tables would be removed", server.Reports[^1].Problem);
        var reports = server.Reports.Count;
        await curator.PassAsync(LibraryVPin.Curator, 1); // still held: told once
        Assert.Equal(reports, server.Reports.Count);

        // one comes back (two of ten gone): published as list 2
        File.WriteAllText(Path.Combine(curator.Tables, "Table 3.vpx"), "table 3");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal(2, server.Published.List.Number);
        Assert.Equal(8, LibraryList.Parse(server.Published.List.List)!.Tables.Count);

        // the folder can't be reached (an unplugged drive): nothing is published
        Directory.Move(curator.Tables, curator.Tables + "-unplugged");
        await curator.PassAsync(LibraryVPin.Curator, 2);
        Assert.Equal(2, server.Published.List.Number);
        Assert.Contains("can't be reached", server.Reports[^1].Problem);
    }

    /// <summary>Until the server names this VPin the curator's or a follower, the library does nothing at all.</summary>
    [Fact]
    public async Task Without_a_part_in_the_library_a_VPin_reads_sends_and_writes_nothing()
    {
        var server = new FakeServer();
        var vpin = new VPin(server);
        vpin.Put("A.vpx", "table A");
        var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", vpin.Home);
        try
        {
            using var cts = new CancellationTokenSource();
            var run = vpin.Worker.RunAsync(cts.Token);
            vpin.Worker.Notify(0, null);     // what a server with Library off answers
            vpin.Worker.FolderChanged();     // tables change, the VPin is idle
            vpin.Worker.SetIdle(false, 0);
            vpin.Worker.SetIdle(true, int.MaxValue);
            await Task.Delay(300);
            Assert.False(run.IsCompleted);
            Assert.Equal(0, server.Requests);
            Assert.Empty(Directory.GetFileSystemEntries(vpin.Home));

            // named the curator's: the same task publishes by itself
            vpin.Worker.Notify(0, LibraryVPin.Curator);
            for (int i = 0; i < 100 && server.Published is null; i++) await Task.Delay(100);
            Assert.Equal(1, server.Published?.List.Number);

            // Library turned off again: quiet again
            vpin.Worker.Notify(0, null);
            await Task.Delay(100); // a pass under way ends
            var requests = server.Requests;
            vpin.Worker.FolderChanged();
            await Task.Delay(300);
            Assert.Equal(requests, server.Requests);

            cts.Cancel();
            await run; // ends without throwing
        }
        finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
    }

    /// <summary>The server down, a refused request, a damaged state file: the library's task keeps it to itself.</summary>
    [Fact]
    public async Task A_failing_library_never_ends_its_task_or_throws_into_the_session_loop()
    {
        var down = new HttpClient(new Down()) { BaseAddress = new Uri("http://localhost/") };
        var home = TestData.TempDir();
        var tables = TestData.TempDir();
        File.WriteAllText(Path.Combine(tables, "A.vpx"), "table A");
        File.WriteAllText(Path.Combine(home, "library.json"), "{ not json");
        var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", home);
        try
        {
            var worker = new LibraryWorker(down, [tables]);
            using var cts = new CancellationTokenSource();
            var run = worker.RunAsync(cts.Token);
            worker.SetIdle(true, int.MaxValue);
            worker.Notify(0, LibraryVPin.Curator);
            worker.Notify(3, LibraryVPin.Follower);
            worker.FolderChanged();
            await Task.Delay(500);
            Assert.False(run.IsCompleted); // still there, waiting to try again
            cts.Cancel();
            await run;
        }
        finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
    }

    sealed class Down : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("network down");
    }
}
