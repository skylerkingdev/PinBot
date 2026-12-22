using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PinBot.Agent.Discovery;

/// <summary>
/// Script fixes another member shared, installed on this VPin on its member's accept (docs/TABLE-UPDATES.md). A fix is
/// written as a sidecar .vbs next to the table (VPX prefers it over the script inside the .vpx), never into the .vpx.
/// It installs only on exactly the script it was made from and only if the result is exactly the shared one; added
/// lines that create objects, run programs or touch files are refused. A sidecar PinBot wrote is moved aside when the
/// table itself is replaced, so an old fix never overrides a new table's script.
/// </summary>
public static partial class FixFiles
{
    /// <summary>What PinBot wrote for an install: to undo it, and to notice when the table is replaced under it.</summary>
    /// <param name="Backup">the copy of the .vbs this install replaced (null: there was none)</param>
    /// <param name="Under">with <paramref name="Chained"/>: the copy of what was there before the first of PinBot's fixes (null: nothing)</param>
    /// <param name="Chained">this fix replaced another fix of PinBot's, which was still as PinBot wrote it</param>
    public sealed record Installed(long InstallId, string Sidecar, string? Backup, string? EmbeddedHash, string Target, string? Under = null, bool Chained = false)
    {
        /// <summary>The copy of the script that was at this place before any fix of PinBot's, or null when there was none.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? Bottom => Chained ? Under : Backup;
    }

    static string StatePath => Path.Combine(LocalState.Dir, "fixes.json");
    static string BackupDir => Path.Combine(LocalState.Dir, "setup-backups");

    /// <summary>The watch loop and the library's task both use the records: one at a time, from reading to saving.</summary>
    static readonly object Gate = new();

    /// <summary>The records. Throws <see cref="IOException"/> when the file is there and can't be read, so nothing is ever saved over it.</summary>
    static List<Installed> Load()
    {
        if (!File.Exists(StatePath)) return [];
        try { return JsonSerializer.Deserialize<List<Installed>>(File.ReadAllText(StatePath)) ?? []; }
        catch (Exception ex) when (ex is JsonException or UnauthorizedAccessException) { throw new IOException("PinBot's record of installed fixes (fixes.json) can't be read", ex); }
    }

