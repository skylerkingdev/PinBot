using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PinBot.Contracts;

namespace PinBot.Agent.Library;

/// <summary>
/// What this VPin remembers for the library, in a file of its own (library.json), apart from state.json: a problem here
/// never touches pairing or competitions. Written only once a VPin is the curator's or follows.
/// </summary>
public sealed class LibraryStore
{
    /// <summary>The library folder, once found or chosen (<c>pinbot scan --library DIR</c>).</summary>
    public string? Folder { get; set; }

    /// <summary>Curator's VPin: the curator key (PEM, encrypted with DPAPI for this Windows user) and its public half.</summary>
    public string? ProtectedKey { get; set; }
    public string? PublicKey { get; set; }
    /// <summary>Curator's VPin: the last list published: its number, its hash, and the places of its tables.</summary>
    public long Number { get; set; }
    public string? PublishedSha { get; set; }
    public List<string> PublishedTables { get; set; } = [];

    /// <summary>Follower: the curator's public key, taken from the server, and the newest list seen (number and hash).</summary>
    public string? CuratorKey { get; set; }
    public long SeenNumber { get; set; }
    public string? SeenSha { get; set; }

    public static string FilePath => Path.Combine(LocalState.Dir, "library.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static LibraryStore Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<LibraryStore>(File.ReadAllText(FilePath), Json) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(LocalState.Dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }

    /// <summary>The curator key of this VPin, made the first time it is needed. A key this Windows user can't read is replaced.</summary>
    public string CuratorKeyPem()
    {
        if (ProtectedKey is { } stored)
        {
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser)); }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                Log.Warn("[library] the curator key on this VPin can't be read (another Windows user, or Windows was set up again): making a new one");
            }
        }
        var (pem, pub) = UpdateSigning.NewKey();
        ProtectedKey = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(pem), null, DataProtectionScope.CurrentUser));
        PublicKey = pub;
        Number = 0;
        PublishedSha = null;
        PublishedTables = [];
        Save();
        Log.Good($"[library] this VPin is the curator's: curator key {UpdateSigning.ShortKey(pub)} created");
        return pem;
    }
}

/// <summary>
/// The library on a VPin (docs/LIBRARY.md), build step 1. As the curator's VPin it lists the library folder, signs the
/// list and publishes it; as a follower it checks the curator's list and compares it with its own tables. It writes
/// nothing to any table folder.
///
/// It runs in a task of its own with its own connection, does nothing at all until the server names this VPin the
/// curator's or a follower, works only while no table runs, and keeps every failure to itself: the session loop only
/// ever hands it three values (<see cref="Notify"/>, <see cref="SetIdle"/>, <see cref="FolderChanged"/>), none of which
/// can block or throw.
/// </summary>
public sealed class LibraryWorker(HttpClient http, IReadOnlyList<string> tableDirs)
{
    /// <summary>After the folder changed, this long before it is read: the wait table updates use (a copy still in progress).</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(45);
    static readonly TimeSpan Again = TimeSpan.FromHours(1);
    static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(5);

    volatile string? _role;
    long _number;
    volatile bool _idle;
    int _vpxWhenIdle;
    volatile bool _due;
    long _settleUntilTicks;
    readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>From the server's answer: the library's current list number and this VPin's part in it (null: none).</summary>
    public void Notify(long number, string? role)
    {
        if (role == _role && number == Interlocked.Read(ref _number)) return;
        if (role != _role) (_held, _reported) = (Unknown, null); // a new part: the server knows nothing from this VPin yet
        _role = role;
        Interlocked.Exchange(ref _number, number);
        _due = role is not null;
        Wake();
    }

    /// <summary>Whether no table is running, and how many VPX processes there are then (each sitting on its wheel).</summary>
    public void SetIdle(bool idle, int vpxProcesses)
    {
        Volatile.Write(ref _vpxWhenIdle, vpxProcesses);
        if (idle == _idle) return;
        _idle = idle;
        if (idle && _due) Wake();
    }

    /// <summary>A table file appeared, changed or went: the folder is read again once it has been quiet for a while.</summary>
    public void FolderChanged()
    {
        if (_role is null) return;
        Interlocked.Exchange(ref _settleUntilTicks, (DateTime.UtcNow + Settle).Ticks);
        _due = true;
        Wake();
    }

