using PinBot.Agent.Discovery;
using PinBot.Contracts;

namespace PinBot.Agent.Tests;

/// <summary>/pinbot setup (Frame) on the VPin: what is written, what is left alone, and when.</summary>
public sealed partial class GameTests
{
    const string Dots = "- ScoreView\n\tWidth: 128\n\tHeight: 32\n\tFit: Contain\n\n\tVisuals:\n\t\t- DMD:\n\t\t\tRect: [0,0,128,32]\n\t\t\tStyle: Auto\n\t\t\tSize: [128, 32]\n" +
                        "\t\t\tGlass:\n\t\t\t\tImage:     ./Glass.webp\n\t\t\t\tArea:      [0,0,1024,256]\n";
    const string Digits = "- ScoreView\n\tWidth: 301.5\n\tHeight: 75\n\n\tVisuals:\n\t\t- SegDisplay:\n\t\t\tRect: [0,6,310,32]\n\t\t\tGlass:\n\t\t\t\tImage:     ./Glass.webp\n";

    static (Rig R, VolumeServer Server, string Ini, string Layouts) FrameRig(string more = "")
    {
        var r = new Rig(rom: true);
        var ini = r.Inst.Setups[0].IniPath!;
        File.WriteAllText(ini, File.ReadAllText(ini).Replace("\n", "\r\n") + "; mine\r\n[Plugin.Nixie]\r\nEnable = 1\r\n" + more + "[ScoreView]\r\nScoreViewWidth = 1920\r\nScoreViewHeight = 1080\r\n");
        var layouts = Directory.CreateDirectory(Path.Combine(r.Root, "vpx", "plugins", "nixie", "layouts")).FullName;
        File.WriteAllText(Path.Combine(layouts, "dots.nix"), Dots);
        File.WriteAllText(Path.Combine(layouts, "digits.nix"), Digits);
        File.WriteAllText(Path.Combine(layouts, "Glass.webp"), "glass");
        return (r, Connect(r), ini, layouts);
    }

    static string? LayoutFolder(string ini) => IniFile.Read(ini)!.Get("Plugin.Nixie", "LayoutFolder");

