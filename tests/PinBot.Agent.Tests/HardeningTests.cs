using PinBot.Agent.Sessions;
using PinBot.Agent.Sync;
using PinBot.Contracts;

namespace PinBot.Agent.Tests;

/// <summary>Edge cases found in review: re-pairing, NVRAM files PinBot changed mid-game, relative table paths.</summary>
[Collection(PinBotHomeCollection.Name)]
public class HardeningTests
{
    /// <summary>A console window with text selected in it: every write waits until the selection ends.</summary>
    sealed class PausedConsole : TextWriter
    {
        public readonly ManualResetEventSlim Resume = new();
        public readonly System.Text.StringBuilder Seen = new();
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override void Write(char value) { Resume.Wait(); lock (Seen) Seen.Append(value); }
        public override void Write(string? value) { Resume.Wait(); lock (Seen) Seen.Append(value); }
        public override void WriteLine(string? value) => Write(value + "\n");
    }

    [Fact]
    public async Task A_paused_console_window_never_holds_up_the_watcher()
    {
        // on the cabinet, text left selected in PinBot's window froze it at "VPX start": the whole game went unseen
        Log.ConsoleInBackground();
        var console = new PausedConsole();
        var before = Console.Out;
        Console.SetOut(console);
        try
        {
            var logged = Task.Run(() => Log.Info("[s-test] VPX start"));
            Assert.Same(logged, await Task.WhenAny(logged, Task.Delay(TimeSpan.FromSeconds(5)))); // else it waited for the window
            console.Resume.Set();                           // the selection ends: the window catches up
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!console.Seen.ToString().Contains("[s-test] VPX start") && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.Contains("[s-test] VPX start", console.Seen.ToString());
        }
        finally
        {
            console.Resume.Set();
            Console.SetOut(before);
        }
    }

    [Fact]
    public void Queued_results_are_set_aside_not_lost()
    {
        var root = TestData.TempDir();
        var outbox = new Outbox(Path.Combine(root, "outbox"));
        Assert.Null(outbox.SetAside("unsent-cab-1")); // nothing queued: nothing to move

        var ev = new ResultEvent(Guid.NewGuid(), 12, "s-1", "afm_113b", "SKY", 1_000, DateTime.UtcNow, "test");
        outbox.Enqueue(ev);
        var aside = outbox.SetAside("unsent-cab-1");

        Assert.NotNull(aside);
        Assert.StartsWith(Path.Combine(root, "unsent-cab-1-"), aside);
        Assert.Empty(outbox.Pending());                                  // never sent to the new server
        Assert.True(File.Exists(Path.Combine(aside, ev.EventId + ".json"))); // but kept
    }

    [Fact]
    public void A_report_never_contains_the_server_credential()
    {
        var home = TestData.TempDir();
        var desk = TestData.TempDir();
        var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", home);
        try
        {
            var link = ServerLink.Create("https://pinbot.example.ts.net", "cab-1", "the-secret-credential");
            LocalState.Update(s => s.Server = link);
            var opts = new Dictionary<string, List<string>> { ["out"] = [desk] };
            Assert.Equal(0, new Commands(TestData.Maps, opts).Report());

            var zip = Assert.Single(Directory.GetFiles(desk, "PinBot-report-*.zip"));
            using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
            var state = new StreamReader(archive.GetEntry("state.json")!.Open()).ReadToEnd();
            Assert.Contains("(removed)", state);
            Assert.DoesNotContain(link.ProtectedCredential, state);
            Assert.DoesNotContain("the-secret-credential", state);
            Assert.Equal("the-secret-credential", LocalState.Load().Server!.Credential()); // the PC's own copy is untouched
        }
        finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
    }

    [Fact]
    public void A_report_holds_the_librarys_notes_and_no_personal_details()
    {
        var home = TestData.TempDir();
        var desk = TestData.TempDir();
        var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", home);
        try
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), pc = Environment.MachineName;
            var table = Path.Combine(profile, "Tables", "AFM.vpx");
            LocalState.Update(s => s.Observed[table] = new("afm_113b", Path.Combine(profile, "nvram", "afm_113b.nv"), DateTime.UtcNow));
            Directory.CreateDirectory(Path.Combine(home, "logs"));
            File.WriteAllText(Path.Combine(home, "logs", "pinbot-20261221.log"), $"paired as '{pc}'\r\nwatching {table}\r\n");
            new PinBot.Agent.Library.LibraryStore { Folder = Path.Combine(profile, "Tables"), ProtectedKey = "the-curator-key", PublicKey = "public" }.Save();
            File.WriteAllText(Path.Combine(home, "library-cache.json"), "{}");

            Assert.Equal(0, new Commands(TestData.Maps, new Dictionary<string, List<string>> { ["out"] = [desk] }).Report());
            using var archive = System.IO.Compression.ZipFile.OpenRead(Assert.Single(Directory.GetFiles(desk, "PinBot-report-*.zip")));
            string Text(string name) => new StreamReader(archive.GetEntry(name)!.Open()).ReadToEnd();

