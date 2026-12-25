using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using PinBot.Agent.Discovery;
using PinBot.Contracts;

namespace PinBot.Agent.Sync;

/// <summary>
/// Updates VPX when its owner asked for it with /pinbot setup (Visual Pinball) (docs/VPIN.md), and takes that back. The exact release
/// comes from VPX's own GitHub page and must match the SHA-256 GitHub gives for it; PinBot's server only names it.
///
/// The download and all comparing happen first, next to VPX and out of its way (<see cref="PrepareAsync"/>, also while
/// a table runs). The change itself (<see cref="Install"/>) is only renames, with no VPX open: the old program files
/// move to the backup, VPX's exe first, and the new ones take their place, the exe last. So there is no moment in
/// which a half-changed VPX can be started, and whatever goes wrong, also a power cut, is put back (<see cref="Recover"/>).
/// Only files the release has are replaced; nothing else in the folder is touched, and settings and tables never are.
/// </summary>
public sealed class VpxUpdater(HttpClient http, Func<bool> noVpx, Func<string, string?>? buildOf = null)
{
    /// <summary>In VPX's folder, so that every step is a rename on one drive: one folder for each update, by its number.</summary>
    public const string BackupFolder = "pinbot-vpx-backup";
    const string Releases = "https://api.github.com/repos/vpinball/vpinball/releases/tags/";
    const string Downloads = "https://github.com/vpinball/vpinball/releases/download/";
    const long MaxDownload = 1L << 30, MaxUnpacked = 4L << 30, Spare = 200L << 20;
    const int MaxFiles = 50_000;
    static readonly TimeSpan Stalled = TimeSpan.FromSeconds(60);

    /// <summary>What VPX or its owner keeps and changes: never replaced, should a release ever carry one.</summary>
    static readonly string[] Owners = [".ini", ".vpx", ".nv", ".directb2s"];

    readonly Func<string, string?> _buildOf = buildOf ?? VpxProgram.BuildOf;

    /// <summary>For tests: called before each file is moved.</summary>
    internal Action<string>? BeforeMove { get; init; }

    /// <summary>PinBot leaves VPX as it is; the message is for its owner.</summary>
    public sealed class Refused(string message) : Exception(message);

    public enum Stage { Prepared, Changing, Installed, Undoing, Undone, Failed }

    /// <param name="Had">it replaces a file that was there (now in the backup)</param>
    /// <param name="Sha256">of the release's file</param>
    public sealed record Item(string Path, bool Had, string Sha256);

    /// <summary>One update, on disk (vpx-updates\&lt;id&gt;.json) from the moment VPX's files begin to change.</summary>
    public sealed record Job(long Id, Stage Stage, string Dir, string From, string To, IReadOnlyList<Item> Files, long? UndoneBy = null, string? Detail = null);

