using System.Diagnostics;

namespace PinBot.Updater;

/// <summary>
/// The docker CLI (and its compose plugin) against the host's Docker through the mounted socket. Only the PinBot
/// project's server and updater are changed for a release; the database, Tailscale and backups keep running, and are
/// replaced only for a newer image of the tag they already run (ImageRefresh).
/// </summary>
public sealed class Docker(string composeDir)
{
    string _composeDir = composeDir;

    /// <summary>Whether compose can be run with paths the host understands (see <see cref="UseHostProjectPathAsync"/>).</summary>
    public bool Ready { get; private set; }

    /// <summary>
    /// Compose resolves the project's relative paths (./data/...) against its project directory and hands them to the
    /// host's Docker, which knows only host paths. Inside this container the project is mounted at /deploy, a path the
    /// host does not have. So: find the host folder behind that mount (from Docker itself), make the same path exist in
    /// here as a link to /deploy, and run compose from it; every path compose produces is then a real host path.
    /// If that cannot be done, <see cref="Ready"/> stays false and nothing is ever recreated: guessing wrong paths would
    /// create a server that cannot start.
    /// </summary>
    public async Task UseHostProjectPathAsync(CancellationToken ct)
    {
        var self = Environment.GetEnvironmentVariable("HOSTNAME");
        if (self is null) return;
        var (exit, source) = await RunAsync(ct, "inspect", "--format",
            "{{range .Mounts}}{{if eq .Destination \"" + _composeDir + "\"}}{{.Source}}{{end}}{{end}}", self);
        source = source.Trim();
        if (exit != 0 || !source.StartsWith('/')) return;
        if (source != _composeDir && !Directory.Exists(source) && !File.Exists(source))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            Directory.CreateSymbolicLink(source, _composeDir);
        }
        // the host path, seen from in here, must be this project (not some unrelated folder that happens to exist)
        if (!File.Exists(Path.Combine(source, "docker-compose.yml"))) return;
        _composeDir = source;
        Ready = true;
    }

    /// <summary>
    /// The image the server service runs (compose's `image:`). A fresh `docker compose up` pulls it once; from then on the
    /// updater re-points this local tag at each verified release, so a restart runs what was verified, never a newer pull.
    /// </summary>
    public static string ServerCurrent => Environment.GetEnvironmentVariable("PINBOT_SERVER_IMAGE") is { Length: > 0 } v
        ? v : "ghcr.io/skylerkingdev/pinbot-server:latest";
    public const string ServerPrevious = "pinbot-server:previous";
    /// <summary>The container that replaces the updater with a new one (it can't replace itself).</summary>
    public const string SwitchHelper = "pinbot-updater-switch";

    public async Task<(int Exit, string Output)> RunAsync(CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("docker CLI not found");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, ((await stdout) + (await stderr)).Trim());
    }

    public async Task CheckedAsync(CancellationToken ct, params string[] args)
    {
        var (exit, output) = await RunAsync(ct, args);
        if (exit != 0) throw new InvalidOperationException($"docker {string.Join(' ', args)} failed ({exit}): {output}");
    }

    public async Task<bool> ImageExistsAsync(string image, CancellationToken ct) =>
        (await RunAsync(ct, "image", "inspect", image)).Exit == 0;

    /// <summary>The image's ID (sha256:…), or null if there is no such image here.</summary>
    public async Task<string?> ImageIdAsync(string image, CancellationToken ct)
    {
        var (exit, output) = await RunAsync(ct, "image", "inspect", "--format", "{{.Id}}", image);
        return exit == 0 && output.StartsWith("sha256:", StringComparison.Ordinal) ? output.Trim() : null;
    }

    string[] Compose(params string[] args) =>
        ["compose", "--project-directory", _composeDir, "-f", Path.Combine(_composeDir, "docker-compose.yml"), .. args];

    /// <summary>
    /// Replaces one service's container of the PinBot project with one from the image already here, leaving the others
    /// running. Never pulls: the updater put exactly the verified image under the service's tag, and a pull would swap
    /// in whatever the registry's tag points at now.
    ///
    /// The old container is removed and a new one created, not recreated in place (<c>up --force-recreate</c>): an
    /// in-place recreate first renames the old container to "&lt;id&gt;_&lt;name&gt;", and Synology's Container Manager
    /// keeps showing that temporary name afterwards and can then neither stop nor build the project.
    /// </summary>
    public async Task<string?> TryRecreateAsync(string service, CancellationToken ct)
    {
        var (gone, why) = await RunAsync(ct, Compose("rm", "-s", "-f", service));
        if (gone != 0) return $"docker compose rm {service} failed ({gone}): {why}";
        var (exit, output) = await RunAsync(ct, Compose("up", "-d", "--no-deps", "--pull", "never", service));
        return exit == 0 ? null : $"docker compose up {service} failed ({exit}): {output}";
    }

    /// <summary>Creates the service's container if there is none and starts it, from the image already here. Replaces nothing.</summary>
    public async Task<string?> UpAsync(string service, CancellationToken ct)
    {
        var (exit, output) = await RunAsync(ct, Compose("up", "-d", "--no-deps", "--pull", "never", service));
        return exit == 0 ? null : $"docker compose up {service} failed ({exit}): {output}";
    }

    /// <summary>The ID (sha256:…) of the image a container was made from, or null.</summary>
    public async Task<string?> ContainerImageAsync(string container, CancellationToken ct)
    {
        if (container.Length == 0) return null;
        var (exit, output) = await RunAsync(ct, "inspect", "--format", "{{.Image}}", container);
        return exit == 0 && output.StartsWith("sha256:", StringComparison.Ordinal) ? output.Trim() : null;
    }

    /// <summary>The ID of the image the service's container was made from, or null when it has none.</summary>
    public async Task<string?> ServiceImageAsync(string service, CancellationToken ct)
    {
        var (exit, id) = await RunAsync(ct, Compose("ps", "-a", "-q", service));
        id = id.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        return exit == 0 ? await ContainerImageAsync(id, ct) : null;
    }

    /// <summary>The names of the project's services, as its file lists them.</summary>
    public async Task<IReadOnlyList<string>?> ServicesAsync(CancellationToken ct)
    {
        var (exit, output) = await RunAsync(ct, Compose("config", "--services"));
        return exit == 0 ? output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;
    }

    /// <summary>The service's container: the image name it was created with ("postgres:16-alpine") and the ID of that image, or null.</summary>
    public async Task<(string Name, string Id)?> ServiceImageNameAsync(string service, CancellationToken ct)
    {
        var (exit, id) = await RunAsync(ct, Compose("ps", "-a", "-q", service));
        id = id.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        if (exit != 0 || id.Length == 0) return null;
        var (code, output) = await RunAsync(ct, "inspect", "--format", "{{.Image}} {{.Config.Image}}", id);
        var parts = output.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return code == 0 && parts.Length == 2 && parts[0].StartsWith("sha256:", StringComparison.Ordinal) ? (parts[1], parts[0]) : null;
    }

    /// <summary>The service's container: state, restarts, and its own health check's verdict ("none" without one), or null.</summary>
    public async Task<(string Status, int Restarts, string Health)?> HealthAsync(string service, CancellationToken ct)
    {
        var (exit, id) = await RunAsync(ct, Compose("ps", "-a", "-q", service));
        id = id.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        if (exit != 0 || id.Length == 0) return null;
        var (code, state) = await RunAsync(ct, "inspect", "--format",
            "{{.State.Status}} {{.RestartCount}} {{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}", id);
        var parts = state.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return code == 0 && parts.Length == 3 && int.TryParse(parts[1], out var restarts) ? (parts[0], restarts, parts[2]) : null;
    }

    /// <summary>The service's container: its state ("running", "exited", …) and how often Docker restarted it, or null.</summary>
    public async Task<(string Status, int Restarts)?> ContainerStateAsync(string service, CancellationToken ct, bool byName = false)
    {
        var (exit, id) = byName ? (0, service) : await RunAsync(ct, Compose("ps", "-a", "-q", service));
        id = id.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        if (exit != 0 || id.Length == 0) return null;
        var (code, state) = await RunAsync(ct, "inspect", "--format", "{{.State.Status}} {{.RestartCount}}", id);
        var parts = state.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return code == 0 && parts.Length == 2 && int.TryParse(parts[1], out var restarts) ? (parts[0], restarts) : null;
    }

    /// <summary>
    /// Removes this repository's images except <paramref name="keep"/> (image IDs): each release leaves the previous
    /// one untagged, and a NAS disk would otherwise fill up over the years. An image still in use is skipped by Docker.
    /// </summary>
    public async Task PruneAsync(string repository, IReadOnlyCollection<string?> keep, CancellationToken ct)
    {
        var (exit, output) = await RunAsync(ct, "images", "--no-trunc", "--format", "{{.ID}}", repository);
        if (exit != 0) return;
        foreach (var id in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct())
            if (!keep.Contains(id)) await RunAsync(ct, "rmi", id);
    }
}
