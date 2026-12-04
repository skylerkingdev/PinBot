using PinBot.Agent.Discovery;
using PinBot.Agent.Sessions;

namespace PinBot.Agent.Tests;

/// <summary>
/// PinBot's VPX 10.9 plugin: what its state file says, how a VPX that stays open on its wheel is split into one session
/// per game, and installing the plugin only where VPX 10.9 runs (a 10.8 cabinet gets nothing and works as before).
/// </summary>
public class VpxBridgeTests
{
    static readonly DateTime Start = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    static string Json(int pid = 4242, string state = "table", long seq = 100, string? table = @"C:\\Tables\\AFM.vpx", DateTime? start = null, int version = 1) =>
        $$"""
        { "version": {{version}}, "pid": {{pid}}, "processStartUtc": "{{(start ?? Start):yyyy-MM-ddTHH:mm:ss.fffZ}}", "seq": {{seq}},
          "state": "{{state}}", "table": {{(table is null ? "null" : $"\"{table}\"")}}, "prefPath": "C:\\prefs\\", "appPath": "C:\\vpx\\",
          "atUtc": "2026-12-03T10:05:00.000Z" }
        """;

    static BridgeState State(string state, long seq, DateTime? at = null) =>
        new(1, 4242, Start, seq, state, state == "table" ? @"C:\Tables\AFM.vpx" : null, null, null, at ?? Start);

    // ---------------- the state file ----------------

    [Fact]
    public void A_state_file_is_read_with_its_table_and_times_in_UTC()
    {
        var b = VpxBridge.Parse(Json(), 4242, Start)!;
        Assert.Equal(BridgeState.Table_, b.State);
        Assert.Equal(@"C:\Tables\AFM.vpx", b.Table);
        Assert.Equal(100, b.Seq);
        Assert.Equal(DateTimeKind.Utc, b.AtUtc.Kind);
        Assert.Equal(new DateTime(2026, 12, 3, 10, 5, 0, DateTimeKind.Utc), b.AtUtc);
    }

    [Fact]
    public void A_file_left_by_an_earlier_process_with_the_same_id_is_ignored()
    {
        Assert.Null(VpxBridge.Parse(Json(start: Start.AddMinutes(-30)), 4242, Start));
        Assert.Null(VpxBridge.Parse(Json(pid: 99), 4242, Start));
        Assert.NotNull(VpxBridge.Parse(Json(start: Start.AddSeconds(1)), 4242, Start)); // clock rounding
        Assert.NotNull(VpxBridge.Parse(Json(), 4242, null)); // start time unknown (elevated VPX): the id must do
    }

    [Fact]
    public void Another_format_or_a_broken_file_is_ignored()
    {
        Assert.Null(VpxBridge.Parse(Json(version: 2), 4242, Start));
        Assert.Null(VpxBridge.Parse(Json(state: "paused"), 4242, Start));
        Assert.Null(VpxBridge.Parse("{ \"version\": 1, \"pid\": 42", 4242, Start));
        Assert.Null(VpxBridge.Parse("", 4242, Start));
    }

    [Fact]
    public void The_wheel_has_no_table()
    {
        var b = VpxBridge.Parse(Json(state: "wheel", table: null), 4242, Start)!;
        Assert.Equal(BridgeState.Wheel, b.State);
        Assert.Null(b.Table);
    }

    [Fact]
    public void A_missing_file_means_no_plugin()
    {
        var dir = TestData.TempDir();
        Assert.Null(VpxBridge.Read(4242, Start, dir));
        File.WriteAllText(Path.Combine(dir, "vpx-4242.json"), Json());
        Assert.NotNull(VpxBridge.Read(4242, Start, dir));
    }

    // ---------------- one session per game ----------------

    static readonly BridgeView NoPlugin = new(0, true, null);

    [Fact]
    public void Without_the_plugin_a_VPX_is_one_game_from_start_to_exit_as_before()
    {
        // VPX 10.8 or a frontend launching VPX per table: no file, nothing ever changes the session
        Assert.Equal(BridgeStep.None, BridgeRules.Next(NoPlugin, null, Start.AddHours(2)));
    }

    [Fact]
    public void The_first_word_from_the_plugin_is_taken_without_ending_the_session()
    {
        Assert.Equal(BridgeStep.Adopt, BridgeRules.Next(NoPlugin, State("wheel", 5), Start));
        Assert.Equal(BridgeStep.Adopt, BridgeRules.Next(NoPlugin, State("table", 5), Start));
        Assert.Equal(BridgeStep.Adopt, BridgeRules.Next(NoPlugin, State("ending", 5), Start));
    }

