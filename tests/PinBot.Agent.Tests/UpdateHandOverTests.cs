namespace PinBot.Agent.Tests;

/// <summary>
/// An update hand-over: the old watcher keeps running until the installer stops it, and meanwhile the server still
/// announces a newer release. On a VPin (4 Dec 2026) that started a second installer 170 ms after the first; both
/// installed and started a watcher. Only one installer may run.
/// </summary>
public class UpdateHandOverTests
{
    [Fact]
    public void Only_one_update_installer_runs_at_a_time()
    {
        // installers are separate processes: the first holds its claim on a thread of its own while it installs
        using var claimed = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        bool firstGotIt = false;
        var first = new Thread(() =>
        {
            using var c = Setup.ClaimInstaller();
            firstGotIt = c is not null;
            claimed.Set();
            done.Wait();
        });
        first.Start();
        claimed.Wait();
        try
        {
            Assert.True(firstGotIt);
            bool secondGotIt = true;
            var second = new Thread(() => { using var c = Setup.ClaimInstaller(); secondGotIt = c is not null; });
            second.Start();
            second.Join();
            Assert.False(secondGotIt);
        }
        finally { done.Set(); first.Join(); }

        // once the first has finished, a later installer may run
        bool laterGotIt = false;
        var later = new Thread(() => { using var c = Setup.ClaimInstaller(); laterGotIt = c is not null; });
        later.Start();
        later.Join();
        Assert.True(laterGotIt);
    }
}
