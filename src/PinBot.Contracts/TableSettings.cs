using System.Globalization;

namespace PinBot.Contracts;

/// <summary>
/// The settings of one table that VPins may take from each other, from the .ini VPX keeps next to it: its volume levels,
/// its options, and its view (POV). Each setting has a name, "Section/Key", and a number as its value. A view belongs
/// together, so all view keys of one view mode are a single setting: "TableOverride/ViewCab" = "FOV=45 Mode=2".
/// Where the eye is and the screen it was worked out for only mean something together with the cabinet view made for
/// them: they are no setting of their own, and go along with that view (<see cref="EyeOf"/>). Everything else in the file
/// (how the picture is drawn, say) belongs to that VPin.
/// </summary>
public static class TableSettings
{
    public const string Rom = "Player/AudioSource.PinMAME.Gain", Playfield = "Player/SoundVolume", Backglass = "Player/MusicVolume";
    /// <summary>More than any table has: what a list or a request may name for one table.</summary>
    public const int Max = 256;
    const int MaxViewKeys = 64;

    static readonly (string Name, double Full, double Max)[] Volumes = [(Rom, 1, 2), (Playfield, 100, 100), (Backglass, 100, 100)];
    static readonly (string Mode, string Name)[] Views =
        [("desktop", "TableOverride/ViewDT"), ("cabinet", "TableOverride/ViewCab"), ("fss", "TableOverride/ViewFSS")];

    /// <summary>The cabinet view: the one the eye belongs to.</summary>
    public const string CabinetView = "TableOverride/ViewCab";
    /// <summary>In [Player] of a table's .ini: the screen a cabinet view was made for and where the eye is before it, in cm (and degrees).</summary>
    static readonly string[] EyeKeys = ["ScreenWidth", "ScreenHeight", "ScreenInclination", "ScreenPlayerX", "ScreenPlayerY", "ScreenPlayerZ"];