    [Fact]
    public void On_the_wheel_a_table_starting_ends_the_wheel_session_and_starts_the_game()
    {
        var wheel = new BridgeView(5, false, null);
        Assert.Equal(BridgeStep.NextSession, BridgeRules.Next(wheel, State("table", 6), Start));
    }

    [Fact]
    public void The_wheel_coming_back_ends_the_game()
    {
        var game = new BridgeView(6, true, Start);
        Assert.Equal(BridgeStep.NextSession, BridgeRules.Next(game, State("wheel", 8), Start.AddSeconds(1)));
    }

    [Fact]
    public void Ending_alone_does_not_end_the_game_its_NVRAM_is_saved_after_that()
    {
        var game = new BridgeView(6, true, null);
        Assert.Equal(BridgeStep.Ending, BridgeRules.Next(game, State("ending", 7), Start));
        // VPX exits or the wheel follows; with neither, VPX stays in its editor and the game is over after a while
        var ending = new BridgeView(7, true, Start);
        Assert.Equal(BridgeStep.None, BridgeRules.Next(ending, State("ending", 7), Start.AddSeconds(5)));
        Assert.Equal(BridgeStep.GameOverInEditor, BridgeRules.Next(ending, State("ending", 7), Start + BridgeRules.EditorGrace));
    }

    [Fact]
    public void The_wheel_ending_while_a_table_loads_is_never_taken_for_a_finished_game()
    {
        var wheelEnding = new BridgeView(7, false, Start);
        Assert.Equal(BridgeStep.None, BridgeRules.Next(wheelEnding, State("ending", 7), Start.AddMinutes(5)));
    }

    [Fact]
    public void Nothing_newer_changes_nothing()
    {
        var game = new BridgeView(6, true, null);
        Assert.Equal(BridgeStep.None, BridgeRules.Next(game, State("table", 6), Start));
        Assert.Equal(BridgeStep.None, BridgeRules.Next(game, State("wheel", 3), Start)); // older (a copy) or the same
        Assert.Equal(BridgeStep.None, BridgeRules.Next(game, null, Start));               // file gone: VPX is exiting
    }

    [Fact]
    public void A_game_missed_between_two_wheel_states_still_ends_the_wheel_session()
    {
        // wheel (5) -> table (6) -> wheel (7), PinBot only sees 7: the wheel session's NVRAM changes are that game's
        var wheel = new BridgeView(5, false, null);
        Assert.Equal(BridgeStep.NextSession, BridgeRules.Next(wheel, State("wheel", 7), Start));
    }

    // ---------------- installing the plugin ----------------

    static readonly IReadOnlyDictionary<string, byte[]> Files = new Dictionary<string, byte[]>
    {
        ["plugin.cfg"] = "[configuration]\r\nid = \"PinBot\"\r\n\r\n[libraries]\r\nwindows.x64 = \"plugin-pinbot64.dll\"\r\n"u8.ToArray(),
        ["plugin-pinbot64.dll"] = [1, 2, 3, 4],
    };

    static VpxSetup SetupAt(string root, Version version, bool exeExists = true)
    {
        var exe = Path.Combine(root, "VPinballX64.exe");
        Directory.CreateDirectory(root);
        if (exeExists) File.WriteAllText(exe, "");
        return VpxSetups.Resolve(new VpxLaunch(exe), version, new PinMameRegistration(null), Path.Combine(root, "AppData"));
    }

    [Fact]
    public void The_plugin_goes_only_into_VPX_109_and_later()
    {
        var root = TestData.TempDir();
        var v108 = SetupAt(Path.Combine(root, "10.8"), new Version(10, 8, 1));
        var v109 = SetupAt(Path.Combine(root, "10.9"), new Version(10, 9, 0, 7145));
        var gone = SetupAt(Path.Combine(root, "gone"), new Version(10, 9), exeExists: false);
        var unknown = SetupAt(Path.Combine(root, "unknown"), null!);
        var targets = VpxPlugin.Targets([v108, v109, gone, unknown]);
        Assert.Equal([Path.Combine(root, "10.9", "plugins", "pinbot")], targets);
    }

    [Fact]
    public void A_cabinet_with_only_VPX_108_gets_nothing()
    {
        var root = TestData.TempDir();
        var v108 = SetupAt(root, new Version(10, 8, 1));
        Assert.True(VpxPlugin.EnsureAll([v108], Files));
        Assert.False(Directory.Exists(Path.Combine(root, "plugins")));
    }

