using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace PinBot.Controls.Tests
{
    public class SettingsTests
    {
        static void Same(object want, object got, string what) => Assert.True(Equals(want, got), $"{what}\n  expected: {want}\n  got:      {got}");

        static IniFile Ini(string text, out string path)
        {
            path = Path.Combine(Path.GetTempPath(), "pinbot-controls-" + Guid.NewGuid().ToString("N") + ".ini");
            File.WriteAllText(path, text, new UTF8Encoding(false));
            return IniFile.Load(path);
        }
        static IniFile Ini(string text) { var i = Ini(text, out var p); File.Delete(p); return i; }
        static string Map(IniFile i, string id) => i.Get("Input", "Mapping." + id);

        [Fact]
        public void What_was_pressed_pulled_and_pushed_goes_into_VPX_settings_and_nothing_else_changes()
        {
            const string Sample = "; mine\r\n[Player]\r\nBGSet = 1\r\n\r\n[Input]\r\nNudgeSensorCount = 2\r\nPlungerSensorCount = 2\r\nMapping.LeftFlipper = Key;225\r\nMapping.LeftStagedFlipper = \r\n"
                + "Mapping.CenterNudge = \r\nMapping.Lockbar = \r\nMapping.GenTournament = Key;226 & Key;30\r\nMapping.Plunger0.Position = Pin;514;P;0.000000;1.000000;1.000000\r\nMapping.Plunger0.Velocity = \r\n"
                + "Mapping.Nudge0.Type = 2\r\nMapping.Nudge0.Strength = 1.4\r\nMapping.Nudge0.CabWeight = 113.0\r\nMapping.Nudge0.VelX = \r\nMapping.Nudge0.AccX = Pin;512;A;0.000000;9.806650;1.000000\r\n"
                + "Mapping.Nudge0.AccY = Pin;513;A;0.000000;9.806650;1.000000\r\nMapping.Plunger1.Position = Xbox;516;P;0.000000;1.000000;1.000000\r\nMapping.Nudge1.Type = 0\r\nMapping.Nudge1.X = Xbox;512;P;0;1;1\r\n\r\n[Editor]\r\nName = \u00e9\r\n";

            // nothing chosen, nothing changed
            string path;
            var ini = Ini(Sample, out path);
            new Choices().Apply(ini);
            ini.Save(path);
            Same(Sample, File.ReadAllText(path), "an untouched file stays as it was");
            File.WriteAllBytes(path, new byte[] { (byte)'[', 0xE9, (byte)']' });
            bool refused = false;
            try { IniFile.Load(path); } catch (DecoderFallbackException) { refused = true; }
            Same(true, refused, "a file in another encoding is refused");
            File.Delete(path);

            // Space becomes the lockbar button: VPX's default for "nudge forward" must not fire too
            var c = new Choices();
            c.Buttons["Lockbar"] = "Key;44";
            ini = Ini(Sample);
            var lost = c.Apply(ini);
            Same("Key;44", Map(ini, "Lockbar"), "lockbar");
            Same(Choices.Nothing, Map(ini, "CenterNudge"), "nudge forward gives Space up");
            Same("CenterNudge", string.Join(",", lost), "only that one lost its key");
            Same("Key;226 & Key;30", Map(ini, "GenTournament"), "two keys together stay");

            // a key moves between actions, and one of several buttons is taken away
            c = new Choices();
            c.Buttons["Start"] = "Key;34";
            ini = Ini("[Input]\r\nMapping.Credit1 = Key;34 | Pin;3\r\n");
            c.Apply(ini);
            Same("Pin;3", Map(ini, "Credit1"), "the other button of the coin slot stays");
            Same("Key;34", Map(ini, "Start"), "start");

            // flippers: the second stage follows, or keeps its own switch
            c = new Choices();
            c.Buttons["LeftFlipper"] = "Pin;5";
            ini = Ini(Sample);
            c.Apply(ini);
            Same("Key;225 | Pin;5", Map(ini, "LeftStagedFlipper"), "second stage follows");
            Same("1", ini.Get("Input", "Device.Pin.NoAutoLayout"), "VPX does not offer its own layout over it");
            ini = Ini("[Input]\r\nMapping.LeftStagedFlipper = Pin;9\r\n");
            c.Apply(ini);
            Same("Pin;9", Map(ini, "LeftStagedFlipper"), "a second stage of its own stays");
            c = new Choices();
            c.Buttons["LeftFlipper"] = "Key;225"; c.Buttons["RightFlipper"] = "Key;229";
            ini = Ini("[Input]\r\n");
            Same(0, c.Apply(ini).Count, "the default flippers take nothing away");
            Same("Key;225", Map(ini, "LeftStagedFlipper"), "second stage with the default key");
            c = new Choices();
            c.Buttons["LeftStagedFlipper"] = "Key;4";
            ini = Ini("[Input]\r\n");
            Same(0, c.Apply(ini).Count, "only a second stage");
            Same(null, Map(ini, "LeftFlipper"), "leaves the flipper alone");

            // plunger and nudge: the same board's are replaced and keep their strength, the gamepad's move down
            c = new Choices { Plunger = new AxisUse { Device = "Pin", Axis = 2, Scale = -1.25f }, Kind = NudgeKind.Cabinet,
                NudgeX = new AxisUse { Device = "Pin", Axis = 1, Scale = -9.80665f }, NudgeY = new AxisUse { Device = "Pin", Axis = 0, Scale = 9.80665f } };
            ini = Ini(Sample);
            c.Apply(ini);
            Same("Pin;514;P;0.000000;-1.250000;1.000000", Map(ini, "Plunger0.Position"), "plunger");
            Same("Xbox;516;P;0.000000;1.000000;1.000000", Map(ini, "Plunger1.Position"), "the gamepad's plunger stays");
            Same("Pin;513;A;0.000000;-9.806650;1.000000", Map(ini, "Nudge0.AccX"), "nudge X");
            Same("1.4", Map(ini, "Nudge0.Strength"), "the strength stays");
            Same("0|Xbox;512;P;0;1;1", Map(ini, "Nudge1.Type") + "|" + Map(ini, "Nudge1.X"), "the gamepad's nudge stays");
            Same("2,2", ini.Get("Input", "NudgeSensorCount") + "," + ini.Get("Input", "PlungerSensorCount"), "counts");
            var once = Ini(Sample); c.Apply(once); var twice = Ini(Sample); c.Apply(twice); c.Apply(twice);
            Same(string.Join("|", once.Keys("Input").Select(k => k + once.Get("Input", k))), string.Join("|", twice.Keys("Input").Select(k => k + twice.Get("Input", k))), "a second time changes nothing");
            // a new board goes first, and the kinds don't mix
            c = new Choices { NudgeX = new AxisUse { Device = "New", Axis = 0 }, NudgeY = new AxisUse { Device = "New", Axis = 1 }, Kind = NudgeKind.Intent };
            ini = Ini(Sample);
            c.Apply(ini);
            Same("3|1|New;512;A;0.000000;1.000000;1.000000||", ini.Get("Input", "NudgeSensorCount") + "|" + Map(ini, "Nudge0.Type") + "|" + Map(ini, "Nudge0.AccX") + "|" + Map(ini, "Nudge0.Strength") + "|" + Map(ini, "Nudge0.X"), "a new board first");
            Same("Pin;512;A;0.000000;9.806650;1.000000|1.4", Map(ini, "Nudge1.AccX") + "|" + Map(ini, "Nudge1.Strength"), "the old board second");
            Same("0|Xbox;512;P;0;1;1|", Map(ini, "Nudge2.Type") + "|" + Map(ini, "Nudge2.X") + "|" + (Map(ini, "Nudge2.AccX") ?? ""), "the gamepad third");

            // a button the person had given to nudge: it says so, and does both when asked to. A default key still moves
            const string Magna = "[Player]\r\nNudgeStrength = 0.020000\r\nKeyboardNudgeStrength = 0\r\n[Input]\r\nNudgeSensorCount = 1\r\nMapping.Nudge0.Type = 2\r\nMapping.Nudge0.AccX = Pin;512;A;0;1;1\r\nMapping.LeftNudge = Key;29 | Pin;10\r\nMapping.LeftMagna = Key;224\r\n";
            c = new Choices();
            c.Buttons["LeftMagna"] = "Pin;10"; c.Buttons["Lockbar"] = "Key;44";
            ini = Ini(Magna);
            c.Apply(ini);
            Same("LeftNudge=Pin;10", string.Join(",", c.Taken.Select(t => t.Key + "=" + t.Value)), "only the button given by hand is asked about");
            Same("Key;29", Map(ini, "LeftNudge"), "taken away");
            Same("0.020000|0", ini.Get("Player", "NudgeStrength") + "|" + ini.Get("Player", "KeyboardNudgeStrength"), "no nudge set up, no strength changed");
            c.KeepBoth = true;
            ini = Ini(Magna);
            Same("CenterNudge", string.Join(",", c.Apply(ini)), "both jobs: only the default key moves");
            Same("Key;29 | Pin;10|Key;224 | Pin;10|" + Choices.Nothing, Map(ini, "LeftNudge") + "|" + Map(ini, "LeftMagna") + "|" + Map(ini, "CenterNudge"), "both jobs");
            Same(0, c.Taken.Count, "nothing left to ask");

            // a controller's button replaces the one before it, and the keyboard key stays (a friend's cabinet lost its keys, 2026-12-27)
            const string Cab = "[Input]\r\nMapping.LeftNudge = Key;29 | Pin;10\r\nMapping.LeftFlipper = Key;225 | Pin;4\r\nMapping.LeftStagedFlipper = Key;225 | Pin;4\r\nMapping.Start = Key;30 | Pin;7\r\nMapping.ExitGame = \r\nMapping.ExtraBall = " + Choices.Nothing + "\r\n";
            c = new Choices();
            c.Buttons["Start"] = "Pin;7"; c.Buttons["LeftFlipper"] = "Pin;4";
            ini = Ini(Cab);
            Same(0, c.Apply(ini).Count, "the same buttons again take nothing away");
            Same("Key;29 | Pin;10,Key;225 | Pin;4,Key;225 | Pin;4,Key;30 | Pin;7,", string.Join(",", new[] { "LeftNudge", "LeftFlipper", "LeftStagedFlipper", "Start", "ExitGame" }.Select(id => Map(ini, id))), "and change nothing");
            c = new Choices();
            c.Buttons["Start"] = "Pin;8"; c.Buttons["ExitGame"] = "Pin;0"; c.Buttons["ExtraBall"] = "Pin;1"; c.Buttons["Credit1"] = "Key;30";
            ini = Ini(Cab);
            c.Apply(ini);
            Same("Pin;8,Key;41 | Pin;0,Pin;1,Key;30", string.Join(",", new[] { "Start", "ExitGame", "ExtraBall", "Credit1" }.Select(id => Map(ini, id))), "a key with a new job goes, VPX's default key stays, no key stays none");
            c = new Choices { KeepBoth = true };
            c.Buttons["Credit1"] = "Key;5"; c.Buttons["Start"] = "Pin;8";
            ini = Ini("[Input]\r\nMapping.Start = Key;5 | Pin;7\r\n");
            c.Apply(ini);
            Same("Pin;8", Map(ini, "Start"), "a key given to another action goes, also when buttons keep both jobs");

            // a second stage with a switch of its own is asked about; one that only follows its flipper is not
            c = new Choices();
            c.Buttons["LeftMagna"] = "Pin;9";
            c.Apply(Ini("[Input]\r\nMapping.LeftFlipper = Pin;5\r\nMapping.LeftStagedFlipper = Pin;9\r\n"));
            Same("LeftStagedFlipper", string.Join(",", c.Taken.Where(t => !Choices.Follows(t.Key, c.Taken.Select(o => o.Key))).Select(t => t.Key)), "its own switch");
            c.Apply(Ini("[Input]\r\nMapping.LeftFlipper = Pin;9\r\nMapping.LeftStagedFlipper = Pin;9\r\n"));
            Same("LeftFlipper", string.Join(",", c.Taken.Where(t => !Choices.Follows(t.Key, c.Taken.Select(o => o.Key))).Select(t => t.Key)), "the flipper's");

            // nudge buttons: strengths that hide a nudge are put right, others stay; a sensor goes only when buttons were chosen instead of it
            c = new Choices { NoSensor = true };
            c.Buttons["LeftNudge"] = "Pin;10";
            var strong = Ini(Magna);
            c.Apply(strong);
            Same("1.000000|1.000000|0||True", strong.Get("Player", "NudgeStrength") + "|" + strong.Get("Player", "KeyboardNudgeStrength") + "|" + strong.Get("Input", "NudgeSensorCount") + "|" + Map(strong, "Nudge0.AccX") + "|" + c.SensorOff, "buttons only");
            Same("NudgeStrength,KeyboardNudgeStrength", string.Join(",", c.Raised), "what was raised");
            Same("", string.Join(",", new Choices().Raised), "nothing raised");
            Ini(Magna, out path);
            var backup = VpxPlaces.Backup(path, c.Raised);
            var later = Ini("[Player]\r\nNudgeStrength = 1.5\r\nKeyboardNudgeStrength = 1\r\n[Input]\r\n");
            VpxPlaces.RestoreControls(later, IniFile.Load(backup));
            Same("1.5|0", later.Get("Player", "NudgeStrength") + "|" + later.Get("Player", "KeyboardNudgeStrength"), "undo leaves what was changed since");
            later = Ini("[Player]\r\nNudgeStrength = 1\r\n[Input]\r\n");
            VpxPlaces.RestoreControls(later, Ini(Magna));
            Same("1", later.Get("Player", "NudgeStrength"), "undo leaves what this never raised");
            VpxPlaces.RestoreControls(strong, IniFile.Load(backup));
            File.Delete(path); File.Delete(backup);
            Same("0.020000|0|1|Pin;512;A;0;1;1", strong.Get("Player", "NudgeStrength") + "|" + strong.Get("Player", "KeyboardNudgeStrength") + "|" + strong.Get("Input", "NudgeSensorCount") + "|" + Map(strong, "Nudge0.AccX"), "undo");
            const string Own = "[Player]\r\nNudgeStrength = 0\r\nKeyboardNudgeStrength = 2.0\r\n[Input]\r\nNudgeSensorCount = 1\r\n";
            c.NoSensor = false;
            ini = Ini(Own);
            c.Apply(ini);
            Same("0|2.0|1|False", ini.Get("Player", "NudgeStrength") + "|" + ini.Get("Player", "KeyboardNudgeStrength") + "|" + ini.Get("Input", "NudgeSensorCount") + "|" + c.SensorOff, "what somebody chose stays");
            ini = Ini("[Input]\r\n");
            c.Apply(ini);
            Same(null, ini.Get("Player", "NudgeStrength"), "VPX's own values need no line");

            // finding axes. 0: still, 1: pushed right, 2: plunger, 3: a trigger at -1
            var quiet = Enumerable.Range(0, 50).Select(i => new[] { 0f, 0.004f * (i % 3 - 1), 0.01f, -1f }).ToList();
            var rest = Detect.Rest(quiet);
            var noise = Detect.Noise(quiet, rest);
            Func<int, bool> any = a => true;
            Same(null, Detect.Push(quiet, rest, noise, any), "no push, no axis");
            Same(null, Detect.Plunger(quiet, rest, any), "no pull, no axis");
            var push = Enumerable.Range(0, 100).Select(i => new[] { 0.03f, i < 10 ? 0f : i < 15 ? 0.2f : i < 25 ? -0.35f : 0.1f, 0.01f, -1f }).ToList();
            var hit = Detect.Push(push, rest, noise, any);
            Same("1,1", hit.Index + "," + hit.Sign, "the first jolt gives the direction, not the bigger swing back");
            Same("0", Detect.Push(push, rest, noise, a => a != 1).Index.ToString(), "without that axis");
            var pull = Enumerable.Range(0, 100).Select(i => new[] { 0f, 0.05f, i < 60 ? -i / 70f : i < 65 ? 0.3f : 0.01f, -1f }).ToList();
            hit = Detect.Plunger(pull, rest, any);
            Same("2,-1", hit.Index + "," + hit.Sign, "the plunger, and that it reads backwards");
            Same(true, Math.Abs(Detect.PlungerScale(hit) * (hit.Rest + hit.Peak) - 1) < 0.001, "a full pull becomes 1");
            Same(1f, Detect.PlungerScale(new Detect.Hit { Peak = 0.97f, Rest = 0f }), "a calibrated board keeps its range");
            Same(false, Detect.NotCalibrated(new Detect.Hit { Peak = 0.97f, Rest = -0.03f }), "a calibrated board rests at 0");
            Same(true, Detect.NotCalibrated(new Detect.Hit { Peak = 1.3f, Rest = -1f }), "one that rests at the end of its range is not");

            // a plunger that rests away from 0: pulled further away it works, what VPX makes of it is worked out as VPX does
            float dead, scale;
            foreach (var p in new[] { new[] { 0.3f, 0.6f }, new[] { -0.4f, -0.5f } })
            {
                Same(true, Detect.FromRest(new Detect.Hit { Rest = p[0], Peak = p[1] }, 0.01f, out dead, out scale), "pulled away from 0");
                Func<float, float> vpx = v => (v < -dead ? (v + dead) / (1 - dead) : v > dead ? (v - dead) / (1 - dead) : 0) * scale;
                Same(0f, vpx(p[0]), "rest");
                Same(true, Math.Abs(vpx(p[0] + p[1]) - 1) < 0.001 && vpx(p[0] + p[1] / 2) > 0.4f, "halfway and all the way");
            }
            Same(true, Detect.FromRest(new Detect.Hit { Rest = 0.3f, Peak = 0.6f }, 0.3f, out dead, out scale) && dead < 0.41f, "one odd reading while it rested");
            Same(false, Detect.FromRest(new Detect.Hit { Rest = -1f, Peak = 2f }, 0, out dead, out scale), "pulled through 0");
            Same(false, Detect.FromRest(new Detect.Hit { Rest = 0.9f, Peak = -0.9f }, 0, out dead, out scale), "pulled to 0");

            Func<int, float, int, Detect.Hit> h = (i, p, s) => new Detect.Hit { Index = i, Peak = p, Sign = s };
            hit = Detect.Majority(new[] { h(1, 0.3f, -1), h(1, 0.1f, 1), h(1, 0.1f, 1) });
            Same("1,1", hit.Index + "," + hit.Sign, "two of three pushes decide the direction");
            Same(1, Detect.Majority(new[] { h(0, 0.05f, 1), h(1, 0.3f, 1), h(0, 0.05f, 1) }).Index, "the axis that felt the most");
            Same("9.80665 9.80665 -9.80665 9.80665", string.Join(" ", new[] { Detect.NudgeScale(true, true, 1), Detect.NudgeScale(true, false, -1), Detect.NudgeScale(false, true, 1), Detect.NudgeScale(false, false, 1) }.Select(v => v.ToString("0.00000", System.Globalization.CultureInfo.InvariantCulture))), "a Pinscape follows VPX's rule, others what was felt");

            // keys: scan code, extended, virtual key
            foreach (var k in new[] { new[] { 0x2A, 0, 0x10, 225 }, new[] { 0x36, 0, 0x10, 229 }, new[] { 0x1D, 1, 0x11, 228 }, new[] { 0x1C, 0, 0x0D, 40 }, new[] { 0x39, 0, 0x20, 44 }, new[] { 0x02, 0, 0x31, 30 },
                new[] { 0x06, 0, 0x35, 34 }, new[] { 0x01, 0, 0x1B, 41 }, new[] { 0x58, 0, 0x7B, 69 }, new[] { 0x4F, 1, 0x23, 77 }, new[] { 0x35, 0, 0xBF, 56 }, new[] { 0x2C, 0, 0x5A, 29 }, new[] { 0x3F, 0, 0x74, 62 },
                new[] { 0x4C, 0, 0x65, 93 }, new[] { 0x45, 1, 0x90, 83 }, new[] { 0x45, 0, 0x13, 72 }, new[] { 0x76, 0, 0x87, 115 }, new[] { 0x38, 0, 0x12, 226 }, new[] { 0x14, 0, 0x54, 23 } })
                Same(k[3], KeyCodes.FromWindows(k[0], k[1] == 1, k[2]), "key " + k[0].ToString("X") + " (" + KeyCodes.Name(k[3]) + ")");
            // Windows' calibration of a board nobody has
            const string Board = "SDLJoy_03008a5affff0000fdff000000000000_1";
            Same(@"System\CurrentControlSet\Control\MediaProperties\PrivateProperties\DirectInput\VID_2207&PID_0019\Calibration", WindowsCalibration.KeyOf("SDLJoy_03008a5a072200001900000000000000_1"), "its place");
            Same(false, WindowsCalibration.Exists("SDLJoy_board_1"), "a name without a vendor");
            var key = WindowsCalibration.KeyOf(Board);
            var copy = Path.Combine(Path.GetTempPath(), "pinbot-controls-" + Guid.NewGuid().ToString("N") + ".reg");
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key + @"\0\Type")) k.SetValue("", "");
                Same(false, WindowsCalibration.Exists(Board), "Windows numbers a board without calibrating it");
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key + @"\0\Type\Axes\2")) k.SetValue("Calibration", new byte[12]);
                Same(true, WindowsCalibration.Exists(Board), "calibrated");
                WindowsCalibration.Clear(Board, copy);
                Same(false, WindowsCalibration.Exists(Board), "cleared");
                Same(true, File.ReadAllText(copy).Contains(@"Type\Axes\2]"), "the copy has it");
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key + @"\0\Type")) Same(true, k != null, "the rest stays");
            }
            finally
            {
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(Path.GetDirectoryName(key), false);
                File.Delete(copy);
            }
            Same("F12,F24,5,0,Numpad 5,Z", string.Join(",", new[] { 69, 115, 34, 39, 93, 29 }.Select(KeyCodes.Name)), "key names");
        }
    }
}