    public static SortedDictionary<string, T> Map<T>() => new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The view of a view mode ("desktop", "cabinet", "fss"), or null for a mode PinBot doesn't know.</summary>
    public static string? ViewOf(string? mode) => Views.FirstOrDefault(v => v.Mode == mode).Name;
    public static bool IsView(string name) => Views.Any(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    public static bool IsVolume(string name) => Volumes.Any(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    /// <summary>An option of the table: some set how hard it is, so these never change during a competition on it.</summary>
    public static bool IsOption(string name) => !IsView(name) && !IsVolume(name);

    /// <summary>Which setting a line of the .ini belongs to, and for a view which of its keys; null: none that travels.</summary>
    public static (string Name, string? ViewKey)? Find(string section, string key)
    {
        if (section.Equals("Player", StringComparison.OrdinalIgnoreCase))
            return Volumes.FirstOrDefault(v => v.Name.Equals("Player/" + key, StringComparison.OrdinalIgnoreCase)).Name is { } volume ? (volume, null) : null;
        if (section.Equals("TableOption", StringComparison.OrdinalIgnoreCase))
            return key.Length is > 0 and <= 100 && key.All(c => c is >= ' ' and <= '~') && key.Trim() == key && !";#[".Contains(key[0]) && EqualsAt(key) < 0
                ? ("TableOption/" + key, null) : null;
        if (!section.Equals("TableOverride", StringComparison.OrdinalIgnoreCase) || key.Length is 0 or > 40 || !key.All(char.IsAsciiLetterOrDigit)) return null;
        foreach (var (_, view) in Views)
            if (key.StartsWith(view["TableOverride/".Length..], StringComparison.OrdinalIgnoreCase) && key.Length > view.Length - "TableOverride/".Length)
                return (view, key[(view.Length - "TableOverride/".Length)..]);
        return key.StartsWith("View", StringComparison.OrdinalIgnoreCase) ? null : ("TableOverride/" + key, null);
    }

    /// <summary>Where a line's key ends: its first "=" (VPX writes one inside a name as "\="), or -1.</summary>
    public static int EqualsAt(string line)
    {
        int at = line.IndexOf('=');
        while (at > 0 && line[at - 1] == '\\') at = line.IndexOf('=', at + 1);
        return at;
    }

    /// <summary>A number as PinBot writes it (VPX keeps six decimals), or null when it is none.</summary>
    public static string? Number(string text) =>
        text.Trim() is { Length: <= 24 } t && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && Math.Abs(v) <= 1e9
            ? v.ToString("0.######", CultureInfo.InvariantCulture) is var number && number == "-0" ? "0" : number
            : null;

    static double Parse(string number) => double.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>The settings in the lines of a table's .ini. A value that is no number, or none VPX can have, is not a setting.</summary>
    public static SortedDictionary<string, string> Read(IEnumerable<(string Section, string Key, string Value)> entries)
    {
        var found = Map<string>();
        var views = Map<SortedDictionary<string, string>>();
        foreach (var (section, key, value) in entries)
        {
            if (Find(section, key) is not { } s) continue;
            var number = Number(value);
            if (s.ViewKey is { } viewKey)
            {
                if (number is null) continue;
                if (!views.TryGetValue(s.Name, out var view)) views[s.Name] = view = Map<string>();
                view[viewKey] = number;
            }
            else if (number is not null && Valid(s.Name, number)) found[s.Name] = number;
            else found.Remove(s.Name);
        }
        foreach (var (name, keys) in views) found[name] = Join(keys);
        while (found.Count > Max) found.Remove(found.Keys.Last(IsOption));
        return found;
    }

    static string Join(IEnumerable<KeyValuePair<string, string>> view) => string.Join(' ', view.Take(MaxViewKeys).Select(k => $"{k.Key}={k.Value}"));

    /// <summary>A view's keys with their numbers, or null when the text is not a view.</summary>
    static SortedDictionary<string, string>? Keys(string view)
    {
        var keys = Map<string>();
        foreach (var part in view.Split(' '))
        {
            var at = part.IndexOf('=');
            if (at is < 1 or > 33 || !part[..at].All(char.IsAsciiLetterOrDigit) || Number(part[(at + 1)..]) is not { } number) return null;
            if (!keys.TryAdd(part[..at], number) || keys.Count > MaxViewKeys) return null;
        }
        return keys;
    }

    /// <summary>Whether this is a setting that travels, with a value VPX can have. Asked of everything that comes from elsewhere.</summary>
    public static bool Valid(string? name, string? value)
    {
        if (name is null || value is null || name.IndexOf('/') is not (> 0 and var slash)) return false;
        if (IsView(name)) return Keys(value) is not null;
        return Find(name[..slash], name[(slash + 1)..]) is { ViewKey: null } && Number(value) is { } n
            && (Volumes.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { Name: not null } volume || Parse(n) >= 0 && Parse(n) <= volume.Max);
    }

    /// <summary>Whether two values are the same setting: VPX keeps its numbers less exactly than they are written. Null: not set.</summary>
    public static bool Same(string name, string? a, string? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (!IsView(name)) return Close(a, b);
        return Keys(a) is { } x && Keys(b) is { } y && x.Count == y.Count && x.All(k => y.TryGetValue(k.Key, out var other) && Close(k.Value, other));
        static bool Close(string a, string b) => Math.Abs(Parse(a) - Parse(b)) < Math.Max(0.0001, Math.Abs(Parse(a)) * 1e-6);
    }

    /// <summary>VPX's full volume, written down: it turns nothing down, so it is as good as not set.</summary>
    public static bool IsFull(string name, string? value) =>
        value is not null && Volumes.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Name: not null } volume
        && Same(name, value, Number(volume.Full.ToString(CultureInfo.InvariantCulture)));

    /// <summary>The lines of the .ini for a setting: its section, and each key with its number.</summary>
    public static (string Section, IReadOnlyList<string> Lines) Lines(string name, string value)
    {
        var slash = name.IndexOf('/');
        var (section, key) = (name[..slash], name[(slash + 1)..]);
        return (section, IsView(name) ? Keys(value)!.Select(k => $"{key}{k.Key} = {k.Value}").ToList() : [$"{key} = {Number(value)}"]);
    }

    // ---------------- the eye of a cabinet view ----------------

    /// <summary>The eye and screen in the lines of a table's .ini (keys of [Player]); empty when the table has none of its own.</summary>
    public static SortedDictionary<string, string> EyeOf(IEnumerable<(string Section, string Key, string Value)> entries)
    {
        var eye = Map<string>();
        foreach (var (section, key, value) in entries)
            if (section.Equals("Player", StringComparison.OrdinalIgnoreCase) && EyeKeys.FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } name
                && Number(value) is { } number) eye[name] = number;
        return eye;
    }

    /// <summary>
    /// The eye VPX really uses for a table: what the table's .ini leaves out comes from VPX's own settings
    /// (<paramref name="defaults"/>). VPX leaves out what is the same there when it saves a view.
    /// </summary>
    public static SortedDictionary<string, string> FullEye(IReadOnlyDictionary<string, string> own, IReadOnlyDictionary<string, string> defaults)
    {
        var eye = Map<string>();
        foreach (var key in EyeKeys)
            if ((own.GetValueOrDefault(key) ?? defaults.GetValueOrDefault(key) ?? (key is "ScreenInclination" or "ScreenPlayerX" && own.Count + defaults.Count > 0 ? "0" : null)) is { } value) eye[key] = value;
        return eye;
    }

    /// <summary>Whether nothing of an eye is missing: only then it is the same picture on another VPin.</summary>
    public static bool IsWhole(IReadOnlyDictionary<string, string> eye) => EyeKeys.All(eye.ContainsKey);

