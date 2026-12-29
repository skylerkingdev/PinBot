using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PinBot.Agent.Discovery;
using PinBot.Contracts;

namespace PinBot.Agent.Sync;

/// <summary>The paired server. The credential is encrypted with DPAPI for the current Windows user.</summary>
/// <param name="VolumeTaken">the highest <see cref="VolumeChange"/> of this server's noted on this VPin</param>
public sealed record ServerLink(string Url, string CabinetId, string ProtectedCredential, long VolumeTaken = 0)
{
    public static ServerLink Create(string url, string cabinetId, string credential) =>
        new(url.TrimEnd('/'), cabinetId, Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(credential), null, DataProtectionScope.CurrentUser)));

    public string Credential() =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ProtectedCredential), null, DataProtectionScope.CurrentUser));

    public HttpClient CreateClient()
    {
        // longer than the server holds a waiting request (25 s), so that request is never cut short
        var http = new HttpClient { BaseAddress = new Uri(Url + "/"), Timeout = TimeSpan.FromSeconds(40) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Credential());
        return http;
    }
}

/// <summary>
/// Durable queue of result events: one JSON file per event, written atomically before any network call.
/// An event keeps its id across retries and is removed only when the server has given a final outcome.
/// </summary>
public sealed class Outbox(string dir)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void Enqueue(ResultEvent ev)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, ev.EventId + ".json");
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, ev, Json);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public List<ResultEvent> Pending()
    {
        if (!Directory.Exists(dir)) return [];
        var list = new List<ResultEvent>();
        foreach (var f in Directory.GetFiles(dir, "*.json").Order())
        {
            try { if (JsonSerializer.Deserialize<ResultEvent>(File.ReadAllText(f), Json) is { } ev) list.Add(ev); }
            catch (JsonException) { File.Move(f, f + ".bad", overwrite: true); Log.Warn($"unreadable outbox entry set aside: {f}"); }
        }
        return list;
    }

    public void Remove(Guid eventId) => File.Delete(Path.Combine(dir, eventId + ".json"));

    /// <summary>
    /// Moves every queued event into a sibling folder named <paramref name="name"/> (kept, never sent), e.g. when the
    /// cabinet is paired with another server: its competition ids mean nothing there. Returns that folder, or null if
    /// nothing was queued.
    /// </summary>
    public string? SetAside(string name)
    {
        if (!Directory.Exists(dir)) return null;
        var files = Directory.GetFiles(dir, "*.json");
        if (files.Length == 0) return null;
        var target = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dir))!, $"{name}-{DateTime.UtcNow:yyyyMMddTHHmmss}");
        Directory.CreateDirectory(target);
        foreach (var f in files) File.Move(f, Path.Combine(target, Path.GetFileName(f)));
        return target;
    }
}

/// <summary>Talks to the PinBot server: inventory up, competitions down, results up. Never needed for gameplay.</summary>
public sealed class AgentSync(HttpClient http, Outbox outbox)
{
    static readonly string AgentVersion = AutoUpdate.Enabled ? AutoUpdate.Version.ToString() : typeof(AgentSync).Assembly.GetName().Version?.ToString() ?? "0";

    /// <summary>
    /// Each table with a ROM, once per name (see <see cref="Inventory.SharedByName"/>): eligible when any copy is; a ROM this
    /// cabinet recorded as rejecting competition files is not eligible.
    /// </summary>
    public static List<InventoryTable> Inventory(IEnumerable<TableInfo> tables, LocalState? state = null) =>
        Discovery.Inventory.SharedByName(tables.Where(t => t.Rom != null))
            .Select(copies => copies
                .Select(t => state != null && t.Eligible && RejectedRom.Applies(state, t.Rom, AutoUpdate.Version)
                    ? new InventoryTable(t.Name, t.Rom!, false, RejectedRom.Reason, copies.Any(c => c.Volume))
                    : new InventoryTable(t.Name, t.Rom!, t.Eligible, t.Eligible ? null : t.Problem, copies.Any(c => c.Volume)))
                .ToList())
            .Select(rows => rows.FirstOrDefault(r => r.Eligible) ?? rows[0])
            .ToList();

    /// <summary>Every table file as it describes itself (with or without a ROM), for table-update posts: one copy per name, the preferred one.</summary>
    public static List<TableFile> Files(IEnumerable<TableInfo> tables) => FilesToSend(tables, out _);