    static string JobsDir => Path.Combine(LocalState.Dir, "vpx-updates");
    static string JobPath(long id) => Path.Combine(JobsDir, id + ".json");
    static string Folder(Job j) => Path.Combine(j.Dir, BackupFolder, j.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
    static string New(Job j, Item f) => Path.Combine(Folder(j), "new", f.Path);
    static string Old(Job j, Item f) => Path.Combine(Folder(j), "old", f.Path);
    /// <summary>What its owner made of a file since the update, while that is being taken back; then beside the old file, with this ending.</summary>
    static string Mine(Job j, Item f) => Path.Combine(Folder(j), "mine", f.Path);
    const string Kept = ".pinbot-old";
    static string Live(Job j, Item f) => Path.Combine(j.Dir, f.Path);
    static bool IsExe(Item f) => f.Path.Equals(VpxProgram.ExeName, StringComparison.OrdinalIgnoreCase);

    // ---------------- getting it ready ----------------

    /// <summary>Downloads the release, checks it and lays out what it changes. Nothing of VPX is changed yet.</summary>
    public async Task<Job> PrepareAsync(long id, string wanted, VpxProgram? here, CancellationToken ct)
    {
        if (here is null) throw new Refused("no VPX 10.9 was found on it");
        if (here.Problem is { } problem) throw new Refused(problem);
        if (VpxBuild.Parse(wanted) is not { } to) throw new Refused("the version asked for is not one PinBot knows how to get");
        if (!to.NewerThan(here.Build!)) throw new Refused($"it has VPX {here.Build!.Text} already");

        var job = new Job(id, Stage.Prepared, here.Dir, here.Build!.ToString(), to.ToString(), []);
        var zip = Path.Combine(LocalState.Dir, "vpx-update.zip.part");
        try
        {
            Delete(Folder(job));
            Save(job); // so that its folder is known, whatever happens
            Directory.CreateDirectory(Folder(job)); // also finds out whether PinBot may write here at all
            Log.Info($"[vpx] getting VPX {to.Text} from its GitHub page");
            await DownloadAsync(to, zip, ct);
            job = job with { Files = await Task.Run(() => Unpack(job, to, zip, ct), ct) };
            Log.Info($"[vpx] VPX {to.Text} is ready: {Plural.Of(job.Files.Count, "file")} to change once no table is running");
            return job;
        }
        catch (Exception ex)
        {
            Forget(job);
            throw ex switch
            {
                Refused or OperationCanceledException when ex is Refused || ct.IsCancellationRequested => ex,
                HttpRequestException or HttpIOException or OperationCanceledException => new Refused("VPX's GitHub page could not be reached, or the download was cut short. Try again later"),
                InvalidDataException or JsonException => new Refused("the release is not what PinBot expects, so it was not installed"),
                UnauthorizedAccessException => new Refused($"PinBot may not write to VPX's folder ({here.Dir})"),
                IOException => new Refused($"getting it ready failed ({ex.Message})"),
                _ => new Refused($"getting it ready failed ({ex.GetType().Name}: {ex.Message})"), // never tried over and over
            };
        }
        finally { try { File.Delete(zip); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    async Task DownloadAsync(VpxBuild to, string path, CancellationToken ct)
    {
        using var ask = Request(Releases + to.Tag);
        using var answer = await http.SendAsync(ask, ct);
        if (answer.StatusCode == HttpStatusCode.NotFound) throw new Refused($"VPX {to.Text} is not an official release");
        answer.EnsureSuccessStatusCode();
        using var release = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(ct));
        var (url, size, sha) = Asset(release.RootElement, to);
        NeedSpace(path, size + Spare);

        using var get = Request(url);
        using var r = await http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, ct);
        r.EnsureSuccessStatusCode();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var from = await r.Content.ReadAsStreamAsync(ct);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[1 << 17];
        long total = 0;
        while (true)
        {
            stalled.CancelAfter(Stalled);
            int n = await from.ReadAsync(buffer, stalled.Token);
            if (n == 0) break;
            if ((total += n) > size) throw new InvalidDataException("longer than the release says");
            hash.AppendData(buffer, 0, n);
            await file.WriteAsync(buffer.AsMemory(0, n), ct);
        }
        if (total < size) throw new HttpRequestException("the download was cut short");
        if (!Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(sha, StringComparison.Ordinal))
            throw new Refused("the download does not match the checksum on VPX's GitHub page, so it was not installed");
    }

    static HttpRequestMessage Request(string url)
    {
        var r = new HttpRequestMessage(HttpMethod.Get, url);
        r.Headers.UserAgent.ParseAdd("PinBot"); // GitHub answers nobody without one
        return r;
    }

    /// <summary>The standard 64-bit build in GitHub's description of the release. Anything unexpected is refused, never guessed.</summary>
    internal static (string Url, long Size, string Sha256) Asset(JsonElement release, VpxBuild to)
    {
        static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (release.ValueKind != JsonValueKind.Object || Text(release, "tag_name") != to.Tag
            || !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("not a release");
        var mine = assets.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object && Text(a, "name") == to.Asset).ToList();
        if (mine.Count != 1) throw new Refused($"the release of VPX {to.Text} has no standard 64-bit build for Windows");
        if (Text(mine[0], "digest") is not { } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal)
            || digest[7..] is not { Length: 64 } sha || !sha.All(char.IsAsciiHexDigit))
            throw new Refused($"VPX's GitHub page gives no checksum for VPX {to.Text}, so PinBot can't check it");
        var url = $"{Downloads}{to.Tag}/{to.Asset}";
        if (Text(mine[0], "browser_download_url") != url || !mine[0].TryGetProperty("size", out var s) || !s.TryGetInt64(out var size) || size is <= 0 or > MaxDownload)
            throw new InvalidDataException("the release's file is not where or what it should be");
        return (url, size, sha.ToLowerInvariant());
    }

    /// <summary>Unpacks what differs from the VPX here. The whole archive is checked before the first file is written.</summary>
    List<Item> Unpack(Job job, VpxBuild to, string path, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(path);
        var entries = new List<(ZipArchiveEntry Entry, string Path)>();
        foreach (var e in zip.Entries)
        {
            if (e.FullName.EndsWith('/')) continue;
            entries.Add((e, SafePath(e.FullName) ?? throw new InvalidDataException($"a file with the name {e.FullName}")));
        }
        bool Has(string name) => entries.Any(e => e.Path.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (entries.Count > MaxFiles || entries.Sum(e => e.Entry.Length) > MaxUnpacked
            || entries.DistinctBy(e => e.Path, StringComparer.OrdinalIgnoreCase).Count() != entries.Count
            || !Has(VpxProgram.ExeName) || Has(VpxProgram.LegacyOnly)
            || !new[] { "plugins\\", "scripts\\", "assets\\" }.All(d => entries.Any(e => e.Path.StartsWith(d, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("not laid out like a VPX release");
        NeedSpace(Folder(job), entries.Sum(e => e.Entry.Length) + Spare);

        var items = new List<Item>();
        var whole = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (entry, name) in entries)
        {
            ct.ThrowIfCancellationRequested();
            var live = Path.Combine(job.Dir, name);
            // the change is renames, which can't cross drives: a part of VPX that lies elsewhere is not PinBot's to change
            for (var d = Path.GetDirectoryName(live)!; d.Length > job.Dir.TrimEnd('\\').Length; d = Path.GetDirectoryName(d)!)
                if (whole.Add(d) && Directory.Exists(d) && new DirectoryInfo(d).LinkTarget is not null)
                    throw new Refused($"the folder {Path.GetRelativePath(job.Dir, d)} in its VPX is a link to another place, so PinBot leaves that VPX alone");
            if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue; // 130 MB for VPX's developers
            if (Directory.Exists(live)) throw new Refused($"there is a folder where VPX has a file: {name}");
            bool had = File.Exists(live);
            if (had && (Owners.Any(x => name.EndsWith(x, StringComparison.OrdinalIgnoreCase)) || Same(entry, live))) continue;
            var target = Path.Combine(Folder(job), "new", name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // on disk, not only in Windows' memory, before the old file gives up its place
            using (var from = entry.Open())
            using (var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                from.CopyTo(file);
                file.Flush(flushToDisk: true);
            }
            items.Add(new(name, had, Hash(target)));
        }
        if (VpxBuild.Parse(_buildOf(Path.Combine(Folder(job), "new", VpxProgram.ExeName))) != to)
            throw new InvalidDataException("the program in it is another version");
        return items;
    }

    /// <summary>A name in the archive as a path below VPX's folder, or null for anything that could lead elsewhere.</summary>
    internal static string? SafePath(string name)
    {
        if (name.Length is 0 or > 200 || name.Contains('\\')) return null;
        var parts = name.Split('/');
        if (parts.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return null;
        return parts[0].Equals(BackupFolder, StringComparison.OrdinalIgnoreCase) ? null : string.Join('\\', parts);
    }

    static bool Same(ZipArchiveEntry entry, string file)
    {
        using var b = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (b.Length != entry.Length) return false;
        using var a = entry.Open();
        byte[] x = new byte[1 << 16], y = new byte[1 << 16];
        while (true)
        {
            int n = a.ReadAtLeast(x, x.Length, throwOnEndOfStream: false);
            if (b.ReadAtLeast(y, y.Length, throwOnEndOfStream: false) != n || !x.AsSpan(0, n).SequenceEqual(y.AsSpan(0, n))) return false;
            if (n == 0) return true;
        }
    }

    static string Hash(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(s));
    }

    static void NeedSpace(string path, long bytes)
    {
        long free;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch (ArgumentException) { return; } // a network folder: found out while writing
        if (free < bytes) throw new Refused($"there is not enough room on drive {Path.GetPathRoot(Path.GetFullPath(path))} ({bytes >> 20} MB needed)");
    }

    // ---------------- changing VPX ----------------

    /// <summary>
    /// Puts a prepared update in place, with no VPX open. Returns false when one opened: try again once it is closed.
    /// Throws <see cref="Refused"/> when VPX was left, or put back, as it was.
    /// </summary>
    public bool Install(Job job)
    {
        if (!noVpx()) return false;
        var exe = Path.Combine(job.Dir, VpxProgram.ExeName);
        if (VpxProgram.At(exe, _buildOf) is not { Problem: null, Build: { } now } || now.ToString() != job.From
            || job.Files.Any(f => File.Exists(Live(job, f)) != f.Had || !File.Exists(New(job, f))))
        {
            Forget(job);
            throw new Refused("its VPX was changed while the update was being prepared. Press Update again, on /pinbot setup under Visual Pinball");
        }
        Save(job = job with { Stage = Stage.Changing });
        try
        {
            foreach (var f in job.Files.Where(f => f.Had).OrderByDescending(IsExe))
            {
                Move(Live(job, f), Old(job, f));
                if (IsExe(f) && !noVpx()) throw new Opened(); // from here on none can start
            }
            foreach (var f in job.Files.OrderBy(IsExe)) Move(New(job, f), Live(job, f));
            if (VpxBuild.Parse(_buildOf(exe))?.ToString() != job.To) throw new IOException("the new VPX could not be read back");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ex is not Opened) Log.Warn($"[vpx] the update failed ({ex.Message}); putting the old VPX back");
            var detail = $"a file could not be changed ({ex.Message})";
            Save(job = job with { Detail = detail });
            if (!PutBack(job)) throw new Refused($"{detail}, and the old VPX is not completely back yet: PinBot keeps trying. If VPX doesn't start, restart the PC");
            if (ex is Opened)
            {
                Save(job with { Stage = Stage.Prepared, Detail = null });
                return false;
            }
            Failed(job);
            throw new Refused($"{detail}. Your VPX is as it was");
        }
        Save(job with { Stage = Stage.Installed });
        Delete(Path.Combine(Folder(job), "new"));
        // one update can be taken back: the one before it can't any more
        foreach (var older in Jobs().Where(j => j.Id != job.Id && j.Stage != Stage.Changing && j.Stage != Stage.Undoing)) Forget(older);
        Log.Good($"[vpx] VPX is now {VpxBuild.Parse(job.To)!.Text}");
        return true;
    }

    /// <summary>A VPX started in the moment between looking and moving its exe away.</summary>
    sealed class Opened() : IOException("a VPX was opened");

    /// <summary>
    /// Puts back the VPX from before an update. False when a VPX is open; throws <see cref="Refused"/> when it can't be
    /// done, and then the updated VPX is whole again, so it can be played and Undo tried again.
    /// </summary>
    public bool Undo(long id, long undoId)
    {
        if (!noVpx()) return false;
        if (Load(id) is not { Stage: Stage.Installed } job) throw new Refused("the version from before that update is no longer kept there");
        if (VpxBuild.Parse(_buildOf(Path.Combine(job.Dir, VpxProgram.ExeName)))?.ToString() != job.To)
            throw new Refused("its VPX was changed since that update, so PinBot leaves it as it is");
        if (job.Files.Any(f => f.Had && !File.Exists(Old(job, f)))) throw new Refused("the backup from that update is no longer complete");
        Save(job with { Stage = Stage.Undoing, UndoneBy = undoId });
        if (PutBack(job with { Stage = Stage.Undoing }))
        {
            Undone(job with { UndoneBy = undoId });
            return true;
        }
        if (!PutForward(job)) throw new Refused("a file is in use, and VPX is not complete at the moment: PinBot keeps trying. If VPX doesn't start, restart the PC");
        Save(job);
        Delete(Path.Combine(Folder(job), "new"));
        if (!noVpx()) return false;
        throw new Refused("a file of VPX is in use. VPX is still the updated version. Press Undo again, on /pinbot setup under Visual Pinball");
    }

    void Undone(Job job)
    {
        bool all = true;
        foreach (var f in job.Files.Where(f => File.Exists(Mine(job, f))))
        {
            var kept = Live(job, f) + Kept;
            for (int n = 2; File.Exists(kept); n++) kept = Live(job, f) + Kept + n;
            try { Move(Mine(job, f), kept); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                all = false;
                Log.Warn($"[vpx] your own copy of {f.Path} stays in {Mine(job, f)}: {ex.Message}");
            }
        }
        Save(job with { Stage = Stage.Undone });
        if (all) Delete(Folder(job));
        Log.Good($"[vpx] VPX is back to {VpxBuild.Parse(job.From)?.Text}");
    }

    static void Failed(Job job)
    {
        Save(job with { Stage = Stage.Failed });
        Delete(Folder(job));
    }

    /// <summary>
    /// The old files back in place, told from where each file is now, so it can be done again after any interruption:
    /// each move is one rename, so every file is in exactly one place. The exe leaves first and comes back last.
    /// </summary>
    bool PutBack(Job job)
    {
        try
        {
            foreach (var f in job.Files.OrderByDescending(IsExe))
            {
                bool live = File.Exists(Live(job, f));
                if (f.Had ? !File.Exists(Old(job, f)) : File.Exists(New(job, f))) continue; // never replaced, or back already
                if (live)
                {
                    // changed by its owner since the update: a file PinBot added is theirs now, and what they made of
                    // one it replaced is kept beside the old one. During the update itself no one else changes a file:
                    // another content then is damage
                    bool theirs = job.Stage == Stage.Undoing && Hash(Live(job, f)) != f.Sha256;
                    if (theirs && !f.Had) continue;
                    // over PinBot's own copy, should its owner have unpacked the same VPX there again
                    Move(Live(job, f), theirs ? Mine(job, f) : New(job, f), overwrite: true);
                    if (IsExe(f) && !noVpx()) throw new Opened();
                }
            }
            foreach (var f in job.Files.Where(f => f.Had && File.Exists(Old(job, f))).OrderBy(IsExe)) Move(Old(job, f), Live(job, f));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error($"[vpx] the old VPX could not be put back ({ex.Message}). Its files are in {Folder(job)}");
            return false;
        }
    }

    /// <summary>An Undo that could not finish: the updated files in place again, the exe last.</summary>
    bool PutForward(Job job)
    {
        try
        {
            foreach (var f in job.Files.OrderBy(IsExe))
            {
                var updated = File.Exists(New(job, f)) ? New(job, f) : Mine(job, f);
                if (!File.Exists(updated)) continue; // it never left
                if (f.Had && !File.Exists(Old(job, f))) Move(Live(job, f), Old(job, f));
                Move(updated, Live(job, f));
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error($"[vpx] VPX is not complete at the moment ({ex.Message}); trying again in a minute. Its files are in {Folder(job)}");
            return false;
        }
    }

    /// <summary>The folder of a VPX that is half changed on a drive that is not there now, or null.</summary>
    public static string? Away() => Jobs().FirstOrDefault(j => j.Stage is Stage.Changing or Stage.Undoing && !Directory.Exists(Path.GetPathRoot(j.Dir)))?.Dir;

    /// <summary>Whether a change of VPX is still half done (<see cref="Recover"/> could not finish it yet).</summary>
    public bool Unfinished => Jobs().Any(j => j.Stage is Stage.Changing or Stage.Undoing);

    /// <summary>
    /// Finishes what was interrupted (PinBot or the PC stopped in the middle, or a file was in use): the VPX from before
    /// is put back. Returns false when something is still to be done. Not while an update is being prepared.
    /// </summary>
    public bool Recover()
    {
        bool done = true;
        foreach (var job in Jobs())
        {
            if (job.Stage == Stage.Prepared) { Forget(job); continue; } // never began
            if (job.Stage is not (Stage.Changing or Stage.Undoing)) continue;
            if (!Directory.Exists(job.Dir))
            {
                // the whole VPX is gone, or only its drive is away: then it is finished when that is back
                if (Directory.Exists(Path.GetPathRoot(job.Dir))) Forget(job); else done = false;
                continue;
            }
            // its owner could not start VPX and installed another one over it: that one is left alone
            if (VpxBuild.Parse(_buildOf(Path.Combine(job.Dir, VpxProgram.ExeName)))?.ToString() is { } now && now != job.From && now != job.To)
            {
                Failed(job with { Detail = "VPX was installed anew meanwhile" });
                continue;
            }
            if (!noVpx() || !PutBack(job)) { done = false; continue; }
            if (job.Stage == Stage.Undoing) { Undone(job); continue; }
            Failed(job with { Detail = job.Detail ?? "the update was interrupted" });
            Log.Warn($"[vpx] an update that did not finish was taken back: VPX is as it was ({VpxBuild.Parse(job.From)?.Text})");
        }
        return done;
    }
    /// <summary>
    /// What became of this request if PinBot already did it, for a report that did not get through. The version is
    /// compared too: a server put back from a backup counts its requests from an earlier number again.
    /// </summary>
    public SetupInstallResult? Outcome(SetupInstall s) => Jobs().Select(j =>
        j.UndoneBy == s.Id && j.Id == s.UndoOf && j.Stage == Stage.Undone ? new SetupInstallResult("installed", null, j.To, j.From)
        : j.Id != s.Id || s.UndoOf is not null || j.To != s.Content ? null
        : j.Stage == Stage.Installed ? new("installed", null, j.From, j.To)
        : j.Stage == Stage.Failed ? new("refused", $"{j.Detail}. Your VPX is as it was") : null).FirstOrDefault(r => r is not null);

    // ---------------- its own records ----------------

    static List<Job> Jobs()
    {
        try
        {
            return Directory.Exists(JobsDir)
                ? Directory.GetFiles(JobsDir, "*.json").Select(p => long.TryParse(Path.GetFileNameWithoutExtension(p), out var id) ? Load(id) : null).OfType<Job>().OrderBy(j => j.Id).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    static Job? Load(long id)
    {
        try { return File.Exists(JobPath(id)) ? JsonSerializer.Deserialize<Job>(File.ReadAllText(JobPath(id))) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Error($"[vpx] {JobPath(id)} can't be read: {ex.Message}");
            return null;
        }
    }

    static void Save(Job job)
    {
        Directory.CreateDirectory(JobsDir);
        var tmp = JobPath(job.Id) + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, job);
            fs.Flush(flushToDisk: true);
        }
        Native.Rename(tmp, JobPath(job.Id), overwrite: true); // on disk before the first file of VPX moves
    }

    static void Forget(Job job)
    {
        Delete(Folder(job));
        try { File.Delete(JobPath(job.Id)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>PinBot leaves this PC, with nothing half done (<see cref="Recover"/>): the kept old version goes too.</summary>
    public static void ForgetAll()
    {
        foreach (var job in Jobs())
        {
            Forget(job);
            try { Directory.Delete(Path.Combine(job.Dir, BackupFolder)); } // only when empty
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    void Move(string from, string to, bool overwrite = false)
    {
        BeforeMove?.Invoke(from);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        for (int attempt = 1; ; attempt++)
        {
            // a virus scanner may hold a file for a moment
            try { Native.Rename(from, to, overwrite); return; }
            catch (IOException) when (attempt < 5 && File.Exists(from) && (overwrite || !File.Exists(to))) { Thread.Sleep(200); }
        }
    }
    /// <summary>Deletes a folder PinBot made. What can't go now is left for the next time.</summary>
    static void Delete(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories)) if (f.IsReadOnly) f.IsReadOnly = false;
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn($"[vpx] {dir} could not be deleted now: {ex.Message}"); }
    }
}
