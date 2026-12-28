using System.Collections.Concurrent;

namespace PinBot.Agent.Nvram;

/// <summary>
/// Makes the first score file of ROMs that have none, in the background. On its first start about half of all ROMs only
/// write their factory settings and stop; on the second they run. So each ROM is started twice, in a folder of its
/// own under PinBot's, and the file it leaves is what a played table has. Nothing here touches a table's own folders:
/// the watch loop puts the files in place (<see cref="NvramCoordinator.Create"/>).
///
/// Only while no VPX is open: when one opens, what is running ends within a second and is thrown away.
/// </summary>
sealed class RomPreparer(Func<RomJob, string, CancellationToken, Task<bool>> start, Func<bool> noVpx, Scoring.MemoryMaps maps)
{
    const int GoodStarts = 2, MostStarts = 4; // a start that failed, or left an unfinished file, is followed by another
    static readonly int AtOnce = Math.Clamp(Environment.ProcessorCount / 2, 1, 3);
    static string Folder => Path.Combine(LocalState.Dir, "rom-start");

    /// <summary>What is finished: the score file; null for a ROM that makes none, and empty when its time ran out.</summary>
    public ConcurrentDictionary<RomJob, byte[]?> Done { get; } = new();

    /// <summary>The ROMs being started; completed when none is.</summary>
    public Task Work { get; private set; } = Task.CompletedTask;

    /// <summary>PinBot's own folder could not be written (a full disk): the watch loop says when to try again.</summary>
    public bool Broken { get; set; }

    /// <summary>Starts these ROMs. <paramref name="finished"/> is called after each. What a VPX cut short is not in <see cref="Done"/>: ask again.</summary>
    public void Begin(IReadOnlyCollection<RomJob> jobs, Action finished, CancellationToken ct) =>
        Work = Task.Run(() => RunAsync(jobs, finished, ct), CancellationToken.None);

    async Task RunAsync(IReadOnlyCollection<RomJob> jobs, Action finished, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            DeleteFolder(Folder); // left behind when PinBot was ended half way
            var all = Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = stop.Token }, async (job, token) =>
            {
                try { Done[job] = await PrepareAsync(job, token); }
                catch (TimeoutException) { Done[job] = []; } // no further try now: the other ROMs are waiting
                finished();
            });
            while (await Task.WhenAny(all, Task.Delay(1000, CancellationToken.None)) != all)
                if (!noVpx()) stop.Cancel();
            await all;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { } // PinBot stops
        catch (OperationCanceledException) { Log.Info("[roms] stopped preparing score files: it goes on once VPX is closed"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Broken = true; Log.Warn($"[roms] preparing score files stopped: {ex.Message}"); }
        finally { DeleteFolder(Folder); }
    }

    async Task<byte[]?> PrepareAsync(RomJob job, CancellationToken ct)
    {
        var dir = Path.Combine(Folder, Path.GetRandomFileName());
        var nv = Path.Combine(dir, "nvram", job.Rom + ".nv");
        Directory.CreateDirectory(Path.Combine(dir, "nvram"));
        Directory.CreateDirectory(Path.Combine(dir, "cfg"));
        for (int tries = 0, good = 0; tries < MostStarts; tries++)
        {
            if (!await start(job, dir, ct) || !File.Exists(nv)) continue;
            good++;
            var file = await File.ReadAllBytesAsync(nv, ct);
            if (maps.TryLoad(job.Rom, out _)?.ForNextStart(file) is { } next) await File.WriteAllBytesAsync(nv, next, ct);
            else if (good >= GoodStarts && Scoring.HighScoreReader.Finished(maps, job.Rom, file)) return file;
        }
        return null;
    }

    static void DeleteFolder(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the next time
    }
}