    [Fact]
    public async Task The_frame_comes_between_games_and_goes_without_a_trace()
    {
        var (r, server, ini, layouts) = FrameRig();
        var before = File.ReadAllText(ini);
        server.Frame = new(5, true);
        r.Open(1);
        await AskAndDo(r, server);
        Assert.Equal(before, File.ReadAllText(ini)); // VPX writes its settings when it closes
        r.Close(1);
        r.Skew += TimeSpan.FromMinutes(5);
        await AskAndDo(r, server);
        await r.Step();

        Assert.Equal(ScoreFrame.Folder, LayoutFolder(ini));
        Assert.Equal(before.Replace("[Plugin.Nixie]\r\n", $"[Plugin.Nixie]\r\nLayoutFolder = {ScoreFrame.Folder}\r\n"), File.ReadAllText(ini));
        Assert.Equal(["Glass.webp", "digits.nix", "dmd-frame.png", "dots.nix"], Directory.GetFiles(ScoreFrame.Folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(Digits, File.ReadAllText(Path.Combine(ScoreFrame.Folder, "digits.nix")));
        Assert.Contains("- Picture:\n\t\t\tRect: [0,0,1366,768]\n\t\t\tImage: ./dmd-frame.png\n\t\t- DMD:\n\t\t\tRect: [54,185,1258,398]", File.ReadAllText(Path.Combine(ScoreFrame.Folder, "dots.nix")));
        Assert.Equal(Dots, File.ReadAllText(Path.Combine(layouts, "dots.nix"))); // VPX's own are as they were
        Assert.Equal(new FrameReport(5, "on"), server.Frames[^1]);

        // VPX brings another layout: it is there after the next start
        File.WriteAllText(Path.Combine(layouts, "more.nix"), Digits);
        await AskAndDo(r, server);
        Assert.True(File.Exists(Path.Combine(ScoreFrame.Folder, "more.nix")));

        server.Frame = new(6, false);
        await AskAndDo(r, server);
        await r.Step();
        Assert.False(Directory.Exists(ScoreFrame.Folder));
        Assert.Equal(before.Replace("[Plugin.Nixie]\r\n", "[Plugin.Nixie]\r\nLayoutFolder = \r\n"), File.ReadAllText(ini));
        Assert.Equal(new FrameReport(6, "off"), server.Frames[^1]);
    }

    [Fact]
    public async Task A_layout_folder_of_the_members_own_gives_way_only_on_their_yes_and_comes_back()
    {
        var (r, server, ini, _) = FrameRig("LayoutFolder = C:\\mine\r\n");
        var before = File.ReadAllText(ini);
        server.Frame = new(5, true);
        await AskAndDo(r, server);
        await r.Step();
        Assert.Equal(new FrameReport(5, "own"), server.Frames[^1]);
        Assert.Equal(before, File.ReadAllText(ini));
        server.Frame = new(6, false);
        await AskAndDo(r, server);
        await r.Step();
        Assert.Equal(new FrameReport(6, "off"), server.Frames[^1]);
        Assert.Equal(before, File.ReadAllText(ini));
        Assert.False(Directory.Exists(ScoreFrame.Folder));

        server.Frame = new(7, true, Replace: true);
        await AskAndDo(r, server);
        await r.Step();
        Assert.Equal(new FrameReport(7, "on"), server.Frames[^1]);
        Assert.Equal(ScoreFrame.Folder, LayoutFolder(ini));
        server.Frame = new(8, false);
        await AskAndDo(r, server);
        await r.Step();
        Assert.Equal("C:\\mine", LayoutFolder(ini));
        Assert.Equal(before, File.ReadAllText(ini));
        Assert.False(Directory.Exists(ScoreFrame.Folder));
    }

    [Fact]
    public async Task A_frame_taken_out_of_VPXs_settings_by_hand_stays_off()
    {
        var (r, server, ini, _) = FrameRig();
        server.Frame = new(5, true);
        await AskAndDo(r, server);
        await r.Step();
        File.WriteAllText(ini, ScoreFrame.WithFolder(File.ReadAllText(ini), ""));
        await AskAndDo(r, server);
        await r.Step();
        Assert.Equal("", LayoutFolder(ini));
        Assert.Equal(new FrameReport(5, "off"), server.Frames[^1]);
        server.Frame = new(6, true); // pressed again
        await AskAndDo(r, server);
        await r.Step();
        Assert.Equal(ScoreFrame.Folder, LayoutFolder(ini));
        Assert.Equal(new FrameReport(6, "on"), server.Frames[^1]);
    }

    [Fact]
    public async Task A_frame_that_is_on_stays_on_when_it_cant_be_looked_after()
    {
        var (r, server, ini, layouts) = FrameRig();
        server.Frame = new(5, true);
        await AskAndDo(r, server);
        await r.Step();
        File.WriteAllText(ini, File.ReadAllText(ini).Replace("ScoreViewHeight = 1080", "ScoreViewHeight = 300"));
        Directory.Delete(layouts, recursive: true);
        await AskAndDo(r, server);
        await r.Step();
        Assert.Equal("on", LocalState.Load().FrameState);
        Assert.Equal(ScoreFrame.Folder, LayoutFolder(ini));
    }

    [Fact]
    public async Task Off_does_not_open_a_settings_file_that_is_not_ours_to_change()
    {
        var (r, server, ini, _) = FrameRig();
        File.WriteAllBytes(ini, [.. File.ReadAllBytes(ini), (byte)';', 0xE4, (byte)'\n']); // Latin-1
        var before = File.ReadAllBytes(ini);
        server.Frame = new(5, true);
        await AskAndDo(r, server);
        await r.Step();
        Assert.Contains("UTF-8", server.Frames[^1]!.State);
        server.Frame = new(6, false);
        await AskAndDo(r, server);
        await r.Step();
        Assert.Equal(new FrameReport(6, "off"), server.Frames[^1]);
        Assert.Equal(before, File.ReadAllBytes(ini));
        Assert.False(Directory.Exists(ScoreFrame.Folder));
    }

    [Theory]
    [InlineData("[ScoreView]\nScoreViewWidth=1920\nScoreViewHeight=1080", null)]
    [InlineData("[ScoreView]\nScoreViewWidth=1280\nScoreViewHeight=1024", null)]
    [InlineData("", null)]
    [InlineData("[ScoreView]\nScoreViewWidth=1920\nScoreViewHeight=480", "too wide")]
    [InlineData("[Plugin.Nixie]\nEnable=0", "turned off")]
    public void What_keeps_the_frame_away(string ini, string? problem)
    {
        var said = ScoreFrame.Problem(IniFile.Parse(ini));
        if (problem is null) Assert.Null(said); else Assert.Contains(problem, said);
    }

    /// <summary>The dots of a lower display stay as round as they are: it does not fill the window.</summary>
    [Theory]
    [InlineData(128, 32, "[54,185,1258,398]")]
    [InlineData(192, 64, "[54,185,1258,398]")]
    [InlineData(128, 16, "[54,305.38,1258,157.25]")]
    public void The_display_sits_in_the_middle_of_the_frame(int w, int h, string rect) =>
        Assert.Contains($"Rect: {rect}", ScoreFrame.Framed(Dots.Replace("128, 32", $"{w}, {h}"))!);

    [Fact]
    public void Only_a_layout_of_one_dot_matrix_alone_gets_the_frame()
    {
        Assert.Null(ScoreFrame.Framed(Digits));
        Assert.Null(ScoreFrame.Framed(Dots + Dots[Dots.IndexOf("\t\t- DMD:", StringComparison.Ordinal)..]));
        Assert.Null(ScoreFrame.Framed("nothing of the kind"));
    }
}
