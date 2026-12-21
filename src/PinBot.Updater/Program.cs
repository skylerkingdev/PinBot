using System.Reflection;
using System.Text.Json;
using PinBot.Contracts;
using PinBot.Updater;

// Keeps a PinBot server on the releases its maintainer publishes, without anyone logging in to the host:
//   pinbot-updater                  check every hour (PINBOT_UPDATE_INTERVAL_MINUTES) and install what is due
//   pinbot-updater --healthcheck    healthy while the server image is present
//   pinbot-updater --recreate-self  run in a throwaway container: replaces the updater container with its new image
//   pinbot-updater --refresh-images look at the other services' images once, now (the weekly look; CI tries it this way)
// Settings (env): PINBOT_UPDATE_RING early|stable (default stable), PINBOT_UPDATE_DELAY_HOURS (48), PINBOT_UPDATE_REPO
// (default: the repository this build came from), PINBOT_UPDATE_TOKEN (optional: a GitHub token raises the rate limit).
// State (installed release, an unfinished swap, refused releases) lives in /state/updater.json; the server reads it to
// announce skipped releases and a nightly backup that stopped.
// Once a week the other services (database, Tailscale, backup) get the current image of the tag they run (ImageRefresh).
var composeDir = Environment.GetEnvironmentVariable("PINBOT_COMPOSE_DIR") ?? "/deploy";
var stateDir = Environment.GetEnvironmentVariable("PINBOT_UPDATE_STATE") ?? "/state";
var docker = new Docker(composeDir);
// not disposed: ProcessExit runs after the top-level code returns (every --healthcheck), and Cancel on a disposed source
// throws, which made each health check fail
var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Cancel();

if (args.Contains("--healthcheck"))
    return await docker.ImageExistsAsync(Docker.ServerCurrent, CancellationToken.None) ? 0 : 1;
await docker.UseHostProjectPathAsync(CancellationToken.None);
if (args.Contains("--recreate-self"))
{
    if (!docker.Ready) { Log("cannot find this project's folder on the host: the updater is not replaced"); return 1; }
    await Task.Delay(TimeSpan.FromSeconds(3)); // let the old updater finish writing its log line
    // The old updater is removed before the new one is created, and nothing else would create it. So this helper does
    // not give up until that is done, and Docker starts it again after a restart (--restart always). Once an updater
    // from its own image runs, or it created one, it removes its own container: nothing of it is left on the server,
    // whichever updater started it (an earlier one starts it without a name, so nobody else could remove it).
    var me = Environment.GetEnvironmentVariable("HOSTNAME") ?? "";
    var mine = await docker.ContainerImageAsync(me, CancellationToken.None);
    while (!stop.IsCancellationRequested)
    {
        bool done = mine is not null && await docker.ServiceImageAsync("updater", CancellationToken.None) == mine
                    && await docker.ContainerStateAsync("updater", CancellationToken.None) is { Status: "running" };
        if (!done)
        {
            if (await docker.TryRecreateAsync("updater", CancellationToken.None) is { } error) Log($"replacing the updater failed: {error}; tried again");
            // created, whatever image the project's file names for it: an updater is never replaced twice by one helper
            else done = true;
        }
        if (done)
        {
            if (me.Length > 0) await docker.RunAsync(CancellationToken.None, "rm", "-f", me); // ends this process
            return 0;
        }
        try { await Task.Delay(TimeSpan.FromSeconds(20), stop.Token); } catch (OperationCanceledException) { break; }
    }
    return 0;
}

if (args.Contains("--refresh-images"))
{
    if (!docker.Ready) { Log("cannot find this project's folder on the host: images are not looked at"); return 1; }
    var once = UpdaterState.Load(stateDir);
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    await new ImageRefresh(docker, once, Log, async ct =>
    {
        try { using var answer = await client.GetAsync("http://server:8080/healthz", ct); return answer.IsSuccessStatusCode; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return false; }
    })
    {
        // the waits can be shortened for a trial run
        Steady = TimeSpan.FromSeconds(double.TryParse(Environment.GetEnvironmentVariable("PINBOT_REFRESH_STEADY_SECONDS"), out var steady) ? steady : 30),
    }.RunAsync(stop.Token);
    return once.Refresh is null ? 0 : 1;
}

static string? Meta(string key) => typeof(Ring).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .FirstOrDefault(a => a.Key == key)?.Value is { Length: > 0 } v ? v : null;
static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v.Trim() : null;

