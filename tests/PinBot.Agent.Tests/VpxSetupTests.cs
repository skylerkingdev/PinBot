using PinBot.Agent.Discovery;
using PinBot.Agent.Nvram;
using PinBot.Agent.Sessions;

namespace PinBot.Agent.Tests;

/// <summary>
/// VPX with its own PinMAME plugin and settings file, next to a registered VPinMAME (the plugin turned off): each session's
/// NVRAM folder and table come from the settings file that VPX runs with, never from one global folder.
/// </summary>
public class VpxSetupTests
{
    static readonly Version V109 = new(10, 9, 0), Older = new(10, 8, 1);

    /// <summary>A temp "PC": a 10.9 install with a prefs folder, its own PinMAME folder, and the registered VPinMAME.</summary>
    sealed class Pc
    {
        public string Root = TestData.TempDir();
        public string AppData => Path.Combine(Root, "AppData");
        public string Exe => Path.Combine(Root, "vpx-test", "VPinballX_BGFX64.exe");
        public string Prefs => Path.Combine(Root, "vpx-test", "prefs");
        public string PinMame109 => Path.Combine(Root, "VPinMAME 10.9");
        public string Tables109 => Path.Combine(Root, "Tables 10.9");
        public string RegisteredNvram => Path.Combine(Root, "VisualPinball", "VPinMame", "nvram");
        public PinMameRegistration Reg => new(Path.Combine(Root, "VisualPinball", "VPinMAME"), RegisteredNvram);

