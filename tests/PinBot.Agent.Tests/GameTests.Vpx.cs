using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PinBot.Agent.Discovery;
using PinBot.Agent.Sync;
using PinBot.Contracts;

namespace PinBot.Agent.Tests;

/// <summary>A VPX folder and VPX's GitHub page, played by the test. An exe here is a text file that holds its version.</summary>
public sealed class FakeVpx : HttpMessageHandler
{
    public const string Old = "10.9.0.7447.aaaaaaaaa", New = "10.9.0.7482.60138bc76";
    public static string? BuildOf(string exe) => File.Exists(exe) ? File.ReadAllText(exe) : null;

    public readonly string Dir = Directory.CreateDirectory(Path.Combine(TestData.TempDir(), "VisualPinball")).FullName;
    public string Exe => Path.Combine(Dir, VpxProgram.ExeName);
    public VpxProgram Here => VpxProgram.At(Exe, BuildOf);
    public Dictionary<string, string> Release = new()
    {
        [VpxProgram.ExeName] = New, ["winevbs64.dll"] = "same", ["VPinballX_BGFX64.pdb"] = "for developers", ["VPinballX.ini"] = "the release's",
        ["plugins/pinmame/pinmame64.dll"] = "new pinmame", ["plugins/new/new.dll"] = "a new plugin", ["scripts/core.vbs"] = "new core", ["assets/a.png"] = "same",
    };
    public Func<string, string> Metadata = json => json;
    public Func<byte[], byte[]> Download = zip => zip;
    /// <summary>Until this is done, the download does not arrive.</summary>
    public Task Arrives = Task.CompletedTask;
    public int Downloads;

    public FakeVpx()
    {
        foreach (var (name, content) in new Dictionary<string, string>
        {
            [VpxProgram.ExeName] = Old, ["winevbs64.dll"] = "same", ["VPinballX.ini"] = "my settings", ["plugins/pinmame/pinmame64.dll"] = "old pinmame",
            ["plugins/mine/mine.dll"] = "my own plugin", ["scripts/core.vbs"] = "old core", ["scripts/mine.vbs"] = "my script", ["assets/a.png"] = "same",
            ["Tables/My Table.vpx"] = "a table", ["pinmame/nvram/afm_113b.nv"] = "scores",
        }) Put(name, content);
    }

    public void Put(string name, string content)
    {
        var path = Path.Combine(Dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>Every file with its content, without PinBot's own backup folder.</summary>
    public SortedDictionary<string, string> Files() => new(Directory.GetFiles(Dir, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(Dir, f)).Where(f => !f.StartsWith(VpxUpdater.BackupFolder)).ToDictionary(f => f, f => File.ReadAllText(Path.Combine(Dir, f))));

    public string[] Backups => Directory.Exists(Path.Combine(Dir, VpxUpdater.BackupFolder)) ? Directory.GetDirectories(Path.Combine(Dir, VpxUpdater.BackupFolder)) : [];

    public VpxUpdater Updater(Action<string>? beforeMove = null, Func<bool>? noVpx = null) =>
        new(new HttpClient(this, disposeHandler: false), noVpx ?? (() => true), BuildOf) { BeforeMove = beforeMove };

    byte[] Zip()
    {
        using var m = new MemoryStream();
        using (var z = new ZipArchive(m, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in Release.Prepend(new("plugins/", "")))
            {
                var entry = z.CreateEntry(name);
                entry.LastWriteTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero); // packed again for each request: always the same bytes
                using var s = entry.Open();
                s.Write(Encoding.UTF8.GetBytes(content));
            }
        return m.ToArray();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.NotEmpty(request.Headers.UserAgent);
        var build = VpxBuild.Parse(New)!;
        var zip = Zip();
        var url = $"https://github.com/vpinball/vpinball/releases/download/{build.Tag}/{build.Asset}";
        if (request.RequestUri!.ToString() == $"https://api.github.com/repos/vpinball/vpinball/releases/tags/{build.Tag}")
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(Metadata(JsonSerializer.Serialize(new
                {
                    tag_name = build.Tag,
                    assets = new[]
                    {
                        new { name = build.Asset.Replace("Release", "Legacy_BGFX"), size = 1L, digest = "sha256:" + new string('0', 64), browser_download_url = url + "x" },
                        new { name = build.Asset, size = (long)zip.Length, digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(zip)), browser_download_url = url },
                    },
                }))),
            };
        if (request.RequestUri.ToString() != url) return new(HttpStatusCode.NotFound);
        Downloads++;
        await Arrives.WaitAsync(ct);
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Download(zip)) };
    }
}