var publicKey = Meta("UpdatePublicKey");
var repo = Env("PINBOT_UPDATE_REPO") ?? Meta("UpdateRepo");
var early = string.Equals(Env("PINBOT_UPDATE_RING"), "early", StringComparison.OrdinalIgnoreCase);
var delay = TimeSpan.FromHours(double.TryParse(Env("PINBOT_UPDATE_DELAY_HOURS"), out var h) ? h : 48);
var every = TimeSpan.FromMinutes(double.TryParse(Env("PINBOT_UPDATE_INTERVAL_MINUTES"), out var m) && m >= 5 ? m : 60);
if (publicKey is null || repo is null)
{
    Log("this updater was built without a release key or repository: it does nothing (development build)");
    await Task.Delay(Timeout.Infinite, stop.Token).ContinueWith(_ => { });
    return 0;
}
if (!docker.Ready)
    Log("cannot find this project's folder on the host (the /deploy mount): releases are checked but not installed. " +
        "Start the project from its own folder (Container Manager → Project → Build).");

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
var releases = new GitHubReleases(http, repo, Env("PINBOT_UPDATE_TOKEN"));
var state = UpdaterState.Load(stateDir);
DateTime? switchingSince = null;
bool switchStuckSaid = false;
var images = new ImageRefresh(docker, state, Log, async ct => await RunningReleaseAsync(ct) is not null);
Log($"watching {repo} releases, {(early ? "early ring: installs each release at once" : $"stable ring: installs a release once it has been out {delay.TotalHours:0} h")}");

try { await RecoverAsync(stop.Token); }
catch (Exception ex) when (ex is not OperationCanceledException) { Log($"recovery failed: {ex.Message}"); }