    /// <summary>
    /// The same list for the server. <paramref name="complete"/> is false when the library's records are there but
    /// can't be read now: then the list must not be sent, because it would say "nothing is from the library".
    /// </summary>
    public static List<TableFile> FilesToSend(IEnumerable<TableInfo> tables, out bool complete)
    {
        // what the library placed here (docs/LIBRARY.md) is marked, so the server asks nothing about it. Only a VPin
        // that follows a library has this file.
        Library.LibraryRecords? placed = null;
        complete = true;
        try { if (File.Exists(Library.LibraryRecords.FilePath)) placed = Library.LibraryRecords.Load(); }
        catch (IOException) { complete = false; }
        return Discovery.Inventory.SharedByName(tables).Select(copies => copies[0]).Select(t => new TableFile(
                Path.GetFileNameWithoutExtension(t.TablePath), t.Rom, t.Meta?.Name, t.Meta?.Version, t.Meta?.Authors, t.Meta?.ScriptHash,
                t.Backglass?.Name, t.Backglass?.Author, t.Backglass?.DmdType, t.AltColor, t.AltSound, t.Pov?.Mode, t.Pov?.Settings, t.Change?.Base, t.Change?.Diff,
                FromLibrary: placed?.FromLibrary(t.TablePath) == true, Options: t.Options, Placed: placed?.PlacedSettings(t)))
            .ToList();
    }

    public async Task PushInventoryAsync(IEnumerable<TableInfo> tables, CancellationToken ct = default)
    {
        var list = tables.ToList();
        // the inventory always goes (competitions need it); the table files only when they can be told right, and
        // otherwise with the next push: the server keeps what it has when they are left out
        var files = FilesToSend(list, out var complete);
        if (!complete) Log.Warn("[sync] table files not sent this time: the library's records can't be read just now");
        var vpx = Vpx?.Invoke();
        var state = LocalState.Load();
        var frame = state is { Frame: { } wish, FrameState: { } became } ? new FrameReport(wish.Id, became) : null;
        var r = await http.PutAsJsonAsync($"api/v1/agent/inventory", new InventoryRequest(Inventory(list, state), AgentVersion, complete ? files : null, vpx, frame), ct);
        r.EnsureSuccessStatusCode();
        VpxSent = vpx;
    }

    /// <summary>This VPin's VPX as it is now, sent along with the inventory, and what was sent last.</summary>
    public Func<VpxReport?>? Vpx { get; set; }
    public VpxReport? VpxSent { get; private set; }

    /// <summary>The newest agent release the server offered at the last <see cref="PullCompetitionsAsync"/> (0: none).</summary>
    public long LatestRelease { get; private set; }

    /// <summary>How many shared setups (POVs) wait to be installed here, as of the last answer from the server.</summary>
    public int PendingSetups { get; private set; }

    /// <summary>The competitions of the last answer, as the server sent them, with the ones that ended lately: only to show.</summary>
    public IReadOnlyList<AgentCompetition> Offered { get; private set; } = [];

    /// <summary>The library's current list number and this VPin's part in it (null: none), as of the last answer from the server.</summary>
    public long LibraryNumber { get; private set; }
    public string? LibraryRole { get; private set; }
    public string? LibraryNote { get; private set; }

    /// <summary>What the member asked for with /pinbot setup (Volume), as of the last answer (null: a server that doesn't say).</summary>
    public VolumeSettings? Volume { get; private set; }

    /// <summary>What the member asked for with /pinbot setup (Frame), as of the last answer.</summary>
    public FrameWish? Frame { get; private set; }

    /// <summary>The highest <see cref="VolumeChange"/> noted here (on disk: <see cref="ServerLink.VolumeTaken"/>).</summary>
    public long VolumeTaken { get; set; }

    /// <summary>While the server still sends changes, the next request says which are noted, and it lets go of those.</summary>
    long VolumeNoted => Volume is { Changes.Count: > 0 } ? VolumeTaken : 0;

    public async Task<List<SetupInstall>> GetSetupsAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<List<SetupInstall>>("api/v1/agent/setups", ct) ?? [];

    public async Task ReportSetupAsync(long id, SetupInstallResult result, CancellationToken ct = default)
    {
        var r = await http.PutAsJsonAsync($"api/v1/agent/setups/{id}", result, ct);
        if (r.StatusCode != System.Net.HttpStatusCode.NotFound) r.EnsureSuccessStatusCode(); // not found: already settled
    }

    /// <summary>Told with every answer, before its competitions are used: the server's clock minus this PC's (too low by the time the answer travelled).</summary>
    public Action<TimeSpan>? ClockSeen { get; set; }

    /// <summary>Server competitions mapped onto this VPin's actual NVRAM files.</summary>
    public async Task<List<LocalCompetition>> PullCompetitionsAsync(IReadOnlyList<TableInfo> tables, CancellationToken ct = default)
    {
        var resp = await http.GetFromJsonAsync<AgentCompetitionsResponse>($"api/v1/agent/competitions?volume={VolumeNoted}", ct)
                   ?? throw new InvalidDataException("empty competitions response");
        LatestRelease = resp.LatestRelease;
        PendingSetups = resp.Setups;
        (LibraryNumber, LibraryRole, LibraryNote) = (resp.Library, resp.LibraryRole, resp.LibraryNote);
        (Volume, Frame) = (resp.Volume, resp.Frame);
        ClockSeen?.Invoke(resp.ServerTimeUtc - DateTime.UtcNow);
        Offered = [.. resp.Competitions, .. resp.Ended ?? []];
        return Map(resp.Competitions, tables);
    }

