using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

namespace PinBot.Server.Discord;

/// <summary>
/// Things only the person who runs the server can fix, said in the info channel: once when one goes wrong and stays
/// wrong, and once when it is fine again. Nothing to set up: each is looked at only where it applies.
/// - The public address (PinBot__PublicUrl) no longer reaches this server: VPins can't pair or send scores.
/// - The nightly database backup has stopped (the updater looks at the backups folder and notes it in its state file).
/// </summary>
public sealed class UpkeepNotices(DiscordOptions discord, IConfiguration config, TimeProvider clock, IDiscordApi api, ILogger<UpkeepNotices> log)
{
    public static readonly TimeSpan ProbeEvery = TimeSpan.FromMinutes(5);
    /// <summary>A restart of the NAS or of Tailscale is over well before this: only an address that stays down is said.</summary>
    public static readonly TimeSpan AddressDownFor = TimeSpan.FromMinutes(30);
    /// <summary>One dump a day: two missed in a row is a backup that has stopped.</summary>
    public static readonly TimeSpan BackupMaxAge = TimeSpan.FromHours(50);

    /// <summary>Asks the public address for this server's own health answer; replaceable in tests.</summary>
    public Func<string, CancellationToken, Task<bool>> Probe { get; set; } = DefaultProbeAsync;
    /// <summary>The updater's state file (mounted read-only): it notes when it last looked at the backups and the newest one.</summary>
    public string? UpdaterStatePath { get; set; } = config["PinBot:UpdaterState"];
    /// <summary>The updater looks every hour: a note older than this is from an updater that no longer runs, and says nothing.</summary>
    public static readonly TimeSpan BackupNoteMaxAge = TimeSpan.FromHours(6);

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    readonly DateTime _started = clock.GetUtcNow().UtcDateTime;
    DateTime _nextProbe = DateTime.MinValue;
    DateTime? _downSince;
    bool? _reachable;

    public async Task RunOnceAsync(NpgsqlConnection conn, string channel, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (discord.PublicUrl is { } url)
        {
            if (now >= _nextProbe)
            {
                _nextProbe = now + ProbeEvery;
                _reachable = await Probe(url, ct);
                _downSince = _reachable == true ? null : _downSince ?? now;
            }
            if (_reachable is { } ok)
                await TellAsync(conn, channel, Settings.NoticeAddress, wrong: !ok && now - _downSince >= AddressDownFor, fine: ok,
                    $"⚠️ **PinBot's public address can't be reached** (<{url}>). VPins can't send scores or be connected until it is back; they keep " +
                    "their scores and send them then. Whoever runs this PinBot server should look at it (Tailscale Funnel, or the address in its settings).",
                    "✅ PinBot's public address is reachable again. VPins send what they kept by themselves.", ct);
        }
        if (BackupAge(now) is { } age)
            await TellAsync(conn, channel, Settings.NoticeBackup, wrong: age > BackupMaxAge, fine: age <= BackupMaxAge,
                $"⚠️ **PinBot's nightly database backup has stopped**: the newest one is {age.TotalDays:0} days old. Nothing is lost, but there is no " +
                "fresh copy to go back to. Whoever runs this PinBot server should look at its `backup` container.",
                "✅ PinBot's nightly database backup works again.", ct);
    }

    /// <summary>How old the newest dump is (counted from this server's start when there is none yet); null when nobody looked lately.</summary>
    TimeSpan? BackupAge(DateTime now)
    {
        try
        {
            if (UpdaterStatePath is null || !File.Exists(UpdaterStatePath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(UpdaterStatePath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("backupSeenUtc", out var seen)
                || seen.ValueKind != JsonValueKind.String || !seen.TryGetDateTime(out var seenUtc)
                || now - seenUtc.ToUniversalTime() > BackupNoteMaxAge) return null;
            DateTime? newest = doc.RootElement.TryGetProperty("backupNewestUtc", out var n) && n.ValueKind == JsonValueKind.String
                               && n.TryGetDateTime(out var newestUtc) ? newestUtc.ToUniversalTime() : null;
            return now - (newest ?? _started);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Posts on the change only: remembered in the database, so a restart never says it twice.</summary>
    async Task TellAsync(NpgsqlConnection conn, string channel, string key, bool wrong, bool fine, string wrongText, string fineText, CancellationToken ct)
    {
        bool told = await Settings.GetAsync(conn, key) == "told";
        if (!(wrong && !told) && !(fine && told)) return;
        try
        {
            await api.PostMessageAsync(channel, new JsonObject
            {
                ["content"] = wrong ? wrongText : fineText,
                ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
            }, ct);
        }
        catch (Exception ex) when (ex is DiscordRestException or HttpRequestException or TaskCanceledException)
        {
            log.LogWarning("upkeep notice not posted: {Message}", ex.Message);
            return; // said at the next pass
        }
        await Settings.SetAsync(conn, key, wrong ? "told" : "");
    }

    static async Task<bool> DefaultProbeAsync(string url, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync($"{url.TrimEnd('/')}/healthz", ct));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("status", out var s)
                   && s.ValueKind == JsonValueKind.String && s.GetString() == "ok";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return ct.IsCancellationRequested; }
    }
}