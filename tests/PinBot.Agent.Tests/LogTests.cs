namespace PinBot.Agent.Tests;

[Collection(PinBotHomeCollection.Name)]
public class LogTests
{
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