    /// <summary>
    /// Like <see cref="PullCompetitionsAsync"/>, but the server holds the request until competitions change from
    /// <paramref name="known"/> (or 25 s pass), so new competitions arrive within a second or two.
    /// </summary>
    public async Task<(List<LocalCompetition> Competitions, long Version, long LatestRelease)> WaitForCompetitionsAsync(
        IReadOnlyList<TableInfo> tables, long known, CancellationToken ct = default)
    {
        var resp = await http.GetFromJsonAsync<AgentCompetitionsResponse>($"api/v1/agent/competitions?known={known}&wait={LiveWaitSeconds}&volume={VolumeNoted}", ct)
                   ?? throw new InvalidDataException("empty competitions response");
        ClockSeen?.Invoke(resp.ServerTimeUtc - DateTime.UtcNow);
        PendingSetups = resp.Setups;
        (LibraryNumber, LibraryRole, LibraryNote) = (resp.Library, resp.LibraryRole, resp.LibraryNote);
        (Volume, Frame) = (resp.Volume, resp.Frame);
        Offered = [.. resp.Competitions, .. resp.Ended ?? []];
        return (Map(resp.Competitions, tables), resp.Version, resp.LatestRelease);
    }

    /// <summary>How long the server holds the waiting request (its maximum): fewer wake-ups than a shorter wait.</summary>
    public const int LiveWaitSeconds = 25;

    /// <summary>Tells the server a table started or no table runs any more (busy, not offline, on cards and status).</summary>
    public async Task SetPlayingAsync(bool playing, CancellationToken ct = default)
    {
        var r = await http.PutAsJsonAsync("api/v1/agent/activity", new AgentActivity(playing), ct);
        r.EnsureSuccessStatusCode();
    }

    /// <summary>Reports which competitions this cabinet is ready for; shown on the Discord card.</summary>
    public async Task PushStatesAsync(IReadOnlyList<CompetitionState> states, CancellationToken ct = default)
    {
        var r = await http.PutAsJsonAsync("api/v1/agent/competition-states", new CompetitionStatesRequest(states), ct);
        r.EnsureSuccessStatusCode();
    }

    /// <summary>One local competition per (competition, NVRAM file): related ROM revisions use different files.</summary>
    public static List<LocalCompetition> Map(IEnumerable<AgentCompetition> competitions, IReadOnlyList<TableInfo> tables) =>
        competitions.SelectMany(c => tables
                .Where(t => t.Eligible && t.NvPath != null && c.RomIds.Contains(t.Rom!, StringComparer.OrdinalIgnoreCase))
                .GroupBy(t => t.NvPath!, StringComparer.OrdinalIgnoreCase)
                .Select(g => new LocalCompetition(c.Id.ToString(), g.First().Rom!, g.Key, c.Title, c.StartsAtUtc, c.EndsAtUtc)))
            .ToList();

    /// <summary>Uploads queued events in batches; removes each one the server answered. Returns how many remain.</summary>
    /// <summary>Whether the PinBot server itself answers at this address right now (its open health address), not something in front of it.</summary>
    public async Task<bool> ServerAnswersAsync(CancellationToken ct = default)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync("healthz", ct));
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("status", out var status) && status.ValueKind == System.Text.Json.JsonValueKind.String && status.GetString() == "ok"
                && doc.RootElement.TryGetProperty("release", out _);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { return false; }
    }

    public async Task<int> FlushOutboxAsync(CancellationToken ct = default)
    {
        var pending = outbox.Pending();
        foreach (var batch in pending.Chunk(100))
        {
            var r = await http.PostAsJsonAsync("api/v1/agent/results", new ResultsRequest(batch), ct);
            r.EnsureSuccessStatusCode();
            var resp = await r.Content.ReadFromJsonAsync<ResultsResponse>(cancellationToken: ct) ?? throw new InvalidDataException("empty results response");
            foreach (var o in resp.Outcomes)
            {
                var ev = batch.FirstOrDefault(e => e.EventId == o.EventId);
                if (ev is null) continue;
                var line = $"[sync] competition {ev.CompetitionId}: {ev.Initials} {ev.Score:N0} -> {o.Status}{(o.Reason is null ? "" : $" ({o.Reason})")}";
                if (o.Status == ResultStatus.Accepted) Log.Good(line); else Log.Warn(line);
                outbox.Remove(o.EventId);
            }
        }
        return outbox.Pending().Count;
    }
}
