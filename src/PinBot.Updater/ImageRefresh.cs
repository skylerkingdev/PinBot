using PinBot.Contracts;

namespace PinBot.Updater;

/// <summary>
/// Keeps the project's other services (database, Tailscale, backup) on the current image of the tag they already run:
/// "postgres:16-alpine" gets PostgreSQL 16's fixes, never PostgreSQL 17. Once a week each tag is fetched again, and a
/// service whose tag now names a newer image is replaced the way the server is: what ran before is written down
/// first, the container must come up and stay up (its own health check, where it has one), and the server must still
/// answer. If not, the service goes back to the image it had, and that newer image is not tried again.
///
/// Nothing here reads or changes the project's file: a new major version, a new service or a new setting is its
/// owner's to apply (docs/DEPLOY-NAS.md). The server and the updater are never touched here; releases move those.
/// </summary>
public sealed class ImageRefresh(Docker docker, UpdaterState state, Action<string> log, Func<CancellationToken, Task<bool>> serverAnswers)
{
    public static readonly TimeSpan Every = TimeSpan.FromDays(7);
    /// <summary>How long a replaced service gets to be ready, how often it is looked at, and how long one without a health check must stay up.</summary>
    public TimeSpan Limit { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan Steady { get; init; } = TimeSpan.FromSeconds(30);

    static readonly string[] Own = ["server", "updater"];

    public bool Due(DateTime now) => state.Refresh is not null || state.ImagesCheckedUtc is not { } last || now - last >= Every || now < last;

    /// <summary>A refresh that never finished (the NAS went down, Docker failed): the service gets the image it had.</summary>
    public async Task GoBackAsync(CancellationToken ct)
    {
        if (state.Refresh is not { } p || !docker.Ready) return;
        log($"refreshing {p.Service} was interrupted: going back to the image it had");
        if (await docker.ImageIdAsync(p.PreviousImage, ct) is null)
            log($"the image {p.Service} had is no longer here: it stays as it is");
        else
        {
            await docker.CheckedAsync(ct, "tag", p.PreviousImage, p.Image);
            if (await docker.TryRecreateAsync(p.Service, ct) is { } error) { log($"going back failed: {error}; tried again in a minute"); return; }
        }
        state.EndRefresh(refused: null); // not refused: nothing says the image was at fault
    }

    public async Task RunAsync(CancellationToken ct)
    {
        await GoBackAsync(ct);
        if (state.Refresh is not null || !docker.Ready) return;
        if (await docker.ServicesAsync(ct) is not { } services) { log("the project's services could not be listed: images not looked at"); return; }
        foreach (var service in services.Where(s => !Own.Contains(s)))
        {
            // no container: not this updater's to create. A name with a digest never moves.
            if (await docker.ServiceImageNameAsync(service, ct) is not { } running || running.Name.Contains('@')) continue;
            var (pulled, why) = await docker.RunAsync(ct, "pull", running.Name);
            if (pulled != 0) log($"{running.Name} could not be fetched: {why.Split('\n')[^1]}");
            if (await docker.ImageIdAsync(running.Name, ct) is not { } newer || newer == running.Id) continue;
            if (state.RefusedImages.Contains(newer))
            {
                // fetched again, and still the one that did not run: the tag goes back to what runs, so that building
                // the project by hand does not start it either
                await docker.RunAsync(ct, "tag", running.Id, running.Name);
                continue;
            }
            await ReplaceAsync(service, running.Name, running.Id, newer, ct);
            if (state.Refresh is not null) return; // going back failed: first that (every minute), then the rest
        }
        state.SetImagesChecked(DateTime.UtcNow);
    }

    async Task ReplaceAsync(string service, string image, string before, string newer, CancellationToken ct)
    {
        bool serverUp = await serverAnswers(ct);
        log($"{service}: a newer {image} is out, replacing its container");
        state.BeginRefresh(service, image, before); // before anything changes, as for a server swap
        var failure = await docker.TryRecreateAsync(service, ct) ?? await WaitReadyAsync(service, ct)
                      ?? (serverUp && !await ServerStillAnswersAsync(ct) ? "the server stopped answering afterwards" : null);
        if (failure is null)
        {
            state.EndRefresh(refused: null);
            await docker.RunAsync(ct, "rmi", before); // still used by another service: Docker keeps it until that one moved too
            log($"{service} runs the newer {image}");
            return;
        }
        log($"{service} did not run with the newer {image} ({failure}): going back to the image it had");
        // if either step fails, the refresh stays written down and GoBackAsync finishes it
        await docker.CheckedAsync(ct, "tag", before, image);
        if (await docker.TryRecreateAsync(service, ct) is { } error) { log($"going back failed: {error}; tried again in a minute"); return; }
        state.EndRefresh(refused: newer);
        log($"{service} is back on the image it had; that newer image is not tried again");
    }

    /// <summary>Null once the service's container is up: healthy by its own check, or running without a restart for a while.</summary>
    async Task<string?> WaitReadyAsync(string service, CancellationToken ct)
    {
        var until = DateTime.UtcNow + Limit;
        DateTime? steadySince = null;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(Poll, ct);
            if (await docker.HealthAsync(service, ct) is not { } s) continue;
            if (s.Restarts > 0 || s.Status is "exited" or "dead") return $"it stopped ({s.Status}, restarted {Plural.Of(s.Restarts, "time")})";
            if (s.Health == "unhealthy") return "its own health check fails";
            if (s.Status != "running") { steadySince = null; continue; }
            if (s.Health == "healthy") return null;
            if (s.Health != "none") continue; // its health check has not answered yet
            steadySince ??= DateTime.UtcNow;
            if (DateTime.UtcNow - steadySince >= Steady) return null;
        }
        return $"it was not ready within {Limit.TotalMinutes:0} minutes";
    }

    async Task<bool> ServerStillAnswersAsync(CancellationToken ct)
    {
        for (var until = DateTime.UtcNow + TimeSpan.FromMinutes(2); DateTime.UtcNow < until; await Task.Delay(Poll, ct))
            if (await serverAnswers(ct)) return true;
        return false;
    }
}
