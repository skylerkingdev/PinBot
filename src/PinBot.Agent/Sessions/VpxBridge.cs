using System.Text.Json;
using System.Text.Json.Serialization;

namespace PinBot.Agent.Sessions;

/// <summary>
/// What PinBot's VPX 10.9 plugin (plugin/, GPLv3) last said about one VPX process: one file per process in
/// <see cref="Dir"/>, replaced as a whole at every change. "table": a table session started (Table is its file);
/// "wheel": the frontend session started (any table before it has fully closed, its NVRAM saved); "ending": the
/// session is shutting down. Seq only grows.
/// </summary>
public sealed record BridgeState(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("pid")] int Pid,
    [property: JsonPropertyName("processStartUtc")] DateTime ProcessStartUtc,
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("table")] string? Table,
    [property: JsonPropertyName("prefPath")] string? PrefPath,
    [property: JsonPropertyName("appPath")] string? AppPath,
    [property: JsonPropertyName("atUtc")] DateTime AtUtc)
{
    public const string Wheel = "wheel", Table_ = "table", Ending = "ending";
}

/// <summary>
/// The plugin's files. A VPX without the plugin (turned off, or before PinBot installed it) has none, and PinBot
/// watches it as before: the whole process is one game. With it, a 10.9 VPX playing many tables from its wheel is one
/// session per game, and an idle wheel no longer holds back competition files, updates and setups.
/// </summary>
public static class VpxBridge
{
    public static string Dir => Path.Combine(LocalState.Dir, "bridge");

    public static string PathFor(int pid) => Path.Combine(Dir, $"vpx-{pid}.json");

    /// <summary>
    /// The state the plugin wrote for this process, or null: no file, unreadable, another format, or left by an earlier
    /// process that had the same id (its start time differs).
    /// </summary>
    public static BridgeState? Read(int pid, DateTime? processStartUtc, string? dir = null)
    {
        var path = Path.Combine(dir ?? Dir, $"vpx-{pid}.json");
        string text;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            text = new StreamReader(fs).ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        return Parse(text, pid, processStartUtc);
    }

    internal static BridgeState? Parse(string text, int pid, DateTime? processStartUtc)
    {
        BridgeState? b;
        try { b = JsonSerializer.Deserialize<BridgeState>(text); }
        catch (JsonException) { return null; }
        if (b is not { Version: 1 } || b.Pid != pid || b.State is not (BridgeState.Wheel or BridgeState.Table_ or BridgeState.Ending)) return null;
        // a process id is reused: a file whose process started at another time is someone else's
        if (processStartUtc is { } started && Math.Abs((b.ProcessStartUtc.ToUniversalTime() - started).TotalSeconds) > 2) return null;
        return b with { ProcessStartUtc = b.ProcessStartUtc.ToUniversalTime(), AtUtc = b.AtUtc.ToUniversalTime() };
    }

    public static void Delete(int pid)
    {
        try { File.Delete(PathFor(pid)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Files of processes no longer running (VPX crashed or was killed while PinBot was not watching).</summary>
    public static void DeleteStale(IReadOnlyCollection<int> running)
    {
        if (!Directory.Exists(Dir)) return;
        try
        {
            foreach (var f in Directory.GetFiles(Dir, "vpx-*.json*"))
            {
                var name = Path.GetFileName(f);
                var id = name["vpx-".Length..name.IndexOf('.')];
                if (!int.TryParse(id, out var pid) || !running.Contains(pid)) File.Delete(f);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Wakes PinBot as soon as the plugin writes (no looking every few seconds while a table runs).</summary>
    public static IDisposable? Watch(Action changed)
    {
        try
        {
            Directory.CreateDirectory(Dir); // the plugin writes only where PinBot is installed: this folder's parent
            var w = new FileSystemWatcher(Dir, "vpx-*.json")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                InternalBufferSize = 8192,
            };
            w.Created += (_, _) => changed();
            w.Changed += (_, _) => changed();
            w.Renamed += (_, _) => changed();
            w.EnableRaisingEvents = true;
            return w;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Log.Warn($"the VPX 10.9 plugin's messages are read only every {SessionWatcher.BridgeFallback.TotalSeconds:0} s: {ex.Message}");
            return null;
        }
    }
}

/// <summary>Where a VPX process with the plugin stands, as far as PinBot has followed it.</summary>
/// <param name="Seq">The last state PinBot acted on (0: none yet: the process is followed as a whole).</param>
/// <param name="Game">The current session is a game (false: the wheel, or the editor after a game, where nothing is played).</param>
/// <param name="EndingUtc">When the current session said it is ending, if it did.</param>
internal sealed record BridgeView(long Seq, bool Game, DateTime? EndingUtc);

/// <summary>What to do about a newer state from the plugin.</summary>
internal enum BridgeStep
{
    /// <summary>Nothing new.</summary>
    None,
    /// <summary>The first state seen for this process: take what it says (the table, or that it sits on the wheel), keep the session.</summary>
    Adopt,
    /// <summary>The current session is ending: note when; it is not idle (a table may be loading).</summary>
    Ending,
    /// <summary>The current session ended (its NVRAM is saved): report it, then a new session from the state's table (or the wheel).</summary>
    NextSession,
    /// <summary>A game ended and VPX stayed open without a wheel (the editor): report it; idle from now on.</summary>
    GameOverInEditor,
}

internal static class BridgeRules
{
    /// <summary>
    /// After a game says it is ending, the next state normally follows within a second (the wheel, or VPX exits). With
    /// none this long after it, VPX stays open on its editor: the game is over, its NVRAM saved by then.
    /// </summary>
    public static readonly TimeSpan EditorGrace = TimeSpan.FromSeconds(15);

    public static BridgeStep Next(BridgeView view, BridgeState? latest, DateTime now)
    {
        if (latest is null || latest.Seq <= view.Seq)
            return view.Game && view.EndingUtc is { } ending && now - ending >= EditorGrace ? BridgeStep.GameOverInEditor : BridgeStep.None;
        if (view.Seq == 0) return BridgeStep.Adopt;
        // a table or the wheel starts only after the session before it has been torn down (PinMAME saved its NVRAM)
        return latest.State == BridgeState.Ending ? BridgeStep.Ending : BridgeStep.NextSession;
    }
}
