using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using PinBot.Contracts;
using PinBot.Server.Discord;
using static PinBot.Server.Tests.DiscordRequests;

namespace PinBot.Server.Tests;

/// <summary>/pinbot utils vpx: who is offered what, and that one press is one update.</summary>
public class VpxTests
{
    const string Old = "10.9.0.7447.aaaaaaaaa", New = "10.9.0.7482.60138bc76";

    static async Task SayAsync(HttpClient cab, string? build, string? problem = null) =>
        (await cab.PutAsJsonAsync($"{ApiV1.Prefix}/agent/inventory",
            new InventoryRequest([TestServer.Table("twenty4_150", "24 (Stern 2009)")], "test", Vpx: new(build, problem)))).EnsureSuccessStatusCode();

    static async Task OwnAsync(TestServer s, string cabinet, string user)
    {
        await using var conn = new NpgsqlConnection(s.ConnectionString);
        await conn.ExecuteAsync("UPDATE cabinet SET paired_by = @user, paired_by_name = @user WHERE id = @cabinet", new { user, cabinet });
    }

    static async Task<(string Text, List<(string Label, string Id)> Buttons)> OpenAsync(TestServer s, string user) =>
        Read(await AskAsync(s, Command("utils vpx", userId: user)));

    static async Task<(string Text, List<(string Label, string Id)> Buttons)> PressAsync(TestServer s, string id, string user, bool dm = false)
    {
        var press = Command("utils vpx", userId: user, type: 3);
        if (dm) // no server, no member
        {
            press.Remove("guild_id");
            press.Remove("member");
            press["user"] = new JsonObject { ["id"] = user, ["username"] = "someone" };
        }
        press["data"] = new JsonObject { ["custom_id"] = id };
        press["message"] = new JsonObject { ["id"] = "1" };
        return Read(await AskAsync(s, press));
    }

    static (string, List<(string, string)>) Read(JsonObject data) => (data["content"]!.GetValue<string>(),
        (data["components"] as JsonArray ?? []).SelectMany(r => r!["components"]!.AsArray())
            .Select(b => (b!["label"]!.GetValue<string>(), b["custom_id"]!.GetValue<string>())).ToList());

    static async Task<List<SetupInstall>> PendingAsync(HttpClient cab) => (await cab.GetFromJsonAsync<List<SetupInstall>>($"{ApiV1.Prefix}/agent/setups"))!;

    static async Task ReportAsync(HttpClient cab, long id, SetupInstallResult result) =>
        (await cab.PutAsJsonAsync($"{ApiV1.Prefix}/agent/setups/{id}", result)).EnsureSuccessStatusCode();

    static async Task<(TestServer S, HttpClient Curator, HttpClient Mine, string MyId)> StartAsync()
    {
        var s = await TestServer.StartWithDiscordAsync();
        var (curatorId, curator, _) = await s.PairCabinetAsync("Curator PC");
        var (id, mine, _) = await s.PairCabinetAsync("Garage");
        await OwnAsync(s, curatorId, "111");
        await OwnAsync(s, id, "222");
        await AskAsync(s, Command("library", [Opt("curator", curatorId)], userId: "9", permissions: Manager, command: "pinbot-admin"));
        return (s, curator, mine, id);
    }

