using PinBot.Agent.Scoring;

namespace PinBot.Agent.Sessions;

public sealed record FileStamp(long Length, DateTime LastWriteUtc);

/// <summary>What one save of a .nv file changed, and whether its new entries can be trusted.</summary>
public sealed record RomOutcome(
    string Rom, string NvPath, Extraction? Before, Extraction? After, ScoreDiff? Diff, IReadOnlyList<string> Problems)
{
    public bool Trusted => Problems.Count == 0;
}

/// <summary>
/// What the score files held before a game: size and time of every .nv in the watched folders, and the bytes of
/// those PinBot can read scores from. Taken when a VPX opens, kept in memory while one is open, and brought up to
/// date file by file as each is saved or replaced. Written to disk only when PinBot stops with a VPX open, for the
/// PinBot that starts next (SessionWatcher.LeaveBaseline).
/// </summary>
public sealed class NvramSnapshot
{
    public required IReadOnlyList<string> Dirs { get; set; }
    public required Dictionary<string, FileStamp> Stamps { get; init; }
    public required Dictionary<string, byte[]> Bytes { get; init; }

    const long MaxBaselineBytes = 64L * 1024 * 1024;

    /// <param name="expectedRoms">ROMs to keep the bytes of. Empty = every supported ROM's file.</param>
    public static NvramSnapshot Capture(IReadOnlyList<string> dirs, IReadOnlyCollection<string> expectedRoms, MemoryMaps maps)
    {
        var stamps = Stamp(dirs);
        var bytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        var wanted = stamps.Keys.Where(p =>
        {
            var rom = HighScoreReader.RomFromFileName(p);
            return expectedRoms.Count > 0 ? expectedRoms.Contains(rom, StringComparer.OrdinalIgnoreCase) : maps.HasMap(rom);
        });
        foreach (var path in wanted)
        {
            if (total + stamps[path].Length > MaxBaselineBytes) break;
            var (data, _, _) = HighScoreReader.ReadShared(path);
            if (data is null) continue;
            bytes[path] = data;
            total += data.Length;
        }
        return new() { Dirs = dirs, Stamps = stamps, Bytes = bytes };
    }

    public static Dictionary<string, FileStamp> Stamp(IEnumerable<string> dirs)
    {
        var result = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            try
            {
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*.nv"))
                    result[f.FullName] = new FileStamp(f.Length, f.LastWriteTimeUtc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* folder vanished: no files */ }
        }
        return result;
    }