    public static bool SameEye(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
        EyeKeys.All(k => Same("Player/" + k, a.GetValueOrDefault(k), b.GetValueOrDefault(k)));

    /// <summary>The changes that make a table's eye <paramref name="eye"/>: every key of it, null for one it hasn't.</summary>
    public static SortedDictionary<string, string?> EyeChanges(IReadOnlyDictionary<string, string> eye)
    {
        var all = Map<string?>();
        foreach (var key in EyeKeys) all[key] = eye.GetValueOrDefault(key);
        return all;
    }

    // ---------------- as text, between a VPin and the server ----------------

    /// <summary>One "Section/Key = value" line for each setting; nothing after the "=": not set (the table's own applies).</summary>
    public static string Text<T>(IEnumerable<KeyValuePair<string, T>> settings) where T : class? =>
        string.Join('\n', settings.Select(s => $"{s.Key} = {s.Value}".TrimEnd()));

    /// <summary>The settings in <see cref="Text"/>.</summary>
    /// <param name="bad">whether a line was left out because it is no setting that travels</param>
    public static SortedDictionary<string, string?> Parse(string? text, out bool bad)
    {
        var found = Map<string?>();
        bad = false;
        foreach (var line in (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = EqualsAt(line);
            var name = at > 0 ? line[..at].Trim() : "";
            string? value = at > 0 && line[(at + 1)..].Trim() is { Length: > 0 } v ? v : null;
            // a setting that is not set still has to be one: tried with a value every setting can have
            if (found.Count >= Max || !Valid(name, value ?? (IsView(name) ? "Mode=0" : "0"))) { bad = true; continue; }
            found[name] = value is null ? null : IsView(name) ? Join(Keys(value)!) : Number(value);
        }
        return found;
    }

    /// <summary>A view as table updates carry it ("ViewCabFOV = 45" lines for its mode) as the value of its setting; null: none, or not a view.</summary>
    public static string? FromPov(string? mode, string? pov) =>
        ViewOf(mode) is { } view && Parse(pov, view) is { Count: > 0 and <= MaxViewKeys } keys ? Join(keys) : null;

    static SortedDictionary<string, string>? Parse(string? pov, string view)
    {
        var keys = Map<string>();
        foreach (var line in (pov ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = line.IndexOf('=');
            if (at < 1 || Find("TableOverride", line[..at].Trim()) is not { ViewKey: { } key } found || found.Name != view || Number(line[(at + 1)..]) is not { } number) return null;
            keys[key] = number;
        }
        return keys;
    }

    /// <summary>The other way: a view's lines as table updates carry them.</summary>
    public static string? ToPov(string name, string? value) => value is null ? null : string.Join('\n', Lines(name, value).Lines);

    // ---------------- in the library's list ----------------

    /// <summary>A table's settings as the curator's list carries them. Full volume turns nothing down, so it is left out.</summary>
    public static (LibraryLevels? Levels, IReadOnlyDictionary<string, string>? Settings) ForList(IReadOnlyDictionary<string, string> settings)
    {
        double? Level(string name) => settings.TryGetValue(name, out var v) && !IsFull(name, v) ? Parse(v) : null;
        var levels = new LibraryLevels(Level(Rom), Level(Playfield), Level(Backglass));
        var rest = Map<string>();
        foreach (var (name, value) in settings) if (!IsVolume(name)) rest[name] = value;
        return (levels == new LibraryLevels() ? null : levels, rest.Count == 0 ? null : rest);
    }

    /// <summary>The settings a table of the library's list has.</summary>
    public static SortedDictionary<string, string> Of(LibraryTable table)
    {
        var all = Map<string>();
        foreach (var (name, value) in table.Settings ?? new Dictionary<string, string>()) all[name] = value;
        foreach (var (name, value) in Of(table.Levels)) all[name] = value;
        return all;
    }

    /// <summary>Volume levels as settings.</summary>
    public static IEnumerable<KeyValuePair<string, string>> Of(LibraryLevels? levels) =>
        from l in new[] { (Name: Rom, Level: levels?.Rom), (Name: Playfield, Level: levels?.Playfield), (Name: Backglass, Level: levels?.Backglass) }
        let value = l.Level?.ToString("0.######", CultureInfo.InvariantCulture)
        where value is not null
        select KeyValuePair.Create(l.Name, value);

    /// <summary>Whether every setting of a list's table is one that travels, with a value VPX can have.</summary>
    public static bool Valid(LibraryTable table) =>
        (table.Settings?.Count ?? 0) <= Max && (table.Settings ?? new Dictionary<string, string>()).All(s => Valid(s.Key, s.Value))
        && Of(table.Levels).All(l => Valid(l.Key, l.Value))
        && (table.Eye ?? new Dictionary<string, string>()).All(e => EyeKeys.Contains(e.Key) && e.Value is not null && Number(e.Value) is not null);
}