    [Fact]
    public async Task A_member_updates_to_the_curators_VPX_and_takes_it_back()
    {
        var (s, curator, mine, id) = await StartAsync();
        await using var _ = s;
        await SayAsync(curator, New);
        await SayAsync(mine, Old);

        Assert.Contains("No VPin is linked", (await OpenAsync(s, "333")).Text);
        var own = await OpenAsync(s, "111");
        Assert.Contains("is the curator's VPin", own.Text);
        Assert.Empty(own.Buttons);

        var offer = await OpenAsync(s, "222");
        Assert.Contains("runs VPX **10.9.0 (build 7482)**", offer.Text);
        Assert.Contains("**Garage** has VPX **10.9.0 (build 7447)**", offer.Text);
        var (label, go) = Assert.Single(offer.Buttons);
        Assert.Equal("Update to 10.9.0 (build 7482)", label);
        Assert.InRange(go.Length, 1, 100); // Discord's limit

        Assert.Contains("Nothing was started", (await PressAsync(s, go.Replace(New, "10.9.0.9999.bbbbbbbbb"), "222")).Text);
        Assert.Contains("No VPin is linked", (await PressAsync(s, go, "333")).Text); // not theirs
        Assert.Empty(await PendingAsync(mine));

        var queued = await PressAsync(s, go, "222");
        Assert.Contains("is on its way", queued.Text);
        Assert.Empty(queued.Buttons);
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => PressAsync(s, go, "222")));
        var install = Assert.Single(await PendingAsync(mine));
        Assert.Equal(("vpx", New, (long?)null), (install.Kind, install.Content, install.UndoOf));
        Assert.Empty(await PendingAsync(curator));

        await ReportAsync(mine, install.Id, new("installed", null, Old, New));
        var publisher = s.Service<TableUpdatePublisher>();
        await publisher.RunOnceAsync(default); // no updates channel is set here: the DM comes all the same
        Assert.Contains(s.Discord!.DirectMessages("222"), m => m.Contains("**Garage** now has VPX **10.9.0 (build 7482)**. Undo puts 10.9.0 (build 7447) back."));

        var after = await OpenAsync(s, "222");
        Assert.Contains("has the same VPX", after.Text);
        var undo = Assert.Single(after.Buttons);
        Assert.Equal(("Undo: back to 10.9.0 (build 7447)", $"vpx:undo:{id}:{install.Id}"), undo);
        Assert.Contains("No VPin is linked", (await PressAsync(s, undo.Id, "333")).Text);
        Assert.Contains("is on its way", (await PressAsync(s, undo.Id, "222", dm: true)).Text);
        await PressAsync(s, undo.Id, "222");
        var back = Assert.Single(await PendingAsync(mine));
        Assert.Equal(("vpx", Old, (long?)install.Id), (back.Kind, back.Content, back.UndoOf));
        await ReportAsync(mine, back.Id, new("installed", null, New, Old));
        await publisher.RunOnceAsync(default);
        Assert.Contains(s.Discord!.DirectMessages("222"), m => m.Contains("**Garage** has VPX **10.9.0 (build 7447)** again"));
        Assert.StartsWith("Update to", Assert.Single((await OpenAsync(s, "222")).Buttons).Label);
        Assert.Equal(1, await s.CountAsync($"SELECT count(*) FROM cabinet WHERE id = '{id}' AND vpx_build = '{Old}'"));
    }

    [Fact]
    public async Task A_VPin_that_cannot_or_need_not_be_updated_is_told_why_and_gets_no_button()
    {
        var (s, curator, mine, _) = await StartAsync();
        await using var _ = s;
        async Task Expect(string text)
        {
            var said = await OpenAsync(s, "222");
            Assert.Contains(text, said.Text);
            Assert.Empty(said.Buttons);
        }
        await SayAsync(mine, Old);
        await Expect("has not said which VPX it runs yet");
        await SayAsync(curator, New, "there is more than one VPX 10.9 on it");
        await Expect("can't be the example: there is more than one");
        await SayAsync(curator, New);
        await SayAsync(mine, "10.9.1.8000.bbbbbbbbb");
        await Expect("newer than the curator's");
        await SayAsync(mine, New);
        await Expect("has the same VPX");
        await SayAsync(mine, null, "its VPX is not the standard 64-bit build");
        await Expect("doesn't update it, because its VPX is not the standard");
        await SayAsync(mine, "nonsense");
        await Expect("hasn't said which VPX");
        await SayAsync(mine, Old);
        await using (var conn = new NpgsqlConnection(s.ConnectionString)) await conn.ExecuteAsync("UPDATE cabinet SET revoked_at_utc = now() WHERE name = 'Garage'");
        await Expect("No VPin is linked");
    }

    /// <summary>The server before this one sets the kinds of setup_install again at every start: it must still start over what this one stored.</summary>
    [Fact]
    public async Task A_server_put_back_to_the_release_before_still_starts()
    {
        var (s, curator, mine, _) = await StartAsync();
        await using var _ = s;
        await SayAsync(curator, New);
        await SayAsync(mine, Old);
        await PressAsync(s, Assert.Single((await OpenAsync(s, "222")).Buttons).Id, "222");
        Assert.Equal(1, await s.CountAsync("SELECT count(*) FROM vpx_update"));
        await using var conn = new NpgsqlConnection(s.ConnectionString);
        await conn.ExecuteAsync("ALTER TABLE setup_install DROP CONSTRAINT setup_install_kind_check; ALTER TABLE setup_install ADD CONSTRAINT setup_install_kind_check CHECK (kind IN ('pov', 'fix', 'settings'))");
    }

    [Fact]
    public async Task Without_a_library_there_is_nothing_to_update_to()
    {
        await using var s = await TestServer.StartWithDiscordAsync();
        var (id, mine, _) = await s.PairCabinetAsync("Garage");
        await OwnAsync(s, id, "222");
        await SayAsync(mine, Old);
        var said = await OpenAsync(s, "222");
        Assert.Contains("the library is off", said.Text);
        Assert.Contains("**Garage** has VPX **10.9.0 (build 7447)**.", said.Text);
        Assert.Empty(said.Buttons);
    }

    [Fact]
    public async Task A_refused_update_says_why_and_can_be_asked_for_again()
    {
        var (s, curator, mine, _) = await StartAsync();
        await using var _ = s;
        await SayAsync(curator, New);
        await SayAsync(mine, Old);
        var go = Assert.Single((await OpenAsync(s, "222")).Buttons).Id;
        await PressAsync(s, go, "222");
        await ReportAsync(mine, Assert.Single(await PendingAsync(mine)).Id, new("refused", "there is not enough room on that drive"));
        await s.Service<TableUpdatePublisher>().RunOnceAsync(default);
        Assert.Contains(s.Discord!.DirectMessages("222"), m => m.Contains("VPX was not updated on **Garage**: there is not enough room"));
        Assert.Equal(go, Assert.Single((await OpenAsync(s, "222")).Buttons).Id);
    }
}