    /// <summary>Size and time of one file, or null when it is not there.</summary>
    public static FileStamp? StampOf(string path)
    {
        try
        {
            var f = new FileInfo(path);
            return f.Exists ? new FileStamp(f.Length, f.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Whether the file is not what this snapshot holds of it: saved since, or new.</summary>
    public bool Differs(string path) => StampOf(path) is { } now && (!Stamps.TryGetValue(path, out var was) || was != now);

    /// <summary>Folders that were not watched when the snapshot was taken: their files as they are now.</summary>
    public void Include(IReadOnlyList<string> dirs, MemoryMaps maps)
    {
        var added = dirs.Where(d => !Dirs.Contains(d, StringComparer.OrdinalIgnoreCase)).ToList();
        if (added.Count == 0) return;
        Dirs = [.. Dirs, .. added];
        foreach (var (path, stamp) in Stamp(added))
            if (!Stamps.ContainsKey(path)) Hold(path, stamp, maps.HasMap(HighScoreReader.RomFromFileName(path)) ? HighScoreReader.ReadShared(path).Bytes : null);
    }

    /// <summary>From now on this is what the file held before the next game: its bytes as read, and its size and time from before they were read.</summary>
    public void Hold(string path, FileStamp? stamp, byte[]? bytes)
    {
        if (stamp is null) { Stamps.Remove(path); Bytes.Remove(path); return; }
        Stamps[path] = stamp;
        if (bytes is null) Bytes.Remove(path); else Bytes[path] = bytes;
    }

    /// <summary>The file as it is now (PinBot just put it there).</summary>
    public void Hold(string path, MemoryMaps maps)
    {
        var stamp = StampOf(path);
        Hold(path, stamp, stamp is not null && maps.HasMap(HighScoreReader.RomFromFileName(path)) ? HighScoreReader.ReadShared(path).Bytes : null);
    }

    /// <summary>
    /// Waits until PinMAME has finished saving these files. It writes a file in place, so for a moment the file is
    /// empty or half written and nobody else can open it: each must keep its size and time from one look to the next,
    /// open, and decode. A file that stays unchanged for two seconds without decoding is taken as it is (the analysis
    /// then says what is wrong with it). False when a file kept changing until the timeout.
    /// </summary>
    public static async Task<bool> WaitUntilWrittenAsync(IReadOnlyList<string> paths, MemoryMaps maps, TimeSpan step, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        var previous = paths.Select(StampOf).ToList();
        for (int unchanged = 0; ;)
        {
            await Task.Delay(step, ct);
            var current = paths.Select(StampOf).ToList();
            unchanged = current.SequenceEqual(previous) ? unchanged + 1 : 0;
            if (unchanged >= 1 && paths.All(p => Whole(p, maps))) return true;
            if (unchanged * step >= TimeSpan.FromSeconds(2)) return true;
            if (DateTime.UtcNow >= deadline) return false;
            previous = current;
        }
    }

    static bool Whole(string path, MemoryMaps maps)
    {
        var (bytes, status, _) = HighScoreReader.ReadShared(path);
        if (status == ExtractStatus.NoFile) return true; // gone again: nothing to wait for
        if (bytes is null || bytes.Length == 0) return false;
        return maps.TryLoad(HighScoreReader.RomFromFileName(path), out _) is not { } map || HighScoreReader.Extract(map, bytes).Ok;
    }

    /// <summary>Files whose size/mtime changed or that appeared since the snapshot.</summary>
    public IReadOnlyList<string> ChangedFiles(Dictionary<string, FileStamp> after) =>
        after.Where(kv => !Stamps.TryGetValue(kv.Key, out var b) || b != kv.Value)
             .Select(kv => kv.Key).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Decodes before/after for one changed file and lists every reason its new entries cannot be trusted.</summary>
    public RomOutcome Analyze(string nvPath, MemoryMaps maps)
    {
        var (bytes, status, detail) = HighScoreReader.ReadShared(nvPath);
        return Analyze(nvPath, maps, bytes, status, detail);
    }

    /// <summary>As <see cref="Analyze(string, MemoryMaps)"/>, for the file's bytes as they were just read.</summary>
    public RomOutcome Analyze(string nvPath, MemoryMaps maps, byte[]? now, ExtractStatus status, string? detail)
    {
        var rom = HighScoreReader.RomFromFileName(nvPath);
        var problems = new List<string>();
        if (maps.TryLoad(rom, out var why) is not { } map)
            return new(rom, nvPath, null, null, null, [$"unsupported ROM: {why}"]);
        if (map.OverlapProblem is { } overlap) problems.Add(overlap);

        Extraction? before = null;
        if (Bytes.TryGetValue(nvPath, out var b)) before = HighScoreReader.Extract(map, b, nvPath);
        else if (!Stamps.ContainsKey(nvPath)) problems.Add("the score file was created by this game; its entries are ROM defaults, not new scores");
        else problems.Add("what this file held before the game was not kept");

        var after = now is null ? new Extraction(rom, nvPath, status, detail, [], null) : HighScoreReader.Extract(map, now, nvPath);
        if (after.Status == ExtractStatus.FileLocked)
            problems.Add("NVRAM file still locked by another process");
        else if (!after.Ok) problems.Add($"after: {after.Status} {after.Detail}");
        if (before is { Ok: false }) problems.Add($"before: {before.Status} {before.Detail}");

        ScoreDiff? diff = null;
        if (before is { Ok: true } && after.Ok)
        {
            diff = ScoreDiff.Compare(before.Entries, after.Entries);
            if (diff.SuspectedReset) problems.Add("every previous high score disappeared: NVRAM looks re-initialized (factory reset?)");
        }
        return new(rom, nvPath, before, after, diff, problems);
    }
}
