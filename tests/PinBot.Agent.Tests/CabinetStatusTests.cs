using System.Net;
using System.Text;
using System.Text.Json;
using PinBot.Agent.Discovery;
using PinBot.Agent.Sync;
using PinBot.Contracts;

namespace PinBot.Agent.Tests;

/// <summary>competitions.json and <c>pinbot challenge</c>: what another program on the PC (a frontend) gets from PinBot.</summary>
[Collection(PinBotHomeCollection.Name)]
public class CabinetStatusTests
{
    [Fact]
    public void Pairing_the_same_VPin_again_keeps_its_running_competitions()
    {
        var running = new LocalCompetition("52", "ww_lh6", @"C:\nvram\ww_lh6.nv", "White Water", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
        LocalState Held() => new() { Server = ServerLink.Create("https://a.example", "cab-1", "old"), Competitions = [running], ServerRefusedUtc = DateTime.UtcNow };

        var same = Held();
        Setup.Paired(same, ServerLink.Create("https://a.example", "cab-1", "new"));
        Assert.Equal([running], same.Competitions);
        Assert.Equal("new", same.Server!.Credential());
        Assert.Null(same.ServerRefusedUtc);

        foreach (var link in new[] { ServerLink.Create("https://a.example", "cab-2", "new"), ServerLink.Create("https://b.example", "cab-1", "new") })
        {
            var other = Held();
            Setup.Paired(other, link);
            Assert.Empty(other.Competitions);
        }
    }

    static readonly DateTime Start = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

    static TableInfo Table(string path, string? rom, bool eligible = true) =>
        new(path, rom, RomSource.Observed, rom is null ? [] : [rom], "", eligible ? path + ".nv" : null, eligible ? NvState.Resolved : NvState.NotCreatedYet, [], eligible, null);

    static AgentCompetition Competition(long id, string rom, Standings? standings) =>
        new(id, rom, "Attack from Mars (Bally 1995)", [rom], Start, Start.AddDays(id), "active", standings);

    [Fact]
    public async Task The_file_names_what_runs_on_which_table_here_and_is_written_only_when_that_changes()
    {
        var home = TestData.TempDir();
        await InHome(home, () =>
        {
            var file = Path.Combine(home, CabinetStatus.FileName);
            var standings = new Standings(true, false, 2, [new(1, "Bob", 900), new(2, "Ävery", 500, true)], new(2, "Ävery", 500, true));
            TableInfo[] tables = [Table(@"C:\T\AFM.vpx", "afm_113b"), Table(@"C:\T\AFM mod.vpx", "AFM_113b"), Table(@"C:\T\TZ.vpx", "tz_94h"), Table(@"C:\T\EM.vpx", null, false)];
            AgentCompetition[] offered = [Competition(2, "afm_113b", standings), Competition(1, "tz_94h", null), Competition(3, "mm_109c", standings)];
            CabinetStatus.Write(offered, tables);
            using (var doc = JsonDocument.Parse(File.ReadAllText(file)))
            {
                var root = doc.RootElement;
                Assert.Equal(1, root.GetProperty("format").GetInt32());
                Assert.Equal(["AFM mod.vpx", "AFM.vpx", "TZ.vpx"], root.GetProperty("tables").EnumerateObject().Select(t => Path.GetFileName(t.Name)));
                Assert.Equal([1, 2, 4, 24, 72, 168], root.GetProperty("hours").EnumerateArray().Select(h => h.GetInt32()));
                // one without standings (an older server) and one with no table here are left out
                var c = Assert.Single(root.GetProperty("competitions").EnumerateArray());
                Assert.Equal((2, true, false, 2, 500L), (c.GetProperty("id").GetInt64(), c.GetProperty("weekly").GetBoolean(), c.GetProperty("mine").GetBoolean(),
                    c.GetProperty("players").GetInt32(), c.GetProperty("me").GetProperty("score").GetInt64()));
                Assert.Equal(Start.AddDays(2), c.GetProperty("endsUtc").GetDateTime().ToUniversalTime());
                Assert.Equal([@"C:\T\AFM mod.vpx", @"C:\T\AFM.vpx"], c.GetProperty("tables").EnumerateArray().Select(t => t.GetString()));
                Assert.Equal("Ävery", c.GetProperty("top")[1].GetProperty("name").GetString());
                Assert.Equal([false, true], c.GetProperty("top").EnumerateArray().Select(t => t.GetProperty("mine").GetBoolean()));
            }

            File.SetLastWriteTimeUtc(file, Start);
            CabinetStatus.Write(offered.ToArray(), tables);
            CabinetStatus.Write(offered, tables.ToArray()); // another list of the same tables
            Assert.Equal(Start, File.GetLastWriteTimeUtc(file));
            CabinetStatus.Write(offered, tables, TimeSpan.FromSeconds(0.3)); // a clock that is right, as well as can be told
            Assert.Equal(Start, File.GetLastWriteTimeUtc(file));
            // a PC 10 s slow gets times by its own clock, so the time left it shows is right
            CabinetStatus.Write(offered, tables, TimeSpan.FromSeconds(10.2));
            using (var doc = JsonDocument.Parse(File.ReadAllText(file)))
            {
                var c = doc.RootElement.GetProperty("competitions")[0];
                Assert.Equal((Start.AddSeconds(-10), Start.AddDays(2).AddSeconds(-10)),
                    (c.GetProperty("startsUtc").GetDateTime().ToUniversalTime(), c.GetProperty("endsUtc").GetDateTime().ToUniversalTime()));
            }
            File.SetLastWriteTimeUtc(file, Start);
            CabinetStatus.Write([], tables);
            Assert.NotEqual(Start, File.GetLastWriteTimeUtc(file));
            CabinetStatus.Remove();
            Assert.False(File.Exists(file));
            return Task.CompletedTask;
        });
    }

    sealed class Server(HttpStatusCode status, string answer) : HttpMessageHandler
    {
        public string? Asked;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked = $"{request.RequestUri!.AbsolutePath} {await request.Content!.ReadAsStringAsync(ct)}";
            return new(status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task A_challenge_is_asked_for_by_table_and_every_outcome_is_one_line_of_JSON()
    {
        await InHome(TestData.TempDir(), async () =>
        {
            async Task<(int Exit, ChallengeAnswer Answer, string? Asked)> Run(string args, HttpStatusCode status = HttpStatusCode.OK, string answer = """{"ok":true,"message":"Challenge started."}""")
            {
                var server = new Server(status, answer);
                var said = new StringWriter();
                var exit = await CabinetStatus.RunAsync(["challenge", .. args.Split('|')], said, new HttpClient(server) { BaseAddress = new("http://pinbot/") });
                return (exit, JsonSerializer.Deserialize<ChallengeAnswer>(Assert.Single(said.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)), JsonSerializerOptions.Web)!, server.Asked);
            }
            Assert.Contains("can't use this table", (await Run(@"start|C:\T\AFM.vpx|24")).Answer.Message); // PinBot has not said yet what it can use
            CabinetStatus.Write([], [Table(@"C:\T\AFM.vpx", "afm_113b")]);
            var ok = await Run(@"start|c:\t\afm.vpx|24");
            Assert.Equal((0, "Challenge started.", """/api/v1/agent/challenges {"rom":"afm_113b","hours":24,"anyway":false}"""), (ok.Exit, ok.Answer.Message, ok.Asked));
            Assert.Contains("\"anyway\":true", (await Run(@"start|C:\T\AFM.vpx|24|--anyway")).Asked);
            Assert.StartsWith("/api/v1/agent/challenges/7/end", (await Run("end|7")).Asked);
            var ask = await Run(@"start|C:\T\AFM.vpx|24", answer: """{"ok":false,"message":"Start anyway?","ask":true}""");
            Assert.Equal((1, true), (ask.Exit, ask.Answer.Ask));
            Assert.Contains("can't do this yet", (await Run("end|7", HttpStatusCode.NotFound)).Answer.Message);
            Assert.Contains("not paired any more", (await Run("end|7", HttpStatusCode.Unauthorized)).Answer.Message);
            Assert.Contains("can't be reached", (await Run("end|7", HttpStatusCode.BadGateway)).Answer.Message);
            Assert.Contains("can't be reached", (await Run("end|7", answer: "<html>")).Answer.Message);
            Assert.False((await Run("start||24")).Answer.Ok);
            Assert.Contains("Use:", (await Run("end|x")).Answer.Message);
        });
    }

    static async Task InHome(string home, Func<Task> test)
    {
        var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", home);
        try { CabinetStatus.Remove(); await test(); }
        finally { CabinetStatus.Remove(); Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
    }
}