/// <summary>/pinbot setup (Visual Pinball) on the VPin: what is replaced, what never is, and that VPX is always whole.</summary>
public sealed partial class GameTests
{
    static SetupInstall Asked(long id, long? undoOf = null) => new(id, "vpx", "Visual Pinball X", null, undoOf is null ? FakeVpx.New : FakeVpx.Old, UndoOf: undoOf);

    static async Task UpdateAsync(FakeVpx vpx, long id = 1) =>
        Assert.True(vpx.Updater().Install(await vpx.Updater().PrepareAsync(id, FakeVpx.New, vpx.Here, default)));

    [Fact]
    public async Task An_update_replaces_only_what_the_release_has_and_Undo_puts_exactly_the_old_VPX_back()
    {
        var vpx = new FakeVpx();
        var before = vpx.Files();
        await UpdateAsync(vpx);
        var expected = new SortedDictionary<string, string>(before)
        {
            [VpxProgram.ExeName] = FakeVpx.New, [@"plugins\pinmame\pinmame64.dll"] = "new pinmame", [@"plugins\new\new.dll"] = "a new plugin", [@"scripts\core.vbs"] = "new core",
        };
        Assert.Equal(expected, vpx.Files()); // settings, tables, scores and what the owner added: as they were
        Assert.Equal(new SetupInstallResult("installed", null, FakeVpx.Old, FakeVpx.New), vpx.Updater().Outcome(Asked(1)));

        Assert.True(vpx.Updater().Undo(1, 2));
        Assert.Equal(before, vpx.Files());
        Assert.Empty(vpx.Backups);
        Assert.Equal(new SetupInstallResult("installed", null, FakeVpx.New, FakeVpx.Old), vpx.Updater().Outcome(Asked(2, undoOf: 1)));
        Assert.Throws<VpxUpdater.Refused>(() => vpx.Updater().Undo(1, 3)); // once
        Assert.Equal(before, vpx.Files());
    }

    /// <summary>A file that can't be moved, whichever it is: the owner reads why, and VPX is what it was.</summary>
    [Fact]
    public async Task An_update_that_fails_at_any_file_leaves_the_old_VPX()
    {
        for (int at = 1; ; at++)
        {
            var vpx = new FakeVpx();
            var before = vpx.Files();
            int n = 0;
            var job = await vpx.Updater().PrepareAsync(at, FakeVpx.New, vpx.Here, default);
            var updater = vpx.Updater(_ => { if (++n == at) throw new IOException("in use"); });
            try { Assert.True(updater.Install(job)); }
            catch (VpxUpdater.Refused ex)
            {
                Assert.Contains("in use", ex.Message);
                Assert.Equal(before, vpx.Files());
                Assert.Empty(vpx.Backups);
                Assert.Equal("refused", updater.Outcome(Asked(at))!.State);
                continue;
            }
            Assert.Equal(8, at); // three files out, four in: all of them were tried
            return;
        }
    }