while (!stop.IsCancellationRequested)
{
    try { await PassAsync(); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
    catch (Exception ex) { Log($"check failed: {ex.Message}"); } // the network, GitHub or Docker: next hour
    try { await UpkeepAsync(stop.Token); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
    catch (Exception ex) { Log($"upkeep failed: {ex.Message}"); }
    // a server (or another service) this updater removed and could not create again is the only thing that can't wait for the next hour
    try { await Task.Delay(state.ServerRemoved || state.Pending is not null || state.Refresh is not null ? TimeSpan.FromMinutes(1) : every, stop.Token); } catch (OperationCanceledException) { break; }
}
return 0;

// At start: finish what a stopped updater left (a NAS reboot or a Build during a swap), and learn the running release
// when the state was lost, so a stable server does not jump ahead of its 48 hours.
async Task RecoverAsync(CancellationToken ct)
{
    await GoBackAsync(ct);
    await RestoreAsync(ct);
    await images.GoBackAsync(ct);
    if (state.Installed == 0 && await RunningReleaseAsync(ct) is { } running)
    {
        state.Adopt(running);
        Log($"the server runs release {running}: counted as installed");
    }
}

// A swap that never finished: the image that ran before becomes the server's image again, and only then is the server
// replaced. Until that tag is back, nothing else may create the server: it would start the image that was never
// checked. So an error here leaves the swap pending, and it is tried again.
async Task GoBackAsync(CancellationToken ct)
{
    if (state.Pending is not { } p || !docker.Ready) return;
    Log($"a swap to release {p.Version} was interrupted: going back to the server that ran before");
    if (p.PreviousImage is { } previous && await docker.ImageIdAsync(previous, ct) is not null)
    {
        await docker.CheckedAsync(ct, "tag", previous, Docker.ServerCurrent);
        if (await ReplaceServerAsync(ct) is { } error) Log($"going back failed: {error}");
    }
    // nothing to go back to: the server keeps the image it has, and that release counts as installed only once the
    // server itself reports it (PassAsync), exactly as after a swap
    else Log("the server image from before is no longer here: the server stays as it is");
    state.ClearPending(); // not refused: nothing says the release itself was at fault; it is tried again
}

// The server's container is removed before the new one is created. That it was removed is written down first, so a
// server left without a container (Docker failed in between, or the NAS went down) is created again by RestoreAsync.
async Task<string?> ReplaceServerAsync(CancellationToken ct)
{
    state.SetServerRemoved(true);
    var error = await docker.TryRecreateAsync("server", ct);
    if (error is null) state.SetServerRemoved(false);
    return error;
}

// Only ever after this updater removed the container itself: a project that is just being built is left to its builder.
// Done only once the server's container runs: one that was created and never started, or that stopped, is started.
async Task RestoreAsync(CancellationToken ct)
{
    if (!state.ServerRemoved || !docker.Ready) return;
    if (await docker.ContainerStateAsync("server", ct) is not { Status: "running" or "restarting" })
    {
        Log("the server is not running (replacing it was interrupted): starting it");
        if (await docker.UpAsync("server", ct) is { } error) { Log($"starting the server failed: {error}; tried again in a minute"); return; }
        if (await docker.ContainerStateAsync("server", ct) is not { Status: "running" or "restarting" }) return; // looked at again in a minute
    }
    state.SetServerRemoved(false);
}

// What is not a release: the newest nightly backup is noted for the server (which says in Discord when backups have
// stopped), and once a week the other services' images are looked at. Never while the server or this updater is
// being replaced.
async Task UpkeepAsync(CancellationToken ct)
{
    var backups = Path.Combine(composeDir, "backups"); // where the project's backup service writes (docker-compose.yml)
    if (Directory.Exists(backups))
    {
        var newest = new DirectoryInfo(backups).EnumerateFiles("pinbot-*.dump").Select(f => (DateTime?)f.LastWriteTimeUtc).Max();
        state.SetBackup(DateTime.UtcNow, newest);
    }
    if (state.Pending is not null || state.ServerRemoved || !docker.Ready || !images.Due(DateTime.UtcNow)) return;
    if (await SelfSwitchAsync(ct)) return; // this updater is replaced any moment: the new one looks
    await images.RunAsync(ct);
}

async Task PassAsync()
{
    var ct = stop.Token;
    bool switching = await SelfSwitchAsync(ct);
    // a swap an error cut short (Docker failing between two steps): back to the server that ran before, as at a start
    if (state.Pending is not null) await GoBackAsync(ct);
    await RestoreAsync(ct);
    if (state.ServerRemoved) return; // first the server, then anything new
    // This updater is being replaced any moment: a swap begun now would be cut off half way. A switch that is still
    // not done after an hour is stuck, and the server's updates do not wait on it any longer.
    if (switching)
    {
        switchingSince ??= DateTime.UtcNow;
        if (DateTime.UtcNow - switchingSince < TimeSpan.FromHours(1)) return;
        if (!switchStuckSaid) Log("switching to the updater of this release has not finished in an hour: server updates go on with this updater meanwhile");
        switchStuckSaid = true;
        // the helper is taken away first: one that got through at last would stop this updater in the middle of a
        // swap. The next check starts a new one.
        await docker.RunAsync(ct, "rm", "-f", Docker.SwitchHelper);
        switchingSince = null; // the new helper gets its own hour
    }
    else { switchingSince = null; switchStuckSaid = false; }
    var current = state.Installed;
    var all = await releases.ListAsync(ct);
    if (Ring.Choose(all, early, delay, DateTime.UtcNow, current, state.Refused) is not { } next) return;
    if (!docker.Ready) { Log($"release {next.Version} is due, but this project's folder on the host is unknown: not installed"); return; }

    var r = await releases.FetchAsync(next, ct);
    if (r is null || r.Version != next.Version)
    {
        state.Refuse(next.Version, "its description could not be read");
        Log($"release {next.Version} refused: server-release.json is missing, unreadable or for another release");
        return;
    }
    if (!UpdateSigning.VerifyServer(r, publicKey))
    {
        state.Refuse(r.Version, "its signature does not match this server's release key");
        Log($"release {r.Version} refused: signature does not match");
        return;
    }

    Log($"installing release {r.Version} (now {(current > 0 ? current.ToString() : "unverified")})");
    await docker.CheckedAsync(ct, "pull", r.ServerImage);
    var newId = await docker.ImageIdAsync(r.ServerImage, ct) ?? throw new InvalidOperationException($"pulled {r.ServerImage} but cannot find it");
    var oldId = await docker.ImageIdAsync(Docker.ServerCurrent, ct);
    if (oldId == newId)
    {
        // The server's image is already this one (a fresh install pulled it as :latest, or a swap that could not go
        // back left it there): nothing to swap. It still counts as installed only once the server itself reports
        // this release, like after any swap.
        if (await RunningReleaseAsync(ct) != r.Version)
        {
            Log($"release {r.Version} is the server's image, but the server does not report it: not counted as installed; looked at again at the next check");
            return;
        }
        state.Install(r.Version);
        Log($"release {r.Version} was already running");
        await AfterInstallAsync(r, newId, oldId, ct);
        return;
    }

    // remembered before anything changes: an updater stopped half way puts this server back at its next start
    state.BeginSwap(r.Version, oldId);
    if (oldId is not null) await docker.CheckedAsync(ct, "tag", oldId, Docker.ServerPrevious);
    await docker.CheckedAsync(ct, "tag", newId, Docker.ServerCurrent);
    var (failure, releaseAtFault) = await SwapAsync(r.Version, ct);
    if (failure is null)
    {
        state.Install(r.Version);
        Log($"release {r.Version} is running");
        await AfterInstallAsync(r, newId, oldId, ct);
        return;
    }

    Log($"release {r.Version} failed: {failure}");
    if (oldId is not null)
    {
        Log($"going back to {(current > 0 ? $"release {current}" : "the previous image")}");
        // if this throws, the swap stays pending and the next check goes back first (GoBackAsync): the new image is
        // never started without its health check
        await docker.CheckedAsync(ct, "tag", oldId, Docker.ServerCurrent);
        if (await ReplaceServerAsync(ct) is { } stillBroken)
            Log($"going back failed too: {stillBroken}. It is tried again every minute.");
    }
    else Log("there is no previous server image to go back to");
    state.ClearPending();
    // Docker itself failing (a busy port, a typo in .env) is not the release's fault: tried again, up to 3 times
    if (releaseAtFault || state.CountFailure(r.Version) >= 3)
        state.Refuse(r.Version, "the server did not start with it, so this server went back to the previous release");
}

// Recreates the server from its new image and waits until it reports that release. A slow start (a long database
// migration) is given up to 30 minutes; a server that stops or restarts has failed, whatever the time.
async Task<(string? Failure, bool ReleaseAtFault)> SwapAsync(long version, CancellationToken ct)
{
    if (await ReplaceServerAsync(ct) is { } error) return (error, false);
    var until = DateTime.UtcNow + TimeSpan.FromMinutes(30);
    while (DateTime.UtcNow < until)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), ct);
        if (await RunningReleaseAsync(ct) == version) return (null, false);
        if (await docker.ContainerStateAsync("server", ct) is { } s && (s.Restarts > 0 || s.Status is "exited" or "dead"))
            return ($"the server stopped ({s.Status}, restarted {Plural.Of(s.Restarts, "time")}) before it was ready", true);
    }
    return ("the server did not report the new release within 30 minutes", true);
}

