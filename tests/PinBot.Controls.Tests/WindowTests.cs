using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Xunit;

namespace PinBot.Controls.Tests
{
    /// <summary>Goes through the window like a person would: off screen, with a pretend board and settings of its own.</summary>
    public class WindowTests
    {
        const string Settings = "[Player]\r\nBGSet = 1\r\n[Input]\r\nNudgeSensorCount = 1\r\nPlungerSensorCount = 1\r\nMapping.LeftFlipper = Key;225\r\nMapping.Start = \r\nMapping.CenterNudge = \r\n"
            + "Mapping.Plunger0.Position = Old;514;P;0.000000;1.000000;1.000000\r\nMapping.Nudge0.Type = 2\r\nMapping.Nudge0.Strength = 1.4\r\nMapping.Nudge0.AccX = Old;512;A;0.000000;9.806650;1.000000\r\n";

        [DllImport("user32")] static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        readonly List<string> _bad = new List<string>();
        readonly float[] _axes = { 0, 0, 0, -0.1f };
        readonly Pads _pads = new Pads(new List<Pad> { new Pad { Id = "SDLJoy_board_1", Name = "Test board", Axes = 4, Buttons = 16 } });
        Wizard _w;

        T Field<T>(string name) => (T)typeof(Wizard).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_w);
        string Title => Field<Label>("_title").Text;
        string Status => Field<Label>("_status").Text;

        void Run(int ms)
        {
            var t = Stopwatch.StartNew();
            while (t.ElapsedMilliseconds < ms) { _pads.Feed((float[])_axes.Clone()); Application.DoEvents(); Thread.Sleep(3); }
        }

        void Check(bool ok, string what) { if (!ok) _bad.Add(what + " | page: " + Title + " | " + Status); }

        // a page that never comes ends the test: everything after it would fail too, slowly
        void Wait(Func<bool> there, string what)
        {
            var t = Stopwatch.StartNew();
            while (!there() && t.ElapsedMilliseconds < 20000) Run(30);
            if (!there()) throw new InvalidOperationException("never came: " + what + " | page: " + Title + " | " + Status);
        }
        void Until(string title) => Wait(() => Title.StartsWith(title), title);
        void UntilStatus(string s) => Wait(() => Status.StartsWith(s), s);

        void Click(string text)
        {
            var b = Field<FlowLayoutPanel>("_choices").Controls.OfType<Button>().Concat(new[] { Field<Button>("_skip"), Field<Button>("_back") }).FirstOrDefault(x => x.Visible && x.Text.StartsWith(text));
            if (b == null) throw new InvalidOperationException("no button: " + text + " | page: " + Title);
            b.PerformClick();
            Run(60);
        }

        void Key(int vk, int scan)
        {
            Run(300);
            PostMessage(_w.Handle, 0x100, (IntPtr)vk, (IntPtr)(1 + scan * 0x10000L));
            Run(60);
            PostMessage(_w.Handle, 0x101, (IntPtr)vk, (IntPtr)(0xC0000001L + scan * 0x10000L));
            Run(60);
        }

        void Button(int n)
        {
            Run(300);
            foreach (var down in new[] { true, false }) { _pads.Presses.Enqueue(new PadPress { Mapping = "SDLJoy_board_1;" + n, Label = "Test board, button " + (n + 1), Down = down }); Run(60); }
        }

        void Push(int axis, float first) { foreach (var v in new[] { first, first, -first * 1.5f, -first, first * 0.5f, 0f }) { _axes[axis] = v; Run(25); } }

        void Open(string ini, Func<bool> vpxIsOpen)
        {
            _w = new Wizard(_pads, ini) { StartPosition = FormStartPosition.Manual, Location = new Point(-9000, -9000), ShowInTaskbar = false, InFront = () => true, VpxIsOpen = vpxIsOpen };
            _w.Show();
            Run(100);
        }