    /// <summary>The power goes at any moment. No VPX that is half new can be started, and the next start of PinBot puts the old one back.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_update_or_Undo_that_is_cut_off_anywhere_ends_as_the_old_VPX(bool undo)
    {
        for (int at = 1; ; at++)
        {
            var vpx = new FakeVpx();
            var before = vpx.Files();
            long id = at * 10;
            var job = await vpx.Updater().PrepareAsync(id, FakeVpx.New, vpx.Here, default);
            if (undo) Assert.True(vpx.Updater().Install(job));
            int n = 0;
            var updater = vpx.Updater(_ =>
            {
                n++;
                if (n > 1 && File.Exists(vpx.Exe)) Assert.Fail("VPX could be started half changed");
                if (n == at) throw new InvalidOperationException("the power went");
            });
            try { if (undo) updater.Undo(id, id + 1); else updater.Install(job); }
            catch (InvalidOperationException)
            {
                Assert.False(vpx.Updater(noVpx: () => false).Recover());
                Assert.True(vpx.Updater().Recover());
                Assert.Equal(before, vpx.Files());
                Assert.Empty(vpx.Backups);
                Assert.Equal(undo ? "installed" : "refused", vpx.Updater().Outcome(undo ? Asked(id + 1, undoOf: id) : Asked(id))!.State);
                continue;
            }
            Assert.Equal(8, at);
            return;
        }
    }

    [Fact]
    public async Task What_the_owner_did_to_VPX_since_the_update_is_theirs()
    {
        var vpx = new FakeVpx();
        await UpdateAsync(vpx);
        vpx.Put("plugins/new/new.dll", "their own build");
        Assert.True(vpx.Updater().Undo(1, 2));
        Assert.Equal("their own build", vpx.Files()[@"plugins\new\new.dll"]);
        Assert.Equal(FakeVpx.Old, FakeVpx.BuildOf(vpx.Exe));

        var updated = new FakeVpx();
        await UpdateAsync(updated, 5);
        updated.Put(VpxProgram.ExeName, "10.9.1.8000.bbbbbbbbb"); // a newer VPX, installed by hand
        var now = updated.Files();
        Assert.Contains("changed since", Assert.Throws<VpxUpdater.Refused>(() => updated.Updater().Undo(5, 6)).Message);
        Assert.Equal(now, updated.Files());
    }

    [Fact]
    public async Task Only_the_newest_update_keeps_its_old_version_and_uninstalling_PinBot_leaves_only_VPX()
    {
        var vpx = new FakeVpx();
        await UpdateAsync(vpx);
        vpx.Put(VpxProgram.ExeName, FakeVpx.Old);
        await UpdateAsync(vpx, 2);
        Assert.EndsWith("2", Assert.Single(vpx.Backups));
        Assert.Contains("no longer kept", Assert.Throws<VpxUpdater.Refused>(() => vpx.Updater().Undo(1, 3)).Message);
        var files = vpx.Files();
        VpxUpdater.ForgetAll();
        Assert.False(Directory.Exists(Path.Combine(vpx.Dir, VpxUpdater.BackupFolder)));
        Assert.Equal(files, vpx.Files());
    }

