// Set up my controls: the window. One question at a time, in plain words.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace PinBot.Controls
{
    public sealed class Wizard : Form, IMessageFilter
    {
        const string AppName = "Set up my controls";
        static readonly Color Back0 = Color.FromArgb(24, 26, 32), Card = Color.FromArgb(44, 48, 58), Accent = Color.FromArgb(255, 176, 46), Good = Color.FromArgb(110, 220, 130);

        static readonly string[] MainButtons = { "LeftFlipper", "RightFlipper", "Start", "Credit1", "LaunchBall", "ExitGame", "ExtraBall", "LeftMagna", "RightMagna", "Lockbar" };
        static readonly string[] DoorButtons = { "Service4", "Service3", "Service2", "Service1", "CoinDoor", "VolumeDown", "VolumeUp" };
        static readonly string[] NudgeButtons = { "LeftNudge", "RightNudge", "CenterNudge" };
        // what to press, and a line for someone who has never heard of it
        static readonly Dictionary<string, string[]> Ask = new Dictionary<string, string[]>
        {
            { "LeftFlipper", new[] { "Press your LEFT FLIPPER button", "The one on the left side of the cabinet." } },
            { "RightFlipper", new[] { "Press your RIGHT FLIPPER button", "The one on the right side of the cabinet." } },
            { "Start", new[] { "Press your START button", "The one that starts a game." } },
            { "Credit1", new[] { "Press your COIN button", "The one that adds a credit." } },
            { "LaunchBall", new[] { "Press your LAUNCH button", "The one that shoots the ball. No launch button, only a plunger? Click Skip." } },
            { "ExitGame", new[] { "Press your EXIT button", "The one that closes the table." } },
            { "ExtraBall", new[] { "Press your EXTRA BALL button", "Some cabinets have one next to Start. No such button? Click Skip." } },
            { "LeftMagna", new[] { "Press your second button on the LEFT side", "Often called MagnaSave. It sits next to the flipper button. No such button? Click Skip." } },
            { "RightMagna", new[] { "Press your second button on the RIGHT side", "Often called MagnaSave. It sits next to the flipper button. No such button? Click Skip." } },
            { "Lockbar", new[] { "Press your FIRE button", "The button in the middle of the metal bar at the front. No such button? Click Skip." } },
            { "Service1", new[] { "Press the CANCEL button inside the coin door", "It may also say Back or Escape." } },
            { "Service2", new[] { "Press the MINUS button inside the coin door", "It may also say Down." } },
            { "Service3", new[] { "Press the PLUS button inside the coin door", "It may also say Up." } },
            { "Service4", new[] { "Press the ENTER button inside the coin door", "It may also say Select." } },
            { "CoinDoor", new[] { "Press the DOOR button inside the coin door", "It tells the table that the coin door is open. No such button? Click Skip." } },
            { "VolumeDown", new[] { "Press the VOLUME DOWN button", "No such button? Click Skip." } },
            { "VolumeUp", new[] { "Press the VOLUME UP button", "No such button? Click Skip." } },
            { "LeftNudge", new[] { "Press the button for a nudge from the LEFT", "It bumps the table as if you hit its left side." } },
            { "RightNudge", new[] { "Press the button for a nudge from the RIGHT", "It bumps the table as if you hit its right side." } },
            { "CenterNudge", new[] { "Press the button for a nudge FORWARD", "It bumps the table away from you. No such button? Click Skip." } },
        };

        readonly Pads _pads;
        readonly string _ini;
        readonly Choices _c = new Choices();
        readonly Dictionary<string, string> _labels = new Dictionary<string, string>();
        readonly Stack<Action> _history = new Stack<Action>();
        readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer { Interval = 30 };
        readonly Stopwatch _since = new Stopwatch();
        readonly Label _step = new Label(), _title = new Label(), _text = new Label(), _status = new Label(), _focus = new Label();
        readonly FlowLayoutPanel _choices = new FlowLayoutPanel(), _page = new FlowLayoutPanel();
        readonly Button _back = new Button(), _skip = new Button();
        readonly float _dpi;
        Action _now, _tick, _onSkip;
        Action<string, string, bool> _press; // set while a button is being asked for: every key then belongs to it
        string _nudge; // what the nudge will be, in words

        internal Func<bool> VpxIsOpen = () => Process.GetProcesses().Any(p => p.ProcessName.StartsWith("VPinballX", StringComparison.OrdinalIgnoreCase));

        internal Func<string, bool> HasCalibration = WindowsCalibration.Exists;
        internal Action<string, string> ClearCalibration = WindowsCalibration.Clear;

        internal Func<bool> InFront = () => ActiveForm != null;

        public Wizard(Pads pads, string ini)
        {
            _pads = pads;
            _ini = ini;
            using (var g = CreateGraphics()) _dpi = g.DpiX / 96f;
            Text = AppName;
            Icon = Icon.ExtractAssociatedIcon(System.Reflection.Assembly.GetExecutingAssembly().Location);
            BackColor = Back0;
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 12f);
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(S(760), S(600));

            _page.Dock = DockStyle.Fill;
            _page.FlowDirection = FlowDirection.TopDown;
            _page.WrapContents = false;
            _page.AutoScroll = true;
            _page.Padding = new Padding(S(36), S(24), S(20), S(8));
            _choices.FlowDirection = FlowDirection.TopDown;
            _choices.WrapContents = false;
            _choices.AutoSize = true;
            _choices.Margin = new Padding(0, S(10), 0, 0);
            Line(_step, 11f, FontStyle.Regular, Color.Silver, 0);
            Line(_title, 22f, FontStyle.Bold, Color.White, 6);
            Line(_text, 13f, FontStyle.Regular, Color.Gainsboro, 10);
            Line(_status, 16f, FontStyle.Bold, Accent, 18);
            Line(_focus, 13f, FontStyle.Regular, Color.White, 14);
            _focus.Text = "Click this window with the mouse first, so it can see your keys.";
            _focus.Visible = false;
            _page.Controls.AddRange(new Control[] { _step, _title, _text, _status, _focus, _choices });

            var bar = new Panel { Dock = DockStyle.Bottom, Height = S(76), BackColor = Color.FromArgb(32, 35, 42) };
            Style(_back, S(140));
            Style(_skip, S(200));
            _back.Text = "Back";
            _back.Location = new Point(S(36), S(14));
            _skip.Location = new Point(ClientSize.Width - S(236), S(14));
            _back.Click += (s, e) => { if (_history.Count > 0) { _now = _history.Pop(); _now(); } };
            _skip.Click += (s, e) => { if (_onSkip != null) _onSkip(); };
            bar.Controls.Add(_back);
            bar.Controls.Add(_skip);
            Controls.Add(_page);
            Controls.Add(bar);

            _timer.Tick += (s, e) => Tick();
            _timer.Start();
            Application.AddMessageFilter(this);
            FormClosed += (s, e) => { _timer.Stop(); Application.RemoveMessageFilter(this); };
            _now = Welcome;
            _now();
        }

        int S(int v) { return (int)Math.Round(v * _dpi); }

        void Line(Label l, float size, FontStyle style, Color color, int above)
        {
            l.AutoSize = true;
            l.UseMnemonic = false;
            l.MaximumSize = new Size(S(680), 0);
            l.Font = new Font("Segoe UI", size, style);
            l.ForeColor = color;
            l.Margin = new Padding(0, S(above), 0, 0);
        }

        void Style(Button b, int width)
        {
            b.Size = new Size(width, S(48));
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Color.FromArgb(90, 96, 110);
            b.BackColor = Card;
            b.ForeColor = Color.White;
            b.UseMnemonic = false;
        }

        // ---- pages ----

        void Go(Action page) { _history.Push(_now); _now = page; page(); }

        void Show(string step, string title, string text)
        {
            _tick = null; _press = null; _onSkip = null;
            _pads.StopRecording();
            _step.Text = step; _title.Text = title; _text.Text = text;
            Status("", Accent);
            ClearChoices();
            _back.Visible = _history.Count > 0;
            _skip.Visible = false;
            _since.Restart();
        }

        void Status(string text, Color color) { if (_status.Text != text) _status.Text = text; _status.ForeColor = color; }

        void ClearChoices()
        {
            foreach (var c in _choices.Controls.Cast<Control>().ToList()) { _choices.Controls.Remove(c); c.Dispose(); }
        }

        void Choice(string text, string small, Action go)
        {
            var b = new Button();
            Style(b, S(670));
            b.Height = S(small == null ? 54 : 74);
            b.Margin = new Padding(0, S(5), 0, S(5));
            b.TextAlign = ContentAlignment.MiddleLeft;
            b.Padding = new Padding(S(12), 0, S(8), 0);
            b.Text = small == null ? text : text + "\n" + small;
            // later, so that a page is not taken apart while its button is still being clicked
            b.Click += (s, e) => BeginInvoke(go);
            _choices.Controls.Add(b);
        }

        void Skip(string text, Action go) { _skip.Text = text; _onSkip = go; _skip.Visible = true; }

        void Welcome()
        {
            Show("", "Let's set up your controls", "This asks you to press each button, pull the plunger and push the cabinet. Then it sets up Visual Pinball X to match.\n\nYou can skip anything. Nothing is changed until you click Save at the end.");
            Choice("Start", null, () => Go(() => ButtonPage(MainButtons, 0, AskDoor)));
            var backup = VpxPlaces.LastBackup(_ini);
            if (backup != null) Choice("Undo the last setup", "Puts back the controls you had before.", () => Undo(backup));
            Status(_pads.Error ?? "", Accent);
        }

        void ButtonPage(string[] ids, int i, Action after)
        {
            if (i == ids.Length) { after(); return; }
            var id = ids[i];
            Show("Buttons: " + (i + 1) + " of " + ids.Length, Ask[id][0], Ask[id][1]);
            Action next = () => { if (i + 1 == ids.Length) Go(after); else Go(() => ButtonPage(ids, i + 1, after)); };
            string had;
            bool have = _labels.TryGetValue(id, out had);
            Status(have ? "You chose: " + had : "Waiting for you to press it...", have ? Good : Accent);
            Skip(have ? "Keep it" : "Skip", next);

            string got = null;
            bool released = false;
            var at = new Stopwatch();
            Action<string, string> take = (mapping, label) =>
            {
                got = mapping;
                _c.Buttons[id] = mapping;
                _labels[id] = label;
                ClearChoices();
                Status("Got it: " + label, Good);
                _skip.Visible = false;
                at.Start();
            };
            _press = (mapping, label, down) =>
            {
                if (got != null) { if (!down && mapping == got) released = true; return; }
                if (!down || _since.ElapsedMilliseconds < 250) return;
                var other = _c.Buttons.Where(b => b.Key != id && b.Value == mapping).Select(b => b.Key).FirstOrDefault();
                if (other == null) { take(mapping, label); return; }
                ClearChoices();
                Status("That is already your button for: " + VpxAction.Of(other).Label + ".\nPress a different one.", Accent);
                Choice("Use it for both", null, () => { take(mapping, label); released = true; });
            };
            _tick = () =>
            {
                if (got == null && !have && _since.ElapsedMilliseconds > 12000 && _status.Text.StartsWith("Waiting"))
                    Status("Nothing has arrived yet.\nDid you press it? Then this button does not reach the computer. Its wire or its board needs a look. Click Skip to go on.", Accent);
                if (got != null && at.ElapsedMilliseconds > (released ? 700 : 3000)) next();
            };
        }

        void AskDoor()
        {
            Show("Buttons", "Do you have buttons inside the coin door?", "Small buttons like Enter, Plus, Minus and Cancel, for the machine's own menu. Many cabinets don't have them.");
            Choice("Yes, set them up", null, () => Go(() => ButtonPage(DoorButtons, 0, AskPlunger)));
            Choice("No, or I'm not sure", null, () => Go(AskPlunger));
        }

        void AskPlunger()
        {
            Show("Plunger", "Do you have a plunger you pull back?", "The rod at the front right that you pull and let go to shoot the ball.");
            Choice("Yes, I pull it back and let go", null, () => Go(PlungerPage));
            Choice("No, I only have a launch button", null, () => Go(AskNudge));
            Choice("I'm not sure", "Skip this. Your plunger stays as it is now.", () => Go(AskNudge));
        }

        bool PlungerAxis(int index)
        {
            int axis;
            var p = _pads.PadOf(index, out axis);
            return !p.IsPinscape || axis == 2;
        }

        bool NudgeAxis(int index)
        {
            int axis;
            var p = _pads.PadOf(index, out axis);
            return p.IsPinscape ? axis < 2 : _c.Plunger == null || _c.Plunger.Device != p.Id || _c.Plunger.Axis != axis;
        }

        /// <summary>Lets everything come to rest first; <paramref name="then"/> gets how each axis rests and how much it wobbles.</summary>
        void Calm(string text, Action<float[], float[]> then)
        {
            Status(text, Accent);
            _pads.StartRecording();
            var t = Stopwatch.StartNew();
            _tick = () =>
            {
                if (t.ElapsedMilliseconds < 1500) return;
                var quiet = _pads.Recorded;
                if (quiet.Count == 0) { then(new float[0], new float[0]); return; }
                var rest = Detect.Rest(quiet);
                then(rest, Detect.Noise(quiet, rest));
            };
        }

        /// <summary>What the axes did since the recording began; null when a controller came or went in between.</summary>
        List<float[]> Watched(float[] rest)
        {
            if (_pads.Now.Length != rest.Length) return null;
            return _pads.Recorded.Where(s => s.Length == rest.Length).ToList();
        }

        void PlungerPage()
        {
            Show("Plunger", "Pull the plunger ALL the way back, then let go", "Wait for the word Now.");
            Skip("Skip", () => Go(AskNudge));
            Calm("Don't touch the plunger yet...", (rest, noise) =>
            {
                Status("Now: pull it all the way back, and let go", Good);
                _pads.StartRecording();
                var t = Stopwatch.StartNew();
                Stopwatch home = null;
                _tick = () =>
                {
                    var seen = Watched(rest);
                    if (seen == null) { PlungerPage(); return; }
                    var hit = Detect.Plunger(seen, rest, PlungerAxis);
                    if (hit == null)
                    {
                        if (t.ElapsedMilliseconds > 15000) Failed("I did not see a plunger move", "Check that its board is plugged in with a USB cable. Then try again.", PlungerPage, "Go on without a plunger", AskNudge);
                        return;
                    }
                    bool back = Math.Abs(_pads.Now[hit.Index] - hit.Rest) < Math.Abs(hit.Peak) * 0.3f;
                    if (!back) { home = null; Status("I see it. Pull all the way, then let go", Good); return; }
                    if (home == null) home = Stopwatch.StartNew();
                    if (home.ElapsedMilliseconds < 700) return;
                    int axis;
                    var pad = _pads.PadOf(hit.Index, out axis);
                    float dead = 0, scale = Detect.PlungerScale(hit);
                    if (Detect.NotCalibrated(hit))
                    {
                        if (HasCalibration(pad.Id)) { Go(() => OldCalibration(pad.Id)); return; }
                        if (!Detect.FromRest(hit, noise[hit.Index], out dead, out scale))
                        {
                            Failed("Your plunger needs to be calibrated first", "I can see it move, but its board does not know where it rests. If a program came with the board, calibrate the plunger with that, then come back. Everything else can be set up now.", PlungerPage, "Go on without a plunger", AskNudge);
                            return;
                        }
                    }
                    _c.Plunger = new AxisUse { Device = pad.Id, Axis = axis, Scale = scale, Dead = dead };
                    Status("Got it. Your plunger works.", Good);
                    Later(1200, () => Go(AskNudge));
                };
            });
        }

        void OldCalibration(string pad)
        {
            Show("Plunger", "Windows has an old calibration for this board", "It makes Windows think your plunger rests in the wrong place. Clearing it usually fixes that.\n\nIt counts for every game on this PC. A copy is kept next to your Visual Pinball settings.");
            Choice("Clear it and try again", null, () =>
            {
                try { ClearCalibration(pad, Path.Combine(Path.GetDirectoryName(_ini), "plunger-calibration-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".reg")); }
                catch (Exception ex) { Status("That did not work. Nothing was changed.\n" + ex.Message, Accent); return; }
                _pads.Reopen();
                _now = _history.Pop(); // the plunger page asked this: back on it
                _now();
            });
            Choice("Go on without a plunger", null, () => Go(AskNudge));
        }

        void Later(int ms, Action go)
        {
            var t = Stopwatch.StartNew();
            _skip.Visible = false;
            _tick = () => { if (t.ElapsedMilliseconds >= ms) go(); };
        }

        void Failed(string title, string text, Action again, string without, Action next)
        {
            Show(_step.Text, title, text);
            Choice(without, null, () => Go(next));
            Choice("Try again", null, again);
        }

        void AskNudge()
        {
            _c.NoSensor = false;
            Show("Nudge", "How do you nudge?", "Nudging is bumping the machine to steer the ball.");
            Choice("I push the cabinet", "A sensor inside the cabinet feels it.", () => Go(PushPage));
            Choice("I press buttons", "A button or key bumps the table for me.", () => { _c.NoSensor = true; Go(NudgeButtonPages); });
            Choice("I'm not sure, check for me", "You push the cabinet, and I see if anything feels it.", () => Go(PushPage));
            Skip("Skip", () => Go(Review));
        }

        void NudgeButtonPages()
        {
            _c.NudgeX = _c.NudgeY = null;
            _nudge = null;
            ButtonPage(NudgeButtons, 0, Review);
        }

        void PushPage()
        {
            Show("Nudge: 1 of 2", "Push the LEFT side of the cabinet", "Three short, firm pushes toward the right. Wait for the word Now, and let the cabinet come to rest after each one.");
            Skip("Use buttons instead", () => Go(NudgeButtonPages));
            Calm("Hands off the cabinet...", (rest, noise) => WaitForPush("Now: push the left side", rest, noise, NudgeAxis, x =>
            {
                _title.Text = "Now push the FRONT of the cabinet";
                _text.Text = "Three short, firm pushes away from you. Wait for the word Now, and let the cabinet come to rest after each one.";
                _step.Text = "Nudge: 2 of 2";
                int ax;
                var pad = _pads.PadOf(x.Index, out ax);
                Calm("Got it. Hands off the cabinet again...", (rest2, noise2) => WaitForPush("Now: push the front", rest2, noise2,
                    a => a != x.Index && a >= pad.FirstAxis && a < pad.FirstAxis + pad.Axes && NudgeAxis(a), y =>
                    {
                        int ay;
                        _pads.PadOf(y.Index, out ay);
                        _c.NudgeX = new AxisUse { Device = pad.Id, Axis = ax, Scale = Detect.NudgeScale(pad.IsPinscape, false, x.Sign) };
                        _c.NudgeY = new AxisUse { Device = pad.Id, Axis = ay, Scale = Detect.NudgeScale(pad.IsPinscape, true, y.Sign) };
                        // only a board VPX knows is trusted to be exact; for others VPX works out what the push was meant to be
                        _c.Kind = pad.IsPinscape ? NudgeKind.Cabinet : NudgeKind.Intent;
                        _nudge = "by pushing the cabinet";
                        Status("Got it. Your cabinet feels your pushes.", Good);
                        Later(1200, () => Go(Review));
                    }));
            }));
        }

        void WaitForPush(string ask, float[] rest, float[] noise, Func<int, bool> allowed, Action<Detect.Hit> then)
        {
            Status(ask, Good);
            _pads.StartRecording();
            var t = Stopwatch.StartNew();
            Stopwatch felt = null;
            var pushes = new List<Detect.Hit>();
            _tick = () =>
            {
                var seen = Watched(rest);
                if (seen == null) { PushPage(); return; }
                var hit = Detect.Push(seen, rest, noise, allowed);
                if (hit == null)
                {
                    if (t.ElapsedMilliseconds > 12000) Failed("I did not feel a push", "Your cabinet probably has no nudge sensor. That is fine: buttons can do it.", PushPage, "Use nudge buttons", NudgeButtonPages);
                    return;
                }
                if (felt == null) felt = Stopwatch.StartNew(); // the whole swing, to be sure of the axis
                if (felt.ElapsedMilliseconds < 1200) { Status("Felt it", Good); return; }
                pushes.Add(hit);
                if (pushes.Count == 3) { then(Detect.Majority(pushes)); return; }
                Status(pushes.Count == 1 ? "Good. Now the same push again" : "Good. One more time", Good);
                felt = null;
                t.Restart();
                _pads.StartRecording();
            };
        }

        /// <summary>A button with a new job that already had one, given to it by hand: which of the two is meant is not for this program to say.</summary>
        void Review()
        {
            _c.KeepBoth = false;
            try { _c.Apply(IniFile.Load(_ini)); }
            catch (Exception) { CheckPage(); return; } // Save says what is wrong
            var taken = _c.Taken.Where(t => !t.Key.EndsWith("StagedFlipper")).ToList();
            if (taken.Count == 0) { CheckPage(); return; }
            var lines = taken.Select(t => "Your button for " + string.Join(" and ", _c.Buttons.Where(b => b.Value == t.Value).Select(b => Called(b.Key))) + " is already the one for " + Called(t.Key) + ".").Distinct();
            Show("Check", "Some buttons already have a job", string.Join("\n", lines) + "\n\nShould they do both?");
            Choice("Yes, do both", "Nothing you have now stops working.", () => { _c.KeepBoth = true; Go(CheckPage); });
            Choice("No, only the new job", "You lose that button for: " + string.Join(", ", taken.Select(t => Called(t.Key)).Distinct()), () => { _c.KeepBoth = false; Go(CheckPage); });
        }

        static string Called(string id) { return VpxAction.Of(id).Label.ToLowerInvariant(); }

        void CheckPage()
        {
            var lines = MainButtons.Concat(DoorButtons).Concat(NudgeButtons).Where(_labels.ContainsKey).Select(id => VpxAction.Of(id).Label + ":  " + _labels[id]).ToList();
            if (_c.Plunger != null) lines.Add("Plunger:  found");
            if (_nudge != null) lines.Add("Nudge:  " + _nudge);
            if (!_c.Any)
            {
                Show("Check", "You skipped everything", "There is nothing to save. Click Back to try again, or just close this window.");
                return;
            }
            string warn = "";
            try
            {
                var lost = _c.Apply(IniFile.Load(_ini)).Where(id => !id.EndsWith("StagedFlipper")).Select(id => VpxAction.Of(id).Label).ToList();
                if (_c.SensorOff) lines.Add("Nudge by pushing the cabinet:  off, you use buttons");
                if (lost.Count > 0) warn = "\n\nThese no longer have that button, because you gave it a new job:  " + string.Join(", ", lost) + ".";
            }
            catch (Exception) { } // Save says what is wrong
            Show("Check", "Does this look right?", string.Join("\n", lines) + "\n\nAnything you skipped stays as it is now." + warn);
            Choice("Save", null, Save);
        }

        bool Ready()
        {
            if (!VpxIsOpen()) return true;
            Status("Visual Pinball is open. Close it, then click again.", Accent);
            return false;
        }

        void Save()
        {
            if (!Ready()) return;
            string backup = null;
            try
            {
                var ini = IniFile.Load(_ini);
                _c.Apply(ini);
                backup = VpxPlaces.Backup(_ini);
                ini.Save(_ini);
            }
            catch (Exception ex)
            {
                try { if (backup != null) File.Delete(backup); } // nothing happened, so there is nothing to undo
                catch (Exception) { }
                Status("It could not be saved. Nothing was changed.\n" + ex.Message, Accent);
                return;
            }
            _history.Clear();
            Show("Done", "Your controls are set up", "Open a table and try them.\n\nNudge too weak, or it tilts too soon? In a table, press F12 and open Nudge & Tilt Settings: raise Nudge Strength (Keyboard Nudge Strength if you use buttons) and Plumb Threshold together.");
            Choice("Close", null, Close);
            Choice("Undo", "Puts back the controls you had before.", () => Undo(backup));
        }

        void Undo(string backup)
        {
            if (!Ready()) return;
            try
            {
                var ini = IniFile.Load(_ini);
                VpxPlaces.RestoreControls(ini, IniFile.Load(backup));
                ini.Save(_ini);
                File.Move(backup, backup.Replace(VpxPlaces.BackupMark, ".undone-controls-"));
            }
            catch (Exception ex) { Status("That did not work.\n" + ex.Message, Accent); return; }
            _history.Clear();
            Show("Done", "Your old controls are back", "You can close this window now.");
            Choice("Close", null, Close);
        }

        // ---- input ----

        void Tick()
        {
            PadPress p;
            while (_pads.Presses.TryDequeue(out p)) if (_press != null) _press(p.Mapping, p.Label, p.Down);
            bool lost = _press != null && !InFront();
            if (_focus.Visible != lost) _focus.Visible = lost;
            if (_tick != null) _tick();
        }

        [DllImport("user32")] static extern uint MapVirtualKey(uint code, uint type);

        public bool PreFilterMessage(ref Message m)
        {
            // keys: WM_KEYDOWN, WM_KEYUP, WM_SYSKEYDOWN, WM_SYSKEYUP. While a button is asked for, none may click or close anything
            if (_press == null || (m.Msg != 0x100 && m.Msg != 0x101 && m.Msg != 0x104 && m.Msg != 0x105)) return false;
            long l = m.LParam.ToInt64();
            int vk = (int)m.WParam.ToInt64(), scan = (int)(l >> 16) & 0xFF;
            bool extended = (l & 0x1000000) != 0, up = (m.Msg & 1) != 0, repeat = !up && (l & 0x40000000) != 0;
            if (scan == 0) // a program that makes key presses may leave it out
            {
                uint s = MapVirtualKey((uint)vk, 4);
                scan = (int)(s & 0xFF);
                extended = (s & 0xFF00) != 0;
            }
            int code = KeyCodes.FromWindows(scan, extended, vk);
            if (code != 0 && !repeat) _press("Key;" + code, KeyCodes.Name(code), !up);
            return true;
        }
    }

    static class Program
    {
        static string FindVpx()
        {
            var here = AppDomain.CurrentDomain.BaseDirectory;
            if (VpxPlaces.IsVpx(here)) return here;
            try // the program Windows opens a table with
            {
                var type = Microsoft.Win32.Registry.GetValue(@"HKEY_CLASSES_ROOT\.vpx", "", null) as string;
                var command = type == null ? null : Microsoft.Win32.Registry.GetValue(@"HKEY_CLASSES_ROOT\" + type + @"\shell\open\command", "", null) as string;
                var m = Regex.Match(command ?? "", "^\\s*(?:\"([^\"]+)\"|(\\S+))");
                var dir = m.Success ? Path.GetDirectoryName(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : null;
                if (VpxPlaces.IsVpx(dir)) return dir;
            }
            catch (Exception) { }
            using (var d = new FolderBrowserDialog { Description = "Where is Visual Pinball X? Pick the folder with " + VpxPlaces.Exe + " in it.", ShowNewFolderButton = false })
                while (d.ShowDialog() == DialogResult.OK)
                {
                    if (VpxPlaces.IsVpx(d.SelectedPath)) return d.SelectedPath;
                    Tell("Visual Pinball X 10.9 (64-bit) is not in that folder. Pick the folder with " + VpxPlaces.Exe + " in it.");
                }
            return null;
        }

        static void Tell(string text) { MessageBox.Show(text, "Set up my controls", MessageBoxButtons.OK, MessageBoxIcon.Information); }

        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // PinBot knows where VPX and its settings are and says so: --vpx <folder> --ini <file>. Started by itself, this looks for them
            Func<string, string> given = name => { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; };
            var vpx = given("--vpx");
            if (!VpxPlaces.IsVpx(vpx)) vpx = FindVpx();
            if (vpx == null) return;
            if (!VpxPlaces.Is109(vpx)) { Tell("This works with Visual Pinball X 10.9 only. Another version is in:\n" + vpx); return; }
            var ini = given("--ini");
            if (ini == null || !File.Exists(ini)) ini = VpxPlaces.FindIni(vpx, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            if (ini == null) { Tell("Visual Pinball X 10.9 has no settings yet. Open a table with it once, close it, and start this again."); return; }
            using (var pads = new Pads(vpx)) Application.Run(new Wizard(pads, ini) { Text = "Set up my controls: " + vpx });
        }
    }
}