            Assert.NotNull(archive.GetEntry("library-cache.json"));
            var library = Text("library.json");
            Assert.Contains("(removed)", library);
            Assert.DoesNotContain("the-curator-key", library);
            Assert.Contains("%USERPROFILE%", library);
            foreach (var name in new[] { "state.json", "library.json", "logs/pinbot-20261221.log" })
            {
                Assert.DoesNotContain(profile, Text(name), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(profile.Replace(@"\", @"\\"), Text(name), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(pc, Text(name), StringComparison.OrdinalIgnoreCase);
            }
            Assert.Contains(@"%USERPROFILE%\Tables\AFM.vpx", Text("logs/pinbot-20261221.log"));
            Assert.Contains("(this PC)", Text("logs/pinbot-20261221.log"));
            Assert.Equal("the-curator-key", PinBot.Agent.Library.LibraryStore.Load().ProtectedKey); // the PC's own copy is untouched
        }
        finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
    }

    [Fact]
    public void A_server_that_answers_it_does_not_know_this_VPin_is_told_apart_from_one_that_cannot_be_reached()
    {
        Assert.True(Setup.NoLongerPaired(new HttpRequestException("401", null, System.Net.HttpStatusCode.Unauthorized)));
        Assert.False(Setup.NoLongerPaired(new HttpRequestException("502", null, System.Net.HttpStatusCode.BadGateway)));
        Assert.False(Setup.NoLongerPaired(new HttpRequestException("no route to host")));
        Assert.False(Setup.NoLongerPaired(new TaskCanceledException()));
        // table folders that keep failing are looked at less and less often, and at once again after a quiet while
        var pause = TimeSpan.Zero;
        var pauses = new List<double>();
        for (int i = 0; i < 9; i++) pauses.Add((pause = Sessions.SessionWatcher.NextRediscoverPause(pause, pause)).TotalMinutes);
        Assert.Equal([1, 2, 4, 8, 16, 32, 60, 60, 60], pauses);
        Assert.Equal(TimeSpan.Zero, Sessions.SessionWatcher.NextRediscoverPause(TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(30)));
        Assert.Equal(TimeSpan.Zero, Sessions.SessionWatcher.NextRediscoverPause(TimeSpan.Zero, TimeSpan.FromDays(1)));
        // a clock that is off is said in plain words, with which way
        Assert.Contains("12 min ahead of the server's", Sessions.SessionWatcher.ClockText(TimeSpan.FromMinutes(-12)));
        Assert.Contains("3 min behind the server's", Sessions.SessionWatcher.ClockText(TimeSpan.FromMinutes(3)));
        Assert.Contains("/pinbot pair", Setup.NotPairedAnyMore);
        // remembered next to the pairing, so the status says it too, and gone again with a new pairing
        var state = System.Text.Json.JsonSerializer.Deserialize<LocalState>(System.Text.Json.JsonSerializer.Serialize(new LocalState { ServerRefusedUtc = DateTime.UtcNow }))!;
        Assert.NotNull(state.ServerRefusedUtc);
    }

    [Fact]
    public void The_session_log_keeps_its_newest_lines_and_stops_growing()
    {
        var path = Path.Combine(TestData.TempDir(), "sessions.jsonl");
        File.WriteAllLines(path, Enumerable.Range(0, 2000).Select(i => $"{{\"session\":{i},\"pad\":\"{new string('x', 80)}\"}}"));
        long before = new FileInfo(path).Length;
        Sessions.SessionWatcher.TrimJournal(path, before + 1); // under the limit: untouched
        Assert.Equal(before, new FileInfo(path).Length);
        Sessions.SessionWatcher.TrimJournal(path, 100_000);
        var lines = File.ReadAllLines(path);
        Assert.InRange(new FileInfo(path).Length, 40_000, 50_000);
        Assert.All(lines, l => Assert.True(l.StartsWith("{\"session\":") && l.EndsWith("\"}"), l)); // whole lines only
        Assert.EndsWith("{\"session\":1999,\"pad\":\"" + new string('x', 80) + "\"}", lines[^1]);
    }

    [Fact]
    public void Remove_PinBot_asks_once_and_does_nothing_without_a_plain_yes()
    {
        var commands = new Commands(TestData.Maps, new Dictionary<string, List<string>>());
        int ran = 0;
        int Refuses() { ran++; return 1; }
        foreach (var answer in new[] { "", "n", "no", "j", "yes please", "uninstall" })
            Assert.Equal(0, commands.UninstallAsked(new StringReader(answer + "\n\n"), Refuses));
        Assert.Equal(0, commands.UninstallAsked(new StringReader(""), Refuses)); // the window was closed instead
        Assert.Equal(0, ran);

        // a yes runs the uninstall once, and what it answers (here: it refused) is the result
        foreach (var answer in new[] { "y", "Y", " yes ", "YES" })
            Assert.Equal(1, commands.UninstallAsked(new StringReader(answer + "\n\n"), Refuses));
        Assert.Equal(4, ran);

        // the entry is one of PinBot's shortcuts: a finished uninstall removes it with the others, a refused one none
        Assert.Contains(Setup.RemoveShortcut, Setup.Shortcuts);
        Assert.Equal("Remove PinBot.lnk", Path.GetFileName(Setup.RemoveShortcut));
        Assert.Equal(Path.GetDirectoryName(Setup.ReportShortcut), Path.GetDirectoryName(Setup.RemoveShortcut));
    }

    [Fact]
    public void A_report_hides_a_user_folder_with_other_letters_and_a_PC_name_only_where_it_stands_alone()
    {
        var profile = @"C:\Users\JÃ¶rg O'Brien";
        var state = new LocalState();
        state.Observed[profile + @"\Tables\AFM.vpx"] = new("afm_113b", profile + @"\nvram\afm_113b.nv", DateTime.UtcNow);
        var json = System.Text.Json.JsonSerializer.Serialize(state); // as PinBot's own files are written: \u00F6, \u0027, \\
        Assert.DoesNotContain("JÃ¶rg", json);
        var clean = Commands.WithoutPersonalDetails(json + "\n" + profile + @"\Desktop" + "\n" + profile.Replace(@"\", @"\\"), profile, "VPX");
        Assert.DoesNotContain("rg O", clean);
        Assert.DoesNotContain("Brien", clean);
        Assert.Equal(4, clean.Split("%USERPROFILE%").Length - 1);

        // a PC called VPX (or PINBALL): file endings, folders and longer words stay as they are
        var text = "paired as 'VPX'\nVPin vpx: C:\\vPinball\\Tables\\AFM.vpx with VPX-test and VPX.ini\n\"name\": \"VPX\"\nthe VPX.";
        Assert.Equal("paired as '(this PC)'\nVPin (this PC): C:\\vPinball\\Tables\\AFM.vpx with VPX-test and VPX.ini\n\"name\": \"(this PC)\"\nthe (this PC).",
            Commands.WithoutPersonalDetails(text, profile, "VPX"));
        Assert.Equal(@"C:\vPinball\PINBALL-PC\x on (this PC)", Commands.WithoutPersonalDetails(@"C:\vPinball\PINBALL-PC\x on PINBALL", profile, "PINBALL"));
        // as a share and as an account, also as JSON writes them; a folder of that name inside a path stays
        Assert.Equal(@"\\(this PC)\tables and (this PC)\Admin and ""\\\\(this PC)\\tables"" and D:\PINBALL\x and ""D:\\PINBALL\\x""",
            Commands.WithoutPersonalDetails(@"\\PINBALL\tables and PINBALL\Admin and ""\\\\PINBALL\\tables"" and D:\PINBALL\x and ""D:\\PINBALL\\x""", profile, "PINBALL"));
    }

    [Theory]
    [InlineData(20261021004511L, "21 Oct 2026, 00:45 UTC")]
    [InlineData(0L, "unknown date")]
    public void Releases_are_shown_with_their_date(long release, string shown) => Assert.Equal(shown, Commands.ReleaseDate(release));

    [Fact]
    public void Files_PinBot_replaced_during_a_game_are_not_the_games()
    {
        var changed = new[] { @"C:\nv\afm_113b.nv", @"C:\nv\tz_94h.nv" };
        var replaced = new HashSet<string>([@"C:\NV\TZ_94H.NV"], StringComparer.OrdinalIgnoreCase);
        Assert.Equal([@"C:\nv\afm_113b.nv"], SessionWatcher.ChangedByGame(changed, replaced));
        Assert.Equal(changed, SessionWatcher.ChangedByGame(changed, new HashSet<string>()));
    }

    [Fact]
    public void Relative_table_paths_are_resolved()
    {
        var vpx = TestData.TempDir();
        var tables = TestData.TempDir();
        Directory.CreateDirectory(Path.Combine(vpx, "Tables"));
        var inVpx = Path.Combine(vpx, "Tables", "AFM.vpx");
        File.WriteAllText(inVpx, "");
        var inTables = Path.Combine(tables, "TZ.vpx");
        File.WriteAllText(inTables, "");

        Assert.Equal(inVpx, SessionWatcher.ResolveTable(@"Tables\AFM.vpx", [vpx, tables], []));  // VPX's own folder
        Assert.Equal(inTables, SessionWatcher.ResolveTable("TZ.vpx", [vpx, tables], []));         // a table folder
        Assert.Equal(@"D:\X\MM.vpx", SessionWatcher.ResolveTable(@"..\MM.vpx", [vpx], [@"D:\X\MM.vpx"])); // unique known name
        Assert.Equal(@"..\MM.vpx", SessionWatcher.ResolveTable(@"..\MM.vpx", [vpx], [@"D:\X\MM.vpx", @"E:\Y\MM.vpx"])); // ambiguous
        Assert.Equal(@"C:\T\A.vpx", SessionWatcher.ResolveTable(@"C:\T\A.vpx", [vpx], []));       // already full
        Assert.Null(SessionWatcher.ResolveTable(null, [vpx], []));
    }
}