    [Fact]
    public void Installing_writes_the_files_once_and_then_only_when_they_change()
    {
        var folder = Path.Combine(TestData.TempDir(), "plugins", "pinbot");
        Assert.Equal(VpxPlugin.Outcome.Installed, VpxPlugin.Ensure(folder, Files).Outcome);
        Assert.Equal(Files["plugin-pinbot64.dll"], File.ReadAllBytes(Path.Combine(folder, "plugin-pinbot64.dll")));
        Assert.Equal(VpxPlugin.Outcome.UpToDate, VpxPlugin.Ensure(folder, Files).Outcome);

        var newer = new Dictionary<string, byte[]>(Files) { ["plugin-pinbot64.dll"] = [9, 9] };
        Assert.Equal(VpxPlugin.Outcome.Installed, VpxPlugin.Ensure(folder, newer).Outcome);
        Assert.Equal([9, 9], File.ReadAllBytes(Path.Combine(folder, "plugin-pinbot64.dll")));
        Assert.Empty(Directory.GetFiles(folder, "*.pinbot-new"));
    }

    [Fact]
    public void A_plugin_held_by_an_open_VPX_is_replaced_later()
    {
        var folder = Path.Combine(TestData.TempDir(), "plugins", "pinbot");
        VpxPlugin.Ensure(folder, Files);
        var newer = new Dictionary<string, byte[]>(Files) { ["plugin-pinbot64.dll"] = [7] };
        // VPX keeps a loaded library open without letting it be deleted or replaced
        using (new FileStream(Path.Combine(folder, "plugin-pinbot64.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(VpxPlugin.Outcome.Busy, VpxPlugin.Ensure(folder, newer).Outcome);
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(Path.Combine(folder, "plugin-pinbot64.dll")));
        Assert.Empty(Directory.GetFiles(folder, "*.pinbot-new"));
        Assert.Equal(VpxPlugin.Outcome.Installed, VpxPlugin.Ensure(folder, newer).Outcome);
    }

    // ---------------- turning it on in VPX's settings file ----------------

    // as VPX 10.9 writes it after finding the plugin: the entry exists, blank (= its default, off)
    const string VpxIni = "[Plugin.PinMAME]\r\nEnable = \r\nPinMAMEPath = C:\\PinMAME\r\n\r\n[Plugin.PinBot]\r\nEnable = \r\n\r\n[Plugin.WMP]\r\nEnable = \r\n";

    [Fact]
    public void A_blank_entry_is_set_to_1_and_every_other_line_stays()
    {
        var text = VpxPlugin.WithEnable(VpxIni);
        Assert.Equal(VpxIni.Replace("[Plugin.PinBot]\r\nEnable = \r\n", "[Plugin.PinBot]\r\nEnable = 1\r\n"), text);
        Assert.Equal("1", VpxPlugin.EnableValue(text));
        Assert.Equal("", VpxPlugin.EnableValue(VpxIni));
    }

    [Fact]
    public void A_missing_section_or_entry_is_added()
    {
        Assert.Equal("[Player]\nX = 1\n\n[Plugin.PinBot]\nEnable = 1\n", VpxPlugin.WithEnable("[Player]\nX = 1\n"));
        Assert.Equal("[Player]\r\nX = 1\r\n\r\n[Plugin.PinBot]\r\nEnable = 1\r\n", VpxPlugin.WithEnable("[Player]\r\nX = 1"));
        Assert.Equal("[Plugin.PinBot]\r\nEnable = 1\r\nOther = 2\r\n", VpxPlugin.WithEnable("[Plugin.PinBot]\r\nOther = 2\r\n"));
        Assert.Null(VpxPlugin.EnableValue("[Player]\r\nX = 1\r\n"));
    }

    [Fact]
    public void A_value_the_user_set_is_never_changed()
    {
        var ini = Path.Combine(TestData.TempDir(), "VPinballX.ini");
        var off = VpxIni.Replace("[Plugin.PinBot]\r\nEnable = ", "[Plugin.PinBot]\r\nEnable = 0");
        File.WriteAllText(ini, off);
        Assert.Equal(VpxPlugin.EnableOutcome.UserSet, VpxPlugin.EnsureEnabled(ini, () => false).Outcome);
        Assert.Equal(off, File.ReadAllText(ini));
    }

    [Fact]
    public void The_settings_file_is_changed_only_while_no_VPX_runs()
    {
        var ini = Path.Combine(TestData.TempDir(), "VPinballX.ini");
        File.WriteAllText(ini, VpxIni);
        // VPX saves its settings when it exits: a change made now would be lost
        Assert.Equal(VpxPlugin.EnableOutcome.VpxOpen, VpxPlugin.EnsureEnabled(ini, () => true).Outcome);
        Assert.Equal(VpxIni, File.ReadAllText(ini));
        Assert.Equal(VpxPlugin.EnableOutcome.Enabled, VpxPlugin.EnsureEnabled(ini, () => false).Outcome);
        Assert.Equal("1", VpxPlugin.EnableValue(File.ReadAllText(ini)));
        Assert.Equal(VpxPlugin.EnableOutcome.AlreadyOn, VpxPlugin.EnsureEnabled(ini, () => true).Outcome);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(ini)!, "*.pinbot-new"));
    }

