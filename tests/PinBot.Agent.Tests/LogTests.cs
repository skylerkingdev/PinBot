namespace PinBot.Agent.Tests;

[Collection(PinBotHomeCollection.Name)]
public class LogTests
{
    /// <summary>An old log that is open somewhere stays; today's is written all the same, and the other old ones go.</summary>
    [Fact]
    public void An_old_log_that_can_not_be_deleted_does_not_stop_the_logging()
    {
        var home = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", TestData.TempDir());
        try
        {
            Directory.CreateDirectory(Log.LogDir);
            for (int i = 1; i <= 20; i++) File.WriteAllText(Path.Combine(Log.LogDir, $"pinbot-202601{i:00}.log"), "");
            using (new FileStream(Path.Combine(Log.LogDir, "pinbot-20260105.log"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Log.Init();
                Log.Info("still written");
            }
            var files = Directory.GetFiles(Log.LogDir).Select(Path.GetFileName).Order().ToList();
            Assert.Equal(15, files.Count); // today's, the 13 before it, and the one in use
            Assert.Equal("pinbot-20260105.log", files[0]);
            Assert.Contains("still written", File.ReadAllText(Path.Combine(Log.LogDir, files[^1]!)));
        }
        finally
        {
            Log.Close();
            Environment.SetEnvironmentVariable("PINBOT_HOME", home);
        }
    }

    /// <summary>PinBot runs for weeks without a restart: each day still gets a file of its own, and old ones go.</summary>
    [Fact]
    public void A_new_day_starts_a_new_file_while_PinBot_keeps_running()
    {
        var (home, today) = (Environment.GetEnvironmentVariable("PINBOT_HOME"), Log.Today);
        Environment.SetEnvironmentVariable("PINBOT_HOME", TestData.TempDir());
        try
        {
            var day = new DateTime(2026, 12, 1);
            Log.Today = () => day;
            Log.Init();
            Log.Info("the first day");
            for (int i = 0; i < 20; i++)
            {
                day = day.AddDays(1);
                Log.Info($"day {i + 2}");
            }
            var files = Directory.GetFiles(Log.LogDir).Order().ToList();
            Assert.Equal(14, files.Count);
            Assert.Equal("pinbot-20261221.log", Path.GetFileName(files[^1]));
            var last = File.ReadAllText(files[^1]);
            Assert.Contains("day 21", last);
            Assert.DoesNotContain("day 20", last);
        }
        finally
        {
            Log.Close();
            Log.Today = today;
            Environment.SetEnvironmentVariable("PINBOT_HOME", home);
        }
    }
}