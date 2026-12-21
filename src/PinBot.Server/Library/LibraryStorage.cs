using System.Security.Cryptography;

namespace PinBot.Server.Library;

/// <summary>
/// Where the library's files are kept and how much room they may take (docs/LIBRARY.md, Server). Env vars:
/// PinBot__Library__Dir (no folder: Library can't be turned on), PinBot__Library__MaxGb, PinBot__Library__MinFreeGb.
/// </summary>
/// <param name="MaxBytes">the most all files of one list may take together</param>
/// <param name="MinFreeBytes">an upload is refused when it would leave less free space than this on the folder's disk</param>
public sealed record LibraryOptions(string? Dir, long MaxBytes, long MinFreeBytes)
{
    public const double DefaultMaxGb = 200, DefaultMinFreeGb = 10;

    public static LibraryOptions From(IConfiguration c) => new(
        string.IsNullOrWhiteSpace(c["PinBot:Library:Dir"]) ? null : c["PinBot:Library:Dir"]!.Trim(),
        (long)(c.GetValue("PinBot:Library:MaxGb", DefaultMaxGb) * (1L << 30)),
        (long)(c.GetValue("PinBot:Library:MinFreeGb", DefaultMinFreeGb) * (1L << 30)));
}

/// <summary>
/// The library's files on the server's own storage: each kept under its SHA-256, in a folder of its own, away from the
/// database. A file is only ever written from the curator's VPin, in parts, and counts only once its whole content
/// matches its name. Nothing here is used by competitions.
/// </summary>
public sealed class LibraryStorage(LibraryOptions options)
{
    /// <summary>The largest part taken in one request: well under the 30 MB a request may be.</summary>
    public const int MaxPartBytes = 16 * 1024 * 1024;
    /// <summary>The largest single file (a table with its pictures and sounds is some hundred MB).</summary>
    public const long MaxFileBytes = 8L << 30;

    readonly SemaphoreSlim _writing = new(1, 1);

    public LibraryOptions Options => options;

    string Dir => options.Dir!;
    string FilePath(string sha) => Path.Combine(Dir, "files", sha[..2], sha);
    string PartPath(string sha) => Path.Combine(Dir, "parts", sha + ".part");

    public static bool IsHash(string? sha) => sha is { Length: 64 } && sha.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Why files can't be kept here, or null: no folder is set, it doesn't exist, or the server may not write to it.</summary>
    public string? Problem()
    {
        if (options.Dir is null) return "no library folder is set";
        try
        {
            if (!Directory.Exists(Dir)) return $"the library folder {Dir} does not exist";
            Directory.CreateDirectory(Path.Combine(Dir, "files"));
            Directory.CreateDirectory(Path.Combine(Dir, "parts"));
            var probe = Path.Combine(Dir, "parts", ".write-test");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"the server can't write to the library folder {Dir}";
        }
    }

    /// <summary>The whole file, checked when it arrived, or null.</summary>
    public string? PathOf(string sha, long size)
    {
        if (options.Dir is null || !IsHash(sha)) return null;
        var file = new FileInfo(FilePath(sha));
        return file.Exists && file.Length == size ? file.FullName : null;
    }

    /// <summary>How many bytes of the file are here: all of it, or the part uploaded so far.</summary>
    public long Have(string sha, long size)
    {
        if (PathOf(sha, size) is not null) return size;
        var part = new FileInfo(PartPath(sha));
        return part.Exists && part.Length < size ? part.Length : 0;
    }

    /// <summary>Free space on the folder's disk, or null when it can't be told.</summary>
    public long? FreeBytes()
    {
        try { return new DriveInfo(Path.GetFullPath(Dir)).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>
    /// Adds a part at <paramref name="offset"/>, which must be exactly where the file stops so far. When the last byte
    /// has arrived the whole file is hashed: only content that matches its name is kept.
    /// </summary>
    /// <returns>how much is here now; whether the file is complete; and why the part was not taken</returns>
    public async Task<(long Have, bool Complete, string? Refused)> AppendAsync(string sha, long size, long offset, Stream body, CancellationToken ct)
    {
        await _writing.WaitAsync(ct);
        try
        {
            if (PathOf(sha, size) is not null) return (size, true, null);
            var part = PartPath(sha);
            Directory.CreateDirectory(Path.GetDirectoryName(part)!);
            var have = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (have >= size && size > 0) { File.Delete(part); have = 0; } // left over from another size: start again
            if (offset != have) return (have, false, "this part does not continue where the file stops");
            await using (var fs = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buffer = new byte[1 << 16];
                long room = Math.Min(size - have, MaxPartBytes);
                int n;
                while ((n = await body.ReadAsync(buffer, ct)) > 0)
                {
                    if (n > room)
                    {
                        fs.SetLength(have); // more than the list names, or than a part may be: none of it is kept
                        return (have, false, "the part is larger than allowed");
                    }
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                    room -= n;
                }
                have = fs.Length;
            }
            if (have < size) return (have, false, null);
            string actual;
            await using (var fs = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
            if (actual != sha)
            {
                File.Delete(part);
                return (0, false, "the file's content does not match its hash");
            }
            var file = FilePath(sha);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.Move(part, file, overwrite: true);
            return (size, true, null);
        }
        catch (OperationCanceledException)
        {
            throw; // the VPin hung up: what arrived stays, and the upload continues from there
        }
        finally { _writing.Release(); }
    }

    /// <summary>Removes every file and part that is not named in <paramref name="keep"/>: only the current list's files stay.</summary>
    public void KeepOnly(IReadOnlySet<string> keep)
    {
        if (options.Dir is null || !Directory.Exists(Dir)) return;
        foreach (var sub in new[] { "files", "parts" })
        {
            var dir = Path.Combine(Dir, sub);
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(f);
                var sha = name.EndsWith(".part", StringComparison.Ordinal) ? name[..^5] : name;
                if (keep.Contains(sha)) continue;
                try { File.Delete(f); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // tried again after the next list
            }
        }
    }
}