    [Fact]
    public void A_byte_order_mark_is_kept_and_a_file_that_is_not_UTF8_is_left_alone()
    {
        var dir = TestData.TempDir();
        var bom = Path.Combine(dir, "bom.ini");
        File.WriteAllBytes(bom, [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(VpxIni)]);
        Assert.Equal(VpxPlugin.EnableOutcome.Enabled, VpxPlugin.EnsureEnabled(bom, () => false).Outcome);
        Assert.Equal([0xEF, 0xBB, 0xBF], File.ReadAllBytes(bom)[..3]);

        var ansi = Path.Combine(dir, "ansi.ini");
        byte[] bytes = [.. System.Text.Encoding.ASCII.GetBytes("[Player]\r\nName = Caf"), 0xE9, .. System.Text.Encoding.ASCII.GetBytes("\r\n")];
        File.WriteAllBytes(ansi, bytes);
        Assert.Equal(VpxPlugin.EnableOutcome.Failed, VpxPlugin.EnsureEnabled(ansi, () => false).Outcome);
        Assert.Equal(bytes, File.ReadAllBytes(ansi));
    }

    [Fact]
    public void No_settings_file_yet_waits_for_VPX_to_create_it()
    {
        var ini = Path.Combine(TestData.TempDir(), "VPinballX.ini");
        Assert.Equal(VpxPlugin.EnableOutcome.NoFile, VpxPlugin.EnsureEnabled(ini, () => false).Outcome);
        Assert.False(File.Exists(ini));
    }

    [Fact]
    public void Uninstall_takes_out_only_the_PinBot_section()
    {
        var on = VpxPlugin.WithEnable(VpxIni);
        Assert.Equal("[Plugin.PinMAME]\r\nEnable = \r\nPinMAMEPath = C:\\PinMAME\r\n\r\n[Plugin.WMP]\r\nEnable = \r\n", VpxPlugin.WithoutSection(on));
        Assert.Equal("[Player]\nX = 1\n\n", VpxPlugin.WithoutSection("[Player]\nX = 1\n\n[Plugin.PinBot]\nEnable = 1\n"));
        Assert.Null(VpxPlugin.WithoutSection("[Player]\r\nX = 1\r\n"));

        var ini = Path.Combine(TestData.TempDir(), "VPinballX.ini");
        File.WriteAllText(ini, on);
        Assert.Equal("VPX is running", VpxPlugin.RemoveSetting(ini, () => true));
        Assert.Null(VpxPlugin.RemoveSetting(ini, () => false));
        Assert.Null(VpxPlugin.EnableValue(File.ReadAllText(ini)));
    }

    [Fact]
    public void Installing_turns_the_plugin_on_only_for_VPX_109()
    {
        var root = TestData.TempDir();
        var v108 = SetupAt(Path.Combine(root, "10.8"), new Version(10, 8, 1));
        var v109 = SetupAt(Path.Combine(root, "10.9"), new Version(10, 9, 0, 7145));
        Assert.NotNull(v109.IniPath);
        Directory.CreateDirectory(Path.GetDirectoryName(v109.IniPath)!);
        File.WriteAllText(v109.IniPath!, "[Player]\r\nX = 1\r\n");
        Assert.True(VpxPlugin.EnsureAll([v108, v109], Files, () => false));
        Assert.Equal("1", VpxPlugin.EnableValue(File.ReadAllText(v109.IniPath!)));
        Assert.True(File.Exists(Path.Combine(root, "10.9", "plugins", "pinbot", "plugin.cfg")));
        Assert.False(Directory.Exists(Path.Combine(root, "10.8", "plugins")));
    }

    [Fact]
    public void Uninstall_removes_only_PinBots_own_plugin_folder()
    {
        var root = TestData.TempDir();
        var ours = Path.Combine(root, "pinbot");
        VpxPlugin.Ensure(ours, Files);
        var someoneElses = Path.Combine(root, "other");
        Directory.CreateDirectory(someoneElses);
        File.WriteAllText(Path.Combine(someoneElses, "plugin.cfg"), "[configuration]\r\nid = \"PinMAME\"\r\n");
        Assert.True(VpxPlugin.IsOurs(ours));
        Assert.False(VpxPlugin.IsOurs(someoneElses));
        Assert.False(VpxPlugin.IsOurs(Path.Combine(root, "missing")));
        Assert.Null(VpxPlugin.Remove(ours));
        Assert.False(Directory.Exists(ours));
    }
}