    /// <summary>Undo moves the exe away first: a file that stays in use must not leave the owner without VPX.</summary>
    [Fact]
    public async Task An_Undo_that_a_file_in_use_stops_leaves_the_updated_VPX_whole_and_can_be_tried_again()
    {
        long id = 0;
        foreach (var name in new[] { VpxProgram.ExeName, @"plugins\pinmame\pinmame64.dll", @"plugins\new\new.dll", @"scripts\core.vbs" })
        {
            var vpx = new FakeVpx();
            var before = vpx.Files();
            await UpdateAsync(vpx, ++id);
            vpx.Put("scripts/core.vbs", "edited by its owner");
            var updated = vpx.Files();
            using (new FileStream(Path.Combine(vpx.Dir, name), FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Contains("still the updated version", Assert.Throws<VpxUpdater.Refused>(() => vpx.Updater().Undo(id, 1000 + id)).Message);
            Assert.Equal(updated, vpx.Files());
            Assert.False(vpx.Updater().Unfinished);
            Assert.True(vpx.Updater().Undo(id, 2000 + id));
            before[@"scripts\core.vbs.pinbot-old"] = "edited by its owner"; // the old file is back, and theirs is not lost
            Assert.Equal(before, vpx.Files());
        }
        // stopped once at any other step
        for (int at = 1; ; at++)
        {
            var vpx = new FakeVpx();
            await UpdateAsync(vpx, ++id);
            var updated = vpx.Files();
            int n = 0;
            try { Assert.True(vpx.Updater(_ => { if (++n == at) throw new IOException("in use"); }).Undo(id, 1000 + id)); }
            catch (VpxUpdater.Refused) { Assert.Equal(updated, vpx.Files()); continue; }
            Assert.Equal(8, at);
            return;
        }
    }

    [Fact]
    public async Task A_new_file_that_was_damaged_by_the_power_cut_is_not_taken_for_the_owners()
    {
        var vpx = new FakeVpx();
        var before = vpx.Files();
        var job = await vpx.Updater().PrepareAsync(1, FakeVpx.New, vpx.Here, default);
        int n = 0;
        Assert.Throws<InvalidOperationException>(() => vpx.Updater(_ => { if (++n == 7) throw new InvalidOperationException("the power went"); }).Install(job));
        foreach (var name in new[] { "plugins/pinmame/pinmame64.dll", "plugins/new/new.dll", "scripts/core.vbs" }) vpx.Put(name, "\0\0\0");
        Assert.True(vpx.Updater().Unfinished);
        Assert.True(vpx.Updater().Recover());
        Assert.Equal(before, vpx.Files());
    }

    [Fact]
    public async Task A_VPX_its_owner_installed_over_a_half_done_update_is_left_alone()
    {
        var vpx = new FakeVpx();
        var job = await vpx.Updater().PrepareAsync(1, FakeVpx.New, vpx.Here, default);
        int n = 0;
        Assert.Throws<InvalidOperationException>(() => vpx.Updater(_ => { if (++n == 5) throw new InvalidOperationException("the power went"); }).Install(job));
        vpx.Put(VpxProgram.ExeName, "10.9.1.8000.bbbbbbbbb");
        vpx.Put("scripts/core.vbs", "newer core");
        var now = vpx.Files();
        Assert.True(vpx.Updater().Recover());
        Assert.Equal(now, vpx.Files());
        Assert.Empty(vpx.Backups);
    }

    /// <summary>The owner unpacks the very VPX again that the cut-off update was from, or to: nothing may stay stuck.</summary>
    [Theory]
    [InlineData(FakeVpx.Old, "old core")]
    [InlineData(FakeVpx.New, "new core")]
    public async Task The_same_VPX_unpacked_over_a_half_done_update_does_not_block_anything(string build, string core)
    {
        for (int at = 2; at <= 7; at++)
        {
            var vpx = new FakeVpx();
            var before = vpx.Files();
            var job = await vpx.Updater().PrepareAsync(at, FakeVpx.New, vpx.Here, default);
            int n = 0;
            Assert.Throws<InvalidOperationException>(() => vpx.Updater(_ => { if (++n == at) throw new InvalidOperationException("the power went"); }).Install(job));
            vpx.Put(VpxProgram.ExeName, build);
            Assert.True(vpx.Updater().Recover());
            var after = vpx.Files();
            Assert.Equal(before, after);
            Assert.Empty(vpx.Backups);
        }
        // and all of its files, where the update had moved some
        var whole = new FakeVpx();
        var old = whole.Files();
        var half = await whole.Updater().PrepareAsync(100, FakeVpx.New, whole.Here, default);
        int m = 0;
        Assert.Throws<InvalidOperationException>(() => whole.Updater(_ => { if (++m == 6) throw new InvalidOperationException("the power went"); }).Install(half));
        whole.Put(VpxProgram.ExeName, build);
        whole.Put("scripts/core.vbs", core);
        Assert.True(whole.Updater().Recover());
        Assert.Equal(old, whole.Files());
    }

    [Fact]
    public async Task A_second_Undo_keeps_what_the_owner_edited_before_the_first()
    {
        var vpx = new FakeVpx();
        for (int i = 0; i < 2; i++)
        {
            await UpdateAsync(vpx, 10 + i);
            vpx.Put("scripts/core.vbs", $"edit {i}");
            Assert.True(vpx.Updater().Undo(10 + i, 20 + i));
        }
        var files = vpx.Files();
        Assert.Equal(("old core", "edit 0", "edit 1"), (files[@"scripts\core.vbs"], files[@"scripts\core.vbs.pinbot-old"], files[@"scripts\core.vbs.pinbot-old2"]));
    }

    [Fact]
    public async Task A_VPX_that_starts_at_the_last_moment_keeps_its_files_and_the_update_waits()
    {
        var vpx = new FakeVpx();
        var before = vpx.Files();
        var job = await vpx.Updater().PrepareAsync(1, FakeVpx.New, vpx.Here, default);
        int asked = 0;
        Assert.False(vpx.Updater(noVpx: () => ++asked == 1).Install(job)); // closed when asked first, open right after the exe left
        Assert.Equal(before, vpx.Files());
        Assert.True(vpx.Updater().Install(job));
        var updated = vpx.Files();
        asked = 0;
        Assert.False(vpx.Updater(noVpx: () => ++asked == 1).Undo(1, 2));
        Assert.Equal(updated, vpx.Files());
        Assert.True(vpx.Updater().Undo(1, 2));
        Assert.Equal(before, vpx.Files());
    }

    [Fact]
    public async Task What_PinBot_only_began_to_prepare_is_cleaned_up()
    {
        var vpx = new FakeVpx();
        var before = vpx.Files();
        await vpx.Updater().PrepareAsync(1, FakeVpx.New, vpx.Here, default); // and PinBot stops here
        Assert.Single(vpx.Backups);
        Assert.True(vpx.Updater().Recover());
        Assert.Empty(vpx.Backups);
        Assert.Equal(before, vpx.Files());
    }

    [Fact]
    public async Task A_VPX_with_a_part_that_lies_elsewhere_is_left_alone()
    {
        var vpx = new FakeVpx();
        var elsewhere = Path.Combine(TestData.TempDir(), "scripts");
        Directory.Move(Path.Combine(vpx.Dir, "scripts"), elsewhere);
        using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(vpx.Dir, "scripts")}\" \"{elsewhere}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!)
            await mk.WaitForExitAsync();
        var ex = await Assert.ThrowsAsync<VpxUpdater.Refused>(() => vpx.Updater().PrepareAsync(1, FakeVpx.New, vpx.Here, default));
        Assert.Contains("is a link to another place", ex.Message);
        Assert.Equal("old core", File.ReadAllText(Path.Combine(elsewhere, "core.vbs")));
        Directory.Delete(Path.Combine(vpx.Dir, "scripts")); // the link only
    }
    /// <summary>What GitHub answers, each wrong in one way, and what the owner reads.</summary>
    static readonly (string Why, Action<FakeVpx> Wrong)[] NotTheRelease =
    [
        ("does not match the checksum", v => v.Download = z => { z[^1] ^= 1; return z; }),
        ("cut short", v => v.Download = z => z[..^10]),
        ("not what PinBot expects", v => v.Download = z => [.. z, 1]),
        ("gives no checksum", v => v.Metadata = j => j.Replace("\"digest\"", "\"digset\"")),
        ("gives no checksum", v => v.Metadata = j => j.Replace("sha256:", "md5:")),
        ("no standard 64-bit build", v => v.Metadata = j => j.Replace("x64-Release", "arm64-Release")),
        ("not what PinBot expects", v => v.Metadata = j => j.Replace("https://github.com/vpinball", "https://example.com/vpinball")),
        ("not what PinBot expects", v => v.Metadata = j => j.Replace("\"v10.9.0-7482", "\"v10.9.0-7483")),
        ("not what PinBot expects", v => v.Metadata = _ => "<html>"),
        ("not what PinBot expects", v => v.Release["../outside.dll"] = "x"),
        ("not what PinBot expects", v => v.Release["scripts/CORE.vbs"] = "twice"),
        ("not what PinBot expects", v => v.Release["SciLexerVP64.dll"] = "the legacy build"),
        ("not what PinBot expects", v => v.Release[VpxProgram.ExeName] = "10.9.0.7481.60138bc76"),
        ("not what PinBot expects", v => v.Release.Remove("scripts/core.vbs")),
        ("a folder where VPX has a file", v => v.Release["Tables"] = "x"),
    ];

    [Fact]
    public async Task Anything_but_the_checked_release_changes_nothing()
    {
        foreach (var (why, wrong) in NotTheRelease)
        {
            var vpx = new FakeVpx();
            var before = vpx.Files();
            wrong(vpx);
            var ex = await Assert.ThrowsAsync<VpxUpdater.Refused>(() => vpx.Updater().PrepareAsync(1, FakeVpx.New, vpx.Here, default));
            Assert.Contains(why, ex.Message);
            Assert.Equal(before, vpx.Files());
            Assert.Empty(vpx.Backups);
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(vpx.Dir)!, "outside.dll")));
            Assert.Empty(Directory.GetFiles(LocalState.Dir, "*.part"));
        }
    }

    [Theory]
    [InlineData("a/b.dll", @"a\b.dll")]
    [InlineData("/a.dll", null)]
    [InlineData("a/../../b.dll", null)]
    [InlineData(@"..\b.dll", null)]
    [InlineData("C:/b.dll", null)]
    [InlineData("a.dll:stream", null)]
    [InlineData("a./b.dll", null)]
    [InlineData("pinbot-vpx-backup/1/old/a.dll", null)]
    public void A_name_in_the_release_stays_inside_VPX(string name, string? path) => Assert.Equal(path, VpxUpdater.SafePath(name));

    [Fact]
    public void The_version_names_its_release()
    {
        var b = VpxBuild.Parse("10.9.0.7482.60138BC76")!;
        Assert.Equal(("v10.9.0-7482-60138bc76", "VPinballX-10.9.0-7482-60138bc76-windows-x64-Release.zip", "10.9.0 (build 7482)", FakeVpx.New), (b.Tag, b.Asset, b.Text, b.ToString()));
        Assert.True(b.NewerThan(VpxBuild.Parse(FakeVpx.Old)!));
        Assert.False(b.NewerThan(VpxBuild.Parse("10.9.0.7482.bbbbbbb")!)); // the same number built from something else: not newer
        Assert.All(new[] { null, "", "10.9.0", "10.9.0.7482", "10.9.0.7482.main", "10.9.0.7482.60138bc76/../x" }, t => Assert.Null(VpxBuild.Parse(t)));
    }

    static VpxSetup Setup(string exe, string version = "10.9.0") =>
        VpxSetups.Resolve(new VpxLaunch(exe, Ini: Path.Combine(Path.GetDirectoryName(exe)!, "VPinballX.ini")), new Version(version), new PinMameRegistration(null), "");

    [Fact]
    public void PinBot_updates_the_one_standard_VPX_and_says_why_it_leaves_another()
    {
        VpxProgram? Find(params VpxSetup[] setups) => VpxProgram.Find(new Installations([], [], [], []) { SetupList = [.. setups] }, FakeVpx.BuildOf);
        FakeVpx one = new(), two = new();
        Assert.Null(Find());
        Assert.Null(Find(Setup(one.Exe, "10.8.0")));
        Assert.Equal(new VpxReport(FakeVpx.Old, null), Find(Setup(one.Exe), Setup(one.Exe), Setup(two.Exe, "10.8.0"))!.Report); // an older one beside it doesn't matter
        Assert.Contains("more than one", Find(Setup(one.Exe), Setup(two.Exe))!.Problem);
        two.Put("SciLexerVP64.dll", "");
        Assert.Contains("not the standard", Find(Setup(two.Exe))!.Problem);
        one.Put("VPinballX64.exe", FakeVpx.Old);
        Assert.Contains("not the standard", Find(Setup(Path.Combine(one.Dir, "VPinballX64.exe")))!.Problem);
        one.Put(VpxProgram.ExeName, "10.9.0.7447");
        Assert.Contains("doesn't say", Find(Setup(one.Exe))!.Problem);
    }

    /// <summary>A server with one request at a time, that keeps what the VPin says.</summary>
    sealed class VpxServer : HttpMessageHandler
    {
        public SetupInstall? Request;
        public readonly List<SetupInstallResult> Results = [];
        public readonly List<VpxReport?> Said = [];
        public bool Unreachable;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            object body = Array.Empty<int>();
            if (path.EndsWith("/competitions")) body = new AgentCompetitionsResponse(DateTime.UtcNow, [], Setups: Request is null ? 0 : 1);
            else if (path.EndsWith("/inventory")) Said.Add((await JsonSerializer.DeserializeAsync<InventoryRequest>(await request.Content!.ReadAsStreamAsync(ct), JsonSerializerOptions.Web, ct))!.Vpx);
            else if (path.EndsWith("/setups")) body = Request is null ? Array.Empty<SetupInstall>() : new[] { Request };
            else if (path.Contains("/setups/"))
            {
                if (Unreachable) return new(HttpStatusCode.BadGateway);
                Results.Add((await JsonSerializer.DeserializeAsync<SetupInstallResult>(await request.Content!.ReadAsStreamAsync(ct), JsonSerializerOptions.Web, ct))!);
                Request = null;
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Asked_for_in_Discord_VPX_is_updated_between_games_and_the_server_hears_of_it_once()
    {
        var arrives = new TaskCompletionSource();
        var vpx = new FakeVpx { Arrives = arrives.Task };
        var before = vpx.Files();
        var r = new Rig();
        var server = new VpxServer();
        void Start()
        {
            r.Sync = new AgentSync(new HttpClient(server) { BaseAddress = new Uri("http://pinbot.test/") }, r.Outbox);
            r.Inst = r.Inst with { SetupList = [Setup(vpx.Exe)] };
            r.GitHub = new HttpClient(vpx, disposeHandler: false);
            r.Restart();
        }
        async Task Until(Func<bool> done)
        {
            for (int i = 0; i < 500 && !done(); i++) { await r.Step(); await Task.Delay(10); }
            Assert.True(done());
        }
        Start();
        server.Request = Asked(1);
        await Until(() => vpx.Downloads == 1);
        Assert.Equal(new VpxReport(FakeVpx.Old, null), Assert.Single(server.Said));

        // a game while it downloads: nothing of VPX changes until that VPX is closed
        r.Open(1);
        await r.Step();
        arrives.SetResult();
        for (int i = 0; i < 20; i++) { await r.Step(); await Task.Delay(10); }
        Assert.Equal(before, vpx.Files());
        r.Close(1);
        await r.Step();
        r.Skew += TimeSpan.FromMinutes(5);
        server.Unreachable = true;
        await Until(() => FakeVpx.BuildOf(vpx.Exe) == FakeVpx.New);
        Assert.Empty(server.Results);

        // the report did not get through, and PinBot starts again: said now, and not done twice
        server.Unreachable = false;
        Start();
        await Until(() => server.Results.Count == 1);
        Assert.Equal(new SetupInstallResult("installed", null, FakeVpx.Old, FakeVpx.New), server.Results[0]);
        Assert.Equal(1, vpx.Downloads);
        await Until(() => server.Said[^1]?.Build == FakeVpx.New);

        server.Request = Asked(2, undoOf: 1);
        Start();
        await Until(() => server.Results.Count == 2);
        Assert.Equal(before, vpx.Files());
        r.Skew += TimeSpan.FromMinutes(5);
        await Until(() => server.Said[^1]?.Build == FakeVpx.Old);
    }
}