        public Pc()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Exe)!);
            Directory.CreateDirectory(Path.Combine(PinMame109, "nvram"));
            Directory.CreateDirectory(RegisteredNvram);
            Directory.CreateDirectory(Tables109);
        }

        public string WriteIni(string dir, string pinmame) // the way VPX 10.9 writes it: empty values mean "default"
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "VPinballX.ini");
            File.WriteAllText(path, $"[Frontend]\r\nSetupDone = 1\r\nTableFolders = {Tables109}\r\nLastTable = \r\n\r\n[Plugin.PinMAME]\r\n{pinmame}\r\nCheat = \r\n");
            return path;
        }

        public VpxSetup Resolve(VpxLaunch launch, Version? v = null) => VpxSetups.Resolve(launch, v ?? V109, Reg, AppData);
        public VpxLaunch Wheel => VpxLaunch.FromCommandLine($"\"{Exe}\" -PrefPath \"{Prefs}\"")!;

        /// <summary>A table whose script names afm_113b, with an existing NVRAM file in <paramref name="nvDir"/>.</summary>
        public string Table(string folder, string name = "AFM", params string[] nvDirs)
        {
            var dir = Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
            var vpx = Path.Combine(dir, name + ".vpx");
            File.WriteAllText(vpx, "");
            File.WriteAllText(Path.ChangeExtension(vpx, ".vbs"), "Const cGameName = \"afm_113b\"");
            foreach (var nv in nvDirs) File.Copy(Path.Combine(TestData.FixtureDir, "afm_113b.nv"), Path.Combine(nv, "afm_113b.nv"), overwrite: true);
            return vpx;
        }
    }

    // ---------------- setups nobody uses any more ----------------

    [Fact]
    public void A_setup_whose_settings_file_is_gone_is_forgotten_once_the_same_VPX_runs_with_another()
    {
        var pc = new Pc();
        var plain = new VpxLaunch(pc.Exe);
        var other = new VpxLaunch(Path.Combine(pc.Root, "other", "VPinballX_GL64.exe"), PrefPath: Path.Combine(pc.Root, "other", "prefs"));
        List<VpxLaunch> Left(params VpxLaunch[] seen) => VpxSetups.StillInUse(seen, _ => V109, pc.AppData);

        // neither has a settings file yet (VPX has not run): both are kept, PinBot waits for the files
        Assert.Equal([pc.Wheel, plain], Left(pc.Wheel, plain));
        // the wheel's preferences folder was removed, and this VPX has been seen running on its own settings since
        pc.WriteIni(Path.Combine(pc.AppData, "VPinballX", "10.9"), "PinMAMEPath = ");
        Assert.Equal([plain], Left(pc.Wheel, plain));
        Assert.Equal([plain], Left(plain, pc.Wheel)); // whichever was seen first
        // another VPX's missing file is its own matter: no run of that exe says it is unused
        Assert.Equal([plain, other], Left(pc.Wheel, plain, other));
        // seen only with the missing folder: kept (VPX creates the file when it next closes)
        Assert.Equal([pc.Wheel], Left(pc.Wheel));
        // the folder is back: the setup counts again, nothing was thrown away
        pc.WriteIni(pc.Prefs, "PinMAMEPath = ");
        Assert.Equal([pc.Wheel, plain], Left(pc.Wheel, plain));
        // a VPX whose version cannot be read is never the reason to forget another
        File.Delete(Path.Combine(pc.Prefs, "VPinballX.ini"));
        Assert.Equal([pc.Wheel, plain], VpxSetups.StillInUse([pc.Wheel, plain], _ => null, pc.AppData));
    }

    [Fact]
    public void Leftover_settings_of_a_VPinMAME_that_is_gone_are_not_a_place_for_score_files()
    {
        var pc = new Pc();
        pc.WriteIni(pc.Prefs, "PinMAMEPath = ");
        // VPinMAME is no longer registered; its old settings still name a ROM folder, and nothing is there
        var gone = new PinMameRegistration(null, null, Path.Combine(pc.Root, "removed", "VPinMAME", "roms"));
        var setup = VpxSetups.Resolve(pc.Wheel, V109, gone, pc.AppData);
        Assert.Null(setup.NvramDir);
        Assert.False(setup.Certain);
        Assert.Contains("not registered", setup.Problem);
        // the folder exists (PinMAME made it at the first game): it is the place again
        var nvram = Directory.CreateDirectory(Path.Combine(pc.Root, "removed", "VPinMAME", "nvram")).FullName;
        setup = VpxSetups.Resolve(pc.Wheel, V109, gone, pc.AppData);
        Assert.Equal(nvram, setup.NvramDir);
        Assert.True(setup.Certain);
        // a registered VPinMAME that has not written a score file yet stays a place
        Directory.Delete(pc.RegisteredNvram);
        Assert.True(pc.Resolve(pc.Wheel).Certain);
    }

    [Fact]
    public void The_view_mode_is_read_from_the_settings_file_of_a_setup_PinBot_knows()
    {
        var pc = new Pc();
        var ini = Path.Combine(pc.AppData, "VPinballX", "10.9", "VPinballX.ini"); // not a place the old lookup knew
        Directory.CreateDirectory(Path.GetDirectoryName(ini)!);
        File.WriteAllText(ini, "[Player]\r\nBGSet = 1\r\n");
        Assert.Equal("cabinet", Pov.FindMode([Path.Combine(pc.Prefs, "VPinballX.ini"), ini], []));
    }

    // ---------------- command line ----------------

    [Fact]
    public void The_cabinet_wheel_command_line_gives_the_exe_and_its_prefs_folder()
    {
        var l = VpxLaunch.FromCommandLine("\"C:\\dev\\vpx-cabinet-plugins\\vpx-test\\VPinballX_BGFX64.exe\" -PrefPath \"C:\\dev\\vpx-cabinet-plugins\\vpx-test\\prefs\" ")!;
        Assert.Equal(@"C:\dev\vpx-cabinet-plugins\vpx-test\VPinballX_BGFX64.exe", l.Exe);
        Assert.Equal(@"C:\dev\vpx-cabinet-plugins\vpx-test\prefs", l.PrefPath);
        Assert.Null(l.Ini);
    }

    [Theory]
    [InlineData("\"C:\\VP\\VPinballX64.exe\" -minimized -play \"C:\\VP\\Tables\\AFM.vpx\"", null, null)]
    [InlineData("C:\\VP\\VPinballX.exe /prefpath C:\\P\\ -play C:\\T\\TZ.vpx", "C:\\P", null)]
    [InlineData("C:\\VP\\VPinballX.exe -INI \"C:\\cfg\\cab.ini\"", null, "C:\\cfg\\cab.ini")]
    public void Settings_options_are_read_case_insensitively(string cmd, string? pref, string? ini)
    {
        var l = VpxLaunch.FromCommandLine(cmd)!;
        Assert.Equal((pref, ini), (l.PrefPath, l.Ini));
    }

    [Fact]
    public void A_relative_exe_needs_the_process_image_path()
    {
        Assert.Null(VpxLaunch.FromCommandLine("VPinballX.exe -play x.vpx"));
        Assert.Equal(@"C:\VP\VPinballX.exe", VpxLaunch.FromCommandLine("VPinballX.exe -play x.vpx", @"C:\VP\VPinballX.exe")!.Exe);
    }

    // ---------------- settings file and NVRAM folder ----------------

    [Fact]
    public void The_109_wheel_uses_PinMAMEPath_from_its_prefs_folder_and_an_empty_Enable_means_on()
    {
        var pc = new Pc();
        var ini = pc.WriteIni(pc.Prefs, $"Enable = \r\nPinMAMEPath = {pc.PinMame109}");
        var s = pc.Resolve(pc.Wheel);
        Assert.True(s.Certain, s.Problem);
        Assert.True(s.UsesPlugin);
        Assert.Equal(ini, s.IniPath);
        Assert.Equal(Path.Combine(pc.PinMame109, "nvram"), s.NvramDir);
        Assert.Equal([pc.Tables109], s.TableDirs);
    }

    [Theory]
    [InlineData("Enable = 0")]
    [InlineData("Enable = false")]
    [InlineData("enable=FALSE")]
    public void With_the_plugin_off_109_uses_the_registered_VPinMAME(string enable)
    {
        var pc = new Pc();
        pc.WriteIni(pc.Prefs, $"{enable}\r\nPinMAMEPath = {pc.PinMame109}");
        var s = pc.Resolve(pc.Wheel);
        Assert.False(s.UsesPlugin);
        Assert.Equal(pc.RegisteredNvram, s.NvramDir);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("yes", true)] // not a value VPX understands: its default, on
    [InlineData("0", false)]
    [InlineData("False", false)]
    public void Enable_is_read_like_VPX_reads_it(string value, bool on) => Assert.Equal(on, VpxSetups.PluginEnabled(value));

    [Fact]
    public void An_empty_PinMAMEPath_falls_back_to_the_registered_VPinMAME()
    {
        var pc = new Pc();
        pc.WriteIni(pc.Prefs, "Enable = \r\nPinMAMEPath = ");
        var s = pc.Resolve(pc.Wheel);
        Assert.True(s.UsesPlugin);
        Assert.Equal(pc.RegisteredNvram, s.NvramDir);

        var unregistered = VpxSetups.Resolve(pc.Wheel, V109, new PinMameRegistration(null), pc.AppData);
        Assert.False(unregistered.Certain);
        Assert.Contains("not registered", unregistered.Problem);
    }

    [Fact]
    public void A_relative_PinMAMEPath_is_not_guessed()
    {
        var pc = new Pc();
        pc.WriteIni(pc.Prefs, "PinMAMEPath = ..\\PinMAME");
        var s = pc.Resolve(pc.Wheel);
        Assert.False(s.Certain);
        Assert.Null(s.NvramFor(null));
    }

    [Fact]
    public void Without_PrefPath_109_reads_its_versioned_AppData_folder_or_an_ini_next_to_the_exe()
    {
        var pc = new Pc();
        var plain = new VpxLaunch(pc.Exe);
        var appIni = Path.Combine(pc.AppData, "VPinballX", "10.9", "VPinballX.ini");
        // nothing yet: VPX will create the AppData one, with defaults (plugin on, PinMAMEPath empty)
        Assert.Equal(appIni, pc.Resolve(plain).IniPath);
        Assert.Equal(pc.RegisteredNvram, pc.Resolve(plain).NvramDir);

        var exeIni = pc.WriteIni(Path.GetDirectoryName(pc.Exe)!, $"PinMAMEPath = {pc.PinMame109}");
        Assert.Equal(exeIni, pc.Resolve(plain).IniPath);

        pc.WriteIni(Path.GetDirectoryName(appIni)!, "Enable = 0");
        Assert.Equal(appIni, pc.Resolve(plain).IniPath); // the preferences folder's file wins once it exists
        Assert.False(pc.Resolve(plain).UsesPlugin);
    }

    [Fact]
    public void An_Ini_option_overrides_the_prefs_folder()
    {
        var pc = new Pc();
        pc.WriteIni(pc.Prefs, "Enable = 0");
        var other = pc.WriteIni(Path.Combine(pc.Root, "cfg"), $"PinMAMEPath = {pc.PinMame109}");
        var s = pc.Resolve(new VpxLaunch(pc.Exe, pc.Prefs, other));
        Assert.Equal(other, s.IniPath);
        Assert.Equal(Path.Combine(pc.PinMame109, "nvram"), s.NvramDir);
    }

    /// <summary>
    /// A PC whose only VPX is older than 10.9, after PinBot updated itself there: it says what is needed on every
    /// table, reads nothing from that VPX's games and prepares no competition file. Found next to a VPX 10.9, the
    /// old one changes nothing.
    /// </summary>
    [Fact]
    public void A_VPX_before_109_is_told_apart_and_nothing_is_read_or_written_for_it()
    {
        var pc = new Pc();
        pc.WriteIni(pc.Prefs, $"PinMAMEPath = {pc.PinMame109}");
        var old = pc.Resolve(new VpxLaunch(pc.Exe), Older);
        Assert.True(old.TooOld);
        Assert.False(old.Certain);
        Assert.Null(old.NvramDir);
        Assert.Contains("VPX 10.9 or newer", old.Problem);
        Assert.False(VpxSetups.Resolve(pc.Wheel, null, pc.Reg, pc.AppData).TooOld); // exe version unreadable: not called old
        Assert.False(VpxSetups.Resolve(pc.Wheel, null, pc.Reg, pc.AppData).Certain);

        // only the old VPX: a table that would be fine otherwise (registered VPinMAME, its file there) is not offered
        var table = pc.Table(Directory.CreateDirectory(Path.Combine(pc.Root, "VisualPinball", "Tables")).FullName, "AFM", pc.RegisteredNvram);
        var onlyOld = new Installations([], [Path.GetDirectoryName(Path.GetDirectoryName(table)!)!], [pc.RegisteredNvram], [], SetupList: [old], Registration: pc.Reg);
        Assert.True(onlyOld.OnlyOldVpx);
        var t = Inventory.Describe(table, onlyOld, TestData.Maps, new LocalState());
        Assert.False(t.Eligible);
        Assert.Contains("VPX 10.9 or newer", t.Problem);
        Assert.Empty(SessionWatcher.SessionDirs(old, table, onlyOld, [t], [pc.RegisteredNvram], [pc.RegisteredNvram]));
        Assert.Empty(SessionWatcher.SessionDirs(old, null, onlyOld, [t], [pc.RegisteredNvram], [pc.RegisteredNvram]));
        // so no competition file is prepared there
        var comp = new LocalCompetition("c1", "afm_113b", Path.Combine(pc.RegisteredNvram, "afm_113b.nv"), "AFM", DateTime.UtcNow, DateTime.UtcNow.AddDays(1));
        Assert.NotNull(SessionWatcher.TargetProblem(comp, [t], onlyOld));

        // a VPX 10.9 found as well: the table is offered again, and only the old VPX's own games are not read
        var both = onlyOld with { SetupList = [old, pc.Resolve(pc.Wheel)] };
        Assert.False(both.OnlyOldVpx);
        var again = Inventory.Describe(table, both, TestData.Maps, new LocalState());
        Assert.True(again.Eligible, again.Problem);
        Assert.Null(SessionWatcher.TargetProblem(comp, [again], both));
        Assert.Empty(SessionWatcher.SessionDirs(old, table, both, [again], [pc.RegisteredNvram], [pc.RegisteredNvram]));
        // no VPX found at all (one a frontend starts, not seen yet) is not "too old"
        Assert.False((onlyOld with { SetupList = [] }).OnlyOldVpx);

        // a VPX 10.9 seen running for the first time counts at once, without a restart of PinBot
        var now = SessionWatcher.WithNewerVpx(onlyOld, pc.Resolve(pc.Wheel));
        Assert.NotNull(now);
        Assert.True(Inventory.Describe(table, now, TestData.Maps, new LocalState()).Eligible);
        Assert.Null(SessionWatcher.WithNewerVpx(onlyOld, old));  // another old one changes nothing
        Assert.Null(SessionWatcher.WithNewerVpx(both, pc.Resolve(pc.Wheel))); // nothing to do where one is known
    }

    [Fact]
    public void A_table_with_its_own_pinmame_roms_folder_uses_its_own_nvram_with_the_plugin()
    {
        var pc = new Pc();
        pc.WriteIni(pc.Prefs, $"PinMAMEPath = {pc.PinMame109}");
        var own = pc.Table(pc.Tables109, "Own");
        var plain = pc.Table(pc.Tables109, "Plain");
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(own)!, "pinmame", "roms"));
        var s = pc.Resolve(pc.Wheel);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(own)!, "pinmame", "nvram"), s.NvramFor(own));
        Assert.Equal(Path.Combine(pc.PinMame109, "nvram"), s.NvramFor(plain));
        pc.WriteIni(pc.Prefs, "Enable = 0");
        Assert.Equal(pc.RegisteredNvram, pc.Resolve(pc.Wheel).NvramFor(own)); // plugin off: VPinMAME has no table-own folder
    }

    [Fact]
    public void Registered_nvram_follows_nvram_directory_then_the_dll_folder_then_the_rom_path()
    {
        Assert.Equal(@"C:\VPM\nvram", new PinMameRegistration(@"C:\VPM").NvramDir);
        Assert.Equal(@"D:\nv", new PinMameRegistration(@"C:\VPM", @"D:\nv\").NvramDir);
        Assert.Equal(@"C:\VPM\mynv", new PinMameRegistration(@"C:\VPM", "mynv").NvramDir);
        Assert.Equal(@"C:\PM\nvram", new PinMameRegistration(null, null, @"C:\PM\roms").NvramDir);
        Assert.Null(new PinMameRegistration(null).NvramDir);
    }

    // ---------------- table from LastTable ----------------

    [Fact]
    public void LastTable_is_read_from_the_settings_file()
    {
        var pc = new Pc();
        var table = pc.Table(pc.Tables109);
        var ini = Path.Combine(pc.Prefs, "VPinballX.ini");
        Directory.CreateDirectory(pc.Prefs);
        File.WriteAllText(ini, $"[Version]\r\nVPinball = 10907145\r\n[frontend]\r\n  LastTable  =  {table}  \r\n", new System.Text.UTF8Encoding(true));
        Assert.Equal(table, VpxSetups.LastTable(ini));
        Assert.Null(VpxSetups.LastTable(Path.Combine(pc.Root, "missing.ini")));
    }

    [Fact]
    public void LastTable_is_taken_only_when_the_game_wrote_that_tables_rom()
    {
        var pc = new Pc();
        var table = pc.Table(pc.Tables109);
        var nv = Path.Combine(pc.PinMame109, "nvram");
        Assert.Equal(table, SessionWatcher.TableFromLastTable(table, ["afm_113b"], [Path.Combine(nv, "afm_113b.nv")], out _));
        // browsed the wheel to another table after playing: LastTable names a table that wrote nothing
        Assert.Null(SessionWatcher.TableFromLastTable(table, ["afm_113b"], [Path.Combine(nv, "tz_92.nv")], out var why));
        Assert.Contains("did not write tz_92", why);
        Assert.Null(SessionWatcher.TableFromLastTable(table, [], [Path.Combine(nv, "afm_113b.nv")], out _));
        Assert.Null(SessionWatcher.TableFromLastTable(Path.Combine(pc.Root, "gone.vpx"), ["afm_113b"], [Path.Combine(nv, "afm_113b.nv")], out _));
    }

    // ---------------- inventory, sessions and competitions ----------------

    /// <summary>A PC where the same ROM's file exists in both the registered VPinMAME's and the plugin's NVRAM folders.</summary>
    static (Pc Pc, Installations Inst, string Outside, string Inside) Cabinet(Func<Pc, string> pinmame)
    {
        var pc = new Pc();
        pc.WriteIni(pc.Prefs, pinmame(pc));
        var otherTables = Directory.CreateDirectory(Path.Combine(pc.Root, "VisualPinball", "Tables")).FullName;
        var outside = pc.Table(otherTables, "AFM", pc.RegisteredNvram);
        var inside = pc.Table(pc.Tables109, "AFM", Path.Combine(pc.PinMame109, "nvram"));
        var inst = new Installations([], [otherTables, pc.Tables109], [pc.RegisteredNvram], [], SetupList: [pc.Resolve(pc.Wheel)], Registration: pc.Reg);
        return (pc, inst, outside, inside);
    }

    [Fact]
    public void Each_tables_nvram_comes_from_the_vpx_setup_that_lists_it()
    {
        var (pc, inst, outside, inside) = Cabinet(p => $"PinMAMEPath = {p.PinMame109}");

        var a = Inventory.Describe(outside, inst, TestData.Maps, new LocalState());
        var b = Inventory.Describe(inside, inst, TestData.Maps, new LocalState());
        Assert.Equal(Path.Combine(pc.RegisteredNvram, "afm_113b.nv"), a.NvPath);
        Assert.Equal(Path.Combine(pc.PinMame109, "nvram", "afm_113b.nv"), b.NvPath);
        Assert.True(a.Eligible, a.Problem);
        Assert.True(b.Eligible, b.Problem);
    }

    [Fact]
    public void A_table_whose_setup_cannot_tell_its_folder_is_not_eligible()
    {
        var (_, inst, outside, inside) = Cabinet(_ => "PinMAMEPath = relative\\pm");
        Assert.Empty(Inventory.NvramDirsFor(inside, inst));
        var b = Inventory.Describe(inside, inst, TestData.Maps, new LocalState());
        Assert.Equal(NvState.NoNvramFolder, b.NvState);
        Assert.False(b.Eligible);
        Assert.True(Inventory.Describe(outside, inst, TestData.Maps, new LocalState()).Eligible); // the table outside that setup's folders is unaffected
    }

    /// <summary>
    /// VPX 10.9 as it installs: settings in %APPDATA%, PinMAMEPath empty, each table in a folder of its own with its own
    /// pinmame folder, and a PC that never had VPinMAME (nothing registered, no shared PinMAME folder anywhere).
    /// </summary>
    [Fact]
    public void A_table_with_its_own_pinmame_folder_needs_no_shared_PinMAME_and_no_registered_VPinMAME()
    {
        var pc = new Pc();
        var none = new PinMameRegistration(null);
        var ini = pc.WriteIni(Path.Combine(pc.AppData, "VPinballX", "10.9"), "Enable = \r\nPinMAMEPath = ");
        var setup = VpxSetups.Resolve(new VpxLaunch(pc.Exe), V109, none, pc.AppData); // no -PrefPath, no -Ini
        Assert.Equal(ini, setup.IniPath);
        Assert.True(setup.UsesPlugin);
        Assert.Contains("not registered", setup.Problem); // still true, for a table without its own folder
        Assert.True(setup.NoPinMame);

        // played before (its own nvram folder has the file), never played (no nvram folder yet), and one with no pinmame folder
        var played = pc.Table(pc.Tables109, "Played");
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(played)!, "pinmame", "roms"));
        var playedNv = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(played)!, "pinmame", "nvram")).FullName;
        File.Copy(Path.Combine(TestData.FixtureDir, "afm_113b.nv"), Path.Combine(playedNv, "afm_113b.nv"));
        var fresh = pc.Table(pc.Tables109, "Fresh");
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(fresh)!, "pinmame", "roms"));
        var freshNv = Path.Combine(Path.GetDirectoryName(fresh)!, "pinmame", "nvram");
        var bare = pc.Table(pc.Tables109, "Bare");
        var inst = new Installations([], [pc.Tables109], [], [], SetupList: [setup], Registration: none);
        Assert.Empty(inst.AllNvramDirs);

        Assert.Equal(playedNv, setup.NvramFor(played));
        Assert.Null(setup.NvramFor(bare));
        var a = Inventory.Describe(played, inst, TestData.Maps, new LocalState());
        Assert.Equal((Path.Combine(playedNv, "afm_113b.nv"), NvState.Resolved), (a.NvPath, a.NvState));
        Assert.True(a.Eligible, a.Problem); // competitions included
        var b = Inventory.Describe(fresh, inst, TestData.Maps, new LocalState());
        Assert.Equal((Path.Combine(freshNv, "afm_113b.nv"), NvState.NotCreatedYet), (b.NvPath, b.NvState)); // play once, as on any VPin
        var c = Inventory.Describe(bare, inst, TestData.Maps, new LocalState());
        Assert.Equal(NvState.NoNvramFolder, c.NvState);
        Assert.False(c.Eligible);

        // a game of such a table is read from its own folder (with every other known folder, as for any setup whose
        // shared folder is not certain)
        var tables = new[] { a, b, c };
        Assert.Equal([playedNv], SessionWatcher.SessionDirs(setup, played, inst, tables, [], [playedNv]));
        Assert.Equal([playedNv, freshNv], SessionWatcher.SessionDirs(setup, fresh, inst, tables, [], [playedNv]));
        Assert.Equal([playedNv], SessionWatcher.SessionDirs(setup, null, inst, tables, [], [playedNv])); // started on the wheel
        // and its ROM and colour files, for the library, are its own too
        Assert.Equal(Path.Combine(Path.GetDirectoryName(played)!, "pinmame", "roms"), PinBot.Agent.Library.PinMameFolders.For(played, inst)?.RomsDir);
        // a table without one can only ever run from one of its own: that is its place, not there yet (a follower makes it)
        Assert.Equal(new(Path.Combine(Path.GetDirectoryName(bare)!, "pinmame", "roms"), Path.Combine(Path.GetDirectoryName(bare)!, "pinmame", "altcolor"), Own: true),
            PinBot.Agent.Library.PinMameFolders.For(bare, inst));

        // the same tables in a folder VPX's settings do not name (no TableFolders): still their own folder alone
        var loose = new Installations([], [pc.Tables109], [], [], SetupList: [setup with { TableDirs = [] }], Registration: none);
        Assert.Equal([playedNv], Inventory.NvramDirsFor(played, loose));
        Assert.True(Inventory.Describe(played, loose, TestData.Maps, new LocalState()).Eligible);
        Assert.Empty(Inventory.NvramDirsFor(bare, loose));
        Assert.Equal([freshNv], Inventory.NvramDirsFor(fresh, loose)); // never played: the only place it can be
        // but not while a VPX that uses the registered VPinMAME is here too: that one would write elsewhere
        var mixed = new Installations([], [pc.Tables109], [pc.RegisteredNvram], [], Registration: pc.Reg,
            SetupList: [setup with { TableDirs = [] }, setup with { UsesPlugin = false, TableDirs = [], NvramDir = pc.RegisteredNvram, Problem = null }]);
        Assert.Equal([playedNv, pc.RegisteredNvram], Inventory.NvramDirsFor(played, mixed));
        // the library's ROM place for the table without a folder: its own (to be made) whether or not VPX's settings
        // name the table folder, as with a Tables folder next to VPX; and none while the two VPX here would disagree
        Assert.True(PinBot.Agent.Library.PinMameFolders.For(bare, loose) is { Own: true } place
                    && place.RomsDir == Path.Combine(Path.GetDirectoryName(bare)!, "pinmame", "roms"));
        Assert.Null(PinBot.Agent.Library.PinMameFolders.For(bare, mixed));

        // a relative PinMAMEPath is the same kind of problem: only tables without their own folder are affected
        pc.WriteIni(Path.Combine(pc.AppData, "VPinballX", "10.9"), "PinMAMEPath = relative\\pm");
        var relative = VpxSetups.Resolve(new VpxLaunch(pc.Exe), V109, none, pc.AppData);
        Assert.False(relative.Certain);
        Assert.Equal(playedNv, relative.NvramFor(played));
        Assert.Null(relative.NvramFor(bare));
        // and it may well work (a shortcut that starts VPX in its folder): no folder is made for the library's ROM
        Assert.False(relative.NoPinMame);
        Assert.Null(PinBot.Agent.Library.PinMameFolders.For(bare, new Installations([], [pc.Tables109], [], [], SetupList: [relative], Registration: none)));
        // a settings file that can't tell whether the plugin is on at all says nothing about any table
        Assert.Null((setup with { UsesPlugin = false }).NvramFor(played));
    }

    /// <summary>
    /// Every way a VPin can be set up, side by side: where each kind of table keeps its NVRAM, that it can take part in
    /// a competition, and that a game of it watches that folder. A change for one of them must not move another.
    /// </summary>
    [Theory]
    [InlineData("no VPX seen yet (started by a frontend), registered VPinMAME")]
    [InlineData("10.9, plugin off, registered VPinMAME")]
    [InlineData("10.9, PinMAMEPath is a shared folder")]
    [InlineData("10.9, PinMAMEPath empty, registered VPinMAME")]
    [InlineData("10.9, PinMAMEPath empty, nothing registered")]
    public void Each_way_a_VPin_is_set_up_reads_scores_where_its_VPX_writes_them(string way)
    {
        var pc = new Pc();
        bool unseen = way.StartsWith("no VPX"), off = way.Contains("plugin off"),
            sharedPath = way.Contains("shared folder"), registered = way.Contains("registered VPinMAME");
        bool plugin = !unseen && !off;
        var reg = registered ? pc.Reg : new PinMameRegistration(null);
        pc.WriteIni(pc.Prefs, (off ? "Enable = 0\r\n" : "Enable = \r\n") + (sharedPath ? $"PinMAMEPath = {pc.PinMame109}" : "PinMAMEPath = "));
        var setup = VpxSetups.Resolve(pc.Wheel, V109, reg, pc.AppData);
        if (!unseen) Assert.Equal(plugin, setup.UsesPlugin);
        // the folder this VPX's PinMAME uses for a table without a pinmame folder of its own
        string? shared = sharedPath ? Path.Combine(pc.PinMame109, "nvram") : registered ? pc.RegisteredNvram : null;
        Assert.Equal(shared, setup.Certain ? setup.NvramDir : null);

        // a table with nothing of its own, one with its own pinmame folder that was played, and one never played:
        // in a table folder this VPX's settings name (10.9), and the same three in a folder no settings name
        foreach (var folder in new[] { pc.Tables109, Directory.CreateDirectory(Path.Combine(pc.Root, "Other tables")).FullName })
        {
            var plain = pc.Table(folder, "Plain");
            var own = pc.Table(folder, "Own");
            Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(own)!, "pinmame", "roms"));
            var ownNv = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(own)!, "pinmame", "nvram")).FullName;
            var fresh = pc.Table(folder, "Fresh");
            Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(fresh)!, "pinmame", "roms"));
            var freshNv = Path.Combine(Path.GetDirectoryName(fresh)!, "pinmame", "nvram");
            // the file is where this VPX's PinMAME wrote it: in the table's own folder only with the plugin
            if (shared is not null) File.Copy(Path.Combine(TestData.FixtureDir, "afm_113b.nv"), Path.Combine(shared, "afm_113b.nv"), overwrite: true);
            if (plugin) File.Copy(Path.Combine(TestData.FixtureDir, "afm_113b.nv"), Path.Combine(ownNv, "afm_113b.nv"), overwrite: true);

            var inst = new Installations([], [folder], registered ? [pc.RegisteredNvram] : [], [], SetupList: unseen ? [] : [setup], Registration: reg);
            bool claimed = inst.Setups.Any(s => s.Claims(plain));
            Assert.Equal(!unseen && folder == pc.Tables109, claimed);
            var tables = new[] { plain, own, fresh }.Select(t => Inventory.Describe(t, inst, TestData.Maps, new LocalState())).ToList();
            IReadOnlyList<string> registeredDirs = inst.GlobalNvramDirs, all = inst.AllNvramDirs;

            void Reads(TableInfo t, string? nvDir, NvState state)
            {
                var what = $"{way}; {(claimed ? "in VPX's table folder" : "in another folder")}; {t.Name}";
                Assert.True(state == t.NvState, $"{what}: {t.NvState} {t.Problem}");
                Assert.Equal(nvDir is null ? null : Path.Combine(nvDir, "afm_113b.nv"), t.NvPath);
                Assert.Equal(state == NvState.Resolved, t.Eligible); // competitions
                // a game of it, started with the table named or on VPX's own wheel, watches that folder
                if (nvDir is null) return;
                Assert.Contains(nvDir, SessionWatcher.SessionDirs(unseen ? null : setup, t.TablePath, inst, tables, registeredDirs, all), StringComparer.OrdinalIgnoreCase);
                // (VPX's own wheel only starts tables from the table folders its settings name)
                if (state == NvState.Resolved && (claimed || !plugin))
                    Assert.Contains(nvDir, SessionWatcher.SessionDirs(unseen ? null : setup, null, inst, tables, registeredDirs,
                        all.Concat(tables.SelectMany(x => Inventory.NvramDirsFor(x.TablePath, inst))).Distinct().ToList()), StringComparer.OrdinalIgnoreCase);
            }

            // a table with nothing of its own: the shared folder, or nothing when there is none
            // (outside VPX's table folders too: with nothing nearer, the folder a VPX found here would use)
            if (shared is null) Reads(tables[0], null, NvState.NoNvramFolder);
            else Reads(tables[0], shared, NvState.Resolved);

            if (plugin && (claimed || !registered))
            {
                // the plugin runs a table with its own pinmame folder from that folder, whatever else there is
                Reads(tables[1], ownNv, NvState.Resolved);
                Reads(tables[2], freshNv, NvState.NotCreatedYet);
            }
            else if (plugin)
            {
                // as before this change: outside VPX's table folders, with a registered VPinMAME as well, both folders
                // are candidates until a game shows which one it is
                Assert.Equal(NvState.Ambiguous, tables[1].NvState);
                Assert.Contains(Path.Combine(ownNv, "afm_113b.nv"), tables[1].NvCandidates);
                Assert.Contains(Path.Combine(shared!, "afm_113b.nv"), tables[1].NvCandidates);
            }
            else
            {
                // without the plugin a table's own pinmame folder means nothing to VPX: the registered folder, as ever
                Assert.Contains(Path.Combine(shared!, "afm_113b.nv"), tables[1].NvCandidates);
                Reads(tables[2], shared, NvState.Resolved);
            }
        }
    }

    /// <summary>
    /// What a watched game showed about a table goes with the table when its folder is renamed or it gets a folder of
    /// its own, and a remembered place whose folder is gone is found again instead of trusted.
    /// </summary>
    [Fact]
    public void What_PinBot_learned_about_a_table_follows_it_to_a_new_place()
    {
        var before = Environment.GetEnvironmentVariable("PINBOT_HOME");
        Environment.SetEnvironmentVariable("PINBOT_HOME", TestData.TempDir());
        try
        {
            var pc = new Pc();
            var none = new PinMameRegistration(null);
            pc.WriteIni(Path.Combine(pc.AppData, "VPinballX", "10.9"), "PinMAMEPath = ");
            var setup = VpxSetups.Resolve(new VpxLaunch(pc.Exe), V109, none, pc.AppData);
            var oldTables = Path.Combine(pc.Root, "Tables 10.9 old");
            var inst = new Installations([], [pc.Tables109], [], [], SetupList: [setup], Registration: none);

            // learned where the tables were: one with its own pinmame folder, one using a shared folder
            var shared = Directory.CreateDirectory(Path.Combine(pc.Root, "Shared", "nvram")).FullName;
            var state = LocalState.Update(s =>
            {
                s.Observed[Path.Combine(oldTables, "AFM", "AFM.vpx")] = new("afm_113b", Path.Combine(oldTables, "AFM", "pinmame", "nvram", "afm_113b.nv"), DateTime.UtcNow);
                s.Observed[Path.Combine(oldTables, "Loose.vpx")] = new("afm_113b", Path.Combine(shared, "afm_113b.nv"), DateTime.UtcNow);
                s.Observed[Path.Combine(oldTables, "Other", "Other.vpx")] = new("mm_109c", Path.Combine(shared, "mm_109c.nv"), DateTime.UtcNow);
            });

            // the folder was renamed, and the loose table got a folder of its own
            var afm = pc.Table(pc.Tables109, "AFM");
            Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(afm)!, "pinmame", "roms"));
            var afmNv = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(afm)!, "pinmame", "nvram")).FullName;
            File.Copy(Path.Combine(TestData.FixtureDir, "afm_113b.nv"), Path.Combine(afmNv, "afm_113b.nv"));
            var loose = pc.Table(pc.Tables109, "Loose");
            var other = pc.Table(pc.Tables109, "Other"); // same name, but its script names another ROM than was learned

            var a = Inventory.Describe(afm, inst, TestData.Maps, state);
            Assert.Equal((RomSource.Observed, Path.Combine(afmNv, "afm_113b.nv"), NvState.Resolved), (a.RomSource, a.NvPath, a.NvState));
            var b = Inventory.Describe(loose, inst, TestData.Maps, state);
            Assert.Equal((RomSource.Observed, Path.Combine(shared, "afm_113b.nv")), (b.RomSource, b.NvPath)); // the shared file stayed where it is
            Assert.Equal(RomSource.Script, Inventory.Describe(other, inst, TestData.Maps, state).RomSource);

            var saved = LocalState.Load().Observed;
            Assert.Equal(new[] { afm, loose, Path.Combine(oldTables, "Other", "Other.vpx") }.Order(StringComparer.OrdinalIgnoreCase), saved.Keys.Order(StringComparer.OrdinalIgnoreCase));
            Assert.Equal(Path.Combine(afmNv, "afm_113b.nv"), saved[afm].NvPath);

            // a table on a drive that is unplugged has not moved: a file of the same name elsewhere takes nothing from it
            var offline = Enumerable.Range('D', 22).Select(c => $"{(char)c}:\\").First(d => !Directory.Exists(d));
            state.Observed[Path.Combine(offline, "Tables", "Away.vpx")] = new("afm_113b", Path.Combine(shared, "afm_113b.nv"), DateTime.UtcNow);
            var away = pc.Table(pc.Tables109, "Away");
            Assert.Equal(RomSource.Script, Inventory.Describe(away, inst, TestData.Maps, state).RomSource);
            Assert.True(state.Observed.ContainsKey(Path.Combine(offline, "Tables", "Away.vpx")));
            // a file whose script can't be read (no ROM named) takes nothing by its name alone
            state.Observed[Path.Combine(oldTables, "Blank.vpx")] = new("afm_113b", Path.Combine(shared, "afm_113b.nv"), DateTime.UtcNow);
            var blankDir = Directory.CreateDirectory(Path.Combine(pc.Tables109, "Blank")).FullName;
            File.WriteAllText(Path.Combine(blankDir, "Blank.vpx"), "");
            Inventory.Describe(Path.Combine(blankDir, "Blank.vpx"), inst, TestData.Maps, state);
            Assert.True(state.Observed.ContainsKey(Path.Combine(oldTables, "Blank.vpx")));
            // two files of the same name where one was learned and is gone: only one of them can take it
            var twinA = pc.Table(Directory.CreateDirectory(Path.Combine(pc.Tables109, "A")).FullName, "Dup");
            var twinB = pc.Table(Directory.CreateDirectory(Path.Combine(pc.Tables109, "B")).FullName, "Dup");
            state.Observed[Path.Combine(oldTables, "Dup.vpx")] = new("afm_113b", Path.Combine(shared, "afm_113b.nv"), DateTime.UtcNow);
            Assert.Equal(RomSource.Observed, Inventory.Describe(twinA, inst, TestData.Maps, state).RomSource);
            Assert.Equal(RomSource.Script, Inventory.Describe(twinB, inst, TestData.Maps, state).RomSource);

            // a table whose old file is still there did not move: nothing is taken from it
            var kept = pc.Table(Directory.CreateDirectory(Path.Combine(pc.Root, "Kept")).FullName, "Twin");
            state.Observed[kept] = new("afm_113b", Path.Combine(shared, "afm_113b.nv"), DateTime.UtcNow);
            Inventory.Describe(pc.Table(pc.Tables109, "Twin"), inst, TestData.Maps, state);
            Assert.True(state.Observed.ContainsKey(kept));

            // a remembered place whose folder is gone is worked out again; the ROM that was seen stays
            state.Observed[afm] = state.Observed[afm] with { NvPath = Path.Combine(pc.Root, "gone", "nvram", "afm_113b.nv") };
            var again = Inventory.Describe(afm, inst, TestData.Maps, state);
            Assert.Equal((RomSource.Observed, Path.Combine(afmNv, "afm_113b.nv"), NvState.Resolved), (again.RomSource, again.NvPath, again.NvState));

            // a game also watches the folder it wrote to the last time, next to what the setup says
            state.Observed[loose] = state.Observed[loose] with { NvPath = Path.Combine(shared, "afm_113b.nv") };
            Assert.Equal([afmNv, shared], SessionWatcher.WithRemembered([afmNv], loose, state));
            Assert.Equal([shared], SessionWatcher.WithRemembered([shared], loose, state));
            Assert.Equal([afmNv], SessionWatcher.WithRemembered([afmNv], null, state));
        }
        finally { Environment.SetEnvironmentVariable("PINBOT_HOME", before); }
    }

    /// <summary>
    /// One VPX 10.9 (settings by -PrefPath, nothing registered) and a library laid out every way at once: tables loose
    /// in one folder with a shared PinMAME folder, one with its own pinmame folder among them, tables grouped in
    /// subfolders, in a second table folder, all in folders with spaces and letters outside plain ASCII.
    /// </summary>
    [Fact]
    public void Tables_are_found_and_read_however_the_folders_are_laid_out()
    {
        var pc = new Pc();
        var none = new PinMameRegistration(null);
        var pinmame = Directory.CreateDirectory(Path.Combine(pc.Root, "Flipper Kästen ö", "PinMAME")).FullName;
        var sharedNv = Directory.CreateDirectory(Path.Combine(pinmame, "nvram")).FullName;
        File.Copy(Path.Combine(TestData.FixtureDir, "afm_113b.nv"), Path.Combine(sharedNv, "afm_113b.nv"));
        var flat = Directory.CreateDirectory(Path.Combine(pc.Root, "Tische für alle")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(pc.Root, "second drive", "More tables")).FullName;
        var prefs = Directory.CreateDirectory(Path.Combine(pc.Root, "Präferenzen 10.9")).FullName;
        File.WriteAllText(Path.Combine(prefs, "VPinballX.ini"),
            $"[Frontend]\r\nTableFolders = {flat};{second}\r\n\r\n[Plugin.PinMAME]\r\nEnable = \r\nPinMAMEPath = {pinmame}\r\n");
        var setup = VpxSetups.Resolve(VpxLaunch.FromCommandLine($"\"{pc.Exe}\" -PrefPath \"{prefs}\" -play \"Flat.vpx\"")!, V109, none, pc.AppData);
        Assert.True(setup.Certain, setup.Problem);
        Assert.Equal([flat, second], setup.TableDirs);

        static string Vpx(string dir, string name)
        {
            var vpx = Path.Combine(Directory.CreateDirectory(dir).FullName, name + ".vpx");
            File.WriteAllText(vpx, "");
            File.WriteAllText(Path.ChangeExtension(vpx, ".vbs"), "Const cGameName = \"afm_113b\"");
            return vpx;
        }
        var loose = Vpx(flat, "Flat");                                             // no folder of its own
        var own = Vpx(Path.Combine(flat, "Own"), "Own");                           // its own pinmame folder, among the loose ones
        Directory.CreateDirectory(Path.Combine(flat, "Own", "pinmame", "roms"));
        var ownNv = Directory.CreateDirectory(Path.Combine(flat, "Own", "pinmame", "nvram")).FullName;
        File.Copy(Path.Combine(TestData.FixtureDir, "afm_113b.nv"), Path.Combine(ownNv, "afm_113b.nv"));
        var grouped = Vpx(Path.Combine(second, "SS", "Williams", "Deep"), "Deep"); // three folders down
        var deeper = Vpx(Path.Combine(second, "a", "b", "c", "d"), "Deeper");      // further than the search goes
        var elsewhere = Vpx(Path.Combine(pc.Root, "nothing names this"), "Elsewhere");

        var inst = new Installations([], setup.TableDirs, [], [], SetupList: [setup], Registration: none);
        var state = new LocalState();
        var tables = Inventory.Build(inst, TestData.Maps, state);
        Assert.Equal(new[] { loose, own, grouped }.Order(), tables.Select(t => t.TablePath).Order());
        TableInfo T(string path) => tables.Single(t => t.TablePath == path);
        foreach (var t in tables) Assert.True(t.Eligible, $"{t.Name}: {t.Problem}"); // competitions included
        Assert.Equal(Path.Combine(sharedNv, "afm_113b.nv"), T(loose).NvPath);
        Assert.Equal(Path.Combine(sharedNv, "afm_113b.nv"), T(grouped).NvPath);
        Assert.Equal(Path.Combine(ownNv, "afm_113b.nv"), T(own).NvPath);
        Assert.Equal([sharedNv], SessionWatcher.SessionDirs(setup, loose, inst, tables, [], inst.AllNvramDirs));
        Assert.Equal([ownNv], SessionWatcher.SessionDirs(setup, own, inst, tables, [], inst.AllNvramDirs));
        var now = DateTime.UtcNow;
        Assert.Null(SessionWatcher.TargetProblem(new("7", "afm_113b", T(own).NvPath!, "Own", now, now.AddDays(1)), tables, inst));

        // a table the search does not reach, or in a folder nothing names, is known from the first game watched on it
        // (and stays known after a restart); one on a drive that is not there is left out until it is back
        var absent = Enumerable.Range('D', 22).Select(c => $"{(char)c}:\\").First(d => !Directory.Exists(d));
        foreach (var played in new[] { deeper, elsewhere, Path.Combine(absent, "Tables", "Away.vpx") })
            state.Observed[played] = new("afm_113b", Path.Combine(sharedNv, "afm_113b.nv"), now);
        tables = Inventory.Build(inst, TestData.Maps, state);
        Assert.Equal(new[] { loose, own, grouped, deeper, elsewhere }.Order(), tables.Select(t => t.TablePath).Order());
        Assert.True(T(deeper).Eligible && T(elsewhere).Eligible);
    }

    /// <summary>Two VPX 10.9 installs, each with its own settings, table folder and PinMAME folder, and the same table in both.</summary>
    [Fact]
    public void Two_109_installs_side_by_side_each_keep_their_own_scores_for_the_same_ROM()
    {
        var pc = new Pc();
        (VpxSetup Setup, string Table, string Nv) Install(string name)
        {
            var root = Path.Combine(pc.Root, name);
            var tables = Directory.CreateDirectory(Path.Combine(root, "Tables")).FullName;
            var nv = Directory.CreateDirectory(Path.Combine(root, "PinMAME", "nvram")).FullName;
            var prefs = Directory.CreateDirectory(Path.Combine(root, "prefs")).FullName;
            File.WriteAllText(Path.Combine(prefs, "VPinballX.ini"), $"[Frontend]\r\nTableFolders = {tables}\r\n[Plugin.PinMAME]\r\nPinMAMEPath = {Path.Combine(root, "PinMAME")}\r\n");
            var setup = VpxSetups.Resolve(new VpxLaunch(Path.Combine(root, "VPinballX_BGFX64.exe"), PrefPath: prefs), V109, new PinMameRegistration(null), pc.AppData);
            return (setup, pc.Table(tables, "AFM", nv), nv);
        }
        var (a, b) = (Install("VPX A"), Install("VPX B"));
        var inst = new Installations([], [.. a.Setup.TableDirs, .. b.Setup.TableDirs], [], [], SetupList: [a.Setup, b.Setup], Registration: new PinMameRegistration(null));
        var tables = Inventory.Build(inst, TestData.Maps, new LocalState());
        Assert.Equal(2, tables.Count);
        Assert.True(tables.All(t => t.Eligible));
        foreach (var x in new[] { a, b })
        {
            Assert.Equal(Path.Combine(x.Nv, "afm_113b.nv"), tables.Single(t => t.TablePath == x.Table).NvPath);
            Assert.Equal([x.Nv], SessionWatcher.SessionDirs(x.Setup, x.Table, inst, tables, [], inst.AllNvramDirs));
        }
        // one table to the server, and its competition prepares the file of each install
        Assert.Single(Sync.AgentSync.Inventory(tables));
        var now = DateTime.UtcNow;
        var comps = Sync.AgentSync.Map([new Contracts.AgentCompetition(5, "afm", "Attack from Mars", ["afm_113b"], now, now.AddDays(1), "running")], tables);
        Assert.Equal(new[] { Path.Combine(a.Nv, "afm_113b.nv"), Path.Combine(b.Nv, "afm_113b.nv") }.Order(), comps.Select(c => c.NvPath).Order());
        foreach (var c in comps) Assert.Null(SessionWatcher.TargetProblem(c, tables, inst));
    }

    [Fact]
    public void A_session_watches_its_own_setups_folder_and_falls_back_to_all_when_unknown()
    {
        var (pc, inst, outside, inside) = Cabinet(p => $"PinMAMEPath = {p.PinMame109}");
        var setup = inst.Setups[0];
        var own = pc.Table(pc.Tables109, "Own");
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(own)!, "pinmame", "roms"));
        var ownNv = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(own)!, "pinmame", "nvram")).FullName;
        var tables = new[] { outside, inside, own }.Select(t => Inventory.Describe(t, inst, TestData.Maps, new LocalState())).ToList();
        IReadOnlyList<string> registered = [pc.RegisteredNvram], all = [pc.RegisteredNvram, Path.Combine(pc.PinMame109, "nvram")];

        Assert.Equal([Path.Combine(pc.PinMame109, "nvram")], SessionWatcher.SessionDirs(setup, inside, inst, tables, registered, all));
        Assert.Equal([ownNv], SessionWatcher.SessionDirs(setup, own, inst, tables, registered, all));
        // started on the wheel: the setup's folder and its tables' own folders, never the registered one
        Assert.Equal([Path.Combine(pc.PinMame109, "nvram"), ownNv], SessionWatcher.SessionDirs(setup, null, inst, tables, registered, all));
        // a VPX with its plugin turned off: the registered folders
        Assert.Equal(registered, SessionWatcher.SessionDirs(setup with { UsesPlugin = false, NvramDir = pc.RegisteredNvram }, null, inst, tables, registered, all));
        // unknown: everything
        Assert.Equal(all, SessionWatcher.SessionDirs(null, null, inst, tables, registered, all));
        Assert.Equal(all, SessionWatcher.SessionDirs(setup with { Problem = "?" }, null, inst, tables, registered, all));
    }

    [Fact]
    public void A_competition_file_is_prepared_only_while_its_folder_is_certain()
    {
        var (pc, inst, outside, inside) = Cabinet(p => $"PinMAMEPath = {p.PinMame109}");
        var real = Path.Combine(pc.PinMame109, "nvram");
        var tables = new[] { outside, inside }.Select(t => Inventory.Describe(t, inst, TestData.Maps, new LocalState())).ToList();
        var now = DateTime.UtcNow;
        LocalCompetition Comp(string nv) => new("7", "afm_113b", nv, "AFM", now, now.AddDays(1));

        Assert.Null(SessionWatcher.TargetProblem(Comp(Path.Combine(real, "afm_113b.nv")), tables, inst));
        Assert.Null(SessionWatcher.TargetProblem(Comp(Path.Combine(pc.RegisteredNvram, "afm_113b.nv")), tables, inst));
        Assert.NotNull(SessionWatcher.TargetProblem(Comp(Path.Combine(pc.Root, "elsewhere", "afm_113b.nv")), tables, inst));

        // the 10.9 settings now point elsewhere: the file the competition was mapped to is no longer this table's
        var moved = Path.Combine(pc.Root, "PinMAME moved");
        File.WriteAllText(Path.Combine(pc.Prefs, "VPinballX.ini"), $"[Frontend]\r\nTableFolders = {pc.Tables109}\r\n[Plugin.PinMAME]\r\nPinMAMEPath = {moved}\r\n");
        var refreshed = inst with { SetupList = [pc.Resolve(pc.Wheel)] };
        Assert.Contains("now uses", SessionWatcher.TargetProblem(Comp(Path.Combine(real, "afm_113b.nv")), tables, refreshed));
        // or can't be told at all
        File.WriteAllText(Path.Combine(pc.Prefs, "VPinballX.ini"), $"[Frontend]\r\nTableFolders = {pc.Tables109}\r\n[Plugin.PinMAME]\r\nPinMAMEPath = rel\r\n");
        refreshed = inst with { SetupList = [pc.Resolve(pc.Wheel)] };
        Assert.Contains("for certain", SessionWatcher.TargetProblem(Comp(Path.Combine(real, "afm_113b.nv")), tables, refreshed));
    }

    [Fact]
    public void Copies_of_a_table_in_both_installs_are_one_table_to_the_server_and_its_competition_covers_both_files()
    {
        var (pc, inst, outside, inside) = Cabinet(p => $"PinMAMEPath = {p.PinMame109}");
        var tables = new[] { inside, outside }.Select(t => Inventory.Describe(t, inst, TestData.Maps, new LocalState())).ToList();
        Assert.True(tables.All(t => t.Eligible));

        var row = Assert.Single(Sync.AgentSync.Inventory(tables));
        Assert.Equal(("AFM", "afm_113b", true), (row.Table, row.RomId, row.Eligible));
        Assert.Single(Sync.AgentSync.Files(tables));

        var now = DateTime.UtcNow;
        var comps = Sync.AgentSync.Map([new Contracts.AgentCompetition(5, "afm", "Attack from Mars", ["afm_113b"], now, now.AddDays(1), "running")], tables);
        Assert.Equal(
            new[] { Path.Combine(pc.RegisteredNvram, "afm_113b.nv"), Path.Combine(pc.PinMame109, "nvram", "afm_113b.nv") }.Order(),
            comps.Select(c => c.NvPath).Order());
    }

    [Fact]
    public void The_shared_row_is_eligible_when_any_copy_is_and_describes_the_copy_outside_VPXs_folders()
    {
        var (pc, inst, outside, inside) = Cabinet(p => $"PinMAMEPath = {p.PinMame109}");
        File.Delete(Path.Combine(pc.PinMame109, "nvram", "afm_113b.nv")); // never played on 10.9 yet
        var tables = new[] { inside, outside }.Select(t => Inventory.Describe(t, inst, TestData.Maps, new LocalState())).ToList();
        Assert.False(tables[0].Eligible);

        Assert.True(Assert.Single(Sync.AgentSync.Inventory(tables)).Eligible);
        var shared = Assert.Single(Inventory.SharedByName(tables));
        Assert.Equal(outside, shared[0].TablePath); // the copy outside VPX's own folders: views and fixes go there
    }

    [Fact]
    public void A_table_without_a_rom_counts_only_outside_the_109_folders()
    {
        var (pc, inst, _, _) = Cabinet(p => $"PinMAMEPath = {p.PinMame109}");
        string NoRom(string folder, string name)
        {
            var vpx = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, name)).FullName, name + ".vpx");
            File.WriteAllText(vpx, "");
            File.WriteAllText(Path.ChangeExtension(vpx, ".vbs"), "Sub Table1_Init : End Sub");
            return vpx;
        }
        var placeholder = Inventory.Describe(NoRom(pc.Tables109, "Pinball FX - Medieval Madness"), inst, TestData.Maps, new LocalState());
        var em = Inventory.Describe(NoRom(Path.Combine(pc.Root, "VisualPinball", "Tables"), "Some EM"), inst, TestData.Maps, new LocalState());
        Assert.True(placeholder.InVpxSetupFolder);
        Assert.Equal(["Some EM"], Sync.AgentSync.Files([placeholder, em]).Select(f => f.Table));
    }

    [Fact]
    public void The_coordinator_leaves_a_refused_target_untouched_and_prepares_it_once_allowed()
    {
        var nvDir = TestData.TempDir();
        var nv = Path.Combine(nvDir, "afm_113b.nv");
        var original = TestData.Nv("afm_113b");
        File.WriteAllBytes(nv, original);
        var now = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        var comps = new List<LocalCompetition> { new("9", "afm_113b", nv, "AFM", now, now.AddDays(1)) };
        string? refuse = "folder not certain";
        var c = new NvramCoordinator(TestData.TempDir(), TestData.Maps, _ => true, () => now) { TargetCheck = _ => refuse };

        c.Tick(comps);
        Assert.Empty(c.LoadEntries());
        Assert.Equal(original, File.ReadAllBytes(nv));

        refuse = null;
        c.Tick(comps);
        Assert.Equal(CompState.Ready, Assert.Single(c.LoadEntries()).State);
        Assert.NotEqual(original, File.ReadAllBytes(nv));
    }
}