        void InWindow(Action<string> walk)
        {
            var dir = Path.Combine(Path.GetTempPath(), "pinbot-controls-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var ini = Path.Combine(dir, "VPinballX.ini");
            File.WriteAllText(ini, Settings);
            Exception failed = null;
            // a window needs a thread of its own kind
            var thread = new Thread(() => { Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException, true); try { walk(ini); } catch (Exception ex) { failed = ex; } finally { _w?.Close(); } });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromMinutes(5)), "the window got stuck");
            Assert.Equal(new[] { ini }, Directory.GetFiles(dir, "*.new").Concat(new[] { ini })); // nothing half-written stays
            Directory.Delete(dir, true);
            Assert.True(failed == null, failed?.ToString());
            Assert.True(_bad.Count == 0, string.Join("\n", _bad));
        }

        [Fact]
        public void All_the_way_through_with_save_and_undo() => InWindow(ini =>
        {
            bool open = true;
            Open(ini, () => open);
            Click("Start");
            Until("Press your LEFT FLIPPER"); Key(0x10, 0x2A);
            Until("Press your RIGHT FLIPPER"); Button(4);
            Until("Press your START"); Key(0x0D, 0x1C); // Enter must not click anything
            Until("Press your COIN"); Button(4); UntilStatus("That is already"); Key(0x35, 0x06);
            Until("Press your LAUNCH"); Button(4); UntilStatus("That is already"); Click("Use it for both");
            Until("Press your EXIT"); Key(0x1B, 0x01);
            Until("Press your EXTRA"); Click("Skip"); Click("Back"); Until("Press your EXTRA"); Click("Skip");
            Until("Press your second button on the LEFT"); Click("Skip");
            Until("Press your second button on the RIGHT"); Click("Skip");
            Until("Press your FIRE"); Key(0x20, 0x39);
            Until("Do you have buttons inside"); Click("Yes");
            Until("Press the ENTER"); UntilStatus("Nothing has arrived"); Key(0x30, 0x0B);
            Until("Press the PLUS"); Click("Back"); Click("Back"); Click("No");
            Until("Do you have a plunger"); Click("Yes"); UntilStatus("Now");
            _axes[3] = 0.6f; Run(300); _axes[3] = -0.1f; // a short pull, most of it past the middle, then the same from a board that rests at the end
            Until("How do you nudge"); _axes[3] = -1; Click("Back"); UntilStatus("Now");
            _axes[3] = 0.5f; Run(300); _axes[3] = -1;
            Until("Your plunger needs to be calibrated"); _axes[3] = -0.1f; Click("Try again"); UntilStatus("Now");
            for (int i = 0; i <= 20; i++) { _axes[3] = -0.1f - i * 0.03f; Run(20); }
            Run(200); _axes[3] = 0.1f; Run(20); _axes[3] = -0.1f;
            Until("How do you nudge"); Click("I'm not sure"); UntilStatus("Now");
            Push(1, 0.1f); UntilStatus("Good. Now"); Push(1, -0.2f); UntilStatus("Good. One"); Push(1, -0.2f);
            Until("Now push the FRONT"); UntilStatus("Now");
            Push(0, -0.2f); UntilStatus("Good. Now"); Push(0, -0.2f); UntilStatus("Good. One"); Push(0, 0.1f);
            Until("Does this look right");
            Click("Save"); UntilStatus("Visual Pinball is open");
            Check(File.ReadAllText(ini) == Settings, "nothing written while VPX is open");
            open = false;
            File.SetAttributes(ini, FileAttributes.ReadOnly);
            Click("Save"); UntilStatus("It could not be saved");
            Check(Directory.GetFiles(Path.GetDirectoryName(ini)).Length == 1, "a save that failed leaves nothing behind");
            File.SetAttributes(ini, FileAttributes.Normal);
            Click("Save"); Until("Your controls are set up");
            var got = IniFile.Load(ini);
            foreach (var want in new Dictionary<string, string>
            {
                { "LeftFlipper", "Key;225" }, { "RightFlipper", "Key;229 | SDLJoy_board_1;4" }, { "Start", "Key;40" }, { "Credit1", "Key;34" }, { "LaunchBall", "SDLJoy_board_1;4" },
                { "ExitGame", "Key;41" }, { "Lockbar", "Key;44" }, { "CenterNudge", Choices.Nothing }, { "Service4", "Key;39" },
                { "Plunger0.Position", "SDLJoy_board_1;515;P;0.000000;-1.428571;1.000000" }, { "Nudge0.Type", "1" },
                { "Nudge0.AccX", "SDLJoy_board_1;513;A;0.000000;-9.806650;1.000000" }, { "Nudge0.AccY", "SDLJoy_board_1;512;A;0.000000;9.806650;1.000000" },
            })
                Check(got.Get("Input", "Mapping." + want.Key) == want.Value, want.Key + " = " + got.Get("Input", "Mapping." + want.Key));

            Click("Undo"); Until("Your old controls are back");
            var was = ini + ".was";
            File.WriteAllText(was, Settings);
            IniFile before = IniFile.Load(was), after = IniFile.Load(ini);
            Check(before.Keys("Input").All(k => before.Get("Input", k) == after.Get("Input", k)), "undo puts every control back");
        });

        [Fact]
        public void A_button_that_nudges_is_not_taken_without_asking_and_an_old_calibration_is_cleared() => InWindow(ini =>
        {
            File.WriteAllText(ini, "[Player]\r\nNudgeStrength = 0.020000\r\n[Input]\r\nNudgeSensorCount = 1\r\nMapping.Nudge0.Type = 0\r\nMapping.LeftNudge = Key;29 | SDLJoy_board_1;10\r\n");
            Open(ini, () => false);
            bool calibrated = true;
            _w.HasCalibration = id => calibrated && id == "SDLJoy_board_1";
            _w.ClearCalibration = (id, copy) => { Check(copy.EndsWith(".reg") && Path.GetDirectoryName(copy) == Path.GetDirectoryName(ini), "where the copy goes"); calibrated = false; _axes[3] = 0; };
            _axes[3] = -1;
            Click("Start");
            for (int i = 0; i < 7; i++) Click("Skip");
            Until("Press your second button on the LEFT"); Button(10);
            Until("Press your second button on the RIGHT"); Click("Skip"); Click("Skip"); Click("No");
            Click("Yes"); UntilStatus("Now"); _axes[3] = 1; Run(300); _axes[3] = -1;
            Until("Windows has an old calibration"); Click("Clear it"); Until("Pull the plunger"); UntilStatus("Now");
            _axes[3] = 1; Run(300); _axes[3] = 0;
            Until("How do you nudge"); Click("Back"); Until("Pull the plunger"); Click("Skip"); Until("How do you nudge"); Click("Skip");
            Until("Some buttons already have a job");
            Check(Field<Label>("_text").Text.StartsWith("Your button for left magna save is already the one for nudge from the left."), Field<Label>("_text").Text);
            Click("No, only"); Until("Does this look right"); Check(Field<Label>("_text").Text.Contains("no longer have"), "it says what is lost");
            Click("Back"); Until("Some buttons"); Click("Back"); Until("How do you nudge"); Click("I press buttons");
            Until("Press the button for a nudge from the LEFT"); Click("Skip"); Button(3); Until("Press the button for a nudge FORWARD"); Click("Skip");
            Until("Some buttons"); Click("Yes, do both"); Until("Does this look right"); Click("Save"); Until("Your controls are set up");
            var got = IniFile.Load(ini);
            Check(got.Get("Input", "Mapping.LeftNudge") == "Key;29 | SDLJoy_board_1;10" && got.Get("Input", "Mapping.LeftMagna") == "Key;224 | SDLJoy_board_1;10", "both jobs");
            Check(got.Get("Player", "NudgeStrength") == "1.000000" && got.Get("Input", "NudgeSensorCount") == "0", "a nudge that shows, and no sensor");
            Check(got.Get("Input", "Mapping.Plunger0.Position") == "SDLJoy_board_1;515;P;0.000000;1.000000;1.000000", "plunger " + got.Get("Input", "Mapping.Plunger0.Position"));
        });

        [Fact]
        public void A_cabinet_without_a_sensor_gets_nudge_buttons() => InWindow(ini =>
        {
            Open(ini, () => false);
            Click("Start");
            for (int i = 0; i < 10; i++) Click("Skip");
            Click("No"); Click("No"); Click("I push the cabinet");
            Until("I did not feel"); Click("Use nudge buttons");
            Until("Press the button for a nudge from the LEFT"); Key(0x5A, 0x2C);
            Until("Press the button for a nudge from the RIGHT"); Click("Skip"); Click("Skip");
            Until("Does this look right"); Click("Save"); Until("Your controls are set up");
            var got = IniFile.Load(ini);
            Check(got.Get("Input", "Mapping.LeftNudge") == "Key;29", "the nudge button");
            Check(got.Get("Input", "Mapping.Nudge0.AccX") == "Old;512;A;0.000000;9.806650;1.000000", "what was skipped stays");
        });
    }
}
