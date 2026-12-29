// Set up my controls: the settings half. No windows and no controllers here, so all of it can be tested.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace PinBot.Controls
{
    /// <summary>VPinballX.ini, changed line by line: everything not asked for stays byte for byte as it was.</summary>
    public sealed class IniFile
    {
        readonly List<string> _lines;
        readonly string _newLine;
        readonly bool _bom;

        IniFile(List<string> lines, string newLine, bool bom) { _lines = lines; _newLine = newLine; _bom = bom; }

        public static IniFile Load(string path)
        {
            var bytes = File.ReadAllBytes(path);
            bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            // strict: a file in another encoding must not be saved with broken characters
            var text = new UTF8Encoding(false, true).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
            var newLine = text.Contains("\r\n") || !text.Contains("\n") ? "\r\n" : "\n";
            return new IniFile(text.Replace("\r\n", "\n").Split('\n').ToList(), newLine, bom);
        }

        public void Save(string path)
        {
            var temp = path + ".new";
            try
            {
                File.WriteAllText(temp, string.Join(_newLine, _lines), new UTF8Encoding(_bom));
                File.Replace(temp, path, null);
            }
            catch { File.Delete(temp); throw; }
        }

        static string SectionOf(string line)
        {
            var t = line.Trim();
            return t.Length > 2 && t[0] == '[' && t[t.Length - 1] == ']' ? t.Substring(1, t.Length - 2).Trim() : null;
        }

        static bool KeyValue(string line, out string key, out string value)
        {
            key = value = null;
            var t = line.TrimStart();
            int eq = t.IndexOf('=');
            if (eq <= 0 || t[0] == ';' || t[0] == '#') return false;
            key = t.Substring(0, eq).Trim();
            value = t.Substring(eq + 1).Trim();
            return true;
        }

        public bool HasSection(string section)
        {
            return _lines.Any(l => string.Equals(SectionOf(l), section, StringComparison.OrdinalIgnoreCase));
        }

        IEnumerable<int> LinesIn(string section)
        {
            bool on = false;
            for (int i = 0; i < _lines.Count; i++)
            {
                var s = SectionOf(_lines[i]);
                if (s != null) on = s.Equals(section, StringComparison.OrdinalIgnoreCase);
                else if (on) yield return i;
            }
        }

        /// <summary>The value, "" when the line is there without one, null when there is no such line.</summary>
        public string Get(string section, string key)
        {
            string found = null, k, v;
            foreach (var i in LinesIn(section))
                if (KeyValue(_lines[i], out k, out v) && k.Equals(key, StringComparison.OrdinalIgnoreCase)) found = v;
            return found;
        }

        public void Set(string section, string key, string value)
        {
            string k, v;
            int last = -1;
            bool set = false;
            foreach (var i in LinesIn(section).ToList())
            {
                if (_lines[i].Trim().Length > 0) last = i;
                if (!KeyValue(_lines[i], out k, out v) || !k.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                _lines[i] = k + " = " + value;
                set = true;
            }
            if (set) return;
            if (last < 0) last = _lines.FindIndex(l => string.Equals(SectionOf(l), section, StringComparison.OrdinalIgnoreCase));
            if (last < 0) { _lines.Add("[" + section + "]"); last = _lines.Count - 1; }
            _lines.Insert(last + 1, key + " = " + value);
        }

        public IEnumerable<string> Keys(string section)
        {
            string k, v;
            foreach (var i in LinesIn(section)) if (KeyValue(_lines[i], out k, out v)) yield return k;
        }
    }

    /// <summary>Something VPX can do with a button, and the key it uses when the settings name none.</summary>
    public sealed class VpxAction
    {
        public readonly string Id, Label, Default;
        public VpxAction(string id, string label, int key) { Id = id; Label = label; Default = key == 0 ? "" : "Key;" + key; }

        // VPX 10.9, src/input/InputManager.cpp (SDL scan codes). A blank setting means the default key, not "none".
        public static readonly VpxAction[] All =
        {
            new VpxAction("LeftFlipper", "Left flipper", 225), new VpxAction("RightFlipper", "Right flipper", 229),
            new VpxAction("LeftStagedFlipper", "Left flipper, second stage", 225), new VpxAction("RightStagedFlipper", "Right flipper, second stage", 229),
            new VpxAction("LeftMagna", "Left magna save", 224), new VpxAction("RightMagna", "Right magna save", 228),
            new VpxAction("LaunchBall", "Launch button", 40), new VpxAction("LeftNudge", "Nudge from the left", 29),
            new VpxAction("RightNudge", "Nudge from the right", 56), new VpxAction("CenterNudge", "Nudge forward", 44),
            new VpxAction("Tilt", "Tilt bob", 23), new VpxAction("Credit1", "Coin", 34), new VpxAction("Credit2", "Second coin slot", 33),
            new VpxAction("Credit3", "Third coin slot", 32), new VpxAction("Credit4", "Fourth coin slot", 35), new VpxAction("Start", "Start", 30),
            new VpxAction("ExtraBall", "Extra ball / buy-in", 31), new VpxAction("Lockbar", "Lockbar (fire) button", 226),
            new VpxAction("Pause", "Pause", 19), new VpxAction("PerfOverlay", "Performance overlay", 68), new VpxAction("ExitGame", "Exit", 41),
            new VpxAction("InGameUI", "VPX menu", 69), new VpxAction("VolumeDown", "Volume down", 45), new VpxAction("VolumeUp", "Volume up", 46),
            new VpxAction("SlamTilt", "Slam tilt", 74), new VpxAction("CoinDoor", "Coin door", 77), new VpxAction("Reset", "Reset", 60),
            new VpxAction("Service1", "Service: back", 36), new VpxAction("Service2", "Service: minus", 37),
            new VpxAction("Service3", "Service: plus", 38), new VpxAction("Service4", "Service: enter", 39), new VpxAction("Service6", "Service button 6", 75),
            new VpxAction("VRCenter", "VR: center", 93), new VpxAction("VRUp", "VR: up", 96), new VpxAction("VRDown", "VR: down", 90),
            new VpxAction("DebugBalls", "Debug balls", 18), new VpxAction("Debugger", "Debugger", 7), new VpxAction("ToggleStereo", "Stereo mode", 67),
        };

        public static VpxAction Of(string id) { return All.First(a => a.Id == id); }
    }

    /// <summary>An axis of a controller, with what VPX needs to read it.</summary>
    public sealed class AxisUse
    {
        public string Device;
        public int Axis;        // VPX counts axes from 512
        public float Scale = 1f, Dead; // Dead: up to here VPX reads 0
        public string ToMapping(char type)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0};{1};{2};{4:0.000000};{3:0.000000};1.000000", Device, 512 + Axis, type, Scale, Dead);
        }
    }

    public enum NudgeKind { Gamepad = 0, Intent = 1, Cabinet = 2 }

    /// <summary>What the person pressed, pulled and pushed; and how that goes into the settings.</summary>
    public sealed class Choices
    {
        public const string Nothing = "Key;115"; // F24: a key nobody has. VPX has no "none".
        public readonly Dictionary<string, string> Buttons = new Dictionary<string, string>();
        public AxisUse Plunger, NudgeX, NudgeY;
        public NudgeKind Kind = NudgeKind.Intent;
        /// <summary>A button that already had a job, chosen by the person before, does both. VPX's own default keys always move.</summary>
        public bool KeepBoth;
        /// <summary>Nudge is done with buttons: a sensor left in the settings must not bump the table by itself.</summary>
        public bool NoSensor;

        /// <summary>What the last <see cref="Apply"/> took away that was not just a default key: the action, and the button.</summary>
        public readonly List<KeyValuePair<string, string>> Taken = new List<KeyValuePair<string, string>>();
        /// <summary>The strengths the last <see cref="Apply"/> put right.</summary>
        public readonly List<string> Raised = new List<string>();
        public bool SensorOff { get; private set; }

        static readonly string[] NudgeIds = { "LeftNudge", "RightNudge", "CenterNudge" };
        bool ByButton { get { return NudgeIds.Any(Buttons.ContainsKey); } }

        public bool Any { get { return Buttons.Count > 0 || Plunger != null || (NudgeX != null && NudgeY != null); } }

        static string Effective(IniFile ini, VpxAction a)
        {
            var v = ini.Get("Input", "Mapping." + a.Id);
            return string.IsNullOrEmpty(v) ? a.Default : v;
        }

        static List<string> Split(string mapping) { return mapping.Split('|').Select(b => b.Trim()).Where(b => b.Length > 0).ToList(); }

        static bool IsKey(string button) { return button.StartsWith("Key;", StringComparison.OrdinalIgnoreCase) && !button.Contains("&"); }

        static string PartnerOf(string id)
        {
            return id == "LeftStagedFlipper" ? "LeftFlipper" : id == "RightStagedFlipper" ? "RightFlipper" : null;
        }

        /// <summary>Writes the choices. Returns the actions that lost their button to a new job, for the review page.</summary>
        public List<string> Apply(IniFile ini)
        {
            Taken.Clear();
            Raised.Clear();
            SensorOff = false;
            var before = VpxAction.All.ToDictionary(a => a.Id, a => Effective(ini, a));
            var set = new Dictionary<string, string>(Buttons);
            // a flipper's second stage follows its first one, unless it had a switch of its own
            foreach (var id in new[] { "LeftStagedFlipper", "RightStagedFlipper" })
            {
                var first = PartnerOf(id);
                if (!set.ContainsKey(id) && set.ContainsKey(first) && before[id] == before[first]) set[id] = set[first];
            }

            var lost = new List<string>();
            foreach (var a in VpxAction.All)
            {
                string mapping;
                var partner = PartnerOf(a.Id);
                var taken = new HashSet<string>(set.Where(s => s.Key != a.Id && s.Key != partner && PartnerOf(s.Key) != a.Id).Select(s => s.Value));
                var old = Split(before[a.Id]);
                var left = old.Where(b => !taken.Contains(b) || (KeepBoth && b != a.Default)).ToList();
                if (set.TryGetValue(a.Id, out mapping))
                {
                    // a controller's button replaces the one before it; the keyboard key goes on working beside it
                    if (!IsKey(mapping)) mapping = string.Join(" | ", old.Where(b => IsKey(b) && b != Nothing && !taken.Contains(b)).Concat(new[] { mapping }));
                }
                else
                {
                    if (left.Count == old.Count) continue;
                    Taken.AddRange(old.Where(b => !left.Contains(b) && b != a.Default).Select(b => new KeyValuePair<string, string>(a.Id, b)));
                    mapping = left.Count > 0 ? string.Join(" | ", left) : Nothing;
                    lost.Add(a.Id);
                }
                ini.Set("Input", "Mapping." + a.Id, mapping);
            }

            if (Plunger != null)
                Sensors(ini, "Plunger", Plunger.Device, new Dictionary<string, string> { { "Position", Plunger.ToMapping('P') }, { "Velocity", "" } }, new string[0]);
            if (NudgeX != null && NudgeY != null)
            {
                var n = new Dictionary<string, string> { { "Type", ((int)Kind).ToString() } };
                bool pad = Kind == NudgeKind.Gamepad;
                n[pad ? "X" : "AccX"] = NudgeX.ToMapping(pad ? 'P' : 'A');
                n[pad ? "Y" : "AccY"] = NudgeY.ToMapping(pad ? 'P' : 'A');
                Sensors(ini, "Nudge", NudgeX.Device, n, new[] { "Strength", "CabWeight" });
            }
            else if (NoSensor && ByButton) NoSensors(ini);
            if (ByButton || (NudgeX != null && NudgeY != null))
                foreach (var k in TooWeak.Keys)
                    if ((k == Shake || ByButton) && IsTooWeak(k, ini.Get("Player", k))) { ini.Set("Player", k, "1.000000"); Raised.Add(k); }

            // VPX offers its own layout for a controller it knows; that would undo this one
            var devices = Buttons.Values.Select(b => b.Split(';')[0])
                .Concat(new[] { Plunger, NudgeX, NudgeY }.Where(x => x != null).Select(x => x.Device)).Where(d => d != "Key").Distinct();
            foreach (var d in devices) ini.Set("Input", "Device." + d + ".NoAutoLayout", "1");
            return lost;
        }

        const string Shake = "NudgeStrength", Push = "KeyboardNudgeStrength";

        /// <summary>
        /// Two settings under which a nudge seems to do nothing. The screen shake was 0.02 by default in VPX 10.8, on another scale: 10.9
        /// takes the number over and hardly moves. The strength of a nudge button (VPX says "keyboard") can be 0. Any other value is somebody's choice.
        /// </summary>
        static readonly Dictionary<string, float> TooWeak = new Dictionary<string, float> { { Shake, 0.02f }, { Push, 0f } };

        static bool IsTooWeak(string key, string value)
        {
            float v;
            return float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && Math.Abs(v - TooWeak[key]) < 0.0005f;
        }

        /// <summary>Undo: the two settings above go back only where <see cref="Apply"/> raised them (the backup says so) and nobody changed them since.</summary>
        public static void RestoreStrength(IniFile ini, IniFile backup)
        {
            float now;
            foreach (var k in (backup.Get("PinBot", "Raised") ?? "").Split(',').Where(TooWeak.ContainsKey))
                if (float.TryParse(ini.Get("Player", k), NumberStyles.Float, CultureInfo.InvariantCulture, out now) && now == 1f) ini.Set("Player", k, backup.Get("Player", k));
        }

        /// <summary>A flipper's second stage that only follows its flipper is not worth a line of its own.</summary>
        public static bool Follows(string id, IEnumerable<string> others) { return PartnerOf(id) != null && others.Contains(PartnerOf(id)); }

        void NoSensors(IniFile ini)
        {
            int count;
            if (!int.TryParse(ini.Get("Input", "NudgeSensorCount"), out count) || count <= 0) return;
            // VPX would offer the board's own layout again, sensor and all
            foreach (var d in ini.Keys("Input").Where(k => k.StartsWith("Mapping.Nudge", StringComparison.OrdinalIgnoreCase)).Select(k => ini.Get("Input", k).Split(';')[0]).Where(d => d.StartsWith("SDLJoy_")).Distinct().ToList())
                ini.Set("Input", "Device." + d + ".NoAutoLayout", "1");
            foreach (var k in ini.Keys("Input").Distinct().Where(k => System.Text.RegularExpressions.Regex.IsMatch(k, @"^Mapping\.Nudge\d+\.", System.Text.RegularExpressions.RegexOptions.IgnoreCase)).ToList())
                ini.Set("Input", k, "");
            ini.Set("Input", "NudgeSensorCount", "0");
            SensorOff = true;
        }

        /// <summary>Puts a sensor first. One of the same controller is replaced (its <paramref name="keep"/> values stay); others move down.</summary>
        static void Sensors(IniFile ini, string kind, string device, Dictionary<string, string> sensor, string[] keep)
        {
            int count;
            int.TryParse(ini.Get("Input", kind + "SensorCount"), out count);
            count = Math.Max(0, Math.Min(count, 100));
            var all = new List<Dictionary<string, string>>();
            var names = new HashSet<string>(sensor.Keys);
            for (int i = 0; i < count; i++)
            {
                var prefix = "Mapping." + kind + i + ".";
                var s = ini.Keys("Input").Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Distinct()
                    .ToDictionary(k => k.Substring(prefix.Length), k => ini.Get("Input", k));
                foreach (var k in s.Keys) names.Add(k);
                if (s.Values.Any(v => v.StartsWith(device + ";", StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var k in keep) if (s.ContainsKey(k) && s[k].Length > 0 && !sensor.ContainsKey(k)) sensor[k] = s[k];
                }
                else all.Add(s);
            }
            all.Insert(0, sensor);
            for (int i = 0; i < Math.Max(all.Count, count); i++)
                foreach (var n in names)
                {
                    var key = "Mapping." + kind + i + "." + n;
                    string v = "";
                    if (i < all.Count && !all[i].TryGetValue(n, out v)) v = "";
                    if (v.Length > 0 || ini.Get("Input", key) != null) ini.Set("Input", key, v);
                }
            ini.Set("Input", kind + "SensorCount", all.Count.ToString());
        }
    }

    /// <summary>Finds the plunger and the nudge sensor in what all the axes did.</summary>
    public static class Detect
    {
        public sealed class Hit { public int Index; public float Peak, Rest; public int Sign; }

        public static float[] Rest(IList<float[]> quiet)
        {
            var n = quiet.Count == 0 ? 0 : quiet[0].Length;
            var rest = new float[n];
            for (int a = 0; a < n; a++) rest[a] = quiet.Select(q => q[a]).OrderBy(v => v).ElementAt(quiet.Count / 2);
            return rest;
        }

        public static float[] Noise(IList<float[]> quiet, float[] rest)
        {
            return rest.Select((r, a) => quiet.Max(q => Math.Abs(q[a] - r))).ToArray();
        }

        /// <summary>The axis that moved the most, and by far enough to be a plunger. It is pulled further than it springs past its rest.</summary>
        public static Hit Plunger(IList<float[]> samples, float[] rest, Func<int, bool> allowed)
        {
            Hit best = null;
            for (int a = 0; a < rest.Length; a++)
            {
                if (!allowed(a)) continue;
                float far = samples.Select(s => s[a] - rest[a]).OrderByDescending(d => Math.Abs(d)).FirstOrDefault();
                if (Math.Abs(far) >= 0.25f && (best == null || Math.Abs(far) > Math.Abs(best.Peak)))
                    best = new Hit { Index = a, Peak = far, Rest = rest[a], Sign = Math.Sign(far) };
            }
            return best;
        }

        /// <summary>The axis a push showed on. The first jolt has the push's direction; the cabinet then swings back, often harder.</summary>
        public static Hit Push(IList<float[]> samples, float[] rest, float[] noise, Func<int, bool> allowed)
        {
            Hit best = null;
            for (int a = 0; a < rest.Length; a++)
            {
                if (!allowed(a) || samples.Count == 0) continue;
                float peak = samples.Max(s => Math.Abs(s[a] - rest[a]));
                float floor = Math.Max(0.02f, noise[a] * 4);
                if (peak < floor || (best != null && peak <= best.Peak)) continue;
                var first = samples.First(s => Math.Abs(s[a] - rest[a]) >= Math.Max(floor, peak * 0.35f));
                best = new Hit { Index = a, Peak = peak, Rest = rest[a], Sign = Math.Sign(first[a] - rest[a]) };
            }
            return best;
        }

        /// <summary>One push can fool it (a pull before it, a lean): the axis that felt the most, and the direction most pushes had.</summary>
        public static Hit Majority(IList<Hit> pushes)
        {
            var axis = pushes.GroupBy(p => p.Index).OrderByDescending(g => g.Sum(p => p.Peak)).First();
            int sum = axis.Sum(p => p.Sign);
            return new Hit { Index = axis.Key, Peak = axis.Max(p => p.Peak), Rest = axis.First().Rest, Sign = sum != 0 ? Math.Sign(sum) : axis.OrderByDescending(p => p.Peak).First().Sign };
        }

        /// <summary>m/s2 for VPX, where right is positive and away from the player negative. A Pinscape turns its readings itself: there VPX's own rule counts.</summary>
        public static float NudgeScale(bool pinscape, bool front, int sign)
        {
            return 9.80665f * (pinscape ? 1 : front ? -sign : sign);
        }

        /// <summary>VPX takes 0 as rest and cannot shift it.</summary>
        public static bool NotCalibrated(Hit h) { return Math.Abs(h.Rest) > Math.Abs(h.Peak) * 0.3f; }

        /// <summary>
        /// A plunger that rests away from 0 and is pulled further away still works: VPX is told to read nothing up to where it rests.
        /// One that is pulled towards or through 0 does not.
        /// </summary>
        public static bool FromRest(Hit h, float noise, out float dead, out float scale)
        {
            float full = h.Rest + h.Peak;
            dead = Math.Abs(h.Rest) + Math.Min(0.1f, Math.Max(0.02f, noise * 2)); // one odd reading must not eat the pull
            scale = 0;
            if (Math.Sign(full) != Math.Sign(h.Rest) || Math.Abs(full) - dead < 0.2f) return false;
            scale = Math.Sign(full) * (1 - dead) / (Math.Abs(full) - dead);
            return true;
        }

        /// <summary>Full pull becomes 1. A board that is calibrated already keeps its exact range.</summary>
        public static float PlungerScale(Hit h)
        {
            float full = h.Rest + h.Peak;
            if (Math.Abs(full) < 0.2f) full = h.Peak;
            return Math.Abs(full) >= 0.9f ? Math.Sign(full) : 1f / full;
        }
    }

    /// <summary>Windows' key codes to the numbers VPX uses (SDL scan codes), and their names.</summary>
    public static class KeyCodes
    {
        static readonly int[] Plain =
        {
            0, 41, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 45, 46, 42, 43, 20, 26, 8, 21, 23, 28, 24, 12, 18, 19, 47, 48, 40, 224, 4, 22,
            7, 9, 10, 11, 13, 14, 15, 51, 52, 53, 225, 49, 29, 27, 6, 25, 5, 17, 16, 54, 55, 56, 229, 85, 226, 44, 57, 58, 59, 60, 61, 62,
            63, 64, 65, 66, 67, 83, 71, 95, 96, 97, 86, 92, 93, 94, 87, 89, 90, 91, 98, 99, 0, 0, 100, 68, 69,
        };
        static readonly Dictionary<int, int> Extended = new Dictionary<int, int>
        {
            { 0x1C, 88 }, { 0x1D, 228 }, { 0x35, 84 }, { 0x38, 230 }, { 0x47, 74 }, { 0x48, 82 }, { 0x49, 75 }, { 0x4B, 80 }, { 0x4D, 79 },
            { 0x4F, 77 }, { 0x50, 81 }, { 0x51, 78 }, { 0x52, 73 }, { 0x53, 76 }, { 0x5B, 227 }, { 0x5C, 231 }, { 0x5D, 101 },
            { 0x2E, 129 }, { 0x30, 128 }, { 0x20, 127 },
        };
        static readonly Dictionary<int, string> Names = new Dictionary<int, string>
        {
            { 40, "Enter" }, { 41, "Esc" }, { 42, "Backspace" }, { 43, "Tab" }, { 44, "Space" }, { 45, "-" }, { 46, "=" }, { 47, "[" }, { 48, "]" },
            { 49, "\\" }, { 51, ";" }, { 52, "'" }, { 53, "`" }, { 54, "," }, { 55, "." }, { 56, "/" }, { 57, "Caps Lock" }, { 71, "Scroll Lock" },
            { 72, "Pause" }, { 73, "Insert" }, { 74, "Home" }, { 75, "Page Up" }, { 76, "Delete" }, { 77, "End" }, { 78, "Page Down" },
            { 79, "Right arrow" }, { 80, "Left arrow" }, { 81, "Down arrow" }, { 82, "Up arrow" }, { 83, "Num Lock" }, { 84, "Numpad /" },
            { 85, "Numpad *" }, { 86, "Numpad -" }, { 87, "Numpad +" }, { 88, "Numpad Enter" }, { 98, "Numpad 0" }, { 99, "Numpad ." },
            { 101, "Menu key" }, { 127, "Mute" }, { 128, "Volume Up key" }, { 129, "Volume Down key" }, { 224, "Left Ctrl" }, { 225, "Left Shift" },
            { 226, "Left Alt" }, { 227, "Left Windows" }, { 228, "Right Ctrl" }, { 229, "Right Shift" }, { 230, "Right Alt" }, { 231, "Right Windows" },
        };

        /// <summary>0 for a key without a number here.</summary>
        public static int FromWindows(int scan, bool extended, int virtualKey)
        {
            if (virtualKey == 0x13) return 72;                       // Pause and Num Lock share a scan code
            if (virtualKey == 0x90) return 83;
            if (virtualKey >= 0x7C && virtualKey <= 0x87) return 104 + virtualKey - 0x7C; // F13-F24
            int code;
            if (extended) return Extended.TryGetValue(scan, out code) ? code : 0;
            return scan > 0 && scan < Plain.Length ? Plain[scan] : 0;
        }

        public static string Name(int code)
        {
            string n;
            if (Names.TryGetValue(code, out n)) return n;
            if (code >= 4 && code <= 29) return ((char)('A' + code - 4)).ToString();
            if (code >= 30 && code <= 38) return (code - 29).ToString();
            if (code == 39) return "0";
            if (code >= 58 && code <= 69) return "F" + (code - 57);
            if (code >= 104 && code <= 115) return "F" + (code - 91);
            if (code >= 89 && code <= 97) return "Numpad " + (code - 88);
            return "Key " + code;
        }
    }

    /// <summary>Finds VPX and its settings.</summary>
    public static class VpxPlaces
    {
        public const string Exe = "VPinballX_BGFX64.exe", Sdl = "SDL364.dll";

        public static bool IsVpx(string dir) { return !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, Sdl)); }

        /// <summary>Another version keeps its controls in another way.</summary>
        public static bool Is109(string dir)
        {
            return Directory.GetFiles(dir, "VPinballX*.exe").Select(f => System.Diagnostics.FileVersionInfo.GetVersionInfo(f)).Any(v => v.FileMajorPart == 10 && v.FileMinorPart == 9);
        }

        /// <summary>VPX 10.9 uses the settings in AppData; one beside its program only while there is none there.</summary>
        public static string FindIni(string vpxDir, string appData)
        {
            return new[] { Path.Combine(appData, "VPinballX", "10.9", "VPinballX.ini"), Path.Combine(vpxDir, "VPinballX.ini") }.FirstOrDefault(File.Exists);
        }

        public const string BackupMark = ".before-controls-";

        public static string Backup(string ini, IEnumerable<string> raised)
        {
            var to = ini + BackupMark + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            File.Copy(ini, to, true);
            File.SetAttributes(to, FileAttributes.Normal); // a read-only file makes a read-only copy
            if (raised.Any()) File.AppendAllText(to, "\r\n[PinBot]\r\nRaised = " + string.Join(",", raised) + "\r\n");
            return to;
        }

        /// <summary>Puts the controls of a backup back. Everything else set in VPX since then stays.</summary>
        public static void RestoreControls(IniFile ini, IniFile backup)
        {
            foreach (var k in ini.Keys("Input").Distinct().ToList())
                if (backup.Get("Input", k) == null) ini.Set("Input", k, k.StartsWith("Mapping.", StringComparison.OrdinalIgnoreCase) ? "" : k.EndsWith("NoAutoLayout") || k.EndsWith("Count") ? "0" : ini.Get("Input", k));
            foreach (var k in backup.Keys("Input").Distinct().ToList()) ini.Set("Input", k, backup.Get("Input", k));
            Choices.RestoreStrength(ini, backup);
        }

        public static string LastBackup(string ini)
        {
            return Directory.GetFiles(Path.GetDirectoryName(ini), Path.GetFileName(ini) + BackupMark + "*").OrderBy(f => f).LastOrDefault();
        }
    }
}