// The server answers /healthz with its release number once it has started (database migrated, ready for requests).
async Task<long?> RunningReleaseAsync(CancellationToken ct)
{
    try
    {
        using var doc = JsonDocument.Parse(await http.GetStringAsync("http://server:8080/healthz", ct));
        // anything but a number (null, text, not an object at all) is "unknown", never an error
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("release", out var rel)
               && rel.ValueKind == JsonValueKind.Number && rel.TryGetInt64(out var running) ? running : null;
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return null; }
}

async Task AfterInstallAsync(ServerRelease r, string newId, string? oldId, CancellationToken ct)
{
    // keep the running release and the one before it (for a rollback); older releases only take disk space
    await docker.PruneAsync(Docker.ServerCurrent.Split(':')[0], [newId, oldId], ct);
    await UpdateSelfAsync(r, ct);
}

// After a successful server update: if the release carries a different updater, switch to it. A container cannot
// replace itself (it would be stopped half way), so a throwaway container with the new image does the swap.
async Task UpdateSelfAsync(ServerRelease r, CancellationToken ct)
{
    var self = Environment.GetEnvironmentVariable("HOSTNAME");
    var tag = Environment.GetEnvironmentVariable("PINBOT_UPDATER_IMAGE");
    if (self is null || tag is null) return;
    var repository = tag.Split(':')[0];
    if (r.UpdaterImage == state.Updater)
    {
        // the switch is done: images of earlier updaters can go (the running one is in use and stays)
        await docker.PruneAsync(repository, [await docker.ImageIdAsync(tag, ct)], ct);
        return;
    }
    await docker.CheckedAsync(ct, "pull", r.UpdaterImage);
    await docker.CheckedAsync(ct, "tag", r.UpdaterImage, tag);
    state.SetUpdater(r.UpdaterImage);
    await SelfSwitchAsync(ct);
}

// Whether this updater is the one its image tag names, looked at on every check, so a switch that did not happen
// (the NAS restarted, the helper was lost) is started again. The helper replaces this container; the updater it
// creates removes the helper, if the helper has not removed itself already. True while a switch is under way.
async Task<bool> SelfSwitchAsync(CancellationToken ct)
{
    var self = Environment.GetEnvironmentVariable("HOSTNAME");
    var tag = Environment.GetEnvironmentVariable("PINBOT_UPDATER_IMAGE");
    if (self is null || tag is null || !docker.Ready) return false;
    if (await docker.ImageIdAsync(tag, ct) is not { } wanted || await docker.ContainerImageAsync(self, ct) is not { } mine) return false;
    if (wanted == mine)
    {
        await docker.RunAsync(ct, "rm", "-f", Docker.SwitchHelper); // done, or there never was one
        return false;
    }
    if (await docker.ContainerStateAsync(Docker.SwitchHelper, ct, byName: true) is { Status: "running" or "restarting" }) return true; // at work
    Log("switching to the updater of this release");
    await docker.RunAsync(ct, "rm", "-f", Docker.SwitchHelper);
    await docker.CheckedAsync(ct, "run", "-d", "--restart", "always", "--name", Docker.SwitchHelper, "--volumes-from", self, tag, "--recreate-self");
    return true;
}

static void Log(string line) => Console.WriteLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z {line}");
