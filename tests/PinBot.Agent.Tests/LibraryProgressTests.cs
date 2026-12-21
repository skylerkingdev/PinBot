using PinBot.Agent.Library;
using PinBot.Contracts;

namespace PinBot.Agent.Tests;

[Collection(PinBotHomeCollection.Name)]
public class LibraryProgressTests
{
    const long MB = 1L << 20, GB = 1L << 30;

    [Fact]
    public void A_line_says_which_table_how_much_how_fast_and_about_how_long()
    {
        // 3.1 GB in 12 minutes 18 seconds is 4.2 MB a second; 34.9 GB more at that speed is about 2 hours
        var fetching = TimeSpan.FromSeconds(3.1 * 1024 / 4.2);
        Assert.Equal("12 of 154: Attack from Mars (Bally 1995), 214 MB · 3.1 of 38 GB · 4.2 MB/s · about 2 h left",
            LibraryProgress.Line(12, 154, "Attack from Mars (Bally 1995)", false, 214 * MB, (long)(3.1 * GB), 38 * GB, fetching));
    }

    [Fact]
    public void The_time_left_is_said_only_after_a_few_minutes_of_downloading()
    {
        Assert.Equal("1 of 154: A, 200 MB · 0.2 of 38 GB · 10 MB/s", LibraryProgress.Line(1, 154, "A", false, 200 * MB, 200 * MB, 38 * GB, TimeSpan.FromSeconds(20)));
        Assert.Equal("1 of 154: A, 200 MB · 0.2 of 38 GB", LibraryProgress.Line(1, 154, "A", false, 200 * MB, 200 * MB, 38 * GB, TimeSpan.FromMilliseconds(300)));
        Assert.EndsWith("about 26 min left", LibraryProgress.Line(9, 20, "A", false, 0, 1 * GB, 2 * GB + 512 * MB, TimeSpan.FromSeconds(1024)));
        Assert.EndsWith("under a minute left", LibraryProgress.Line(9, 20, "A", false, 0, 2 * GB, 2 * GB + 10 * MB, TimeSpan.FromSeconds(2048)));
    }

    [Fact]
    public void A_table_that_only_moved_and_a_pass_without_downloads_show_no_figures_they_do_not_have()
    {
        Assert.Equal("3 of 5: A, moved", LibraryProgress.Line(3, 5, "A", true, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal("3 of 5: A", LibraryProgress.Line(3, 5, "A", false, 0, 0, 0, TimeSpan.Zero));
        // an estimate that was too small is never shown smaller than what was done
        Assert.Equal("6 of 6: A, 300 KB · 2 of 2 MB", LibraryProgress.Line(6, 5, "A", false, 300 << 10, 2 * MB, 1 * MB, TimeSpan.Zero));
    }

    /// <summary>Only what is downloaded counts: not a file already there, not a part from an earlier pass, not a second pass.</summary>
    [Fact]
    public async Task A_pass_counts_what_it_downloads()
    {
        var home = TestData.TempDir();
        var root = TestData.TempDir();
        var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", home);
        try
        {
            var content = new Dictionary<string, string>();
            LibraryTable Table(string name, int size)
            {
                var text = name + new string('x', size - name.Length);
                var sha = UpdateSigning.Sha256Hex(text);
                content[sha] = text;
                return new LibraryTable(name, [new LibraryFile(LibraryRoles.Table, name + ".vpx", text.Length, sha)]);
            }
            var list = new LibraryList([Table("A", 1000), Table("B", 2000), Table("C", 3000)]);
            Task Fetch(LibraryFile f, string tmp, CancellationToken ct) => File.WriteAllTextAsync(tmp, content[f.Sha256], ct);
            LibraryInstaller Installer() => new(root, LibraryRecords.Load(), new HashCache(Path.Combine(home, "c.json")), () => true, _ => null, Fetch);

            // A is there already; of B a part came earlier
            File.WriteAllText(Path.Combine(root, "A.vpx"), content[list.Tables[0].Files[0].Sha256]);
            File.WriteAllText(Path.Combine(root, "B.vpx" + LibraryInstaller.TmpSuffix), content[list.Tables[1].Files[0].Sha256][..500]);

            var first = Installer();
            var did = await first.RunAsync(list, install: true);
            Assert.Null(did.Problem);
            Assert.Equal(2, did.Added);
            Assert.Equal(1500 + 3000, first.Downloaded);

            var second = Installer();
            await second.RunAsync(list, install: true);
            Assert.Equal(0, second.Downloaded);
        }
        finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
    }
}
