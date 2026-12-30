using System.Net;
using System.Net.Http.Json;
using PinBot.Agent.Discovery;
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
    [InlineData("My tables/Williams/Medieval Madness v1.2.vpx")]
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
        Assert.Contains("unknown kind", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), ("playlist", "All.multiball-playlist.json"))));

        // the score display layout has an entry of its own, and nothing else may stand there
        static string? Display(string role, string place) => LibraryCheck.ListProblem(
            new([new LibraryTable("T", [new LibraryFile(LibraryRoles.Table, "S/T.vpx", 1, Sha)], Display: new LibraryFile(role, place, 1, Sha))]));
        Assert.Null(Display(LibraryRoles.Display, "S/T.nix"));
        Assert.Contains("can't be", Display(LibraryRoles.Display, "S/T.exe"));
        Assert.Contains("not next to its table", Display(LibraryRoles.Display, "S/Other.nix"));
        Assert.Contains("leaves its folder", Display(LibraryRoles.Display, "../T.nix"));
        Assert.Contains("where it belongs", Display(LibraryRoles.Sidecar, "S/T.vbs"));
        Assert.Contains("where it belongs", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), (LibraryRoles.Display, "T.nix"))));

        // PinMAME's files are named by role, not by a place under the library folder
        Assert.Null(LibraryCheck.ListProblem(One((LibraryRoles.Table, "S/T.vpx"), (LibraryRoles.Rom, "afm_113b.zip"),
            (LibraryRoles.Color, "afm_113b/pin2dmd.pal"), (LibraryRoles.Color, "afm_113b/afm_113b.cRZ"))));
        Assert.Contains("not a place for a rom", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), (LibraryRoles.Rom, "roms/afm_113b.zip"))));
        Assert.Contains("leaves its folder", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), (LibraryRoles.Rom, ".."))));
        Assert.Contains("can't be", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), (LibraryRoles.Rom, "afm_113b.exe"))));
        Assert.Contains("can't be", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), (LibraryRoles.Color, "afm_113b/run.bat"))));
        Assert.Contains("not a place for a color", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), (LibraryRoles.Color, "pin2dmd.pal"))));
        Assert.Contains("leaves its folder", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), (LibraryRoles.Color, "../pin2dmd.pal"))));
        Assert.Contains("more than one ROM", LibraryCheck.ListProblem(One((LibraryRoles.Table, "T.vpx"), (LibraryRoles.Rom, "a.zip"), (LibraryRoles.Rom, "b.zip"))));
        // two tables may use the same ROM, but not with different content
        var rom = new LibraryFile(LibraryRoles.Rom, "afm_113b.zip", 5, Sha);
        LibraryTable Uses(string name, LibraryFile r) => new(name, [new LibraryFile(LibraryRoles.Table, name + ".vpx", 1, Sha), r]);
        Assert.Null(LibraryCheck.ListProblem(new([Uses("A", rom), Uses("B", rom)])));
        Assert.Contains("different content", LibraryCheck.ListProblem(new([Uses("A", rom), Uses("B", rom with { Size = 6 })])));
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
        Assert.Equal(new FolderPick(@"C:\vPinball\Tables", null), LibraryFolder.Pick([@"C:\vPinball\Tables"], null));
        // a folder inside another known table folder is not a second candidate
        Assert.Equal(@"C:\vPinball\Tables", LibraryFolder.Pick([@"C:\vPinball\Tables\New", @"C:\vPinball\Tables", @"c:\vpinball\tables\"], null).Dir);

        var several = LibraryFolder.Pick([@"C:\vPinball\Tables", @"D:\More tables"], null);
        Assert.Null(several.Dir);
        Assert.Contains("--library", several.Problem);
        Assert.Null(LibraryFolder.Pick([], null).Dir);
        Assert.Equal(@"D:\More tables", LibraryFolder.Pick([@"C:\vPinball\Tables", @"D:\More tables"], @"D:\More tables").Dir);
    }

    [Fact]
    public void Among_several_table_folders_PinBot_picks_only_when_nothing_speaks_for_another()
    {
        string a = TestData.TempDir(), b = TestData.TempDir(), empty = TestData.TempDir();
        File.WriteAllText(Path.Combine(a, "A.vpx"), "table A");
        Directory.CreateDirectory(Path.Combine(b, "Williams"));
        File.WriteAllText(Path.Combine(b, "Williams", "B.vpx"), "table B");
        Directory.CreateDirectory(Path.Combine(empty, "_old"));
        File.WriteAllText(Path.Combine(empty, "_old", "C.vpx"), "kept out of every library"); // no table by the library's rules

        // a folder without any table is nobody's collection
        var one = LibraryFolder.Pick([empty, b], null);
        Assert.Equal((b, "the only table folder with tables in it"), (one.Dir, one.Why));

        // two folders with tables: PinBot does not guess; the owner is asked to choose between exactly these
        var unsure = LibraryFolder.Pick([a, empty, b], null);
        Assert.Null(unsure.Dir);
        Assert.Equal([a, b], unsure.Choices);
        Assert.Contains("Discord", unsure.Problem);
        Assert.Contains("--library", unsure.Problem);

        // unless VPX's own settings name one of them as its table folder (and not the other too)
        var vpx = LibraryFolder.Pick([a, b], null, [b + "\\"]);
        Assert.Equal((b, "the table folder VPX is set to use"), (vpx.Dir, vpx.Why));
        Assert.Equal(b, LibraryFolder.Pick([a, b], null, [Path.Combine(b, "Williams")]).Dir);
        Assert.Null(LibraryFolder.Pick([a, b], null, [a, b]).Dir);
        Assert.Null(LibraryFolder.Pick([a, b], null, [@"X:\Somewhere else"]).Dir);
        // an empty folder VPX names does not win over the folder that has the tables
        Assert.Equal(b, LibraryFolder.Pick([empty, b], null, [empty]).Dir);

        // what was chosen stays, whatever the folders look like later
        Assert.Equal(a, LibraryFolder.Pick([a, b], a, [b]).Dir);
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

        // every table moved into a folder of its own: still asked, but not called a removal
        var foldered = ten.Select(t => $"{Path.GetFileNameWithoutExtension(t)}/{t}").ToList();
        var all = LibraryWorker.LostMuch(ten, foldered)!;
        Assert.Contains("10 of 10 tables are in a new place", all);
        Assert.DoesNotContain("removed", all);
        // some moved, some gone: both are said
        Assert.Contains("2 of 10 tables would be removed from everyone, and 3 are in a new place",
            LibraryWorker.LostMuch(ten, foldered.Take(3).Concat(ten.Skip(5)).ToList()));
        // a second copy of a table that stays is no move of one that went
        Assert.Contains("3 of 11 tables would be removed from everyone:", LibraryWorker.LostMuch(ten.Append("a/Table 4.vpx").ToList(), ten.Skip(3).Append("a/Table 4.vpx").Append("b/Table 4.vpx").ToList()));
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
    /// <summary>Keeps what a real server would: the files, the published list, and what VPins report.</summary>
    sealed class FakeServer : HttpMessageHandler
    {
        public LibraryPublishRequest? Published;
        public LibraryListResponse? Serve; // what followers are given instead of the published list
        public List<LibraryReport> Reports = [];
        public Dictionary<string, byte[]> Files = [];
        public Dictionary<string, byte[]> Parts = [];
        public string? NoRoom;
        public int Requests, Uploads, Downloads;
        public List<LibraryInstall> Installs = []; // what the member said yes to in Discord
        public List<(long Id, LibraryInstallResult Result)> Answers = [];
        public Action<string>? OnDownload; // called with the Range of each download
        public bool IgnoreRange; // a server (or something in between) that sends the whole file whatever was asked for
        public Action? OnUpload;
        public string? FolderAnswer; // the folder the VPin's owner chose in Discord

        public HttpClient Client() => new(this, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };

        static string Sha(byte[] b) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b)).ToLowerInvariant();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var path = request.RequestUri!.AbsolutePath;
            const string api = "/api/v1/agent/library/";
            switch (request.Method.Method, path)
            {
                case ("POST", api + "upload"):
                {
                    if (NoRoom is not null) return new(HttpStatusCode.InsufficientStorage) { Content = JsonContent.Create(new { why = NoRoom }) };
                    var next = (await request.Content!.ReadFromJsonAsync<LibraryPublishRequest>(ct))!;
                    var needs = LibraryList.Parse(next.List.List)!.AllFiles().DistinctBy(f => f.Sha256)
                        .Where(f => !Files.ContainsKey(f.Sha256))
                        .Select(f => new LibraryNeed(f.Sha256, f.Size, Parts.TryGetValue(f.Sha256, out var p) ? p.Length : 0)).ToList();
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new LibraryUploadPlan(needs)) };
                }
                case ("PUT", api + "list"):
                {
                    var next = (await request.Content!.ReadFromJsonAsync<LibraryPublishRequest>(ct))!;
                    if (LibraryList.Parse(next.List.List)!.AllFiles().Any(f => !Files.ContainsKey(f.Sha256)))
                        return new(HttpStatusCode.Conflict);
                    Published = next;
                    return new(HttpStatusCode.NoContent);
                }
                case ("GET", api + "list"):
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(Serve ?? new LibraryListResponse(Published?.PublicKey, Published?.List)) };
                case ("GET", api + "folder"):
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new LibraryFolderAnswer(FolderAnswer)) };
                case ("GET", api + "installs"):
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new LibraryInstallsResponse(Installs.ToList())) };
                case ("PUT", api + "report"):
                    Reports.Add((await request.Content!.ReadFromJsonAsync<LibraryReport>(ct))!);
                    return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Put && path.StartsWith(api + "upload/"))
            {
                Interlocked.Increment(ref Uploads);
                var sha = path[(api + "upload/").Length..];
                var offset = long.Parse(request.RequestUri.Query.Split("offset=")[1]);
                var have = Parts.TryGetValue(sha, out var p) ? p : [];
                if (offset != have.Length)
                    return new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new LibraryPartResult(have.Length)) };
                var all = have.Concat(await request.Content!.ReadAsByteArrayAsync(ct)).ToArray();
                Parts[sha] = all;
                if (Sha(all) == sha) { Files[sha] = all; Parts.Remove(sha); }
                OnUpload?.Invoke();
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new LibraryPartResult(all.Length)) };
            }
            if (request.Method == HttpMethod.Put && path.StartsWith(api + "installs/"))
            {
                var id = long.Parse(path[(api + "installs/").Length..]);
                Answers.Add((id, (await request.Content!.ReadFromJsonAsync<LibraryInstallResult>(ct))!));
                Installs.RemoveAll(i => i.Id == id);
                return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Get && path.StartsWith(api + "file/"))
            {
                Interlocked.Increment(ref Downloads);
                if (!Files.TryGetValue(path[(api + "file/").Length..], out var file)) return new(HttpStatusCode.NotFound);
                var range = request.Headers.Range!.Ranges.Single();
                OnDownload?.Invoke($"{range.From}-{range.To}");
                if (IgnoreRange) return new(HttpStatusCode.OK) { Content = new ByteArrayContent(file) };
                var piece = file.AsSpan((int)range.From!.Value, (int)(range.To!.Value - range.From.Value + 1)).ToArray();
                return new(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(piece) };
            }
            return new(HttpStatusCode.NotFound);
        }
    }

    /// <summary>One VPin: its own PinBot folder (PINBOT_HOME), table folder and PinMAME folder.</summary>
    sealed class VPin
    {
        public string Home { get; }
        public string Tables { get; }
        public string PinMame { get; } = TestData.TempDir();
        public string Roms => Path.Combine(PinMame, "roms");
        public List<TableInfo> Known = [];
        public LibraryWorker Worker { get; }

        /// <param name="plugin">VPX 10.9's PinMAME plugin: true with PinMAMEPath set to this VPin's PinMAME folder, false
        /// with no PinMAME folder at all (PinMAMEPath empty, no VPinMAME registered); null: a VPX without the plugin</param>
        /// <param name="same">the VPin this one is, after a restart: its PinBot folder and its tables</param>
        /// <param name="setups">its VPX setups, from its table folder and its PinMAME folder, instead of the one above</param>
        public VPin(FakeServer server, bool pinmame = true, bool? plugin = null, VPin? same = null, Func<string, string, VpxSetup[]>? setups = null)
        {
            (Home, Tables) = (same?.Home ?? TestData.TempDir(), same?.Tables ?? TestData.TempDir());
            if (pinmame) Directory.CreateDirectory(Roms);
            var launch = new VpxLaunch(@"C:\vpx\VPinballX64.exe");
            var setup = plugin switch
            {
                true => new VpxSetup(launch, new Version(10, 9), null, true, Path.Combine(PinMame, "nvram"), "test", [Tables], null, PinMame, Roms),
                false => new VpxSetup(launch, new Version(10, 9), null, true, null, "test", [Tables], "PinMAMEPath is empty and VPinMAME is not registered", NoPinMame: true),
                null => new VpxSetup(launch, null, null, false, Path.Combine(PinMame, "nvram"), "test", [Tables], null, PinMame, Roms),
            };
            Worker = new LibraryWorker(server.Client(), () => new Installations([], [Tables], [], [], SetupList: setups?.Invoke(Tables, PinMame) ?? [setup]), () => Known);
            Worker.SetIdle(true);
        }

        public string At(string place) => Path.Combine(Tables, place.Replace('/', '\\'));
        public void Put(string place, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At(place))!);
            File.WriteAllText(At(place), content);
        }
        public string? Read(string place) => File.Exists(At(place)) ? File.ReadAllText(At(place)) : null;

        /// <summary>A table whose ROM PinBot has seen it use.</summary>
        public void Uses(string place, string rom) =>
            Known.Add(new TableInfo(At(place), rom, RomSource.Observed, [rom], "", null, NvState.NotCreatedYet, [], false, null));

        public T In<T>(Func<T> f)
        {
            var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
            Environment.SetEnvironmentVariable("PINBOT_HOME", Home);
            try { return f(); }
            finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
        }

        public async Task<LibraryStore> PassAsync(string role, long number, string? note = null)
        {
            var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
            Environment.SetEnvironmentVariable("PINBOT_HOME", Home);
            try
            {
                Worker.Notify(number, role, note);
                if (role == LibraryVPin.Curator) await Worker.CuratorPassAsync(default);
                else await Worker.FollowerPassAsync(default);
                return LibraryStore.Load();
            }
            finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
        }

        public string[] Backups() => Directory.Exists(Path.Combine(Tables, LibraryInstaller.BackupFolder))
            ? Directory.GetFiles(Path.Combine(Tables, LibraryInstaller.BackupFolder), "*", SearchOption.AllDirectories).Select(f => Path.GetFileName(f)!).Order().ToArray()
            : [];
    }

    [Fact]
    public async Task The_curators_VPin_sends_its_files_and_signs_its_list_and_a_follower_checks_it_and_gets_the_tables()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        foreach (var t in new[] { "A", "B", "C", "D", "E" }) curator.Put(t + ".vpx", "table " + t);
        follower.Put("A.vpx", "table A");
        follower.Put("B.vpx", "the member's own B");

        // the curator key is made on first use, kept encrypted, and signs list 1; the files went up first
        var store = await curator.PassAsync(LibraryVPin.Curator, 0);
        var published = server.Published!;
        Assert.Equal((1, 1), (published.List.Number, store.Number));
        Assert.Equal(store.PublicKey, published.PublicKey);
        Assert.True(UpdateSigning.VerifyLibrary(published.List, published.PublicKey));
        Assert.DoesNotContain("PRIVATE KEY", File.ReadAllText(Path.Combine(curator.Home, "library.json")));
        Assert.Equal(curator.Tables, store.Folder);
        Assert.Equal(5, LibraryList.Parse(published.List.List)!.Tables.Count);
        Assert.Equal(5, server.Files.Count);

        // nothing changed: nothing is sent or published again
        var uploads = server.Uploads;
        await curator.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal((1, uploads), (server.Published!.List.Number, server.Uploads));

        // the follower takes the curator's key from the server, checks the list, keeps its own B and gets the rest
        var seen = await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal((published.PublicKey, 1), (seen.CuratorKey, seen.SeenNumber));
        Assert.Equal(new LibraryReport(1, ToGet: 0, Differ: 1, Same: 4, Added: 3), server.Reports[^1] with { Own = null });
        // the member's own table is named, with the library's version of it, so the server can offer that
        var theirs = Assert.Single(server.Reports[^1].Own!);
        Assert.Equal(("B.vpx", "B", UpdateSigning.Sha256Hex("table B")), (theirs.Place, theirs.Name, theirs.Sha256));
        Assert.Equal(3, server.Downloads); // A was already here: adopted, not fetched
        Assert.Equal("the member's own B", follower.Read("B.vpx"));
        Assert.Equal("table D", follower.Read("D.vpx"));
        Assert.Empty(Directory.GetFiles(follower.Tables, "*" + LibraryInstaller.TmpSuffix));
        Assert.Empty(follower.Backups());
        // what the library placed or adopted is marked for the inventory; the member's own table is not
        Assert.True(follower.In(() => LibraryRecords.Load().FromLibrary(follower.At("A.vpx"))));
        Assert.True(follower.In(() => LibraryRecords.Load().FromLibrary(follower.At("D.vpx"))));
        Assert.False(follower.In(() => LibraryRecords.Load().FromLibrary(follower.At("B.vpx"))));

        // nothing new: nothing fetched, nothing reported again
        var (reports, downloads) = (server.Reports.Count, server.Downloads);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal((reports, downloads), (server.Reports.Count, server.Downloads));

        // a change on the curator's VPin: list 2, with the same key; only the new file goes up and comes down
        curator.Put("F.vpx", "table F");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal((2, published.PublicKey), (server.Published!.List.Number, server.Published.PublicKey));
        Assert.Equal(uploads + 1, server.Uploads);
        seen = await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal(new LibraryReport(2, ToGet: 0, Differ: 1, Same: 5, Added: 1), server.Reports[^1] with { Own = null });

        // the server replays list 1: refused, and list 2 stays the newest this VPin has seen
        server.Serve = new LibraryListResponse(published.PublicKey, published.List);
        seen = await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal(2, seen.SeenNumber);
        Assert.Contains("older than list 2", server.Reports[^1].Problem);
        Assert.Equal("table F", follower.Read("F.vpx")); // a refused list removes nothing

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
        Assert.Equal(6, Directory.GetFiles(follower.Tables, "*.vpx").Length);
    }

    [Fact]
    public async Task A_file_the_server_sends_wrong_is_never_put_in_place()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("A.vpx", "table A");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        var sha = server.Files.Keys.Single();
        server.Files[sha] = "table X"u8.ToArray(); // same size, other content

        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Null(follower.Read("A.vpx"));
        Assert.Empty(Directory.GetFiles(follower.Tables, "*", SearchOption.AllDirectories));
        Assert.Contains("did not arrive as the list names it", server.Reports[^1].Problem);
        Assert.Equal((1, 0), (server.Reports[^1].ToGet, server.Reports[^1].Added));
    }

    [Fact]
    public async Task Updates_moves_and_removals_touch_only_what_the_library_placed_and_keep_backups()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("Keep.vpx", "keep 1");
        curator.Put("Keep.directb2s", "backglass 1");
        curator.Put("Keep.ini", "curator's view");
        curator.Put("Mine.vpx", "mine 1");
        curator.Put("Move.vpx", "a table that will move");
        curator.Put("Gone.vpx", "gone");
        curator.Put("Gone.vbs", "gone script");
        curator.Put("Edited.vpx", "edited 1");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(new LibraryReport(1, Same: 5, Added: 5), server.Reports[^1]);
        Assert.Equal("curator's view", follower.Read("Keep.ini")); // this VPin had none

        // the member changes two tables and their view of a third
        follower.Put("Mine.vpx", "mine, changed by the member");
        follower.Put("Edited.vpx", "edited by the member");
        follower.Put("Keep.ini", "my own view");
        follower.Put("Move.ini", "my view of the moving table");

        // the curator updates, moves and removes
        curator.Put("Keep.vpx", "keep 2");
        curator.Put("Keep.ini", "curator's new view");
        File.Delete(curator.At("Keep.directb2s"));
        curator.Put("Mine.vpx", "mine 2");
        Directory.CreateDirectory(curator.At("Williams"));
        File.Move(curator.At("Move.vpx"), curator.At("Williams/Move.vpx"));
        File.Delete(curator.At("Gone.vpx"));
        File.Delete(curator.At("Gone.vbs"));
        File.Delete(curator.At("Edited.vpx"));
        await curator.PassAsync(LibraryVPin.Curator, 1, note: null);
        if (server.Published!.List.Number == 1) // two of five tables gone: held until the curator says so
            await curator.PassAsync(LibraryVPin.Curator, 1, note: server.Reports[^1].Confirm);
        Assert.Equal(2, server.Published.List.Number);

        var downloads = server.Downloads;
        var changed = new List<(string, string?)>();
        follower.Worker.TableChanged = (from, to) => changed.Add((Path.GetFileName(from), to is null ? null : Path.GetRelativePath(follower.Tables, to)));
        await follower.PassAsync(LibraryVPin.Follower, 2);
        var report = server.Reports[^1];
        Assert.Equal((0, 1, 2), (report.ToGet, report.Differ, report.Same));
        Assert.Equal((0, 1, 1), (report.Added, report.Updated, report.Removed));
        Assert.Equal(1, server.Downloads - downloads); // only the new Keep.vpx; the moved table was not fetched again

        Assert.Equal("keep 2", follower.Read("Keep.vpx"));
        Assert.Null(follower.Read("Keep.directb2s"));                     // left the table with the update
        Assert.Equal("my own view", follower.Read("Keep.ini"));            // the view is never changed
        Assert.Equal("mine, changed by the member", follower.Read("Mine.vpx"));
        Assert.Null(follower.Read("Move.vpx"));
        Assert.Equal("a table that will move", follower.Read("Williams/Move.vpx"));
        Assert.Equal("my view of the moving table", follower.Read("Williams/Move.ini"));
        Assert.Null(follower.Read("Gone.vpx"));
        Assert.Null(follower.Read("Gone.vbs"));
        Assert.Equal("edited by the member", follower.Read("Edited.vpx")); // no longer the library's: left alone
        Assert.Equal(["Gone.vbs.pinbot-bak", "Gone.vpx.pinbot-bak", "Keep.directb2s.pinbot-bak", "Keep.vpx.pinbot-bak"], follower.Backups());
        // what PinBot remembered about a replaced, moved or removed table file is told to the watcher
        Assert.Contains(("Keep.vpx", (string?)null), changed);
        Assert.Contains(("Move.vpx", @"Williams\Move.vpx"), changed);
        Assert.Contains(("Gone.vpx", (string?)null), changed);
        Assert.Equal(3, changed.Count);
        // backups are no tables to anything that looks for them
        Assert.Empty(Directory.GetFiles(Path.Combine(follower.Tables, LibraryInstaller.BackupFolder), "*.vpx", SearchOption.AllDirectories));
        Assert.DoesNotContain(LibraryFolder.Tables(follower.Tables), t => t.Contains(LibraryInstaller.BackupFolder));
    }

    [Fact]
    public async Task ROM_and_colour_files_go_where_PinMAME_looks_and_never_over_the_members_own()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        foreach (var (table, rom) in new[] { ("AFM", "afm_113b"), ("AFM mod", "afm_113b"), ("MM", "mm_109c"), ("TZ", "tz_94h") })
        {
            curator.Put(table + ".vpx", "table " + table);
            curator.Uses(table + ".vpx", rom);
            File.WriteAllText(Path.Combine(curator.Roms, rom + ".zip"), "rom " + rom);
        }
        Directory.CreateDirectory(Path.Combine(curator.PinMame, "altcolor", "afm_113b"));
        File.WriteAllText(Path.Combine(curator.PinMame, "altcolor", "afm_113b", "pin2dmd.pal"), "palette");
        File.WriteAllText(Path.Combine(curator.PinMame, "altcolor", "afm_113b", "readme.txt"), "not a colour file");
        curator.Put("EM.vpx", "a table without a ROM");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        var list = LibraryList.Parse(server.Published!.List.List)!;
        Assert.Null(LibraryCheck.ListProblem(list));
        Assert.Equal(["AFM.vpx", "afm_113b.zip", "afm_113b/pin2dmd.pal"], list.Tables.Single(t => t.Name == "AFM").Files.Select(f => f.Place));
        Assert.Equal(["EM.vpx"], list.Tables.Single(t => t.Name == "EM").Files.Select(f => f.Place));

        // a follower with its own, different mm_109c.zip
        var follower = new VPin(server);
        File.WriteAllText(Path.Combine(follower.Roms, "mm_109c.zip"), "the member's own rom");
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(new LibraryReport(1, Same: 5, Added: 5, RomKept: 1), server.Reports[^1]); // MM keeps the member's own ROM, and says so
        Assert.Equal("rom afm_113b", File.ReadAllText(Path.Combine(follower.Roms, "afm_113b.zip")));
        Assert.Equal("the member's own rom", File.ReadAllText(Path.Combine(follower.Roms, "mm_109c.zip")));
        Assert.Equal("palette", File.ReadAllText(Path.Combine(follower.PinMame, "altcolor", "afm_113b", "pin2dmd.pal")));
        Assert.False(File.Exists(Path.Combine(follower.PinMame, "altcolor", "afm_113b", "readme.txt")));

        // the curator's ROM changes and a table leaves: the library's own copy is replaced, and no ROM is ever removed
        File.WriteAllText(Path.Combine(curator.Roms, "afm_113b.zip"), "rom afm_113b, fixed");
        File.WriteAllText(Path.Combine(curator.Roms, "mm_109c.zip"), "rom mm_109c, fixed");
        File.Delete(curator.At("TZ.vpx"));
        // a ROM whose NVRAM a competition holds here waits until the competition ended
        // (until the session loop has said which ROMs competitions use, none is replaced at all)
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal("rom afm_113b", File.ReadAllText(Path.Combine(follower.Roms, "afm_113b.zip")));
        follower.Worker.SetHeldRoms(["AFM_113B"]);
        await follower.PassAsync(LibraryVPin.Follower, 2, "again");
        Assert.Equal("rom afm_113b", File.ReadAllText(Path.Combine(follower.Roms, "afm_113b.zip")));
        follower.Worker.SetHeldRoms([]);
        await follower.PassAsync(LibraryVPin.Follower, 2, "once more");
        Assert.Equal("rom afm_113b, fixed", File.ReadAllText(Path.Combine(follower.Roms, "afm_113b.zip")));
        Assert.Equal("the member's own rom", File.ReadAllText(Path.Combine(follower.Roms, "mm_109c.zip")));
        Assert.Null(follower.Read("TZ.vpx"));
        Assert.Equal("rom tz_94h", File.ReadAllText(Path.Combine(follower.Roms, "tz_94h.zip")));
        Assert.Equal(["afm_113b.zip.pinbot-bak"], Directory.GetFiles(Path.Combine(follower.Roms, LibraryInstaller.BackupFolder), "*", SearchOption.AllDirectories).Select(Path.GetFileName));

        // a VPin without a ROM folder gets the tables only: no PinMAME folder is ever made
        var bare = new VPin(server, pinmame: false);
        await bare.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal("table AFM", bare.Read("AFM.vpx"));
        Assert.Empty(Directory.GetFileSystemEntries(bare.PinMame));
    }

    /// <summary>
    /// A VPX 10.9 with no PinMAME folder of its own (PinMAMEPath empty, no VPinMAME registered) can only run a table
    /// from a pinmame folder next to it. A follower makes that folder with the ROM, so the table starts and its
    /// scores have one certain place. A VPin that has a PinMAME folder keeps using it.
    /// </summary>
    [Fact]
    public async Task A_follower_without_a_PinMAME_folder_gets_each_ROM_in_the_tables_own_pinmame_folder()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        curator.Put("AFM/AFM.vpx", "table AFM");
        curator.Uses("AFM/AFM.vpx", "afm_113b");
        curator.Put("MM/MM.vpx", "table MM");
        curator.Uses("MM/MM.vpx", "mm_109c");
        File.WriteAllText(Path.Combine(curator.Roms, "afm_113b.zip"), "rom afm_113b");
        File.WriteAllText(Path.Combine(curator.Roms, "mm_109c.zip"), "rom mm_109c");
        Directory.CreateDirectory(Path.Combine(curator.PinMame, "altcolor", "afm_113b"));
        File.WriteAllText(Path.Combine(curator.PinMame, "altcolor", "afm_113b", "pin2dmd.pal"), "palette");
        await curator.PassAsync(LibraryVPin.Curator, 0);

        // no certain folder: the table's own pinmame\roms is made, with the colour files beside it
        var follower = new VPin(server, pinmame: false, plugin: false);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(new LibraryReport(1, Same: 2, Added: 2), server.Reports[^1]); // no table came without its ROM
        Assert.Equal("rom afm_113b", follower.Read("AFM/pinmame/roms/afm_113b.zip"));
        Assert.Equal("palette", follower.Read("AFM/pinmame/altcolor/afm_113b/pin2dmd.pal"));
        Assert.Equal("rom mm_109c", follower.Read("MM/pinmame/roms/mm_109c.zip"));
        Assert.Empty(Directory.GetFileSystemEntries(follower.PinMame));
        // which gives the table's scores their one certain place, and the table is read again
        Assert.Equal(follower.At("AFM/pinmame/nvram"), VpxSetups.TableLocalNvram(follower.At("AFM/AFM.vpx")));
        Assert.Contains((follower.At("AFM/AFM.vpx"), (string?)null), follower.Worker.TakeTableChanges());
        // once made, it is a table's own folder like any other: nothing is fetched or reported again
        var (reports, downloads) = (server.Reports.Count, server.Downloads);
        await follower.PassAsync(LibraryVPin.Follower, 1, "again");
        Assert.Equal((reports, downloads), (server.Reports.Count, server.Downloads));
        Assert.Empty(follower.Worker.TakeTableChanges());

        // a VPin with a PinMAME folder (PinMAMEPath) keeps using it: no folder is made next to its tables
        var shared = new VPin(server, plugin: true);
        await shared.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal("rom afm_113b", File.ReadAllText(Path.Combine(shared.Roms, "afm_113b.zip")));
        Assert.Equal("palette", File.ReadAllText(Path.Combine(shared.PinMame, "altcolor", "afm_113b", "pin2dmd.pal")));
        Assert.False(Directory.Exists(shared.At("AFM/pinmame")));
        Assert.Empty(shared.Worker.TakeTableChanges());

        // a table's own pinmame\roms that is already there (brought along with the table) is used as before, and a
        // ROM in it that is the library's is adopted, not fetched
        var moved = new VPin(server, pinmame: false, plugin: false);
        moved.Put("AFM/AFM.vpx", "table AFM");
        moved.Put("AFM/pinmame/roms/afm_113b.zip", "rom afm_113b");
        moved.Put("MM/pinmame/roms/mm_109c.zip", "the member's own rom");
        downloads = server.Downloads;
        await moved.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(new LibraryReport(1, Same: 2, Added: 1, RomKept: 1), server.Reports[^1]);
        Assert.Equal("the member's own rom", moved.Read("MM/pinmame/roms/mm_109c.zip"));
        Assert.Equal(2, server.Downloads - downloads); // MM.vpx and AFM's colour file
    }

    /// <summary>A VPin that followed before PinBot made such folders has the tables and no ROMs: it gets the ROMs alone.</summary>
    [Fact]
    public async Task Tables_that_came_without_their_ROM_get_it_at_the_next_pass_without_being_fetched_again()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        curator.Put("AFM/AFM.vpx", "table AFM");
        curator.Uses("AFM/AFM.vpx", "afm_113b");
        File.WriteAllText(Path.Combine(curator.Roms, "afm_113b.zip"), "rom afm_113b");
        await curator.PassAsync(LibraryVPin.Curator, 0);

        var before = new VPin(server, pinmame: false); // as it was: nowhere certain for the ROM
        await before.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(new LibraryReport(1, Same: 1, Added: 1, RomMissing: 1), server.Reports[^1]);
        var downloads = server.Downloads;

        var now = new VPin(server, pinmame: false, plugin: false, same: before);
        await now.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal("rom afm_113b", now.Read("AFM/pinmame/roms/afm_113b.zip"));
        Assert.Equal(1, server.Downloads - downloads); // the ROM alone
        Assert.Equal(new LibraryReport(1, Same: 1), server.Reports[^1]); // and /pinbot setup (Library) no longer says a ROM is missing
    }

    /// <summary>A curator with AFM and MM (each in a folder of its own, or both in one), with their ROMs.</summary>
    static async Task<FakeServer> TwoGames(string afm = "AFM/AFM.vpx", string mm = "MM/MM.vpx") =>
        (await Games((afm, "afm_113b"), (mm, "mm_109c"))).Server;

    static async Task<(FakeServer Server, VPin Curator)> Games(params (string Place, string Rom)[] games)
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        foreach (var (place, rom) in games)
        {
            curator.Put(place, "table " + rom);
            curator.Uses(place, rom);
            File.WriteAllText(Path.Combine(curator.Roms, rom + ".zip"), "rom " + rom);
        }
        await curator.PassAsync(LibraryVPin.Curator, 0);
        return (server, curator);
    }

    /// <summary>A follower that has MM with its ROM next to it, and whose settings name a PinMAME folder that is gone.</summary>
    static VPin KeepsRomsNextToTables(FakeServer server, bool pinmame = false, Func<string, string, VpxSetup[]>? setups = null)
    {
        var f = new VPin(server, pinmame, plugin: true, setups: setups);
        f.Put("MM/MM.vpx", "table mm_109c");
        f.Put("MM/pinmame/roms/mm_109c.zip", "rom mm_109c");
        return f;
    }

    /// <summary>A table that is on the VPin, as PinBot knows it from its script: never seen played.</summary>
    static void Has(VPin f, string place, string content, params string[] roms)
    {
        f.Put(place, content);
        f.Known.Add(new TableInfo(f.At(place), roms[0], RomSource.Script, roms, "", null, NvState.Ambiguous, [], false, null));
        f.Worker.SetHeldRoms([]); // no competition
    }

    static VpxSetup Plugin(string tables, string pm) => new(new VpxLaunch(@"C:\vpx\VPinballX64.exe"), new Version(10, 9), null, true,
        Path.Combine(pm, "nvram"), "test", [tables], null, pm, Path.Combine(pm, "roms"));

    [Fact]
    public async Task Several_tables_that_came_without_their_ROMs_all_get_them_and_one_that_uses_a_shared_folder_stops_that()
    {
        var (server, _) = await Games(("AFM/AFM.vpx", "afm_113b"), ("MM/MM.vpx", "mm_109c"), ("TZ/TZ.vpx", "tz_94h"));
        var f = KeepsRomsNextToTables(server);
        Has(f, "AFM/AFM.vpx", "table afm_113b", "afm_113b");
        Has(f, "TZ/TZ.vpx", "table tz_94h", "tz_94h");
        await f.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal("rom afm_113b", f.Read("AFM/pinmame/roms/afm_113b.zip"));
        Assert.Equal("rom tz_94h", f.Read("TZ/pinmame/roms/tz_94h.zip"));
        Assert.Equal(0, server.Reports[^1].RomMissing);

        var shares = KeepsRomsNextToTables(server);
        Has(shares, "AFM/AFM.vpx", "table afm_113b", "afm_113b");
        Has(shares, "TZ/TZ.vpx", "table tz_94h", "tz_94h");
        Directory.CreateDirectory(Path.Combine(shares.PinMame, "nvram"));
        File.WriteAllText(Path.Combine(shares.PinMame, "nvram", "tz_94h.nv"), "scores");
        await shares.PassAsync(LibraryVPin.Follower, 1);
        Assert.False(Directory.Exists(shares.At("AFM/pinmame")) || Directory.Exists(shares.At("TZ/pinmame")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_table_with_the_same_ROM_counts_only_when_it_was_played_from_a_shared_folder(bool own)
    {
        var (server, _) = await Games(("AFM/AFM.vpx", "afm_113b"), ("MM/MM.vpx", "mm_109c"), ("MM mod/MM mod.vpx", "mm_109c"));
        var f = KeepsRomsNextToTables(server);
        f.Put("MM/MM.vpx", "table mm_109c");
        var nv = own ? f.At("MM/pinmame/nvram/mm_109c.nv") : @"C:\elsewhere\nvram\mm_109c.nv";
        f.Known.Add(new TableInfo(f.At("MM/MM.vpx"), "mm_109c", RomSource.Observed, ["mm_109c"], "", nv, NvState.Resolved, [], false, null));
        Has(f, "AFM/AFM.vpx", "table afm_113b", "afm_113b");
        Has(f, "MM mod/MM mod.vpx", f.Read("MM/MM.vpx")!, "mm_109c");
        await f.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(own ? "rom mm_109c" : null, f.Read("MM mod/pinmame/roms/mm_109c.zip"));
        Assert.Equal(own ? "rom afm_113b" : null, f.Read("AFM/pinmame/roms/afm_113b.zip"));
    }

    [Fact]
    public async Task The_one_table_in_a_shared_folder_stays_with_it_while_the_folder_is_away()
    {
        var server = await TwoGames();
        var f = KeepsRomsNextToTables(server, pinmame: true);
        await f.PassAsync(LibraryVPin.Follower, 1);
        Assert.True(File.Exists(Path.Combine(f.Roms, "afm_113b.zip")));
        Has(f, "AFM/AFM.vpx", "table afm_113b", "afm_113b");
        Directory.Move(f.PinMame, f.PinMame + "-away");
        await f.PassAsync(LibraryVPin.Follower, 1, "again");
        Directory.Move(f.PinMame + "-away", f.PinMame);
        Assert.False(Directory.Exists(f.At("AFM/pinmame")));
    }

    [Fact]
    public async Task A_relative_PinMAMEPath_is_a_folder_PinBot_cannot_look_into()
    {
        var server = await TwoGames();
        var f = KeepsRomsNextToTables(server, setups: (tables, _) => [new(new VpxLaunch(@"C:\vpx\VPinballX64.exe"), new Version(10, 9), null, true, null, "", [tables], "PinMAMEPath is relative")]);
        Has(f, "AFM/AFM.vpx", "table afm_113b", "afm_113b");
        await f.PassAsync(LibraryVPin.Follower, 1);
        Assert.False(Directory.Exists(f.At("AFM/pinmame")));
    }

    [Fact]
    public async Task A_table_the_curator_moves_keeps_what_is_known_of_it()
    {
        var (server, c) = await Games(("AFM/AFM.vpx", "afm_113b"), ("MM/MM.vpx", "mm_109c"));
        var f = KeepsRomsNextToTables(server, pinmame: true, setups: (t, pm) => [Plugin(t, pm), Plugin(t, pm + "-B")]);
        f.Put("AFM/AFM.vpx", "table afm_113b");
        f.Uses("AFM/AFM.vpx", "afm_113"); // another ROM than the curator's
        f.Worker.SetHeldRoms([]);
        await f.PassAsync(LibraryVPin.Follower, 1);
        Assert.False(Directory.Exists(f.At("AFM/pinmame")));
        Directory.CreateDirectory(c.At("Bally"));
        File.Move(c.At("AFM/AFM.vpx"), c.At("Bally/AFM.vpx"));
        c.Uses("Bally/AFM.vpx", "afm_113b");
        await c.PassAsync(LibraryVPin.Curator, 1);
        if (server.Published!.List.Number == 1) await c.PassAsync(LibraryVPin.Curator, 1, note: server.Reports[^1].Confirm);
        await f.PassAsync(LibraryVPin.Follower, 2);
        Assert.NotNull(f.Read("Bally/AFM.vpx"));
        Assert.False(Directory.Exists(f.At("Bally/pinmame")));
    }

    [Fact]
    public async Task With_an_old_VPX_beside_the_new_one_a_ROM_next_to_its_table_still_follows_the_curators()
    {
        var (server, c) = await Games(("AFM/AFM.vpx", "afm_113b"), ("MM/MM.vpx", "mm_109c"));
        var f = KeepsRomsNextToTables(server, setups: (t, pm) => [Plugin(t, pm) with { TableDirs = [] },
            new(new VpxLaunch(@"C:\vpx\VPinballX8.exe"), new Version(10, 8), null, false, null, "", [], "too old")]);
        f.Worker.SetHeldRoms([]);
        await f.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal("rom afm_113b", f.Read("AFM/pinmame/roms/afm_113b.zip"));
        f.Uses("AFM/AFM.vpx", "afm_113b");
        File.WriteAllText(Path.Combine(c.Roms, "afm_113b.zip"), "rom fixed");
        await c.PassAsync(LibraryVPin.Curator, 1);
        await f.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal("rom fixed", f.Read("AFM/pinmame/roms/afm_113b.zip"));
        Assert.Equal(0, server.Reports[^1].RomMissing);
    }

    [Fact]
    public async Task A_competition_and_a_download_that_stops_only_delay_the_ROM()
    {
        var server = await TwoGames();
        var f = KeepsRomsNextToTables(server);
        Has(f, "AFM/AFM.vpx", "table afm_113b", "afm_113b");
        f.Worker.SetHeldRoms(["afm_113b"]);
        await f.PassAsync(LibraryVPin.Follower, 1);
        Assert.False(Directory.Exists(f.At("AFM/pinmame")));
        // the competition is over, and the download stops after the folder was made
        f.Worker.SetHeldRoms([]);
        var files = server.Files.ToDictionary();
        server.Files.Remove(server.Files.First(x => System.Text.Encoding.UTF8.GetString(x.Value) == "rom afm_113b").Key);
        await f.PassAsync(LibraryVPin.Follower, 1, "again");
        Assert.Null(f.Read("AFM/pinmame/roms/afm_113b.zip"));
        server.Files = files;
        f.Worker.TakeTableChanges();
        await f.PassAsync(LibraryVPin.Follower, 1, "and again");
        Assert.Equal("rom afm_113b", f.Read("AFM/pinmame/roms/afm_113b.zip"));
        Assert.Single(f.Worker.TakeTableChanges()); // the watcher hears where its scores go now
    }

    [Fact]
    public async Task A_new_games_ROM_goes_next_to_its_table_on_a_VPin_that_keeps_all_its_ROMs_that_way()
    {
        var server = await TwoGames();
        var follower = KeepsRomsNextToTables(server);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal("rom afm_113b", follower.Read("AFM/pinmame/roms/afm_113b.zip"));
        Assert.Equal(new LibraryReport(1, Same: 2, Added: 1), server.Reports[^1]);
        var downloads = server.Downloads;
        await follower.PassAsync(LibraryVPin.Follower, 1, "again");
        Assert.Equal(downloads, server.Downloads); // nothing more to do

        // the table came earlier, without its ROM (it said "Failed to start emulation"): it gets the ROM alone
        var broken = KeepsRomsNextToTables(server);
        Has(broken, "AFM/AFM.vpx", "table afm_113b", "afm_113b");
        await broken.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal("rom afm_113b", broken.Read("AFM/pinmame/roms/afm_113b.zip"));
        Assert.Equal(new LibraryReport(1, Same: 2), server.Reports[^1]);
        Assert.Equal(1, server.Downloads - downloads);
    }

    /// <summary>Every doubt leaves the table where it is: a pinmame folder next to it would hide the scores it has elsewhere.</summary>
    [Theory]
    [InlineData("nothing here shows where it keeps ROMs")]
    [InlineData("it is there and was not looked at yet")]
    [InlineData("its scores are there")]
    [InlineData("its scores are there, with an NVOffset")]
    [InlineData("its ROM is there")]
    [InlineData("scores of the ROM it uses here are there")]
    [InlineData("it was played")]
    [InlineData("another table is in its folder")]
    public async Task No_pinmame_folder_is_made_next_to_a_table_in_any_doubt(string why)
    {
        var server = await TwoGames();
        var f = why.StartsWith("nothing") ? new VPin(server, pinmame: false, plugin: true) : KeepsRomsNextToTables(server);
        void Shared(string file)
        {
            var path = Path.Combine(f.PinMame, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
        void Knows(RomSource source, string rom)
        {
            f.Put("AFM/AFM.vpx", "table afm_113b");
            f.Known.Add(new TableInfo(f.At("AFM/AFM.vpx"), rom, source, [rom, "afm_113b"], "", null, NvState.Ambiguous, [], false, null));
            f.Worker.SetHeldRoms([]); // no competition
        }
        switch (why)
        {
            case "it is there and was not looked at yet": f.Put("AFM/AFM.vpx", "table afm_113b"); break;
            case "its scores are there": Shared(@"nvram\afm_113b.nv"); break;
            case "its scores are there, with an NVOffset": Shared(@"nvram\afm_113b v2.nv"); break;
            case "its ROM is there": Shared(@"nvram\other.nv"); File.WriteAllText(Path.Combine(f.PinMame, "nvram", "afm_113b.zip"), "x"); break;
            case "scores of the ROM it uses here are there": Knows(RomSource.Script, "afm_113"); Shared(@"nvram\afm_113.nv"); break;
            case "it was played": Knows(RomSource.Observed, "afm_113b"); break;
            case "another table is in its folder": f.Put("AFM/The member's own.vpx", "own"); break;
        }
        await f.PassAsync(LibraryVPin.Follower, 1);
        Assert.False(Directory.Exists(f.At("AFM/pinmame")), why);
        Assert.True(server.Reports[^1].RomMissing > 0);
    }

    [Fact]
    public async Task Tables_of_a_PinMAME_folder_that_is_away_for_a_moment_stay_with_it()
    {
        var server = await TwoGames();
        var f = new VPin(server, plugin: true);
        await f.PassAsync(LibraryVPin.Follower, 1);
        Assert.True(File.Exists(Path.Combine(f.Roms, "afm_113b.zip")));
        Directory.Move(f.PinMame, f.PinMame + "-away");
        await f.PassAsync(LibraryVPin.Follower, 1, "again");
        Directory.Move(f.PinMame + "-away", f.PinMame);
        Assert.False(Directory.Exists(f.At("AFM/pinmame")) || Directory.Exists(f.At("MM/pinmame")));
    }

    [Fact]
    public async Task Two_library_tables_in_one_folder_get_no_pinmame_folder_there()
    {
        var server = await TwoGames("Bally/AFM.vpx", "Bally/MM.vpx");
        var f = new VPin(server, pinmame: false, plugin: true);
        await f.PassAsync(LibraryVPin.Follower, 1);
        Assert.False(Directory.Exists(f.At("Bally/pinmame")));
        Assert.Equal(2, server.Reports[^1].RomMissing);
    }

    [Fact]
    public void Next_to_its_table_needs_the_plugin_everywhere_a_drive_that_is_there_and_no_scores_with_another_VPX()
    {
        var root = TestData.TempDir();
        var hash = new string('a', 64);
        LibraryTable Table(string n) => new(n, [new(LibraryRoles.Table, $"{n}/{n}.vpx", 1, hash), new(LibraryRoles.Rom, n.ToLowerInvariant() + ".zip", 1, hash)]);
        var list = new LibraryList([Table("New"), Table("Old")]);
        Directory.CreateDirectory(Path.Combine(root, "Old", "pinmame", "roms"));
        File.WriteAllText(Path.Combine(root, "Old", "Old.vpx"), "");
        VpxSetup Setup(string pm, bool plugin = true, Version? version = null, bool claims = true) => new(new VpxLaunch(@"C:\vpx\VPinballX64.exe"), version ?? new(10, 9), null, plugin,
            Path.Combine(pm, "nvram"), "test", claims ? [root] : [], null, pm, Path.Combine(pm, "roms"));
        PinMamePlace? At(params VpxSetup[] setups) => PinMameFolders.NextToTable(list, list.Tables[0], root, new([], [root], [], [], SetupList: [.. setups]), [], new());
        string a = Path.Combine(root, "A"), b = Path.Combine(root, "B");

        Assert.Equal(new PinMamePlace(Path.Combine(root, "New", "pinmame", "roms"), Path.Combine(root, "New", "pinmame", "altcolor"), Own: true), At(Setup(a), Setup(b)));
        Assert.NotNull(At(Setup(a), Setup(b, plugin: false, version: new(10, 8)))); // too old: PinBot has nothing to do with it
        Assert.Null(At(Setup(a), Setup(b, plugin: false))); // would never look next to the table
        Assert.Null(At(Setup(a), Setup(b, plugin: false, claims: false)));
        Assert.Null(At());
        var gone = Enumerable.Range('D', 23).Select(c => (char)c + @":\").First(d => !Directory.Exists(d));
        Assert.Null(At(Setup(a), Setup(gone + "PinMAME")));
        // scores with a VPX whose settings do not name this table folder count too
        Directory.CreateDirectory(Path.Combine(b, "nvram"));
        File.WriteAllText(Path.Combine(b, "nvram", "new.nv"), "scores");
        Assert.Null(At(Setup(a), Setup(b, claims: false)));
    }
    [Fact]
    public async Task A_table_that_starts_stops_a_download_and_an_upload_which_continue_where_they_stopped()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        var big = new byte[LibraryWorker.PartBytes * 2 + 1000];
        new Random(7).NextBytes(big);
        File.WriteAllBytes(curator.At("Big.vpx"), big);

        // a table starts on the curator's VPin after the first part went up
        server.OnUpload = () => curator.Worker.SetIdle(false);
        await Assert.ThrowsAsync<LibraryPausedException>(() => curator.PassAsync(LibraryVPin.Curator, 0));
        Assert.Null(server.Published);
        Assert.Equal(1, server.Uploads);
        server.OnUpload = null;
        curator.Worker.SetIdle(true);
        await curator.PassAsync(LibraryVPin.Curator, 0);
        Assert.Equal(1, server.Published!.List.Number);
        Assert.Equal(3, server.Uploads); // the first part was not sent again
        Assert.Equal(big, server.Files.Values.Single());

        // the same on the follower: the part stays next to the destination, and the table is not there until it is whole
        var ranges = new List<string>();
        server.OnDownload = r => { ranges.Add(r); follower.Worker.SetIdle(false); };
        await Assert.ThrowsAsync<LibraryPausedException>(() => follower.PassAsync(LibraryVPin.Follower, 1));
        Assert.False(File.Exists(follower.At("Big.vpx")));
        Assert.Equal(LibraryWorker.PartBytes, new FileInfo(follower.At("Big.vpx") + LibraryInstaller.TmpSuffix).Length);
        server.OnDownload = ranges.Add;
        follower.Worker.SetIdle(true);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(big, File.ReadAllBytes(follower.At("Big.vpx")));
        Assert.Equal($"{LibraryWorker.PartBytes}-{LibraryWorker.PartBytes * 2 - 1}", ranges[1]);
        Assert.Equal(3, ranges.Count);
        Assert.False(File.Exists(follower.At("Big.vpx") + LibraryInstaller.TmpSuffix));
        Assert.Equal(new LibraryReport(1, Same: 1, Added: 1), server.Reports[^1]);

        // a download that stopped half way, and then the whole file comes instead of the rest: it starts again, cleanly
        var other = new VPin(server);
        server.OnDownload = _ => other.Worker.SetIdle(false);
        await Assert.ThrowsAsync<LibraryPausedException>(() => other.PassAsync(LibraryVPin.Follower, 1));
        Assert.Equal(LibraryWorker.PartBytes, new FileInfo(other.At("Big.vpx") + LibraryInstaller.TmpSuffix).Length);
        server.OnDownload = null;
        server.IgnoreRange = true;
        other.Worker.SetIdle(true);
        await other.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(big, File.ReadAllBytes(other.At("Big.vpx")));
        Assert.Equal(new LibraryReport(1, Same: 1, Added: 1), server.Reports[^1]);
    }

    [Fact]
    public async Task In_manual_mode_a_follower_only_compares_and_says_what_waits()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("A.vpx", "table A");
        curator.Put("B.vpx", "table B");
        follower.Put("A.vpx", "table A");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1, "manual:0");
        Assert.Equal(new LibraryReport(1, ToGet: 1, Same: 1, Waiting: 1), server.Reports[^1]);
        Assert.Equal(0, server.Downloads);
        Assert.Null(follower.Read("B.vpx"));
        // switched to automatic: it gets the table
        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:0");
        Assert.Equal("table B", follower.Read("B.vpx"));
    }

    [Fact]
    public async Task A_tables_score_display_layout_comes_with_it_and_never_replaces_the_members_own()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        for (int i = 0; i < 12; i++) curator.Put($"T{i}.vpx", $"table {i}");
        curator.Put("T0.nix", "layout 0");
        curator.Put("T1.nix", "layout 1");
        curator.Put("T2.nix", "layout 2");
        curator.Put("frame.nix", "belongs to no table");
        follower.Put("T1.vpx", "table 1");
        follower.Put("T1.nix", "the member's own");
        await curator.PassAsync(LibraryVPin.Curator, 0);

        // apart from the files a PinBot from before this knows: that one would refuse the whole list
        var list = LibraryList.Parse(server.Published!.List.List)!;
        Assert.Null(LibraryCheck.ListProblem(list));
        Assert.All(list.Tables.SelectMany(t => t.Files), f => Assert.Equal(LibraryRoles.Table, f.Role));
        Assert.Equal(["T0.nix", "T1.nix", "T2.nix"], list.Tables.Select(t => t.Display).OfType<LibraryFile>().Select(f => f.Place));

        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(("layout 0", "the member's own", "layout 2"), (follower.Read("T0.nix"), follower.Read("T1.nix"), follower.Read("T2.nix")));
        Assert.Equal(new LibraryReport(1, Same: 12, Added: 11), server.Reports[^1]); // a layout of their own makes no table theirs

        // the curator changes one, drops one, adds one, and moves two tables with theirs
        curator.Put("T0.nix", "layout 0, version 2");
        File.Delete(curator.At("T2.nix"));
        curator.Put("T3.nix", "layout 3");
        Directory.CreateDirectory(curator.At("S"));
        foreach (var f in new[] { "T0.vpx", "T0.nix", "T1.vpx", "T1.nix" }) File.Move(curator.At(f), curator.At("S/" + f));
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal(("layout 0, version 2", "the member's own", null, "layout 3"),
            (follower.Read("S/T0.nix"), follower.Read("S/T1.nix"), follower.Read("T2.nix"), follower.Read("T3.nix")));
        Assert.Equal((null, null), (follower.Read("T0.nix"), follower.Read("T1.nix")));

        // one the member edited is theirs from then on
        follower.Put("T3.nix", "edited by the member");
        curator.Put("T3.nix", "layout 3, version 2");
        await curator.PassAsync(LibraryVPin.Curator, 2);
        await follower.PassAsync(LibraryVPin.Follower, 3);
        Assert.Equal("edited by the member", follower.Read("T3.nix"));
        Assert.Equal(new LibraryReport(3, Same: 12), server.Reports[^1]);
    }

    /// <summary>As the curator's Ghostbusters has it: a frame and a place of the curator's own, and the display named.</summary>
    const string TwoDisplays = "- ScoreView\r\n    Width: 1366\r\n    Height: 768\r\n\r\n    Visuals:\r\n        - Picture:\r\n            Rect: [0,0,1366,768]\r\n            Image: ../../x/dmd-frame.png\r\n" +
        "        - DMD:\r\n            Rect: [54,129,1258,398]\r\n            Src: ctrl://PinMAME/display?id=0\r\n            Size: [128, 32]\r\n            Glass:\r\n                Image:     ../../x/none-here.webp\r\n";

    [Fact]
    public async Task PinBots_frame_goes_around_the_librarys_own_layouts_and_they_stay_the_librarys()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        for (int i = 0; i < 8; i++) curator.Put($"T{i}.vpx", $"table {i}");
        curator.Put("T0.nix", TwoDisplays);
        curator.Put("T1.nix", "- ScoreView\n\tVisuals:\n\t\t- Screen:\n"); // an LCD: no frame
        curator.Put("T2.nix", TwoDisplays);
        follower.Put("T2.vpx", "table 2");
        follower.Put("T2.nix", TwoDisplays + "# the member's own");
        async Task Frame(bool on) => await follower.In(() =>
        {
            Directory.CreateDirectory(ScoreFrame.Folder);
            File.WriteAllText(Path.Combine(ScoreFrame.Folder, ScoreFrame.PictureName), "a picture");
            LocalState.Update(s => { (s.Frame, s.FrameState) = (new(1, on), on ? ScoreFrame.On : ScoreFrame.Off); });
            return Task.FromResult(true);
        });
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await Frame(true);
        await follower.PassAsync(LibraryVPin.Follower, 1);

        var framed = follower.Read("T0.nix")!;
        Assert.Contains("- Picture:\n            Rect: [0,0,1366,768]\n            Image: ", framed);
        Assert.Contains("/frame/dmd-frame.png\n        - DMD:\n            Rect: [54,185,1258,398]\n            Src: ctrl://PinMAME/display?id=0", framed);
        Assert.DoesNotContain("x/dmd-frame.png", framed);
        Assert.Contains("../../x/none-here.webp", framed);
        Assert.DoesNotContain("Picture", follower.Read("T1.nix"));
        Assert.EndsWith("# the member's own", follower.Read("T2.nix"));

        // still the library's with another time, and with the records gone (as after the library folder was renamed)
        File.SetLastWriteTimeUtc(follower.At("T0.nix"), DateTime.UtcNow.AddDays(-3));
        await follower.In(() => { File.Delete(LibraryRecords.FilePath); return Task.FromResult(true); });
        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:7");
        Assert.Equal(framed, follower.Read("T0.nix"));
        await follower.In(() => { Assert.Contains(LibraryRecords.Load().Files, f => f.Key == follower.At("T0.nix")); return Task.FromResult(true); });

        // it is the library's all the same: nothing to do, a new version replaces it and is framed again, and it moves
        int reports = server.Reports.Count;
        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:1");
        Assert.Equal(reports, server.Reports.Count); // nothing to tell
        Assert.Equal(framed, follower.Read("T0.nix"));
        curator.Put("T0.nix", TwoDisplays.Replace("id=0", "id=1"));
        Directory.CreateDirectory(curator.At("S"));
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        var second = follower.Read("T0.nix")!;
        Assert.Contains("[54,185,1258,398]", second);
        Assert.Contains("id=1", second);
        foreach (var f in new[] { "T0.vpx", "T0.nix" }) File.Move(curator.At(f), curator.At("S/" + f));
        await curator.PassAsync(LibraryVPin.Curator, 2);
        await follower.PassAsync(LibraryVPin.Follower, 3);
        Assert.Equal((second, null), (follower.Read("S/T0.nix"), follower.Read("T0.nix")));

        // the follower becomes a curator: what is shared is without the frame, and so without a path of that PC
        var third = new FakeServer();
        var asCurator = new VPin(third);
        foreach (var f in new[] { "T0.vpx", "T0.nix" }) asCurator.Put(f, follower.Read("S/" + f)!);
        await asCurator.PassAsync(LibraryVPin.Curator, 0);
        Assert.Equal(TwoDisplays.Replace("id=0", "id=1"), asCurator.Read("T0.nix"));
        var shared = Assert.Single(LibraryList.Parse(third.Published!.List.List)!.Tables).Display!;
        Assert.Equal(TwoDisplays.Length, shared.Size);

        // off: exactly what the curator made
        await Frame(false);
        await follower.PassAsync(LibraryVPin.Follower, 3, "auto:2");
        Assert.Equal(TwoDisplays.Replace("id=0", "id=1"), follower.Read("S/T0.nix"));
        int told = server.Reports.Count;
        await follower.PassAsync(LibraryVPin.Follower, 3, "auto:3");
        Assert.Equal(told, server.Reports.Count);

        // on again, then no longer following, and off
        await Frame(true);
        await follower.PassAsync(LibraryVPin.Follower, 3, "auto:4");
        Assert.Contains("[54,185,1258,398]", follower.Read("S/T0.nix"));
        await follower.In(() => { PinBot.Agent.Sessions.SessionWatcher.UnframeLibrary(); return Task.FromResult(true); });
        Assert.Equal(TwoDisplays.Replace("id=0", "id=1"), follower.Read("S/T0.nix"));

        // the member's own table by now, and gone from the library: its layout stays, without the frame
        await follower.PassAsync(LibraryVPin.Follower, 3, "auto:8");
        Assert.Contains("[54,185,1258,398]", follower.Read("S/T0.nix"));
        follower.Put("S/T0.vpx", "the member's own table 0");
        foreach (var f in new[] { "S/T0.vpx", "S/T0.nix" }) File.Move(curator.At(f), curator.At(f) + ".away");
        await curator.PassAsync(LibraryVPin.Curator, 3);
        await follower.PassAsync(LibraryVPin.Follower, 4);
        Assert.Equal(TwoDisplays.Replace("id=0", "id=1"), follower.Read("S/T0.nix"));
        foreach (var f in new[] { "S/T0.vpx", "S/T0.nix" }) File.Move(curator.At(f) + ".away", curator.At(f));
        follower.Put("S/T0.vpx", curator.Read("S/T0.vpx")!);
        await curator.PassAsync(LibraryVPin.Curator, 4);
        await follower.PassAsync(LibraryVPin.Follower, 5);

        // one the member edits while the frame is on is theirs
        await follower.PassAsync(LibraryVPin.Follower, 5, "auto:5");
        follower.Put("S/T0.nix", "edited by the member");
        await Frame(false);
        await follower.PassAsync(LibraryVPin.Follower, 5, "auto:6");
        Assert.Equal("edited by the member", follower.Read("S/T0.nix"));
    }
    [Fact]
    public async Task In_manual_mode_a_score_display_layout_waits_for_the_members_yes()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("T.vpx", "table");
        follower.Put("T.vpx", "table");
        curator.Put("T.nix", "layout");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1, "manual:0");
        Assert.Null(follower.Read("T.nix"));
        Assert.Equal(1, server.Reports[^1].Waiting);
        server.Installs.Add(new LibraryInstall(9, LibraryInstallModes.Changes, [], 1));
        await follower.PassAsync(LibraryVPin.Follower, 1, "manual:1");
        Assert.Equal("layout", follower.Read("T.nix"));
    }

    [Fact]
    public async Task In_manual_mode_a_table_that_only_moved_with_its_layout_is_not_called_updated()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        for (int i = 0; i < 8; i++) curator.Put($"T{i}.vpx", $"table {i}");
        curator.Put("T0.nix", "layout");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Directory.CreateDirectory(curator.At("S"));
        foreach (var f in new[] { "T0.vpx", "T0.nix" }) File.Move(curator.At(f), curator.At("S/" + f));
        await curator.PassAsync(LibraryVPin.Curator, 1);
        server.Installs.Add(new LibraryInstall(9, LibraryInstallModes.Changes, [], 2));
        await follower.PassAsync(LibraryVPin.Follower, 2, "manual:1");
        Assert.Equal(("layout", null), (follower.Read("S/T0.nix"), follower.Read("T0.nix")));
        Assert.Equal(new LibraryReport(2, Same: 8), server.Reports[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_leaves_a_score_display_layout_the_member_changed_since(bool replacedOne)
    {
        var (server, curator, follower) = await BothSaidYes();
        curator.Put("A.nix", "layout A");
        if (replacedOne)
        {
            // the library's first layout is there already, so the yes replaces it and keeps a backup
            var saidYes = server.Installs.ToList();
            server.Installs.Clear();
            follower.Put("A.nix", "layout A");
            follower.Put("A.vpx", "the curator's A.vpx");
            await curator.PassAsync(LibraryVPin.Curator, 1);
            await follower.PassAsync(LibraryVPin.Follower, 2, "auto:0");
            follower.Put("A.vpx", "the member's own A.vpx");
            curator.Put("A.nix", "layout A, version 2");
            server.Installs.AddRange(saidYes);
            await curator.PassAsync(LibraryVPin.Curator, 2);
        }
        else await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, replacedOne ? 3 : 2, "auto:1");
        Assert.Equal(replacedOne ? "layout A, version 2" : "layout A", follower.Read("A.nix"));

        follower.Put("A.nix", "edited by the member");
        server.Installs.Clear();
        server.Installs.Add(new LibraryInstall(7, LibraryInstallModes.Undo, ["A.vpx", "B.vpx"], 0));
        await follower.PassAsync(LibraryVPin.Follower, replacedOne ? 3 : 2, "auto:9");
        Assert.True(server.Answers[^1].Result.Ok);
        Assert.Equal(("the member's own A.vpx", "edited by the member"), (follower.Read("A.vpx"), follower.Read("A.nix")));
    }

    [Fact]
    public async Task Undo_of_the_librarys_version_takes_its_score_display_layout_back_too()
    {
        var (server, curator, follower) = await BothSaidYes();
        curator.Put("A.nix", "layout A");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2, "auto:1");
        Assert.Equal("layout A", follower.Read("A.nix"));
        server.Installs.Clear();
        server.Installs.Add(new LibraryInstall(7, LibraryInstallModes.Undo, ["A.vpx", "B.vpx"], 0));
        await follower.PassAsync(LibraryVPin.Follower, 2, "auto:9");
        Assert.True(server.Answers[^1].Result.Ok);
        Assert.Equal(("the member's own A.vpx", null), (follower.Read("A.vpx"), follower.Read("A.nix")));
    }

    [Fact]
    public async Task Playlist_files_are_placed_updated_and_removed_like_the_curators_and_belong_to_no_table()
    {
        const string All = "All.multiball-playlist.json", Em = "Lists/EM.multiball-playlist.json", Mine = "Mine.multiball-playlist.json";
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("A.vpx", "table A");
        curator.Put(All, "playlist: all");
        curator.Put(Em, "playlist: em");
        curator.Put(Mine, "the curator's Mine");
        curator.Put("_wip/Draft.multiball-playlist.json", "not shared");
        curator.Put("Private/nosync", "");
        curator.Put("Private/P.multiball-playlist.json", "not shared");
        curator.Put("notes.json", "not a playlist");
        follower.Put(Mine, "the member's own Mine");
        await curator.PassAsync(LibraryVPin.Curator, 0);

        // they are listed apart from the tables, as their own kind, and PinBot never reads what is in them
        var list = LibraryList.Parse(server.Published!.List.List)!;
        Assert.Null(LibraryCheck.ListProblem(list));
        Assert.Equal(["A.vpx"], list.Tables.SelectMany(t => t.Files).Select(f => f.Place));
        Assert.Equal([All, Em, Mine], list.Files!.Select(f => f.Place));
        Assert.All(list.Files!, f => Assert.Equal(LibraryRoles.Playlist, f.Role));

        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal("playlist: all", follower.Read(All));
        Assert.Equal("playlist: em", follower.Read(Em));
        Assert.Equal("the member's own Mine", follower.Read(Mine)); // theirs: left alone
        Assert.Equal(new LibraryReport(1, Same: 1, Added: 1), server.Reports[^1]); // a playlist is no table, and makes none "the member's own"
        Assert.Empty(follower.Backups());

        // the curator changes one and drops another
        curator.Put(All, "playlist: all, version 2");
        File.Delete(curator.At(Em));
        await curator.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal(2, server.Published!.List.Number);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal("playlist: all, version 2", follower.Read(All));
        Assert.Null(follower.Read(Em));
        Assert.Equal(["All.multiball-playlist.json.pinbot-bak", "EM.multiball-playlist.json.pinbot-bak"], follower.Backups());
        Assert.Equal(new LibraryReport(2, Same: 1), server.Reports[^1]);

        // one the member edited is theirs from then on: neither replaced nor removed
        follower.Put(All, "the member edited this");
        curator.Put(All, "playlist: all, version 3");
        await curator.PassAsync(LibraryVPin.Curator, 2);
        await follower.PassAsync(LibraryVPin.Follower, 3);
        Assert.Equal("the member edited this", follower.Read(All));
        File.Delete(curator.At(All));
        await curator.PassAsync(LibraryVPin.Curator, 3);
        await follower.PassAsync(LibraryVPin.Follower, 4);
        Assert.Equal("the member edited this", follower.Read(All));
        Assert.Equal(2, follower.Backups().Length);

        // in manual mode they wait for the member's yes, like everything else
        var manual = new VPin(server);
        await manual.PassAsync(LibraryVPin.Follower, 4, "manual:0");
        Assert.Null(manual.Read(Mine));
        server.Installs.Add(new LibraryInstall(9, LibraryInstallModes.Changes, [], 4));
        await manual.PassAsync(LibraryVPin.Follower, 4, "manual:1");
        Assert.Equal("the curator's Mine", manual.Read(Mine));
    }

    [Fact]
    public void A_playlist_entry_must_be_a_playlist_file_at_a_usable_place()
    {
        var table = new LibraryTable("T", [new LibraryFile(LibraryRoles.Table, "T.vpx", 1, new string('a', 64))]);
        LibraryList With(string role, string place) => new([table], [new LibraryFile(role, place, 1, new string('b', 64))]);
        Assert.Null(LibraryCheck.ListProblem(With(LibraryRoles.Playlist, "Lists/All.multiball-playlist.json")));
        Assert.Contains("unknown kind", LibraryCheck.ListProblem(With("wheel", "T.png")));
        Assert.Contains("unknown kind", LibraryCheck.ListProblem(With(LibraryRoles.Table, "U.vpx")));
        Assert.Contains("a playlist can't be", LibraryCheck.ListProblem(With(LibraryRoles.Playlist, "All.json")));
        Assert.Contains("a playlist can't be", LibraryCheck.ListProblem(With(LibraryRoles.Playlist, "evil.multiball-playlist.json.exe")));
        Assert.Contains("leaves its folder", LibraryCheck.ListProblem(With(LibraryRoles.Playlist, "../All.multiball-playlist.json")));
        Assert.Contains("listed twice", LibraryCheck.ListProblem(new([table], [new LibraryFile(LibraryRoles.Playlist, "a.multiball-playlist.json", 1, new string('b', 64)),
            new LibraryFile(LibraryRoles.Playlist, "A.multiball-playlist.json", 1, new string('c', 64))])));
        // a list without playlist files reads exactly as it did before there were any
        Assert.DoesNotContain("\"files\":null", new LibraryList([table]).ToJson());
    }

    [Fact]
    public async Task A_list_with_a_kind_this_PinBot_does_not_know_is_refused_once_and_quietly()
    {
        var server = new FakeServer();
        var follower = new VPin(server);
        var (priv, pub) = UpdateSigning.NewKey();
        var list = new LibraryList([new LibraryTable("T", [new LibraryFile(LibraryRoles.Table, "T.vpx", 1, new string('a', 64))])],
            [new LibraryFile("wheel-image", "T.png", 1, new string('b', 64))]);
        server.Serve = new LibraryListResponse(pub, UpdateSigning.SignLibrary(priv, 1, list.ToJson()));
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Contains("unknown kind of file 'wheel-image'", Assert.Single(server.Reports).Problem);
        Assert.Null(follower.Read("T.vpx")); // refused whole: not even its tables
        // looked at again: nothing more is said, and the pass does not ask to be run again
        Assert.False(await follower.In(() => follower.Worker.FollowerPassAsync(default)));
        Assert.Single(server.Reports);
    }

    [Fact]
    public async Task A_ROM_that_needs_its_parents_file_brings_it_along()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        static Task<Dictionary<string, IReadOnlyList<string>>?> PinMame(IReadOnlyCollection<string> roms, CancellationToken ct) =>
            Task.FromResult<Dictionary<string, IReadOnlyList<string>>?>(roms.Where(r => r != "unknown").ToDictionary(r => r,
                r => (IReadOnlyList<string>)(r is "kisse" or "kissa" ? ["kiss"] : r is "tz_94h" ? ["tz_92"] : [])));
        curator.Worker.AskParents = PinMame;
        void Rom(string rom, string content) => File.WriteAllText(Path.Combine(curator.Roms, rom + ".zip"), content);
        foreach (var (table, rom) in new[] { ("Kiss", "kisse"), ("Old Kiss", "kiss"), ("TZ", "tz_94h"), ("Other", "unknown") })
        {
            curator.Put($"{table}.vpx", "table " + table);
            curator.Uses($"{table}.vpx", rom);
            Rom(rom, "rom " + rom); // tz_92.zip is not on the curator's VPin
        }
        await curator.PassAsync(LibraryVPin.Curator, 0);
        var list = LibraryList.Parse(server.Published!.List.List)!;
        Assert.Null(LibraryCheck.ListProblem(list));
        // apart from the table's files: an older PinBot refuses a list with two ROMs there
        Assert.All(list.Tables, t => Assert.Single(t.Files, f => f.Role == LibraryRoles.Rom));
        var kiss = Assert.Single(list.Tables, t => t.Parents is not null);
        Assert.Equal(("Kiss", "kiss.zip"), (kiss.Name, Assert.Single(kiss.Parents!).Place));

        // PinBot starts again and PinMAME gives no answer: what it said before stays, and nothing new is published
        var restarted = new VPin(server, same: curator, setups: (t, _) =>
            [new VpxSetup(new VpxLaunch(@"C:\vpx\VPinballX64.exe"), null, null, false, Path.Combine(curator.PinMame, "nvram"), "test", [t], null, curator.PinMame, curator.Roms)]);
        restarted.Known.AddRange(curator.Known);
        int asked = 0;
        restarted.Worker.AskParents = (_, _) => { asked++; return Task.FromResult<Dictionary<string, IReadOnlyList<string>>?>(null); };
        await restarted.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal((1, 1), (asked, server.Published!.List.Number));

        // the tables are here already, without their ROMs: those and the parent's file come by themselves
        var follower = new VPin(server);
        foreach (var t in new[] { "Kiss", "Old Kiss", "TZ", "Other" }) follower.Put($"{t}.vpx", "table " + t);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(new LibraryReport(1, Same: 4), server.Reports[^1]);
        Assert.Equal("rom kiss", File.ReadAllText(Path.Combine(follower.Roms, "kiss.zip")));
        Assert.Equal("rom kisse", File.ReadAllText(Path.Combine(follower.Roms, "kisse.zip")));

        // a parent's file of the member's own stays, and counts only for the table whose own ROM it is
        var own = new VPin(server);
        File.WriteAllText(Path.Combine(own.Roms, "kiss.zip"), "the member's own rom");
        await own.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal("the member's own rom", File.ReadAllText(Path.Combine(own.Roms, "kiss.zip")));
        Assert.Equal(1, server.Reports[^1].RomKept);

        // a competition on Kiss holds its parent's file too, and so does one on a revision the library doesn't have
        Rom("kiss", "rom kiss, fixed");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        follower.Worker.SetHeldRoms(["kisse"]);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal("rom kiss", File.ReadAllText(Path.Combine(follower.Roms, "kiss.zip")));
        follower.Worker.SetHeldRoms(["kissa"]);
        await follower.PassAsync(LibraryVPin.Follower, 2); // nobody to ask whose parent kiss is
        Assert.Equal("rom kiss", File.ReadAllText(Path.Combine(follower.Roms, "kiss.zip")));
        follower.Worker.AskParents = PinMame;
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal("rom kiss", File.ReadAllText(Path.Combine(follower.Roms, "kiss.zip")));
        follower.Worker.SetHeldRoms([]);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal("rom kiss, fixed", File.ReadAllText(Path.Combine(follower.Roms, "kiss.zip")));
    }

    [Fact]
    public void Only_a_ROMs_zip_can_stand_as_a_parent_in_a_list()
    {
        var Sha = new string('0', 64);
        string? Parents(params LibraryFile[] parents) => LibraryCheck.ListProblem(new([new LibraryTable("T",
            [new LibraryFile(LibraryRoles.Table, "T.vpx", 1, Sha), new LibraryFile(LibraryRoles.Rom, "kisse.zip", 1, Sha)], Parents: parents)]));
        LibraryFile Named(string role, string place, long size = 1) => new(role, place, size, Sha);
        Assert.Null(Parents(Named(LibraryRoles.Rom, "kiss.zip")));
        Assert.Contains("parents", Parents(Named(LibraryRoles.Table, "Other.vpx")));
        Assert.Contains("parents", Parents(Named(LibraryRoles.Sidecar, "T.vbs")));
        Assert.Contains("parents", Parents([null!]));
        Assert.Contains("parents", Parents([.. Enumerable.Range(0, 5).Select(i => Named(LibraryRoles.Rom, $"r{i}.zip"))]));
        Assert.Contains("can't be", Parents(Named(LibraryRoles.Rom, "kiss.exe")));
        Assert.Contains("leaves its folder", Parents(Named(LibraryRoles.Rom, "../kiss.zip")));
        Assert.Contains("not a place for a rom", Parents(Named(LibraryRoles.Rom, "roms/kiss.zip")));
        Assert.Contains("different content", Parents(Named(LibraryRoles.Rom, "kisse.zip", 2)));
    }

    [Fact]
    public void What_PinMAME_says_about_parents_is_read_line_by_line()
    {
        var read = RomParents.Read("kisse|kiss\r\nafm_113b\r\na line of PinMAME's own\r\nnot_asked|x\r\nodd|../x\r\nthree|two|one\r\n",
            ["KISSE", "afm_113b", "odd", "three", "unknown"]);
        Assert.Equal(["kiss"], read["kisse"]);
        Assert.Empty(read["afm_113b"]);
        Assert.Equal(["two", "one"], read["three"]);
        Assert.Equal(3, read.Count);
    }

    [Fact]
    public async Task A_follower_says_which_tables_came_without_a_ROM()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        foreach (var (table, rom) in new[] { ("AFM", "afm_113b"), ("MM", "mm_109c") })
        {
            curator.Put(table + ".vpx", "table " + table);
            curator.Uses(table + ".vpx", rom);
            File.WriteAllText(Path.Combine(curator.Roms, rom + ".zip"), "rom " + rom);
        }
        curator.Put("EM.vpx", "a table without a ROM");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        var follower = new VPin(server, pinmame: false); // PinBot can't tell where this VPin keeps ROMs
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(new LibraryReport(1, Same: 3, Added: 3, RomMissing: 2), server.Reports[^1]);
    }

    [Fact]
    public void What_PinBot_saw_a_replaced_table_use_is_kept_when_its_new_script_names_the_same_ROM()
    {
        var dir = TestData.TempDir();
        var inst = new Installations([], [dir], [], [], new Dictionary<string, string> { ["afm_PUP"] = "afm_113b" });
        var same = TableMetadataTests.Vpx(dir, "Same", null, "Const cGameName = \"afm_113b\"");
        var alias = TableMetadataTests.Vpx(dir, "Alias", null, "Const cGameName = \"afm_PUP\"");
        var other = TableMetadataTests.Vpx(dir, "Other", null, "Const cGameName = \"afm_113\"");
        var broken = Path.Combine(dir, "Broken.vpx");
        File.WriteAllText(broken, "not a table file");
        Assert.True(PinBot.Agent.Sessions.SessionWatcher.StillUses(same, "AFM_113B", inst));
        Assert.True(PinBot.Agent.Sessions.SessionWatcher.StillUses(alias, "afm_113b", inst));
        Assert.False(PinBot.Agent.Sessions.SessionWatcher.StillUses(other, "afm_113b", inst));
        Assert.False(PinBot.Agent.Sessions.SessionWatcher.StillUses(broken, "afm_113b", inst));
        Assert.False(PinBot.Agent.Sessions.SessionWatcher.StillUses(Path.Combine(dir, "Gone.vpx"), "afm_113b", inst));
    }

    [Fact]
    public async Task A_list_that_would_replace_or_remove_much_is_not_installed_without_the_members_yes()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        for (int i = 1; i <= 20; i++) curator.Put($"T{i:00}.vpx", $"table {i}");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:0");
        Assert.Equal(new LibraryReport(1, Same: 20, Added: 20), server.Reports[^1]);

        // a list that lost 4 tables and changed 3 reaches the follower: the curator's own check does not help when its
        // VPin forgot what it published (a lost PinBot folder, a new curator's VPin)
        for (int i = 1; i <= 4; i++) File.Delete(curator.At($"T{i:00}.vpx"));
        for (int i = 5; i <= 7; i++) curator.Put($"T{i:00}.vpx", $"table {i}, new");
        File.Delete(Path.Combine(curator.Home, "library.json"));
        server.Published = null;
        await curator.PassAsync(LibraryVPin.Curator, 0);
        Assert.Equal(16, LibraryList.Parse(server.Published!.List.List)!.Tables.Count);

        // automatic mode, but 7 of 20 would go to the backups: nothing is touched, and the member is asked
        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:1");
        Assert.Equal("table 1", follower.Read("T01.vpx"));
        Assert.Equal("table 5", follower.Read("T05.vpx"));
        Assert.Empty(follower.Backups());
        Assert.Equal(new LibraryReport(1, Differ: 3, Same: 13, Waiting: 7), server.Reports[^1]);

        // their yes names this list: then it is done
        server.Installs.Add(new LibraryInstall(5, LibraryInstallModes.Changes, [], 1));
        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:2");
        Assert.Equal((5, new LibraryInstallResult(true)), server.Answers[^1]);
        Assert.Null(follower.Read("T01.vpx"));
        Assert.Equal("table 5, new", follower.Read("T05.vpx"));
        Assert.Equal(7, follower.Backups().Length);
        Assert.Equal(new LibraryReport(1, Same: 16, Updated: 3, Removed: 4), server.Reports[^1]);

        // a few tables are still installed without asking
        File.Delete(curator.At("T08.vpx"));
        curator.Put("T09.vpx", "table 9, new");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2, "auto:2");
        Assert.Null(follower.Read("T08.vpx"));
        Assert.Equal("table 9, new", follower.Read("T09.vpx"));
    }

    [Fact]
    public async Task A_fix_PinBot_installed_leaves_with_the_tables_next_version_and_a_script_of_the_members_own_keeps_the_table_theirs()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        Table(curator, "Fixed", Base);
        Table(curator, "Edited", Base);
        curator.Put("Written.vpx", "Written 1");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);

        // "Use this fix" on two tables; the member then edits one of the two scripts, and writes a script for a third
        InstallFix(follower, "Fixed", 1, Base, Fixed);
        InstallFix(follower, "Edited", 2, Base, Fixed);
        follower.Put("Edited.vbs", "a shared fix, edited by the member");
        follower.Put("Written.vbs", "the member's own script");

        // the library's tables did not change: the fix stays, and its table is not offered as "the library has another version"
        await follower.PassAsync(LibraryVPin.Follower, 1);
        var report = server.Reports[^1];
        Assert.Equal((0, 2, 1), (report.ToGet, report.Differ, report.Same));
        Assert.Equal(["Edited.vpx", "Written.vpx"], report.Own!.Select(o => o.Place).Order());
        Assert.Equal(TableMetadata.HashScript(Fixed), TableMetadata.HashScript(follower.Read("Fixed.vbs")));
        Assert.Empty(follower.Backups());

        // the curator's next version of all three
        Table(curator, "Fixed", Base + "' version 2\n");
        Table(curator, "Edited", Base + "' version 2\n");
        curator.Put("Written.vpx", "Written 2, longer");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal(2, server.Published!.List.Number);
        var old = File.ReadAllBytes(follower.At("Edited.vpx"));
        await follower.PassAsync(LibraryVPin.Follower, 2);

        Assert.Equal(File.ReadAllBytes(curator.At("Fixed.vpx")), File.ReadAllBytes(follower.At("Fixed.vpx")));
        Assert.Null(follower.Read("Fixed.vbs")); // made for the old script: gone with it, and kept
        Assert.Equal(["Fixed.vbs.pinbot-bak", "Fixed.vpx.pinbot-bak"], follower.Backups());
        Assert.Equal(old, File.ReadAllBytes(follower.At("Edited.vpx")));
        Assert.Equal("a shared fix, edited by the member", follower.Read("Edited.vbs"));
        Assert.Equal("Written 1", follower.Read("Written.vpx"));
        Assert.Equal("the member's own script", follower.Read("Written.vbs"));
        // nothing of the fix is remembered: the same script put there again is the member's
        follower.Put("Fixed.vbs", Fixed);
        Assert.Null(follower.In(() => FixFiles.Find(follower.At("Fixed.vbs"))));
    }

    const string Base = "Option Explicit\nSub Table1_Init\n  Controller.Run GetPlayerHWnd\nEnd Sub\nSub Table1_Exit\n  Controller.Stop\nEnd Sub\n";
    static readonly string Fixed = Base.Replace("GetPlayerHWnd\n", "GetPlayerHWnd\n  FastFlips = True\n");
    static readonly string FixedMore = Fixed.Replace("Controller.Stop\n", "Controller.Stop\n  Saved = True\n");

    /// <summary>A real table file with this script inside. To the library it is bytes like any other.</summary>
    static void Table(VPin v, string name, string script)
    {
        File.Delete(v.At(name + ".vpx"));
        TableMetadataTests.Vpx(v.Tables, name, null, script);
    }

    /// <summary>As "Use this fix" does on the VPin: the real install, with its checks and its record.</summary>
    static void InstallFix(VPin v, string table, long id, string from, string to) =>
        v.In(() => FixFiles.Install(v.At(table + ".vpx"), id, ScriptDiff.Make(from, to)!, TableMetadata.HashScript(from), TableMetadata.HashScript(to)));

    [Fact]
    public async Task A_fix_over_a_script_of_the_librarys_stays_until_the_list_changes_that_table()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("T.vpx", "table 1");
        curator.Put("T.vbs", Base);
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        InstallFix(follower, "T", 1, Base, Fixed);

        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(TableMetadata.HashScript(Fixed), TableMetadata.HashScript(follower.Read("T.vbs"))); // not put back, not "theirs"
        Assert.Equal((0, 0, 1), (server.Reports[^1].ToGet, server.Reports[^1].Differ, server.Reports[^1].Same));

        curator.Put("T.vbs", Base + "' the curator's new script\n");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal(Base + "' the curator's new script\n", follower.Read("T.vbs"));
        Assert.Equal(["T.vbs.pinbot-bak"], follower.Backups());
        Assert.Null(follower.In(() => FixFiles.Find(follower.At("T.vbs"))));
    }

    [Fact]
    public async Task A_fix_over_a_script_of_the_members_own_keeps_the_table_theirs_also_through_a_second_fix()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("Own.vpx", "own 1");
        curator.Put("Chain.vpx", "chain 1");
        Table(curator, "Clean", Base);
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);

        // the member's own script on two tables, then a fix over it; on one of them a second fix over the first
        follower.Put("Own.vbs", Base);
        follower.Put("Chain.vbs", Base);
        InstallFix(follower, "Own", 1, Base, Fixed);
        InstallFix(follower, "Chain", 2, Base, Fixed);
        InstallFix(follower, "Chain", 3, Fixed, FixedMore);
        // and two fixes, one over the other, on a table that had no script next to it: nothing of the member's is under them
        InstallFix(follower, "Clean", 4, Base, Fixed);
        InstallFix(follower, "Clean", 5, Fixed, FixedMore);

        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(["Chain.vpx", "Own.vpx"], server.Reports[^1].Own!.Select(o => o.Place).Order());

        curator.Put("Own.vpx", "own 2, longer");
        curator.Put("Chain.vpx", "chain 2, longer");
        Table(curator, "Clean", Base + "' version 2\n");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal(2, server.Published!.List.Number);
        await follower.PassAsync(LibraryVPin.Follower, 2);

        Assert.Equal("own 1", follower.Read("Own.vpx"));
        Assert.Equal(TableMetadata.HashScript(Fixed), TableMetadata.HashScript(follower.Read("Own.vbs")));
        Assert.Equal("chain 1", follower.Read("Chain.vpx"));
        Assert.Equal(TableMetadata.HashScript(FixedMore), TableMetadata.HashScript(follower.Read("Chain.vbs")));
        Assert.Equal(Base, follower.In(() => { FixFiles.Undo(follower.At("Own.vpx"), 1); return follower.Read("Own.vbs"); })); // Undo still works
        Assert.Equal(File.ReadAllBytes(curator.At("Clean.vpx")), File.ReadAllBytes(follower.At("Clean.vpx")));
        Assert.Equal(["Clean.vbs.pinbot-bak", "Clean.vpx.pinbot-bak"], follower.Backups());
    }

    [Fact]
    public async Task Saying_yes_to_the_librarys_version_moves_an_installed_fix_to_the_backups_even_when_the_table_file_is_the_same()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        Table(curator, "T", Base);
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        InstallFix(follower, "T", 1, Base, Fixed);

        server.Installs.Add(new LibraryInstall(7, LibraryInstallModes.Own, ["T.vpx"], 0));
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.True(Assert.Single(server.Answers).Result.Ok);
        Assert.Null(follower.Read("T.vbs"));
        Assert.Equal(["T.vbs.pinbot-bak"], follower.Backups());
        Assert.Equal(File.ReadAllBytes(curator.At("T.vpx")), File.ReadAllBytes(follower.At("T.vpx")));
    }

    [Fact]
    public async Task A_table_the_member_said_yes_to_is_answered_and_not_reported_as_updated_too()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        Table(curator, "Mine", Base);
        Table(curator, "Plain", Base);
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        follower.Put("Mine.vpx", "changed by the member");
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal(["Mine.vpx"], server.Reports[^1].Own!.Select(o => o.Place));

        // alone: the answer is all there is to tell
        server.Installs.Add(new LibraryInstall(7, LibraryInstallModes.Own, ["Mine.vpx"], 0));
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.True(Assert.Single(server.Answers).Result.Ok);
        Assert.Equal(File.ReadAllBytes(curator.At("Mine.vpx")), File.ReadAllBytes(follower.At("Mine.vpx")));
        Assert.Equal((0, 0, 0), (server.Reports[^1].Added, server.Reports[^1].Updated, server.Reports[^1].Removed));
        Assert.Null(server.Reports[^1].Own);

        // together with a table that updates by itself: only that one is counted
        server.Installs.Clear();
        follower.Put("Mine.vpx", "changed again");
        Table(curator, "Plain", Base + "' version 2\n");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        server.Installs.Add(new LibraryInstall(8, LibraryInstallModes.Own, ["Mine.vpx"], 0));
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.True(server.Answers[^1].Result.Ok);
        Assert.Equal(File.ReadAllBytes(curator.At("Mine.vpx")), File.ReadAllBytes(follower.At("Mine.vpx")));
        Assert.Equal(File.ReadAllBytes(curator.At("Plain.vpx")), File.ReadAllBytes(follower.At("Plain.vpx")));
        Assert.Equal((0, 1, 0), (server.Reports[^1].Added, server.Reports[^1].Updated, server.Reports[^1].Removed));
    }

    /// <summary>Two tables of the member's own that one question is about, both with a yes.</summary>
    static async Task<(FakeServer Server, VPin Follower)> SaidYesToBoth()
    {
        var (server, _, follower) = await BothSaidYes();
        return (server, follower);
    }

    static async Task<(FakeServer Server, VPin Curator, VPin Follower)> BothSaidYes()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        foreach (var t in new[] { "A.vpx", "B.vpx" })
        {
            curator.Put(t, "the curator's " + t);
            follower.Put(t, "the member's own " + t);
        }
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        server.Installs.Add(new LibraryInstall(7, LibraryInstallModes.Own, ["A.vpx", "B.vpx"], 0));
        return (server, curator, follower);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_puts_the_members_own_back_when_a_newer_list_replaced_the_table_again(bool editedAgain)
    {
        var (server, curator, follower) = await BothSaidYes();
        using (new FileStream(follower.At("B.vpx"), FileMode.Open, FileAccess.Read, FileShare.Read)) // in use: the question stays open
            await follower.PassAsync(LibraryVPin.Follower, 1, "auto:1");
        Assert.Equal("the curator's A.vpx", follower.Read("A.vpx"));
        if (editedAgain) follower.Put("A.vpx", "the member's newer A");

        curator.Put("A.vpx", "the curator's second A");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2, "auto:2");
        Assert.True(Assert.Single(server.Answers).Result.Ok);
        Assert.Equal("the curator's second A", follower.Read("A.vpx"));

        server.Installs.Clear();
        server.Installs.Add(new LibraryInstall(7, LibraryInstallModes.Undo, ["A.vpx", "B.vpx"], 0));
        await follower.PassAsync(LibraryVPin.Follower, 2, "auto:3");
        Assert.True(server.Answers[^1].Result.Ok);
        Assert.Equal((editedAgain ? "the member's newer A" : "the member's own A.vpx", "the member's own B.vpx"), (follower.Read("A.vpx"), follower.Read("B.vpx")));
    }

    static async Task UndoPutsBothBack(FakeServer server, VPin follower)
    {
        Assert.Equal(("the curator's A.vpx", "the curator's B.vpx"), (follower.Read("A.vpx"), follower.Read("B.vpx")));
        server.Installs.Clear();
        server.Installs.Add(new LibraryInstall(7, LibraryInstallModes.Undo, ["A.vpx", "B.vpx"], 0));
        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:9");
        Assert.True(server.Answers[^1].Result.Ok);
        Assert.Equal(("the member's own A.vpx", "the member's own B.vpx"), (follower.Read("A.vpx"), follower.Read("B.vpx")));
    }

    [Fact]
    public async Task Undo_puts_every_table_back_when_a_game_started_between_two_of_them()
    {
        var (server, follower) = await SaidYesToBoth();
        int downloads = 0;
        server.OnDownload = _ => { if (++downloads == 2) follower.Worker.SetIdle(false); }; // a game starts while the second comes down
        await Assert.ThrowsAsync<LibraryPausedException>(() => follower.PassAsync(LibraryVPin.Follower, 1, "auto:1"));
        server.OnDownload = null;
        Assert.Equal(("the curator's A.vpx", "the member's own B.vpx"), (follower.Read("A.vpx"), follower.Read("B.vpx")));
        Assert.Empty(server.Answers);

        follower.Worker.SetIdle(true);
        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:2");
        Assert.True(Assert.Single(server.Answers).Result.Ok);
        Assert.Equal(0, server.Reports[^1].Updated);
        await UndoPutsBothBack(server, follower);
    }

    [Fact]
    public async Task A_table_is_told_as_updated_while_another_of_its_question_still_waits()
    {
        var (server, follower) = await SaidYesToBoth();
        using (new FileStream(follower.At("B.vpx"), FileMode.Open, FileAccess.Read, FileShare.Read)) // in use: it can't be replaced
            await follower.PassAsync(LibraryVPin.Follower, 1, "auto:1");
        Assert.Equal(("the curator's A.vpx", "the member's own B.vpx"), (follower.Read("A.vpx"), follower.Read("B.vpx")));
        Assert.Empty(server.Answers); // nothing is answered yet, so the count is what tells about A
        Assert.Equal(1, server.Reports[^1].Updated);

        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:2");
        Assert.True(Assert.Single(server.Answers).Result.Ok);
        Assert.Equal(0, server.Reports[^1].Updated);
        await UndoPutsBothBack(server, follower);
    }

    [Fact]
    public async Task A_fix_the_member_edits_while_the_new_table_comes_down_is_not_moved()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        Table(curator, "T", Base);
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        InstallFix(follower, "T", 1, Base, Fixed);
        var old = File.ReadAllBytes(follower.At("T.vpx"));

        Table(curator, "T", Base + "' version 2\n");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        server.OnDownload = _ => follower.Put("T.vbs", "edited by the member during the download");
        await follower.PassAsync(LibraryVPin.Follower, 2);
        server.OnDownload = null;

        Assert.Equal("edited by the member during the download", follower.Read("T.vbs"));
        Assert.Equal(old, File.ReadAllBytes(follower.At("T.vpx")));
        Assert.Empty(follower.Backups());
        // and from the next pass on it is a table of the member's own
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal(["T.vpx"], server.Reports[^1].Own!.Select(o => o.Place));
    }

    [Fact]
    public async Task A_fix_the_curator_then_lists_as_the_tables_own_script_is_the_librarys_from_then_on()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        Table(curator, "T", Base);
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        InstallFix(follower, "T", 1, Base, Fixed);

        // the curator lists exactly that script next to the table, with a new table file whose own script is another
        File.Copy(follower.At("T.vbs"), curator.At("T.vbs"));
        Table(curator, "T", Base + "' version 2\n");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal(File.ReadAllBytes(curator.At("T.vpx")), File.ReadAllBytes(follower.At("T.vpx")));

        // the watch loop reads the replaced table: the script is the library's now, not a fix for the old table
        Assert.Null(follower.In(() => FixFiles.MoveAsideIfStale(follower.At("T.vpx"))));
        Assert.Equal(File.ReadAllBytes(curator.At("T.vbs")), File.ReadAllBytes(follower.At("T.vbs")));
        Assert.False(File.Exists(follower.At("T.vbs.pinbot-old")));
        Assert.Null(follower.In(() => FixFiles.Find(follower.At("T.vbs"))));
        Assert.Equal(["T.vpx.pinbot-bak"], follower.Backups());
    }

    [Fact]
    public async Task A_pass_that_only_places_a_missing_view_or_ROM_leaves_an_installed_fix_and_its_record()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        Table(curator, "T", Base);
        curator.Put("T.ini", "the curator's view");
        Table(curator, "U", Base);
        curator.Uses("U.vpx", "afm_113b");
        File.WriteAllText(Path.Combine(curator.Roms, "afm_113b.zip"), "rom afm_113b");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.True(File.Exists(Path.Combine(follower.Roms, "afm_113b.zip")));
        InstallFix(follower, "T", 1, Base, Fixed);
        InstallFix(follower, "U", 2, Base, Fixed);

        // only an extra is missing: the view of one table, the ROM of the other
        File.Delete(follower.At("T.ini"));
        File.Delete(Path.Combine(follower.Roms, "afm_113b.zip"));
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal("the curator's view", follower.Read("T.ini"));
        Assert.True(File.Exists(Path.Combine(follower.Roms, "afm_113b.zip")));
        foreach (var table in new[] { "T", "U" })
        {
            Assert.Equal(TableMetadata.HashScript(Fixed), TableMetadata.HashScript(follower.Read(table + ".vbs")));
            Assert.NotNull(follower.In(() => FixFiles.Find(follower.At(table + ".vbs")))); // still PinBot's fix
        }
        // and at the pass after that the tables still follow the library
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Empty(server.Reports[^1].Own ?? []);
        Assert.Equal((0, 0, 2), (server.Reports[^1].ToGet, server.Reports[^1].Differ, server.Reports[^1].Same));

        // Undo still works on one; the curator's next version of the other still arrives and takes the fix to the backups
        Assert.Equal(TableMetadata.HashScript(Base), follower.In(() => FixFiles.Undo(follower.At("U.vpx"), 2)));
        Assert.Null(follower.Read("U.vbs"));
        Table(curator, "T", Base + "' version 2\n");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal(File.ReadAllBytes(curator.At("T.vpx")), File.ReadAllBytes(follower.At("T.vpx")));
        Assert.Null(follower.Read("T.vbs"));
        Assert.Equal(["T.vbs.pinbot-bak", "T.vpx.pinbot-bak"], follower.Backups());
    }

    [Fact]
    public void Fix_records_that_can_not_be_read_are_never_written_over()
    {
        var v = new VPin(new FakeServer());
        v.Put("T.vpx", "not a real table");
        v.Put("T.vbs", Base);
        var records = Path.Combine(v.Home, "fixes.json");
        File.WriteAllText(records, "{ not what PinBot wrote");
        Assert.Throws<IOException>(() => InstallFix(v, "T", 1, Base, Fixed)); // refused before anything is written
        Assert.Equal(Base, v.Read("T.vbs"));
        Assert.Null(v.In(() => FixFiles.Find(v.At("T.vbs"))));
        v.In(() => { FixFiles.Forget(v.At("T.vbs")); return 0; });
        Assert.Equal("{ not what PinBot wrote", File.ReadAllText(records));
    }

    [Fact]
    public async Task A_table_that_left_the_library_keeps_all_its_files_when_its_table_file_is_the_members_own_now()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        for (int i = 1; i <= 6; i++) curator.Put($"T{i}.vpx", $"table {i}");
        curator.Put("T1.directb2s", "backglass 1");
        curator.Put("T1.vbs", "script 1");
        curator.Put("T2.directb2s", "backglass 2");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        follower.Put("T1.vpx", "the member's own version of table 1"); // theirs from now on

        File.Delete(curator.At("T1.vpx"));
        File.Delete(curator.At("T1.directb2s"));
        File.Delete(curator.At("T1.vbs"));
        File.Delete(curator.At("T2.directb2s")); // a backglass that leaves a table which stays
        await curator.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal(2, server.Published!.List.Number);
        await follower.PassAsync(LibraryVPin.Follower, 2);

        // their table keeps its backglass and script: without them it would not be the table they have
        Assert.Equal("the member's own version of table 1", follower.Read("T1.vpx"));
        Assert.Equal("backglass 1", follower.Read("T1.directb2s"));
        Assert.Equal("script 1", follower.Read("T1.vbs"));
        Assert.Null(follower.Read("T2.directb2s"));
        Assert.Equal(["T2.directb2s.pinbot-bak"], follower.Backups());
        // and they are no longer the library's: a later list does not take them either
        Assert.False(follower.In(() => LibraryRecords.Load().Files.ContainsKey(follower.At("T1.directb2s"))));
    }

    /// <summary>The curator moves a table whose .vpx the member changed: the member's table keeps the files beside it, and the library's comes to its new place whole.</summary>
    [Fact]
    public async Task A_table_the_curator_moves_leaves_the_files_beside_the_members_own_version()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        for (int i = 1; i <= 6; i++) curator.Put($"T{i}.vpx", $"table {i}");
        string[] beside = ["T1.directb2s", "T1.vbs", "T1.nix"];
        foreach (var f in beside) curator.Put(f, "the library's " + f);
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        follower.Put("T1.vpx", "the member's own version of table 1");

        Directory.CreateDirectory(curator.At("Williams"));
        foreach (var f in beside.Append("T1.vpx")) File.Move(curator.At(f), curator.At("Williams/" + f));
        await curator.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal(2, server.Published!.List.Number);
        var downloads = server.Downloads;
        await follower.PassAsync(LibraryVPin.Follower, 2);

        Assert.Equal("the member's own version of table 1", follower.Read("T1.vpx"));
        Assert.Equal("table 1", follower.Read("Williams/T1.vpx"));
        foreach (var f in beside)
        {
            Assert.Equal("the library's " + f, follower.Read(f));
            Assert.Equal("the library's " + f, follower.Read("Williams/" + f));
        }
        Assert.Equal(2, server.Downloads - downloads); // the table, and the layout: the one here may have PinBot's frame in it. The others were here already
        Assert.Empty(follower.Backups());
    }

    [Fact]
    public async Task An_answer_for_a_table_that_has_left_the_library_does_not_say_it_was_installed()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("A.vpx", "table A");
        follower.Put("Gone.vpx", "the member's own table, once also in the library");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        server.Installs.Add(new LibraryInstall(11, LibraryInstallModes.Own, ["Gone.vpx"], 0));
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal((11, new LibraryInstallResult(false, "stale")), Assert.Single(server.Answers));
        Assert.Equal("the member's own table, once also in the library", follower.Read("Gone.vpx"));
        Assert.False(follower.In(() => LibraryRecords.Load().Undo.ContainsKey(11)));
    }

    [Fact]
    public async Task Unreadable_records_are_never_taken_for_no_records()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("A.vpx", "table A");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        var table = new TableInfo(follower.At("A.vpx"), null, RomSource.Unknown, [], "", null, NvState.NoNvramFolder, [], false, null);
        follower.In(() =>
        {
            Assert.True(Assert.Single(PinBot.Agent.Sync.AgentSync.FilesToSend([table], out var complete)).FromLibrary);
            Assert.True(complete);
            // the library's task has the file for a moment (or something else does, for longer)
            using (new FileStream(LibraryRecords.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() => LibraryRecords.Load());
                PinBot.Agent.Sync.AgentSync.FilesToSend([table], out complete);
                Assert.False(complete); // the caller sends no table files: "nothing is from the library" would be wrong
            }
            // held only briefly: read after a moment, without anyone noticing
            var held = new FileStream(LibraryRecords.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var release = new Timer(_ => held.Dispose(), null, 120, Timeout.Infinite);
            Assert.True(LibraryRecords.Load().FromLibrary(follower.At("A.vpx")));
            return 0;
        });
    }

    [Fact]
    public async Task ROM_and_colour_files_are_never_written_through_a_link_out_of_PinMAMEs_folders()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        curator.Put("AFM.vpx", "table AFM");
        curator.Uses("AFM.vpx", "afm_113b");
        File.WriteAllText(Path.Combine(curator.Roms, "afm_113b.zip"), "rom");
        Directory.CreateDirectory(Path.Combine(curator.PinMame, "altcolor", "afm_113b"));
        File.WriteAllText(Path.Combine(curator.PinMame, "altcolor", "afm_113b", "pin2dmd.pal"), "palette");
        await curator.PassAsync(LibraryVPin.Curator, 0);

        var follower = new VPin(server);
        var outside = TestData.TempDir();
        var link = Path.Combine(follower.PinMame, "altcolor", "afm_113b");
        Directory.CreateDirectory(Path.Combine(follower.PinMame, "altcolor"));
        using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"")
               { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
            mk.WaitForExit();
        Assert.True(Directory.Exists(link), "the junction could not be made");
        try
        {
            await follower.PassAsync(LibraryVPin.Follower, 1);
            Assert.Empty(Directory.GetFiles(outside));
            Assert.Equal("rom", File.ReadAllText(Path.Combine(follower.Roms, "afm_113b.zip"))); // the ROM folder is no link: placed
            Assert.Equal(new LibraryReport(1, Same: 1, Added: 1, RomKept: 1), server.Reports[^1]);
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public async Task A_followers_own_renames_do_not_ask_for_a_second_pass()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("A.vpx", "table A");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        follower.Worker.FolderChanged(); // the table watcher, telling of A.vpx, which this pass just put there
        Assert.Equal(DateTime.MinValue, follower.Worker.SettleUntil);
        curator.Worker.FolderChanged();  // the curator's VPin always looks: there every change is news
        Assert.True(curator.Worker.SettleUntil > DateTime.UtcNow);
    }

    [Fact]
    public void PinBots_backups_folder_is_no_place_in_the_library()
    {
        Assert.Contains("backups folder", LibraryCheck.PlaceProblem("library-backups/20260101-000000/T.vpx"));
        Assert.Contains("backups folder", LibraryCheck.PlaceProblem("Williams/Library-Backups/T.vpx"));
        Assert.Null(LibraryCheck.PlaceProblem("library-backups-of-mine/T.vpx"));
        var root = TestData.TempDir();
        Directory.CreateDirectory(Path.Combine(root, "sub", LibraryInstaller.BackupFolder, "20260101-000000"));
        File.WriteAllText(Path.Combine(root, "sub", LibraryInstaller.BackupFolder, "20260101-000000", "Old.vpx"), "someone renamed a backup");
        File.WriteAllText(Path.Combine(root, "sub", "T.vpx"), "a table");
        Assert.Equal([Path.Combine(root, "sub", "T.vpx")], LibraryFolder.Tables(root));
    }

    [Fact]
    public async Task Tables_taken_one_at_a_time_can_each_still_be_put_back()
    {
        // each table can be a question of its own (the buttons under /pinbot setup (Library)): more than twenty stay undoable
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        for (int i = 1; i <= 30; i++)
        {
            curator.Put($"T{i}.vpx", $"the curator's {i}");
            follower.Put($"T{i}.vpx", $"the member's own {i}");
        }
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        for (int i = 1; i <= 30; i++) server.Installs.Add(new LibraryInstall(i, LibraryInstallModes.Own, [$"T{i}.vpx"], 0));
        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:1");
        Assert.Equal(30, server.Answers.Count(a => a.Result.Ok));
        Assert.Equal("the curator's 1", follower.Read("T1.vpx"));

        server.Installs.Add(new LibraryInstall(1, LibraryInstallModes.Undo, ["T1.vpx"], 0));
        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:2");
        Assert.Equal((1, new LibraryInstallResult(true)), server.Answers[^1]);
        Assert.Equal("the member's own 1", follower.Read("T1.vpx"));
        Assert.Equal("the curator's 30", follower.Read("T30.vpx"));
    }

    [Fact]
    public async Task A_members_own_table_is_replaced_only_after_their_yes_and_can_be_put_back()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("A.vpx", "table A");
        curator.Put("B.vpx", "the curator's B");
        curator.Put("B.directb2s", "the curator's backglass");
        follower.Put("B.vpx", "the member's own B");
        follower.Put("B.vbs", "the member's own script");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal((1, 1, 1), (server.Reports[^1].Differ, server.Reports[^1].Same, server.Reports[^1].Added));
        Assert.Equal("the member's own B", follower.Read("B.vpx"));
        Assert.Null(follower.Read("B.directb2s")); // nothing of a member's own table is touched, not even added to
        Assert.Empty(follower.Worker.TakeTableChanges());

        // the member pressed Install in Discord: the table follows the curator again, whole
        server.Installs.Add(new LibraryInstall(7, LibraryInstallModes.Own, ["B.vpx"], 0));
        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:1");
        Assert.Equal((7, new LibraryInstallResult(true)), Assert.Single(server.Answers));
        Assert.Equal("the curator's B", follower.Read("B.vpx"));
        Assert.Equal("the curator's backglass", follower.Read("B.directb2s"));
        Assert.Null(follower.Read("B.vbs")); // a kept script would run instead of the new table's
        Assert.Equal(["B.vbs.pinbot-bak", "B.vpx.pinbot-bak"], follower.Backups());
        Assert.Equal((0, 2, 0), (server.Reports[^1].Differ, server.Reports[^1].Same, server.Reports[^1].Updated)); // the answer tells it
        Assert.Null(server.Reports[^1].Own);
        // the session loop is told, so what PinBot saw the old file use is forgotten
        Assert.Equal([(follower.At("B.vpx"), (string?)null)], follower.Worker.TakeTableChanges());

        // Undo: their own files come back, and the curator's go to the backups
        server.Installs.Add(new LibraryInstall(7, LibraryInstallModes.Undo, ["B.vpx"], 0));
        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:2");
        Assert.Equal((7, new LibraryInstallResult(true)), server.Answers[^1]);
        Assert.Equal("the member's own B", follower.Read("B.vpx"));
        Assert.Equal("the member's own script", follower.Read("B.vbs"));
        Assert.Null(follower.Read("B.directb2s"));
        Assert.Equal(["B.directb2s.pinbot-bak", "B.vpx.pinbot-bak"], follower.Backups());
        Assert.Equal("B.vpx", Assert.Single(server.Reports[^1].Own!).Place); // theirs again
        // a second Undo has nothing to put back, and says so
        server.Installs.Add(new LibraryInstall(7, LibraryInstallModes.Undo, ["B.vpx"], 0));
        await follower.PassAsync(LibraryVPin.Follower, 1, "auto:3");
        Assert.Equal((false, "nothing is kept to undo this"), (server.Answers[^1].Result.Ok, server.Answers[^1].Result.Message));
        Assert.Equal("the member's own B", follower.Read("B.vpx"));
    }

    [Fact]
    public async Task In_manual_mode_a_list_is_installed_once_the_member_said_yes_to_that_list()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("A.vpx", "table A");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1, "manual:0");
        Assert.Equal(1, server.Reports[^1].Waiting);

        // a yes for an older list is not a yes for this one
        server.Installs.Add(new LibraryInstall(3, LibraryInstallModes.Changes, [], 0));
        await follower.PassAsync(LibraryVPin.Follower, 1, "manual:1");
        Assert.Equal((3, new LibraryInstallResult(false, "stale")), Assert.Single(server.Answers));
        Assert.Null(follower.Read("A.vpx"));

        server.Installs.Add(new LibraryInstall(4, LibraryInstallModes.Changes, [], 1));
        await follower.PassAsync(LibraryVPin.Follower, 1, "manual:2");
        Assert.Equal((4, new LibraryInstallResult(true)), server.Answers[^1]);
        Assert.Equal("table A", follower.Read("A.vpx"));
        Assert.Equal(new LibraryReport(1, Same: 1, Added: 1), server.Reports[^1]);

        // the next list waits for its own yes
        curator.Put("B.vpx", "table B");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2, "manual:2");
        Assert.Null(follower.Read("B.vpx"));
        Assert.Equal((1, 1), (server.Reports[^1].ToGet, server.Reports[^1].Waiting));
    }

    const string View = "[TableOverride]\r\nViewCabRotation = 90\r\n";
    static string Volume(string lines) => "[Player]\r\n" + lines + "\r\n" + View;

    [Fact]
    public async Task The_curators_volume_levels_reach_tables_a_follower_already_has_and_a_level_of_the_members_own_stays()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        foreach (var t in new[] { "Meteor", "Mine", "New", "Locked" })
        {
            curator.Put(t + ".vpx", "table " + t);
            if (t != "New") follower.Put(t + ".vpx", "table " + t);
        }
        curator.Put("Bare.vpx", "table Bare");
        follower.Put("Bare.vpx", "table Bare");
        follower.Put("Meteor.ini", View);
        follower.Put("Mine.ini", Volume("SoundVolume = 60"));
        follower.Put("Locked.ini", View);
        File.SetAttributes(follower.At("Locked.ini"), FileAttributes.ReadOnly);
        curator.Put("Meteor.ini", "[Player]\r\nAudioSource.PinMAME.Gain = 0.032000\r\nSoundVolume = 100\r\n[TableOverride]\r\nViewCabRotation = 5\r\n");
        curator.Put("Mine.ini", "[Player]\r\nSoundVolume = 9\r\nMusicVolume = 2\r\n");
        curator.Put("New.ini", "[Player]\r\nSoundVolume = 7\r\n");
        curator.Put("Locked.ini", "[Player]\r\nSoundVolume = 7\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        try
        {
            await follower.PassAsync(LibraryVPin.Follower, 1);
            // only the volume lines came: the follower's view is as it was, and a level at VPX's full is not sent
            Assert.Equal(View + "\r\n[Player]\r\nAudioSource.PinMAME.Gain = 0.032\r\n", follower.Read("Meteor.ini"));
            Assert.Equal(Volume("MusicVolume = 2\r\nSoundVolume = 60"), follower.Read("Mine.ini")!.Replace("SoundVolume = 60\r\nMusicVolume = 2", "MusicVolume = 2\r\nSoundVolume = 60"));
            Assert.Equal(View, follower.Read("Locked.ini"));
            Assert.Null(follower.Read("Bare.ini"));
            // setting a volume is not reported as an update, so nobody is sent a message about it
            Assert.Equal(new LibraryReport(1, Same: 5, Added: 1), server.Reports[^1]);
            var written = File.GetLastWriteTimeUtc(follower.At("Meteor.ini"));
            await follower.PassAsync(LibraryVPin.Follower, 1);
            Assert.Equal(written, File.GetLastWriteTimeUtc(follower.At("Meteor.ini")));

            // VPX writes the number its own way: still the library's level. The member turns New up again: theirs from now on
            follower.Put("Meteor.ini", Volume("AudioSource.PinMAME.Gain = 0.032000"));
            follower.Put("New.ini", View);
            curator.Put("Meteor.ini", "[Player]\r\nAudioSource.PinMAME.Gain = 0.5\r\n");
            curator.Put("Mine.ini", "[Player]\r\nSoundVolume = 9\r\n");
            curator.Put("New.ini", "[Player]\r\nSoundVolume = 20\r\n");
            await curator.PassAsync(LibraryVPin.Curator, 1);
            await follower.PassAsync(LibraryVPin.Follower, 2);
            Assert.Equal(Volume("AudioSource.PinMAME.Gain = 0.5"), follower.Read("Meteor.ini"));
            Assert.Equal(Volume("SoundVolume = 60"), follower.Read("Mine.ini"));
            Assert.Equal(View, follower.Read("New.ini"));

            // taken away by the curator: gone here too
            curator.Put("Meteor.ini", View);
            await curator.PassAsync(LibraryVPin.Curator, 2);
            await follower.PassAsync(LibraryVPin.Follower, 3);
            Assert.Equal(Volume("").Replace("\r\n\r\n", "\r\n"), follower.Read("Meteor.ini"));
        }
        finally { File.SetAttributes(follower.At("Locked.ini"), FileAttributes.Normal); }
    }

    static string Ini(string cab, string options) => $"[Player]\r\nScreenWidth = 92\r\n[TableOverride]\r\n{cab}\r\n[TableOption]\r\n{options}\r\n";

    [Fact]
    public async Task The_curators_view_and_options_follow_one_by_one_and_what_the_member_changed_stays()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        foreach (var t in new[] { "Fresh", "Tuned" }) curator.Put(t + ".vpx", "table " + t);
        follower.Put("Tuned.vpx", "table Tuned");
        // tuned before PinBot knew of settings: theirs, except what is the same as the curator's
        follower.Put("Tuned.ini", Ini("ViewCabMode = 2\r\nViewCabFOV = 60", "Side Blades = 1.000000\r\nOutlane Difficulty = 2"));
        foreach (var t in new[] { "Fresh", "Tuned" })
            curator.Put(t + ".ini", Ini("ViewCabMode = 2\r\nViewCabFOV = 45", "Side Blades = 1\r\nOutlane Difficulty = 1\r\nShow Rails (Desktop/Cab) = 1"));
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        var tuned = TableIni.Read(follower.At("Tuned.ini"));
        Assert.Equal(("FOV=60 Mode=2", "1", "2", "1"), (tuned["TableOverride/ViewCab"], tuned["TableOption/Side Blades"], tuned["TableOption/Outlane Difficulty"], tuned["TableOption/Show Rails (Desktop/Cab)"]));

        // VPX rewrites the file after a game, with its own rounding; the member moves the view of Fresh a little
        follower.Put("Fresh.ini", Ini("ViewCabMode = 2.000000\r\nViewCabFOV = 47.5", "Side Blades = 1.000000\r\nOutlane Difficulty = 1.000010\r\nShow Rails (Desktop/Cab) = 1.000000"));
        foreach (var t in new[] { "Fresh", "Tuned" })
            curator.Put(t + ".ini", "[Player]\r\nScreenWidth = 200\r\nBallTrail = 0\r\n[TableOverride]\r\nViewCabFOV = 30\r\n[TableOption]\r\nSide Blades = 3\r\nOutlane Difficulty = 0\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        var fresh = TableIni.Read(follower.At("Fresh.ini"));
        Assert.Equal(("FOV=47.5 Mode=2", "3", "0", false), (fresh["TableOverride/ViewCab"], fresh["TableOption/Side Blades"], fresh["TableOption/Outlane Difficulty"], fresh.ContainsKey("TableOption/Show Rails (Desktop/Cab)")));
        tuned = TableIni.Read(follower.At("Tuned.ini"));
        Assert.Equal(("FOV=60 Mode=2", "3", "2"), (tuned["TableOverride/ViewCab"], tuned["TableOption/Side Blades"], tuned["TableOption/Outlane Difficulty"]));
        // this VPin's own screen, and how it draws, never come from the curator
        Assert.Contains("ScreenWidth = 92", follower.Read("Tuned.ini"));
        Assert.DoesNotContain("BallTrail", follower.Read("Tuned.ini"));

        // they take the curator's view from a shared post: it follows the curator again
        follower.In(() => PinBot.Agent.Sessions.SessionWatcher.InstallSettings(Of(follower, "Tuned"), new SetupInstall(1, "settings", "Tuned", "cabinet", "TableOverride/ViewCab = FOV=30"), "cabinet"));
        await follower.PassAsync(LibraryVPin.Follower, 2, "again");
        foreach (var t in new[] { "Fresh", "Tuned" }) curator.Put(t + ".ini", "[TableOverride]\r\nViewCabFOV = 31\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 2);
        await follower.PassAsync(LibraryVPin.Follower, 3);
        Assert.Equal("FOV=31", TableIni.Read(follower.At("Tuned.ini"))["TableOverride/ViewCab"]);
        Assert.Equal("FOV=47.5 Mode=2", TableIni.Read(follower.At("Fresh.ini"))["TableOverride/ViewCab"]);

        // the server is told which settings are the library's, so it asks the member nothing about them
        var file = follower.In(() => PinBot.Agent.Sync.AgentSync.Files([Of(follower, "Tuned"), Of(follower, "Fresh")])).OrderBy(f => f.Table).ToList();
        Assert.Equal("TableOption/Show Rails (Desktop/Cab)\nTableOption/Side Blades\nTableOverride/ViewCab", file[1].Placed); // the options: taken away by it
        Assert.DoesNotContain("ViewCab", file[0].Placed);
    }

    static string Eye(string cab, string y, string z, string extra = "") =>
        $"[Player]\r\nScreenWidth = 92\r\nScreenHeight = 51.7\r\nScreenInclination = 0\r\nScreenPlayerX = 0\r\nScreenPlayerY = {y}\r\nScreenPlayerZ = {z}\r\n{extra}[TableOverride]\r\n{cab}\r\n";

    [Fact]
    public async Task The_eye_goes_with_the_curators_cabinet_view_and_a_view_or_eye_of_the_members_own_stays()
    {
        const string Old = "[Player]\r\nBallTrail = 1\r\nScreenPlayerY = -5\r\n[TableOverride]\r\nViewCabScaleX = 1\r\n";
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        SortedDictionary<string, string> EyeAt(string t) => TableIni.ReadEye(follower.At(t + ".ini"));
        string? ViewAt(string t) => TableIni.Read(follower.At(t + ".ini")).GetValueOrDefault("TableOverride/ViewCab");
        var all = new[] { "Half", "Own", "Follows", "New" };
        foreach (var t in all)
        {
            curator.Put(t + ".vpx", "table " + t);
            if (t != "New") follower.Put(t + ".vpx", "table " + t);
            curator.Put(t + ".ini", Eye("ViewCabScaleX = 1.2", "-17", "88"));
        }
        follower.Put("Half.ini", Old.Replace("ScaleX = 1", "ScaleX = 1.200000")); // a PinBot from before this placed the view alone
        follower.Put("Own.ini", Old);
        await curator.PassAsync(LibraryVPin.Curator, 0);
        // apart from the settings, which a PinBot from before this checks name by name
        var listed = LibraryList.Parse(server.Published!.List.List)!.Tables.First(t => t.Name == "Half");
        Assert.Equal(("-17", "88", "92"), (listed.Eye!["ScreenPlayerY"], listed.Eye["ScreenPlayerZ"], listed.Eye["ScreenWidth"]));
        Assert.Equal(["TableOverride/ViewCab"], listed.Settings!.Keys);

        await follower.PassAsync(LibraryVPin.Follower, 1);
        foreach (var t in new[] { "Half", "Follows", "New" }) Assert.Equal(("ScaleX=1.2", "-17", "88", "92"), (ViewAt(t), EyeAt(t)["ScreenPlayerY"], EyeAt(t)["ScreenPlayerZ"], EyeAt(t)["ScreenWidth"]));
        Assert.Contains("BallTrail = 1", follower.Read("Half.ini"));
        Assert.Equal(Old, follower.Read("Own.ini"));

        // nothing to do the next time
        var written = all.Select(t => File.GetLastWriteTimeUtc(follower.At(t + ".ini"))).ToList();
        await follower.PassAsync(LibraryVPin.Follower, 1, "again");
        Assert.Equal(written, all.Select(t => File.GetLastWriteTimeUtc(follower.At(t + ".ini"))));

        // VPX saves Follows its own way, without the zeros; the member moves the eye of Half. The curator moves only the eye
        follower.Put("Follows.ini", "[Player]\r\nScreenWidth = 92.000000\r\nScreenHeight = 51.700001\r\nScreenPlayerY = -17.000000\r\nScreenPlayerZ = 88.000000\r\n[TableOverride]\r\nViewCabScaleX = 1.200000\r\n");
        follower.Put("Half.ini", Eye("ViewCabScaleX = 1.2", "-30", "88"));
        foreach (var t in all) curator.Put(t + ".ini", Eye("ViewCabScaleX = 1.2", "-20", "90"));
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal(("-20", "-20", "-30"), (EyeAt("Follows")["ScreenPlayerY"], EyeAt("New")["ScreenPlayerY"], EyeAt("Half")["ScreenPlayerY"]));
        Assert.Equal(Old, follower.Read("Own.ini"));

        // a list that doesn't know the eye (the curator's VPX settings can't be found): the one here stays
        foreach (var t in all) curator.Put(t + ".ini", "[TableOverride]\r\nViewCabScaleX = 1.3\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 2);
        await follower.PassAsync(LibraryVPin.Follower, 3);
        Assert.Equal("ScaleX=1.3", ViewAt("Follows"));
        Assert.Equal(("-20", "-20"), (EyeAt("Follows")["ScreenPlayerY"], EyeAt("New")["ScreenPlayerY"]));
        Assert.Equal(("ScaleX=1.2", "-30"), (ViewAt("Half"), EyeAt("Half")["ScreenPlayerY"])); // never the new view with their eye

        // they make a view of their own, and later take the curator's again: whole
        follower.Put("Half.ini", Eye("ViewCabScaleX = 1.5", "-30", "88"));
        foreach (var t in all) curator.Put(t + ".ini", Eye("ViewCabScaleX = 1.4", "-21", "91"));
        await curator.PassAsync(LibraryVPin.Curator, 3);
        await follower.PassAsync(LibraryVPin.Follower, 4);
        Assert.Equal(("ScaleX=1.5", "-30"), (ViewAt("Half"), EyeAt("Half")["ScreenPlayerY"]));
        follower.In(() => PinBot.Agent.Sessions.SessionWatcher.InstallSettings(Of(follower, "Half"), new SetupInstall(1, "settings", "Half", "cabinet", "TableOverride/ViewCab = ScaleX=1.4"), "cabinet"));
        await follower.PassAsync(LibraryVPin.Follower, 4, "again");
        Assert.Equal(("ScaleX=1.4", "-21", "91"), (ViewAt("Half"), EyeAt("Half")["ScreenPlayerY"], EyeAt("Half")["ScreenPlayerZ"]));

        // they move only the eye, a new view waits, and they take that one in Discord: whole too
        follower.Put("Half.ini", Eye("ViewCabScaleX = 1.4", "-30", "91"));
        foreach (var t in all) curator.Put(t + ".ini", Eye("ViewCabScaleX = 1.6", "-22", "92"));
        await curator.PassAsync(LibraryVPin.Curator, 4);
        await follower.PassAsync(LibraryVPin.Follower, 5);
        Assert.Equal(("ScaleX=1.4", "-30"), (ViewAt("Half"), EyeAt("Half")["ScreenPlayerY"]));
        follower.In(() => PinBot.Agent.Sessions.SessionWatcher.InstallSettings(Of(follower, "Half"), new SetupInstall(2, "settings", "Half", "cabinet", "TableOverride/ViewCab = ScaleX=1.6"), "cabinet"));
        await follower.PassAsync(LibraryVPin.Follower, 5, "again");
        Assert.Equal(("ScaleX=1.6", "-22"), (ViewAt("Half"), EyeAt("Half")["ScreenPlayerY"]));

        // the curator goes back to the table's own view: the eye goes with it
        foreach (var t in all) curator.Put(t + ".ini", "[Player]\r\nBallTrail = 1\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 5);
        await follower.PassAsync(LibraryVPin.Follower, 6);
        foreach (var t in new[] { "Half", "Follows", "New" }) { Assert.Null(ViewAt(t)); Assert.Empty(EyeAt(t)); }
        Assert.Equal(Old, follower.Read("Own.ini"));
    }

    [Fact]
    public async Task What_VPX_left_out_of_a_view_comes_from_its_own_settings_on_both_sides()
    {
        static Func<string, string, VpxSetup[]> Vpx(string lines)
        {
            var ini = Path.Combine(TestData.TempDir(), "VPinballX.ini");
            File.WriteAllText(ini, "[Player]\r\n" + lines);
            return (tables, pinmame) => [new VpxSetup(new VpxLaunch(@"C:\vpx\VPinballX64.exe"), new Version(10, 9), ini, false, Path.Combine(pinmame, "nvram"), "test", [tables], null, pinmame, Path.Combine(pinmame, "roms"))];
        }
        var server = new FakeServer();
        var curator = new VPin(server, setups: Vpx("ScreenWidth = 106.7\r\nScreenHeight = 60\r\nScreenPlayerX = 0\r\nScreenPlayerY = 0\r\nScreenPlayerZ = 70\r\nScreenInclination = 0\r\n"));
        var follower = new VPin(server, setups: Vpx("ScreenWidth = 69.7\r\nScreenHeight = 39.2\r\nScreenPlayerX = 0\r\nScreenPlayerY = -15\r\nScreenPlayerZ = 70\r\nScreenInclination = 10\r\n"));
        foreach (var v in new[] { curator, follower }) v.Put("T.vpx", "table T");
        follower.Put("T.ini", "[TableOverride]\r\nViewCabScaleX = 1.2\r\n");
        curator.Put("T.ini", "[Player]\r\nScreenPlayerY = -17\r\n[TableOverride]\r\nViewCabScaleX = 1.2\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        var eye = TableIni.ReadEye(follower.At("T.ini"));
        Assert.Equal(("106.7", "60", "0", "0", "-17", "70"), (eye["ScreenWidth"], eye["ScreenHeight"], eye["ScreenInclination"], eye["ScreenPlayerX"], eye["ScreenPlayerY"], eye["ScreenPlayerZ"]));

        // the follower's VPX saves the view without what is the same in its own settings: still the library's
        follower.Put("T.ini", "[Player]\r\nScreenWidth = 106.699997\r\nScreenHeight = 60.0\r\nScreenInclination = 0.0\r\nScreenPlayerY = -17.0\r\n[TableOverride]\r\nViewCabScaleX = 1.200000\r\n");
        curator.Put("T.ini", "[TableOverride]\r\nViewCabScaleX = 1.3\r\n"); // no eye of its own at all: the curator's VPX has one
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        eye = TableIni.ReadEye(follower.At("T.ini"));
        Assert.Equal(("0", "106.7", "ScaleX=1.3"), (eye["ScreenPlayerY"], eye["ScreenWidth"], TableIni.Read(follower.At("T.ini"))["TableOverride/ViewCab"]));
    }

    [Fact]
    public async Task A_curators_ini_without_an_eye_is_placed_once_and_left_alone()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("A.vpx", "table A");
        curator.Put("A.ini", "[TableOverride]\r\nViewCabFOV = 45\r\n");
        curator.Put("B.vpx", "table B");
        curator.Put("B.ini", "[Player]\r\nScreenWidth = 92\r\n"); // a screen without a view: nothing that travels by itself
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        var written = File.GetLastWriteTimeUtc(follower.At("A.ini"));
        await follower.PassAsync(LibraryVPin.Follower, 1, "again");
        Assert.Equal(written, File.GetLastWriteTimeUtc(follower.At("A.ini")));
        Assert.Equal("[Player]\r\nScreenWidth = 92\r\n", follower.Read("B.ini"));
        Assert.Null(LibraryList.Parse(server.Published!.List.List)!.Tables.First(t => t.Name == "B").Eye);
    }

    [Fact]
    public void An_eye_VPX_can_not_have_refuses_the_list()
    {
        var table = new LibraryTable("T", [new LibraryFile(LibraryRoles.Table, "T.vpx", 1, new string('a', 64))]);
        string? Problem(string key, string value) => LibraryCheck.ListProblem(new([table with { Eye = new Dictionary<string, string> { [key] = value } }]));
        Assert.DoesNotContain("\"eye\"", new LibraryList([table]).ToJson());
        Assert.Null(Problem("ScreenPlayerZ", "88.3"));
        Assert.Contains("setting", Problem("ScreenPlayerZ", "88\nBallTrail = 1"));
        Assert.Contains("setting", Problem("BallTrail", "1"));
    }

    [Fact]
    public async Task What_the_library_took_away_and_a_first_ini_are_known_as_the_librarys_and_levels_of_an_older_PinBot_stay_known()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        string? Placed() => follower.In(() => LibraryRecords.Load().PlacedSettings(Of(follower, "T")));
        foreach (var v in new[] { curator, follower }) v.Put("T.vpx", "table T");
        curator.Put("T.ini", "[Player]\r\nSoundVolume = 100\r\nMusicVolume = 9\r\n[TableOption]\r\nSide Blades = 1\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        Assert.Equal("Player/MusicVolume\nPlayer/SoundVolume\nTableOption/Side Blades", Placed()); // the full level too

        // VPX rewrites it; the curator turns the playfield down after all, and takes the others away
        follower.Put("T.ini", "[Player]\r\nSoundVolume = 100.000000\r\nMusicVolume = 9.000000\r\n[TableOption]\r\nSide Blades = 1.000000\r\n");
        curator.Put("T.ini", "[Player]\r\nSoundVolume = 50\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal(["Player/SoundVolume = 50"], TableIni.Read(follower.At("T.ini")).Select(s => $"{s.Key} = {s.Value}"));
        Assert.Equal("Player/MusicVolume\nPlayer/SoundVolume\nTableOption/Side Blades", Placed()); // gone, by the library
        follower.Put("T.ini", "[Player]\r\nSoundVolume = 50\r\n[TableOption]\r\nSide Blades = 4\r\n");
        Assert.Equal("Player/MusicVolume\nPlayer/SoundVolume", Placed()); // the member's own now

        // records of a PinBot from before settings: it placed 9, and the member took that away
        follower.In(() =>
        {
            var r = LibraryRecords.Load();
            r.Settings.Clear();
            r.Levels = new() { [follower.At("T.ini")] = new LibraryLevels(Playfield: 9) };
            r.Save();
            return 0;
        });
        follower.Put("T.ini", "[Player]\r\nMusicVolume = 30\r\n");
        await follower.PassAsync(LibraryVPin.Follower, 2, "again");
        Assert.Equal(["Player/MusicVolume = 30"], TableIni.Read(follower.At("T.ini")).Select(s => $"{s.Key} = {s.Value}"));
        Assert.DoesNotContain("\"Levels\"", File.ReadAllText(Path.Combine(follower.Home, "library-files.json")));
    }

    [Fact]
    public async Task Options_of_a_table_in_a_competition_wait_also_when_the_curator_moves_it()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("AFM.vpx", "table AFM");
        curator.Uses("AFM.vpx", "afm_113b");
        File.WriteAllText(Path.Combine(curator.Roms, "afm_113b.zip"), "rom");
        for (int i = 0; i < 9; i++) curator.Put($"Other{i}.vpx", $"table {i}"); // a list that loses much is not published
        curator.Put("AFM.ini", "[TableOption]\r\nOutlane = 1\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        follower.Worker.SetHeldRoms([]);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        follower.Uses("AFM.vpx", "afm_113b");
        follower.Worker.SetHeldRoms(["afm_113b"]);
        foreach (var ext in new[] { ".vpx", ".ini" }) File.Delete(curator.At("AFM" + ext));
        curator.Put("Bally/AFM.vpx", "table AFM");
        curator.Uses("Bally/AFM.vpx", "afm_113b");
        curator.Put("Bally/AFM.ini", "[TableOption]\r\nOutlane = 3\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal("1", TableIni.Read(follower.At("Bally/AFM.ini"))["TableOption/Outlane"]);
        follower.Worker.SetHeldRoms([]);
        await follower.PassAsync(LibraryVPin.Follower, 2, "again");
        Assert.Equal("3", TableIni.Read(follower.At("Bally/AFM.ini"))["TableOption/Outlane"]);
    }

    static TableInfo Of(VPin v, string table) => new(v.At(table + ".vpx"), null, RomSource.Unknown, [], "", null, NvState.NoNvramFolder, [], false, null,
        Pov: Pov.Read(v.At(table + ".vpx"), "cabinet"), Options: TableIni.Options(v.At(table + ".vpx")));

    [Fact]
    public async Task Options_wait_for_the_end_of_a_competition_on_the_table_and_the_view_and_volume_do_not()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        foreach (var v in new[] { curator, follower }) v.Put("AFM.vpx", "table AFM");
        follower.Uses("AFM.vpx", "afm_113b");
        curator.Put("AFM.ini", "[TableOverride]\r\nViewCabFOV = 45\r\nDifficulty = 0.5\r\n[TableOption]\r\nOutlane Difficulty = 2\r\n[Player]\r\nSoundVolume = 9\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        follower.Worker.SetHeldRoms(["AFM_113B"]);
        server.Installs.Add(new LibraryInstall(1, LibraryInstallModes.Changes, [], 1));
        await follower.PassAsync(LibraryVPin.Follower, 1, "manual:1");
        var now = TableIni.Read(follower.At("AFM.ini"));
        Assert.Equal(["Player/SoundVolume", "TableOverride/ViewCab"], now.Keys);
        Assert.Empty(server.Answers); // the member's yes stays open for the rest

        follower.Worker.SetHeldRoms([]);
        await follower.PassAsync(LibraryVPin.Follower, 1, "manual:1");
        now = TableIni.Read(follower.At("AFM.ini"));
        Assert.Equal(("2", "0.5"), (now["TableOption/Outlane Difficulty"], now["TableOverride/Difficulty"]));
        Assert.True(Assert.Single(server.Answers).Result.Ok);
    }

    [Fact]
    public void Shared_settings_are_installed_only_when_all_of_them_are_a_tables_and_never_in_a_competition()
    {
        var v = new VPin(new FakeServer());
        v.Put("T.vpx", "table");
        v.Put("T.ini", Ini("ViewCabFOV = 60", "Side Blades = 1\r\nFlasher (default\\=100%) = 0.5"));
        SetupInstallResult Install(string content, string? mode = "cabinet") =>
            v.In(() => PinBot.Agent.Sessions.SessionWatcher.InstallSettings(Of(v, "T"), new SetupInstall(1, "settings", "T", mode, content), "cabinet"));
        var before = v.Read("T.ini");
        foreach (var bad in new[] { "", "Player/ScreenWidth = 5", "TableOption/A = x", "TableOption/A = 1\nStandalone/B = 1", "Player/SoundVolume = 500", "TableOverride/ViewDT = FOV=1", "TableOption/[x = 1" })
            Assert.Equal("refused", Install(bad).State);
        Assert.Equal(before, v.Read("T.ini"));

        var did = Install("Player/SoundVolume = 51\nTableOption/Flasher (default\\=100%) = 1\nTableOption/Side Blades =\nTableOverride/ViewCab = FOV=45 Mode=2");
        Assert.Equal("installed", did.State);
        Assert.Equal("Player/SoundVolume =\nTableOption/Flasher (default\\=100%) = 0.5\nTableOption/Side Blades = 1\nTableOverride/ViewCab = FOV=60", did.Previous);
        Assert.Equal("[Player]\r\nSoundVolume = 51\r\nScreenWidth = 92\r\n[TableOverride]\r\nViewCabFOV = 45\r\nViewCabMode = 2\r\n[TableOption]\r\nFlasher (default\\=100%) = 1\r\n", v.Read("T.ini"));
        // Undo is the same with what was there
        Assert.Equal("installed", Install(did.Previous!).State);
        Assert.Equal(["TableOption/Flasher (default\\=100%)", "TableOption/Side Blades", "TableOverride/ViewCab"], TableIni.Read(v.At("T.ini")).Keys);

        v.In(() => { LocalState.Update(s => s.Competitions.Add(new LocalCompetition("1", "x", "", v.At("T.vpx"), DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1)))); return 0; });
        Assert.Contains("competition", Install("TableOption/Side Blades = 2").Detail);
        Assert.Equal("installed", Install("Player/SoundVolume = 40", null).State);
    }

    [Fact]
    public async Task In_manual_mode_a_volume_level_waits_for_the_members_yes_and_a_changed_table_keeps_its_own()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        foreach (var v in new[] { curator, follower }) { v.Put("A.vpx", "table A"); v.Put("B.vpx", "table B"); }
        follower.Put("B.vpx", "table B, the member's");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1, "manual:0");
        Assert.Equal(0, server.Reports[^1].Waiting);

        curator.Put("A.ini", "[Player]\r\nSoundVolume = 9\r\n");
        curator.Put("B.ini", "[Player]\r\nSoundVolume = 9\r\n");
        follower.Put("A.ini", View);
        follower.Put("B.ini", View);
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2, "manual:0");
        Assert.Equal(1, server.Reports[^1].Waiting);
        Assert.Equal(View, follower.Read("A.ini"));

        server.Installs.Add(new LibraryInstall(1, LibraryInstallModes.Changes, [], 2));
        await follower.PassAsync(LibraryVPin.Follower, 2, "manual:1");
        Assert.Equal(View + "\r\n[Player]\r\nSoundVolume = 9\r\n", follower.Read("A.ini"));
        Assert.Equal(View, follower.Read("B.ini"));
        Assert.Equal((1, 0), (server.Reports[^1].Updated, server.Reports[^1].Waiting)); // they said yes, so they are told
    }

    [Fact]
    public async Task A_level_moves_with_its_table_and_an_ini_of_the_librarys_leaves_with_it()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        for (int i = 0; i < 8; i++) curator.Put($"T{i}.vpx", $"table {i}");
        curator.Put("T0.ini", "[Player]\r\nSoundVolume = 9\r\n");
        curator.Put("T1.ini", "[Player]\r\nSoundVolume = 9\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);

        Directory.CreateDirectory(curator.At("EM"));
        File.Move(curator.At("T0.vpx"), curator.At("EM/T0.vpx"));
        File.Delete(curator.At("T0.ini"));
        curator.Put("EM/T0.ini", "[Player]\r\nSoundVolume = 12\r\n");
        curator.Put("T1.ini", "[Player]\r\nSoundVolume = 12\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Contains("SoundVolume = 12", follower.Read("EM/T0.ini"));
        Assert.Contains("SoundVolume = 12", follower.Read("T1.ini"));

        File.Delete(curator.At("T1.vpx"));
        await curator.PassAsync(LibraryVPin.Curator, 2);
        await follower.PassAsync(LibraryVPin.Follower, 3);
        Assert.Null(follower.Read("T1.vpx"));
        Assert.Null(follower.Read("T1.ini"));
    }

    [Fact]
    public async Task A_table_the_curator_moves_takes_the_members_own_view_and_level_along()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        for (int i = 0; i < 8; i++) curator.Put($"T{i}.vpx", $"table {i}");
        curator.Put("T0.ini", "[Player]\r\nSoundVolume = 9\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        follower.Put("T0.ini", Volume("SoundVolume = 60"));

        Directory.CreateDirectory(curator.At("EM"));
        File.Move(curator.At("T0.vpx"), curator.At("EM/T0.vpx"));
        File.Move(curator.At("T0.ini"), curator.At("EM/T0.ini"));
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal("table 0", follower.Read("EM/T0.vpx"));
        Assert.Equal(Volume("SoundVolume = 60"), follower.Read("EM/T0.ini"));
        Assert.Null(follower.Read("T0.ini"));
    }

    [Fact]
    public async Task Only_the_line_that_changes_is_written_and_every_other_byte_stays()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("T.vpx", "table");
        follower.Put("T.vpx", "table");
        curator.Put("T.ini", "[Player]\r\nAudioSource.PinMAME.Gain = 0.03\r\nSoundVolume = 9\r\n");
        var latin = System.Text.Encoding.Latin1; // a hand-written file that is not UTF-8
        File.WriteAllText(follower.At("T.ini"), "; café\r\n[Player]\r\nSoundVolume = 100\r\nMusicVolume = 100\r\n", latin);
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        // a full level the member wrote down is their own too
        Assert.Equal("; café\r\n[Player]\r\nAudioSource.PinMAME.Gain = 0.03\r\nSoundVolume = 100\r\nMusicVolume = 100\r\n",
            File.ReadAllText(follower.At("T.ini"), latin));
    }

    [Fact]
    public async Task A_level_an_older_PinBot_placed_with_the_whole_ini_follows_the_curator()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("T.vpx", "table");
        curator.Put("T.ini", "[Player]\r\nSoundVolume = 9\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        follower.In(() => { var r = LibraryRecords.Load(); r.Settings.Clear(); r.Save(); return 0; });

        curator.Put("T.ini", "[Player]\r\nSoundVolume = 12\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal("[Player]\r\nSoundVolume = 12\r\n", follower.Read("T.ini"));
    }

    [Fact]
    public async Task In_manual_mode_a_first_ini_with_a_level_is_told_and_an_unanswered_removal_forgets_nothing()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        foreach (var v in new[] { curator, follower })
            for (int i = 0; i < 8; i++) v.Put($"T{i}.vpx", $"table {i}");
        curator.Put("T0.ini", "[Player]\r\nSoundVolume = 9\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1, "manual:0");
        Assert.Equal(1, server.Reports[^1].Waiting);
        server.Installs.Add(new LibraryInstall(1, LibraryInstallModes.Changes, [], 1));
        await follower.PassAsync(LibraryVPin.Follower, 1, "manual:1");
        Assert.Equal(1, server.Reports[^1].Updated);

        // the table leaves the library, and is back at another level before the member answered
        File.Delete(curator.At("T0.vpx"));
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2, "manual:1");
        Assert.NotNull(follower.Read("T0.vpx"));
        curator.Put("T0.vpx", "table 0");
        curator.Put("T0.ini", "[Player]\r\nSoundVolume = 12\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 2);
        server.Installs.Add(new LibraryInstall(2, LibraryInstallModes.Changes, [], 3));
        await follower.PassAsync(LibraryVPin.Follower, 3, "manual:2");
        Assert.Contains("SoundVolume = 12", follower.Read("T0.ini"));
    }

    [Fact]
    public async Task A_table_whose_ini_is_in_use_is_still_reported_as_updated_and_its_level_comes_later()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        curator.Put("T.vpx", "table 1");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        follower.Put("T.ini", View);
        curator.Put("T.vpx", "table 2, longer");
        curator.Put("T.ini", "[Player]\r\nSoundVolume = 9\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        using (new FileStream(follower.At("T.ini"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Equal(1, server.Reports[^1].Updated);
        Assert.Null(server.Reports[^1].Problem);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Contains("SoundVolume = 9", follower.Read("T.ini"));
    }

    [Fact]
    public async Task In_manual_mode_a_yes_stays_open_until_the_level_is_written()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        foreach (var v in new[] { curator, follower }) v.Put("T.vpx", "table");
        curator.Put("T.ini", "[Player]\r\nSoundVolume = 9\r\n");
        follower.Put("T.ini", View);
        await curator.PassAsync(LibraryVPin.Curator, 0);
        server.Installs.Add(new LibraryInstall(1, LibraryInstallModes.Changes, [], 1));
        using (new FileStream(follower.At("T.ini"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await follower.PassAsync(LibraryVPin.Follower, 1, "manual:1");
        Assert.Empty(server.Answers);
        await follower.PassAsync(LibraryVPin.Follower, 1, "manual:1");
        Assert.True(Assert.Single(server.Answers).Result.Ok);
        Assert.Contains("SoundVolume = 9", follower.Read("T.ini"));
    }

    [Fact]
    public async Task A_full_level_the_library_placed_follows_the_curator_and_a_move_is_no_volume_change()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        var follower = new VPin(server);
        for (int i = 0; i < 8; i++) curator.Put($"T{i}.vpx", $"table {i}");
        curator.Put("T0.ini", "[Player]\r\nAudioSource.PinMAME.Gain = 0.03\r\nSoundVolume = 100\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        await follower.PassAsync(LibraryVPin.Follower, 1);
        curator.Put("T0.ini", "[Player]\r\nAudioSource.PinMAME.Gain = 0.03\r\nSoundVolume = 12\r\n");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        await follower.PassAsync(LibraryVPin.Follower, 2);
        Assert.Contains("SoundVolume = 12", follower.Read("T0.ini"));

        Directory.CreateDirectory(curator.At("EM"));
        File.Move(curator.At("T0.vpx"), curator.At("EM/T0.vpx"));
        File.Move(curator.At("T0.ini"), curator.At("EM/T0.ini"));
        await curator.PassAsync(LibraryVPin.Curator, 2);
        server.Installs.Add(new LibraryInstall(1, LibraryInstallModes.Changes, [], 3));
        await follower.PassAsync(LibraryVPin.Follower, 3, "manual:1");
        Assert.Contains("SoundVolume = 12", follower.Read("EM/T0.ini"));
        Assert.Equal(0, server.Reports[^1].Updated);
    }

    [Fact]
    public void A_volume_level_VPX_can_not_have_refuses_the_list_and_an_older_list_has_none()
    {
        var table = new LibraryTable("T", [new LibraryFile(LibraryRoles.Table, "T.vpx", 1, new string('a', 64))]);
        Assert.DoesNotContain("evels", new LibraryList([table]).ToJson());
        Assert.Null(LibraryCheck.ListProblem(LibraryList.Parse(new LibraryList([table with { Levels = new(Rom: 0.032) }]).ToJson())));
        Assert.Contains("setting", LibraryCheck.ListProblem(new([table with { Levels = new(Playfield: 101) }])));
        Assert.Contains("setting", LibraryCheck.ListProblem(new([table with { Levels = new(Rom: -1) }])));
    }

    [Fact]
    public async Task A_list_that_lost_much_is_held_back_until_the_curator_says_to_publish_it()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        for (int i = 1; i <= 10; i++) curator.Put($"Table {i}.vpx", "table " + i);
        await curator.PassAsync(LibraryVPin.Curator, 0);
        Assert.Equal(1, server.Published!.List.Number);
        Assert.Empty(server.Reports); // nothing held, nothing to say

        // three of ten tables gone: not published, and the server is told why and which list is held
        foreach (var i in new[] { 1, 2, 3 }) File.Delete(Path.Combine(curator.Tables, $"Table {i}.vpx"));
        var store = await curator.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal((1, 1), (server.Published.List.Number, store.Number));
        Assert.Contains("3 of 10 tables would be removed", server.Reports[^1].Problem);
        var heldSha = server.Reports[^1].Confirm;
        Assert.Equal(64, heldSha?.Length);
        var reports = server.Reports.Count;
        await curator.PassAsync(LibraryVPin.Curator, 1); // still held: told once
        Assert.Equal(reports, server.Reports.Count);

        // one comes back (two of ten gone): published as list 2
        File.WriteAllText(Path.Combine(curator.Tables, "Table 3.vpx"), "table 3");
        await curator.PassAsync(LibraryVPin.Curator, 1);
        Assert.Equal(2, server.Published.List.Number);
        Assert.Equal(8, LibraryList.Parse(server.Published.List.List)!.Tables.Count);

        // four more go: held; a yes for another list changes nothing; the curator's yes for exactly this one publishes it
        foreach (var i in new[] { 4, 5, 6, 7 }) File.Delete(Path.Combine(curator.Tables, $"Table {i}.vpx"));
        await curator.PassAsync(LibraryVPin.Curator, 2, note: heldSha);
        Assert.Equal(2, server.Published.List.Number);
        Assert.NotEqual(heldSha, server.Reports[^1].Confirm);
        await curator.PassAsync(LibraryVPin.Curator, 2, note: server.Reports[^1].Confirm);
        Assert.Equal(3, server.Published.List.Number);
        Assert.Equal(4, LibraryList.Parse(server.Published.List.List)!.Tables.Count);

        // the server has no room: nothing is published, and the reason is passed on
        curator.Put("New.vpx", "a new table");
        server.NoRoom = "the library would be larger than the server allows (200 GB)";
        await curator.PassAsync(LibraryVPin.Curator, 3);
        Assert.Equal(3, server.Published.List.Number);
        Assert.Contains("larger than the server allows", server.Reports[^1].Problem);
        server.NoRoom = null;

        // the folder can't be reached (an unplugged drive): nothing is published
        Directory.Move(curator.Tables, curator.Tables + "-unplugged");
        await curator.PassAsync(LibraryVPin.Curator, 3);
        Assert.Equal(3, server.Published.List.Number);
        Assert.Contains("can't be reached", server.Reports[^1].Problem);
    }

    [Fact]
    public async Task Backups_are_kept_small_and_a_full_disk_stops_a_table_before_anything_is_written()
    {
        var home = TestData.TempDir();
        var root = TestData.TempDir();
        var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", home);
        try
        {
            var cache = new HashCache(Path.Combine(home, "c.json"));
            var content = new Dictionary<string, string>();
            LibraryList Version(int n)
            {
                var text = $"version {n} " + new string('x', 1000);
                var sha = UpdateSigning.Sha256Hex(text);
                content[sha] = text;
                return new LibraryList([new LibraryTable("T", [new LibraryFile(LibraryRoles.Table, "T.vpx", text.Length, sha)])]);
            }
            Task Fetch(LibraryFile f, string tmp, CancellationToken ct) => File.WriteAllTextAsync(tmp, content[f.Sha256], ct);
            LibraryInstaller Installer(long keepFree = 0, long maxBackups = 2500) => new(root, LibraryRecords.Load(), cache, () => true, _ => null, Fetch)
                { MaxBackupBytes = maxBackups, KeepFreeBytes = keepFree };

            var backups = Path.Combine(root, LibraryInstaller.BackupFolder);
            string[] Sets() => Directory.GetDirectories(backups).Select(d => Path.GetFileName(d)!).Order(StringComparer.Ordinal).ToArray();
            // each pass has its own backup folder, named by its time: this makes one as old as wanted
            var aged = new HashSet<string>();
            void Age(double days)
            {
                var fresh = Sets().First(s => !aged.Contains(s));
                var older = DateTime.UtcNow.AddDays(-days).ToString("yyyyMMdd-HHmmss");
                Directory.Move(Path.Combine(backups, fresh), Path.Combine(backups, older));
                aged.Add(older);
            }

            // three versions: two backups of about 1 KB each, made "minutes ago" as far as their age goes
            for (int n = 1; n <= 3; n++)
            {
                Assert.Null((await Installer().RunAsync(Version(n), install: true)).Problem);
                if (n > 1) Age(days: (4 - n) / 24.0 / 60);
            }
            Assert.Equal(2, Sets().Length);

            // a third does not fit in 2.5 KB. Young backups are the member's only copies: none is deleted to make room.
            // The table stays as it is, nothing is fetched, and the reason is told.
            var stopped = await Installer().RunAsync(Version(4), install: true);
            Assert.Contains("backups", stopped.Problem);
            Assert.Contains("are full", stopped.Problem);
            Assert.True(stopped.Later);
            Assert.StartsWith("version 3", File.ReadAllText(Path.Combine(root, "T.vpx")));
            Assert.Equal(2, Sets().Length);
            Assert.Empty(Directory.GetFiles(root, "*" + LibraryInstaller.TmpSuffix));
            // and again a moment later (the pass's own renames used to start one): still nothing is deleted
            await Installer().RunAsync(Version(4), install: true);
            Assert.Equal(2, Sets().Length);

            // once they are old enough, the oldest goes to make room; never more than needed
            var before4 = Sets();
            foreach (var s in before4) Directory.Move(Path.Combine(backups, s), Path.Combine(backups, DateTime.UtcNow.AddDays(-8).AddMinutes(Array.IndexOf(before4, s)).ToString("yyyyMMdd-HHmmss")));
            var eightDays = Sets();
            aged.UnionWith(eightDays);
            Assert.Null((await Installer().RunAsync(Version(4), install: true)).Problem);
            Assert.StartsWith("version 4", File.ReadAllText(Path.Combine(root, "T.vpx")));
            Assert.Equal(2, Sets().Length);
            Assert.DoesNotContain(eightDays[0], Sets());
            Assert.Contains(eightDays[1], Sets());

            // the newest backup is never deleted, however old it is and however little room there is
            Age(days: 7.5); // the one just made: old enough to go, were it not the newest
            Assert.Contains("are full", (await Installer(maxBackups: 1500).RunAsync(Version(5), install: true)).Problem);
            Assert.StartsWith("version 4", File.ReadAllText(Path.Combine(root, "T.vpx")));
            Assert.Single(Sets()); // the older one went for room; the newest stayed, and with it the table was not touched
            Directory.Delete(backups, recursive: true); // the member makes room themselves
            Assert.Null((await Installer().RunAsync(Version(5), install: true)).Problem);
            Assert.StartsWith("version 5", File.ReadAllText(Path.Combine(root, "T.vpx")));

            // not enough room for the next table: nothing is fetched, and the table stays as it is
            var full = await Installer(keepFree: long.MaxValue / 2).RunAsync(Version(6), install: true);
            Assert.Contains("not enough free space", full.Problem);
            Assert.True(full.Later);
            Assert.StartsWith("version 5", File.ReadAllText(Path.Combine(root, "T.vpx")));
            Assert.Empty(Directory.GetFiles(root, "*" + LibraryInstaller.TmpSuffix));
        }
        finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
    }

    [Fact]
    public async Task A_VPin_that_can_not_tell_its_library_folder_names_its_folders_and_takes_only_one_of_them_as_the_answer()
    {
        var server = new FakeServer();
        string home = TestData.TempDir(), a = TestData.TempDir(), b = TestData.TempDir();
        File.WriteAllText(Path.Combine(a, "A.vpx"), "table A");
        File.WriteAllText(Path.Combine(b, "B.vpx"), "table B");
        var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", home);
        try
        {
            var curator = new LibraryWorker(server.Client(), () => new Installations([], [a, b], [], []));
            curator.SetIdle(true);
            curator.Notify(0, LibraryVPin.Curator);
            await curator.CuratorPassAsync(default);
            Assert.Null(server.Published);
            Assert.Equal([a, b], Assert.Single(server.Reports).Folders);
            Assert.Contains("can't tell which one is for the library", server.Reports[^1].Problem);
            Assert.Null(LibraryStore.Load().Folder);

            // an answer that is not one of this VPin's own folders is not taken, whoever sends it
            server.FolderAnswer = Path.GetTempPath();
            await curator.CuratorPassAsync(default);
            Assert.Null(server.Published);
            Assert.Null(LibraryStore.Load().Folder);
            Assert.Single(server.Reports); // and nothing new to say

            // the owner chose one of them: it is the library's from now on
            server.FolderAnswer = b.ToUpperInvariant() + "\\";
            await curator.CuratorPassAsync(default);
            Assert.Equal(b, LibraryStore.Load().Folder);
            Assert.Equal("B", Assert.Single(LibraryList.Parse(server.Published!.List.List)!.Tables).Name);

            // a follower says the same, and installs nothing meanwhile
            Environment.SetEnvironmentVariable("PINBOT_HOME", TestData.TempDir());
            server.FolderAnswer = null;
            var follower = new LibraryWorker(server.Client(), () => new Installations([], [a, b], [], []));
            follower.SetIdle(true);
            follower.Notify(1, LibraryVPin.Follower, "auto:0");
            await follower.FollowerPassAsync(default);
            Assert.Equal([a, b], server.Reports[^1].Folders);
            Assert.Equal(0, server.Downloads);
            server.FolderAnswer = a;
            await follower.FollowerPassAsync(default);
            Assert.Equal(a, LibraryStore.Load().Folder);
            Assert.Null(server.Reports[^1].Problem);
            Assert.Null(server.Reports[^1].Folders);
            Assert.True(File.Exists(Path.Combine(a, "B.vpx")));
        }
        finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
    }

    /// <summary><c>pinbot scan --library</c> runs in another process: the running PinBot sees what it wrote, without a restart.</summary>
    [Fact]
    public async Task A_library_folder_chosen_on_the_VPin_is_used_by_the_running_PinBot_without_a_restart()
    {
        var server = new FakeServer();
        string home = TestData.TempDir(), a = TestData.TempDir(), b = TestData.TempDir();
        File.WriteAllText(Path.Combine(a, "A.vpx"), "table A");
        File.WriteAllText(Path.Combine(b, "B.vpx"), "table B");
        var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", home);
        try
        {
            var worker = new LibraryWorker(server.Client(), () => new Installations([], [a, b], [], [])) { StoreLook = TimeSpan.FromMilliseconds(100) };
            worker.SetIdle(true);
            using var cts = new CancellationTokenSource();
            var run = worker.RunAsync(cts.Token);
            using var stopped = new Stopper(cts, run); // also when an assertion fails: no worker outlives its test
            worker.Notify(0, LibraryVPin.Curator);
            for (int i = 0; i < 100 && server.Reports.Count == 0; i++) await Task.Delay(50);
            Assert.NotNull(Assert.Single(server.Reports).Folders);
            await Task.Delay(400); // it looks at library.json meanwhile, and finds nothing new
            Assert.Null(server.Published);

            // what `pinbot scan --library DIR` does
            LibraryStore.Choose(a);
            for (int i = 0; i < 100 && server.Published is null; i++) await Task.Delay(50);
            Assert.Equal("A", Assert.Single(LibraryList.Parse(server.Published!.List.List)!.Tables).Name);

            // choosing another folder later is seen the same way; that it would take every table out of the library
            // is still the curator's to confirm
            // (at once, while the running PinBot may still be saving what it published: neither undoes the other)
            LibraryStore.Choose(b);
            for (int i = 0; i < 100 && server.Reports.Count < 2; i++) await Task.Delay(50);
            Assert.Contains("1 of 1 tables would be removed", server.Reports[^1].Problem);
            var kept = LibraryStore.Load();
            Assert.Equal((b, 1L), (kept.Folder, kept.Number));
        }
        finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
    }

    /// <summary>A follower whose drive or share comes after PinBot started: looked for again by itself, and with the folders known by then.</summary>
    [Fact]
    public async Task A_follower_whose_folder_was_away_goes_on_when_it_is_there()
    {
        var server = new FakeServer();
        var curator = new VPin(server);
        curator.Put("A.vpx", "table A");
        await curator.PassAsync(LibraryVPin.Curator, 0);
        var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", TestData.TempDir());
        try
        {
            var drive = Path.Combine(TestData.TempDir(), "Tables");
            var here = new Installations([], [], [], []);
            var worker = new LibraryWorker(server.Client(), () => here) { StoreLook = TimeSpan.FromMilliseconds(50), AwayAgain = TimeSpan.FromMilliseconds(200) };
            worker.SetIdle(true);
            using var cts = new CancellationTokenSource();
            var run = worker.RunAsync(cts.Token);
            using var stopped = new Stopper(cts, run);
            worker.Notify(1, LibraryVPin.Follower, "auto:0");
            for (int i = 0; i < 100 && server.Reports.Count == 0; i++) await Task.Delay(50);
            Assert.NotNull(server.Reports[^1].Problem);
            await Task.Delay(500);
            Assert.Equal(0, server.Downloads);

            Directory.CreateDirectory(drive);
            here = new Installations([], [drive], [], []);
            for (int i = 0; i < 100 && !File.Exists(Path.Combine(drive, "A.vpx")); i++) await Task.Delay(50);
            Assert.Equal("table A", File.ReadAllText(Path.Combine(drive, "A.vpx")));
        }
        finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
    }

    /// <summary>`pinbot scan --library` and the running PinBot write library.json at the same moment: both are kept.</summary>
    [Fact]
    public void A_folder_chosen_on_the_VPin_is_not_undone_by_a_save_that_started_before_it()
    {
        var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", TestData.TempDir());
        try
        {
            LibraryStore.Choose(@"C:\One");
            var running = LibraryStore.Load();       // the running PinBot reads,
            LibraryStore.Choose(@"C:\Two");          // the owner chooses,
            running.Number = 7;
            running.Save();                          // and the running PinBot saves what it did meanwhile
            var now = LibraryStore.Load();
            Assert.Equal((@"C:\Two", 7L), (now.Folder, now.Number));

            // a folder the running PinBot found by itself is saved as before
            var first = new LibraryStore { Folder = @"C:\Found" };
            Environment.SetEnvironmentVariable("PINBOT_HOME", TestData.TempDir());
            first.Save();
            Assert.Equal(@"C:\Found", LibraryStore.Load().Folder);

            // many writers at once: no save fails, and the last choice stands
            Parallel.For(0, 40, i => { if (i % 2 == 0) LibraryStore.Choose($@"C:\T{i}"); else { var s = LibraryStore.Load(); s.SeenNumber = i; s.Save(); } });
            LibraryStore.Choose(@"C:\Last");
            Assert.Equal(@"C:\Last", LibraryStore.Load().Folder);
            Assert.Empty(Directory.GetFiles(LocalState.Dir, "*.tmp"));
        }
        finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
    }

    sealed class Stopper(CancellationTokenSource cts, Task run) : IDisposable
    {
        public void Dispose()
        {
            cts.Cancel();
            try { run.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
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
            vpin.Worker.SetIdle(false);
            vpin.Worker.SetIdle(true);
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
        File.WriteAllText(Path.Combine(home, "library-files.json"), "{ not json");
        var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", home);
        try
        {
            var worker = new LibraryWorker(down, () => new Installations([], [tables], [], []));
            using var cts = new CancellationTokenSource();
            var run = worker.RunAsync(cts.Token);
            worker.SetIdle(true);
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
