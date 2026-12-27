using PinBot.Agent.Discovery;

namespace PinBot.Agent.Tests;

public class ControlSetupTests
{
    static VpxSetup Setup(string dir, string version, DateTime saved, bool sdl = true, bool ini = true)
    {
        Directory.CreateDirectory(dir);
        var (exe, settings) = (Path.Combine(dir, "VPinballX_BGFX64.exe"), Path.Combine(dir, "VPinballX.ini"));
        if (sdl) File.WriteAllText(Path.Combine(dir, ControlSetup.Sdl), "");
        if (ini) { File.WriteAllText(settings, ""); File.SetLastWriteTimeUtc(settings, saved); }
        return new(new(exe), Version.Parse(version), settings, true, null, "", [], null);
    }

    [Fact]
    public void The_VPX_10_9_used_last_is_set_up_and_none_when_there_is_none()
    {
        var root = Directory.CreateTempSubdirectory("pinbot-controls").FullName;
        try
        {
            var now = DateTime.UtcNow;
            var older = Setup(Path.Combine(root, "a"), "10.9.0", now.AddDays(-9));
            var inUse = Setup(Path.Combine(root, "b"), "10.9.0", now.AddDays(-1));
            var other = Setup(Path.Combine(root, "c"), "10.10.0", now);
            var no64 = Setup(Path.Combine(root, "d"), "10.9.0", now, sdl: false);
            var never = Setup(Path.Combine(root, "e"), "10.9.0", now, ini: false);
            Assert.Same(inUse, ControlSetup.Pick([older, inUse, other, no64, never]));
            Assert.Null(ControlSetup.Pick([other, no64, never]));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void The_helper_travels_in_pinbot_exe_and_is_written_only_when_it_is_another_one()
    {
        var root = Directory.CreateTempSubdirectory("pinbot-controls").FullName;
        try
        {
            var exe = ControlSetup.Unpack(root);
            Assert.Equal("MZ"u8.ToArray(), File.ReadAllBytes(exe)[..2]);
            Assert.Equal("PinBot.Controls.exe", System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).OriginalFilename);
            var then = DateTime.UtcNow.AddDays(-3);
            File.SetLastWriteTimeUtc(exe, then);
            ControlSetup.Unpack(root);
            Assert.Equal(then, File.GetLastWriteTimeUtc(exe));

            File.WriteAllText(exe, "an older one");
            using (File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Equal(exe, ControlSetup.Unpack(root));
                Assert.Equal(12, new FileInfo(exe).Length); // open: left as it is
            }
            ControlSetup.Unpack(root);
            Assert.True(new FileInfo(exe).Length > 1000);

            Assert.Contains(PinBot.Agent.Setup.ControlsShortcut, PinBot.Agent.Setup.Shortcuts); // an uninstall takes it away
        }
        finally { Directory.Delete(root, true); }
    }
}