    void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { } // a pass is already due
    }

    DateTime _checkedVpx;
    bool _vpxStarted;

    /// <summary>
    /// Asked between files and every megabyte: no table may have started. The session loop says so within seconds; a new
    /// VPX process is also looked for here, every two seconds while library work is under way.
    /// </summary>
    bool KeepGoing(CancellationToken ct)
    {
        if (!_idle || ct.IsCancellationRequested) return false;
        if (DateTime.UtcNow - _checkedVpx > TimeSpan.FromSeconds(2))
        {
            _checkedVpx = DateTime.UtcNow;
            _vpxStarted = Native.VpxProcessIds().Count > Volatile.Read(ref _vpxWhenIdle);
        }
        return !_vpxStarted;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var notBefore = DateTime.MinValue;
        string? lastFailure = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var settle = new DateTime(Interlocked.Read(ref _settleUntilTicks), DateTimeKind.Utc);
                var start = settle > notBefore ? settle : notBefore;
                // nothing to do without a part in the library; otherwise a pass when due, idle and settled; the curator's
                // VPin also looks at its folder every hour
                var wait = _role is null ? Timeout.InfiniteTimeSpan
                    : !_due ? (_role == LibraryVPin.Curator ? Again : Timeout.InfiniteTimeSpan) // a follower compares only when something changed
                    : !_idle || _vpxStarted ? TimeSpan.FromSeconds(30)
                    : start > DateTime.UtcNow ? start - DateTime.UtcNow : TimeSpan.Zero;
                if (wait != TimeSpan.Zero)
                {
                    var signalled = await _wake.WaitAsync(wait, ct);
                    if (!signalled && wait == Again) _due = true;
                    _vpxStarted = false;
                    continue; // decide again with what is true now
                }
                if (_role is not { } role) continue;
                _due = false;
                try
                {
                    if (role == LibraryVPin.Curator) await CuratorPassAsync(ct);
                    else await FollowerPassAsync(ct);
                    lastFailure = null;
                    notBefore = DateTime.MinValue;
                }
                catch (LibraryPausedException)
                {
                    _due = true; // a table started: continue after it, from the hashes already kept
                    Log.Info("[library] paused: a table started");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // anything at all (the server, the network, a locked file, a full disk): the library waits and tries again;
                // nothing else in PinBot hears of it
                _due = true;
                notBefore = DateTime.UtcNow + RetryAfterFailure;
                if (lastFailure != ex.Message) Log.Warn($"[library] {ex.GetType().Name}: {ex.Message}; trying again in 5 minutes");
                lastFailure = ex.Message;
            }
        }
    }

    // ---------------- curator ----------------

    /// <summary>What the server was last told is held back: a reason, null (nothing), or not told anything yet.</summary>
    volatile string? _held = Unknown;
    const string Unknown = "\0";

    /// <summary>
    /// Lists the library folder and publishes the list when it changed. Nothing is published when the folder can't be
    /// reached or more than a fifth of the tables are gone (an unplugged drive must never empty the library): that is
    /// logged and reported to the server instead.
    /// </summary>
    internal async Task CuratorPassAsync(CancellationToken ct)
    {
        var store = LibraryStore.Load();
        var (dir, problem) = LibraryFolder.Pick(tableDirs, store.Folder);
        if (dir is null) { await HoldAsync(problem!, ct); return; }
        if (!Directory.Exists(dir))
        {
            await HoldAsync($"the library folder {dir} can't be reached: nothing was published", ct);
            return;
        }
        if (store.Folder is null)
        {
            store.Folder = dir;
            store.Save();
            Log.Info($"[library] library folder: {dir}");
        }
        var pem = store.CuratorKeyPem();

        var cache = new HashCache(Path.Combine(LocalState.Dir, "library-cache.json"));
        var skipped = new List<string>();
        LibraryList list;
        try { list = LibraryFolder.Build(dir, cache, () => KeepGoing(ct), skipped); }
        finally { cache.Save(); }
        foreach (var s in skipped) Log.Warn($"[library] left out: {s}");

        var json = list.ToJson();
        var sha = UpdateSigning.Sha256Hex(json);
        var onServer = Interlocked.Read(ref _number);
        if (sha == store.PublishedSha && onServer == store.Number)
        {
            if (_held is not null) await HoldAsync(null, ct); // the folder is as published again
            return;
        }
        var places = list.Tables.Select(t => t.Files[0].Place).ToList();
        if (LostMuch(store.PublishedTables, places) is { } lost)
        {
            await HoldAsync(lost, ct);
            return;
        }

        var number = Math.Max(store.Number, onServer) + 1;
        var signed = UpdateSigning.SignLibrary(pem, number, json);
        var r = await http.PutAsJsonAsync("api/v1/agent/library/list", new LibraryPublishRequest(store.PublicKey!, signed), ct);
        if (r.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) return; // Library was turned off, or another VPin is the curator's now
        r.EnsureSuccessStatusCode();
        store.Number = number;
        store.PublishedSha = sha;
        store.PublishedTables = places;
        store.Save();
        Interlocked.Exchange(ref _number, number);
        _held = null; // the server clears it with a published list
        Log.Good($"[library] list {number} published: {list.Tables.Count} tables (curator key {UpdateSigning.ShortKey(store.PublicKey!)}; {cache.Reads} files read)");
    }

    /// <summary>
    /// Why a new list must not be published by itself, or null: more than a fifth of the tables of the list before
    /// are not in it.
    /// </summary>
    internal static string? LostMuch(IReadOnlyCollection<string> published, IReadOnlyCollection<string> now)
    {
        if (published.Count == 0) return null;
        var gone = published.Except(now, StringComparer.OrdinalIgnoreCase).Count();
        return gone * 5 > published.Count
            ? $"{gone} of {published.Count} tables would be removed from everyone: the list was not published"
            : null;
    }

    /// <summary>Logs why a list is held back and tells the server (shown by /pinbot library); null takes it back.</summary>
    async Task HoldAsync(string? why, CancellationToken ct)
    {
        if (why == _held) return;
        if (why is not null) Log.Warn($"[library] {why}");
        await ReportAsync(new LibraryReport(Interlocked.Read(ref _number), Problem: why), ct);
        _held = why;
    }

    // ---------------- follower ----------------

    volatile LibraryReport? _reported;

    /// <summary>
    /// Fetches the curator's list, checks it (signature, number, places) and compares it with this VPin's library
    /// folder: tables to get, tables that differ, tables already the same. Reports the counts; changes no table file.
    /// </summary>
    internal async Task FollowerPassAsync(CancellationToken ct)
    {
        if (Interlocked.Read(ref _number) == 0) return; // the curator's VPin has not published a list yet
        var store = LibraryStore.Load();
        var (dir, problem) = LibraryFolder.Pick(tableDirs, store.Folder);
        if (dir is not null && !Directory.Exists(dir)) (dir, problem) = (null, $"the library folder {dir} can't be reached");
        if (dir is null)
        {
            await ReportOnceAsync(new LibraryReport(Interlocked.Read(ref _number), Problem: problem), ct);
            return;
        }
        if (store.Folder is null)
        {
            store.Folder = dir;
            store.Save();
            Log.Info($"[library] library folder: {dir}");
        }

        using var resp = await http.GetAsync("api/v1/agent/library/list", ct);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) return; // off, or no longer following
        resp.EnsureSuccessStatusCode();
        var answer = await resp.Content.ReadFromJsonAsync<LibraryListResponse>(cancellationToken: ct);
        if (answer is not { PublicKey: { Length: > 0 } key, List: { } signed }) return;

        // the curator's key comes from the server: on the first follow, and when the curator's VPin has a new one
        if (store.CuratorKey != key)
        {
            if (store.CuratorKey is null) Log.Info($"[library] following the library: curator key {UpdateSigning.ShortKey(key)}");
            else Log.Warn($"[library] the curator's key changed: {UpdateSigning.ShortKey(store.CuratorKey)} -> {UpdateSigning.ShortKey(key)}");
            store.CuratorKey = key;
            store.SeenNumber = 0;
            store.SeenSha = null;
            store.Save();
        }

        var refusal = LibraryCheck.Refusal(signed, key, store.SeenNumber, store.SeenSha);
        var list = refusal is null ? LibraryList.Parse(signed.List) : null;
        refusal ??= LibraryCheck.ListProblem(list);
        LibraryComparison? counts = null;
        if (refusal is null)
        {
            var cache = new HashCache(Path.Combine(LocalState.Dir, "library-cache.json"));
            try { (counts, refusal) = LibraryCheck.Compare(list!, dir, cache, () => KeepGoing(ct)); }
            finally { cache.Save(); }
        }
        if (refusal is not null || counts is null)
        {
            Log.Warn($"[library] list {signed.Number} refused: {refusal}");
            await ReportOnceAsync(new LibraryReport(signed.Number, Problem: $"list {signed.Number} refused: {refusal}"), ct);
            return;
        }
        if (store.SeenNumber != signed.Number || store.SeenSha != signed.ListSha256)
        {
            store.SeenNumber = signed.Number;
            store.SeenSha = signed.ListSha256;
            store.Save();
        }
        var report = new LibraryReport(signed.Number, counts.ToGet, counts.Differ, counts.Same);
        if (report != _reported) Log.Info($"[library] list {signed.Number}: {counts.ToGet} tables to get, {counts.Differ} differ, {counts.Same} the same (nothing is copied yet)");
        await ReportOnceAsync(report, ct);
    }

    async Task ReportOnceAsync(LibraryReport report, CancellationToken ct)
    {
        if (report == _reported) return;
        await ReportAsync(report, ct);
        _reported = report;
    }

    async Task ReportAsync(LibraryReport report, CancellationToken ct)
    {
        using var r = await http.PutAsJsonAsync("api/v1/agent/library/report", report, ct);
        if (r.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) return; // off, or no part in it any more
        r.EnsureSuccessStatusCode();
    }
}