    static void Save(List<Installed> list)
    {
        Directory.CreateDirectory(LocalState.Dir);
        var tmp = StatePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(list));
        File.Move(tmp, StatePath, overwrite: true);
    }
    [GeneratedRegex(@"\b(CreateObject|GetObject|WScript|Shell|ShellExecute|Execute|ExecuteGlobal|Eval|FileSystemObject|DeleteFile|DeleteFolder|CopyFile|CopyFolder|MoveFile|MoveFolder|CreateTextFile|OpenTextFile|CreateFolder|RegWrite|RegDelete|XMLHTTP|ServerXMLHTTP|WinHttp|ADODB|Environment|Exec)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Risky();

    /// <summary>The first added line that does something a table fix shouldn't need (outside comments), or null.</summary>
    public static string? RiskyLine(string diff) =>
        ScriptDiff.Added(diff).Select(l => l.Split('\'')[0]).FirstOrDefault(l => Risky().IsMatch(l))?.Trim();

    /// <summary>
    /// Installs the fix: returns the script hash before and after, or throws <see cref="InvalidDataException"/> with
    /// the reason it refused.
    /// </summary>
    public static (string Previous, string Now) Install(string vpxPath, long installId, string diff, string? baseHash, string? target)
    {
        var (script, _) = TableScript.Read(vpxPath);
        var current = TableMetadata.HashScript(script);
        if (script is null || current is null) throw new InvalidDataException("this VPin can't read the table's script");
        if (target is not null && current == target) throw new InvalidDataException("this VPin already has this fix");
        if (current != baseHash) throw new InvalidDataException("this VPin's script for the table isn't the one the fix was made from");
        if (RiskyLine(diff) is { } risky) throw new InvalidDataException($"the fix adds a line PinBot doesn't install automatically: {risky}");
        var result = ScriptDiff.Apply(script, diff) ?? throw new InvalidDataException("the fix doesn't apply to this VPin's script");
        if (TableMetadata.HashScript(result) != target) throw new InvalidDataException("the fixed script wouldn't match the shared one");

        var sidecar = Path.ChangeExtension(vpxPath, ".vbs");
        lock (Gate)
        {
            var list = Load(); // first: a record that can't be read refuses the install before anything is written
            // over an earlier fix of PinBot's that is still as written: what was under that one is under this one too
            var prior = File.Exists(sidecar) ? list.FirstOrDefault(i => i.Sidecar.Equals(sidecar, StringComparison.OrdinalIgnoreCase) && i.Target == current) : null;
            string? backup = null;
            if (File.Exists(sidecar))
            {
                Directory.CreateDirectory(BackupDir);
                backup = Path.Combine(BackupDir, $"{Path.GetFileNameWithoutExtension(sidecar)}-{installId}.vbs");
                File.Copy(sidecar, backup, overwrite: true);
            }
            Write(sidecar, result);
            list.RemoveAll(i => i.Sidecar.Equals(sidecar, StringComparison.OrdinalIgnoreCase));
            list.Add(new(installId, sidecar, backup, TableMetadata.HashScript(TableScript.ReadEmbedded(vpxPath).Script), target!, prior?.Bottom, prior is not null));
            Save(list);
        }
        return (current, target!);
    }

    /// <summary>
    /// The record of the fix at this place, when the .vbs still has exactly the script PinBot wrote. A script the member
    /// wrote, or changed afterwards, is theirs: the name alone says nothing. Null too when the records can't be read.
    /// </summary>
    public static Installed? Find(string sidecar)
    {
        try
        {
            lock (Gate)
            {
                if (Load().FirstOrDefault(i => i.Sidecar.Equals(sidecar, StringComparison.OrdinalIgnoreCase)) is not { } rec) return null;
                return File.Exists(sidecar) && TableMetadata.HashScript(File.ReadAllText(sidecar, Encoding.Latin1)) == rec.Target ? rec : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The fix at this place is gone (the library replaced its table): nothing of it is remembered.</summary>
    public static void Forget(string sidecar)
    {
        try
        {
            lock (Gate)
            {
                var list = Load();
                if (list.RemoveAll(i => i.Sidecar.Equals(sidecar, StringComparison.OrdinalIgnoreCase)) > 0) Save(list);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // a record of a file that is gone is dropped when it is next looked at
    }

    /// <summary>Takes back install <paramref name="installId"/>: the earlier sidecar back, or none. Returns the script hash now.</summary>
    public static string? Undo(string vpxPath, long installId)
    {
        lock (Gate)
        {
            var list = Load();
            var rec = list.FirstOrDefault(i => i.InstallId == installId) ?? throw new InvalidDataException("this VPin has no record of that fix (already undone?)");
            var (script, _) = TableScript.Read(vpxPath);
            if (TableMetadata.HashScript(script) != rec.Target) throw new InvalidDataException("the table's script changed since the fix was installed: not undone");
            if (rec.Backup is not null && File.Exists(rec.Backup)) File.Copy(rec.Backup, rec.Sidecar, overwrite: true);
            else File.Delete(rec.Sidecar);
            list.Remove(rec);
            Save(list);
        }
        return TableMetadata.HashScript(TableScript.Read(vpxPath).Script);
    }

    /// <summary>
    /// When the table a fix was installed on was replaced (its own script changed), the fix's sidecar would override
    /// the new script: moved aside (kept, renamed). Returns a note for the log, or null.
    /// </summary>
    public static string? MoveAsideIfStale(string vpxPath)
    {
        var sidecar = Path.ChangeExtension(vpxPath, ".vbs");
        lock (Gate)
        {
            if (!File.Exists(StatePath)) return null; // nearly every VPin: no fix was ever installed
            var list = Load();
            var rec = list.FirstOrDefault(i => i.Sidecar.Equals(sidecar, StringComparison.OrdinalIgnoreCase));
            if (rec is null) return null;
            if (!File.Exists(sidecar)) { list.Remove(rec); Save(list); return null; }
            var embedded = TableMetadata.HashScript(TableScript.ReadEmbedded(vpxPath).Script);
            if (embedded is null || embedded == rec.EmbeddedHash) return null;
            var aside = sidecar + ".pinbot-old";
            File.Move(sidecar, aside, overwrite: true);
            list.Remove(rec);
            Save(list);
            return $"{Path.GetFileName(vpxPath)} was replaced: the fix PinBot installed for its old script was moved aside ({Path.GetFileName(aside)})";
        }
    }
    static void Write(string path, string script)
    {
        var tmp = path + ".pinbot-tmp";
        File.WriteAllText(tmp, script, Encoding.Latin1);
        File.Move(tmp, path, overwrite: true);
    }
}
