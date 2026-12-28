using PinBot.Agent.Scoring;

namespace PinBot.Agent.Discovery;

public enum RomSource { Observed, Script, Ambiguous, Unknown }
public enum NvState { Resolved, NotCreatedYet, Ambiguous, NoNvramFolder }

public sealed record TableInfo(
    string TablePath,
    string? Rom,
    RomSource RomSource,
    IReadOnlyList<string> ScriptRoms,
    string ScriptNote,
    string? NvPath,
    NvState NvState,
    IReadOnlyList<string> NvCandidates,
    bool Supported,
    string? SupportNote,
    TableMeta? Meta = null,
    BackglassInfo? Backglass = null,
    bool AltColor = false,
    bool AltSound = false,
    PovInfo? Pov = null,
    ScriptChange? Change = null,
    bool InVpxSetupFolder = false,
    string? NeedsVpx = null,
    string? NotStarted = null,
    Nvram.RomJob? Start = null,
    bool Competing = false,
    bool Volume = false,
    string? Options = null)
{
    /// <summary>The table's name to the server: its file name. Copies in several VPX installs' folders share it.</summary>
    public string Name => Path.GetFileNameWithoutExtension(TablePath);

    /// <summary>
    /// Could take part in a competition: a decoder for this exact revision, and a certain place for its score file:
    /// observed in a game, or a single script ROM with exactly one existing .nv file, or with no file yet, exactly
    /// one folder it can be created in, and a ROM that PinBot can start to make it (<see cref="Start"/>). Without the
    /// ROM a script's name alone proves nothing: it waits for a game. A table that is in a competition already
    /// (<see cref="Competing"/>) stays in it when its file goes missing.
    /// </summary>
    public bool Eligible => Rom != null && RomSource is RomSource.Observed or RomSource.Script
                            && (NvState == NvState.Resolved || Start is not null || Competing) && NvPath is not null && Supported && NeedsVpx is null;

    public string Problem =>
        NeedsVpx is not null ? NeedsVpx :
        Rom == null ? (RomSource == RomSource.Ambiguous ? $"ambiguous ROM ({string.Join(", ", ScriptRoms)})" : $"no ROM found ({ScriptNote})")
        : !Supported ? $"unsupported ROM: {SupportNote}"
        : NvState == NvState.Ambiguous ? $"ambiguous NVRAM: {string.Join(" | ", NvCandidates)}"
        : NvState == NvState.NoNvramFolder ? "no NVRAM folder found for this ROM"
        : NvState == NvState.NotCreatedYet && Start is null
            ? $"no score file yet{(NotStarted is null ? "" : $", and {NotStarted}")}: start the table once"
        : "";
}

/// <summary>A table's script changed while its version didn't: the hash it changed from, and the changed lines.</summary>
public sealed record ScriptChange(string Base, string Diff);

public static class Inventory
{
    public static List<TableInfo> Build(Installations inst, MemoryMaps maps, LocalState state, TableScriptCache? cache = null)
    {
        // and every table a game was watched on, wherever it is: a folder nothing names, or deeper than the search goes
        var vpxFiles = inst.TableDirs
            .SelectMany(d => SafeEnumerate(d))
            .Concat(state.Observed.Keys.Where(k => Path.IsPathRooted(k) && File.Exists(k)))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        return vpxFiles.Select(f => Describe(f, inst, maps, state, cache)).ToList();
    }

    /// <summary>The ROM names, NVRAM offset and script source of a table, its own description, and its backglass header.</summary>
    public static ScriptFacts ReadScript(string vpxPath)
    {
        var (script, source) = TableScript.Read(vpxPath);
        // kept (compressed, locally) so that when the script changes, the changed lines can be shared as a fix
        if (script is not null) ScriptStore.Save(TableMetadata.HashScript(script), script);
        return new(script is null ? [] : TableScript.FindRoms(script).ToList(), script is null ? 0 : TableScript.FindNvOffset(script), source,
            TableMetadata.Read(vpxPath, script), Discovery.Backglass.Read(Discovery.Backglass.PathFor(vpxPath)));
    }

    public static TableInfo Describe(string vpxPath, Installations inst, MemoryMaps maps, LocalState state, TableScriptCache? cache = null)
    {
        // a fix PinBot installed for this table's old script must not override a replaced table's new one
        try { if (FixFiles.MoveAsideIfStale(vpxPath) is { } note) Log.Warn($"[setups] {note}"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var facts = cache?.Get(vpxPath, () => ReadScript(vpxPath)) ?? ReadScript(vpxPath);
        var source = facts.Source;
        // VPMAlias.txt maps a script's ROM name to the real ROM, whose name PinMAME uses for NVRAM.
        var rawRoms = facts.Roms;
        var scriptRoms = rawRoms.Select(inst.ResolveAlias).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var r in rawRoms.Where(r => inst.Aliases.ContainsKey(r)))
            source += $"; alias {r} -> {inst.ResolveAlias(r)}";
        int nvOffset = facts.NvOffset;
        if (nvOffset > 0) source += $"; NVOffset {nvOffset}";
        string? rom = null;
        var romSource = RomSource.Unknown;
        string? nvPath = null;
        NvState nvState;
        IReadOnlyList<string> candidates;

        Follow(vpxPath, scriptRoms, state);
        if (state.Observed.TryGetValue(vpxPath, out var seen))
        {
            rom = seen.Rom;
            romSource = RomSource.Observed;
            // the folder that game wrote to is gone (moved or renamed): the ROM is still true, the place is found again
            if (Path.GetDirectoryName(seen.NvPath) is not { } seenDir || !Directory.Exists(seenDir)) seen = null;
        }
        else if (scriptRoms.Count == 1) { rom = scriptRoms[0]; romSource = RomSource.Script; }
        else if (scriptRoms.Count > 1) romSource = RomSource.Ambiguous;

        // the table's view for this VPin's mode: a small .ini, read every time (not cached)
        var pov = Discovery.Pov.Read(vpxPath, inst.ViewMode);
        var options = TableIni.Options(vpxPath);
        bool inSetup = inst.Setups.Any(s => s.Claims(vpxPath));
        if (rom == null)
            return new(vpxPath, null, romSource, scriptRoms, source, null, NvState.NoNvramFolder, [], false, null, facts.Meta, facts.Backglass, Pov: pov,
                InVpxSetupFolder: inSetup, Options: options);

        if (seen != null)
        {
            candidates = [seen.NvPath];
            nvPath = seen.NvPath;
            nvState = File.Exists(seen.NvPath) ? NvState.Resolved : NvState.NotCreatedYet; // deleted since: made again
        }
        else
            (nvPath, nvState, candidates) = ResolveNv(rom, vpxPath, inst, NvFileName(rom, nvOffset));

        var map = maps.TryLoad(rom, out var why);
        // a file its game never set up is as good as none: no game can be started on it (RomMap.NeverSetUp)
        if (nvState == NvState.Resolved && HighScoreReader.NeverSetUp(map, nvPath!)) nvState = NvState.NotCreatedYet;
        // Attribution needs initials; many pre-1983 machines store only a score.
        if (map is { HasInitials: false }) why = "ROM stores no initials, so scores cannot be attributed";
        else if (map?.CompetitionBlocker is { } blocker) why = blocker;
        bool supported = map is { HasInitials: true, CompetitionBlocker: null };
        var (altColor, altSound) = Extras(rom, vpxPath, inst);
        // no score file yet: where its ROM is, and the PinMAME that can start it, unless these very files failed before
        string? romDir = nvState == NvState.NotCreatedYet && nvPath is not null ? RomDir(rom, nvPath, inst) : null;
        var start = romDir is not null && PinMameFor(vpxPath, nvPath!, inst) is { } pinmame ? new Nvram.RomJob(rom, romDir, pinmame) : null;
        string? notStarted = romDir is null ? "its ROM was not found" : null; // or no VPX here has a PinMAME that PinBot can start
        if (start is not null && state.RomsNotStarted.TryGetValue(start.Key, out var failed) && failed == start.Files())
            (start, notStarted) = (null, "PinBot could not make it");
        bool competing = nvPath is not null && state.Competitions.Any(c => c.Rom.Equals(rom, StringComparison.OrdinalIgnoreCase) && c.NvPath.Equals(nvPath, StringComparison.OrdinalIgnoreCase));
        return new(vpxPath, rom, romSource, scriptRoms, source, nvPath, nvState, candidates, supported, why, facts.Meta, facts.Backglass, altColor, altSound, pov,
            InVpxSetupFolder: inSetup, NeedsVpx: inst.OnlyOldVpx ? VpxSetups.NeedsNewerVpx : null,
            NotStarted: notStarted, Start: start, Competing: competing,
            Volume: nvPath is not null && nvState is NvState.Resolved or NvState.NotCreatedYet && maps.Volume(rom) is not null, Options: options);
    }

    /// <summary>The PinMAME of the VPX this table belongs to (one that lists it, else one that keeps its scores there, else any here), or null.</summary>
    static string? PinMameFor(string vpxPath, string nvPath, Installations inst) =>
        inst.Setups.Where(s => !s.TooOld).OrderByDescending(s => s.Claims(vpxPath))
            .ThenByDescending(s => string.Equals(s.NvramFor(vpxPath), Path.GetDirectoryName(nvPath), StringComparison.OrdinalIgnoreCase))
            .Select(s => Path.Combine(Path.GetDirectoryName(s.Launch.Exe) ?? "", "plugins", "pinmame", "pinmame64.dll")).FirstOrDefault(File.Exists);

    /// <summary>
    /// The roms folder that holds the ROM for the PinMAME that would write this score file: its own zip or folder, or
    /// the zip of its family (afm.zip holds afm_113b in a merged set), in the roms folder next to the NVRAM folder or in
    /// a roms folder a VPX setup or the registered VPinMAME names. A folder with its own comes before one with only its
    /// family's. Null when it is not installed.
    /// </summary>
    static string? RomDir(string rom, string nvPath, Installations inst)
    {
        var roms = new List<string?> { Path.GetDirectoryName(Path.GetDirectoryName(nvPath)) is { } pinmame ? Path.Combine(pinmame, "roms") : null };
        roms.AddRange(inst.Setups.Select(s => s.RomsDir));
        roms.Add(inst.Registration?.RomsDir);
        string family = rom.Split('_')[0];
        var dirs = roms.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return dirs.Find(d => File.Exists(Path.Combine(d, rom + ".zip")) || Directory.Exists(Path.Combine(d, rom)) || File.Exists(Path.Combine(d, rom + ".7z")))
            ?? dirs.Find(d => File.Exists(Path.Combine(d, family + ".zip")));
    }

    /// <summary>
    /// A table file PinBot knows nothing about yet, while what it learned about a file of the same name is left
    /// without its file: the table moved (its folder was renamed, or it got a folder of its own), so what a game showed
    /// goes with it. Only when exactly one such file is missing, its drive is there, and this file's script names that
    /// ROM. An NVRAM file that was inside the table's old folder is taken to be inside the new one.
    /// </summary>
    internal static void Follow(string vpxPath, IReadOnlyList<string> scriptRoms, LocalState state)
    {
        if (state.Observed.Count == 0 || state.Observed.ContainsKey(vpxPath)) return;
        var name = Path.GetFileName(vpxPath);
        var left = state.Observed.Keys.Where(k => Path.GetFileName(k).Equals(name, StringComparison.OrdinalIgnoreCase) && !File.Exists(k)).Take(2).ToList();
        if (left.Count != 1) return;
        string from = left[0];
        var seen = state.Observed[from];
        // the name alone is not enough: this file's own script must name the ROM that was seen
        if (!scriptRoms.Contains(seen.Rom, StringComparer.OrdinalIgnoreCase)) return;
        // a drive that is unplugged or a share that is offline has not moved anything: its table is still there
        if (Path.GetPathRoot(from) is not { Length: > 0 } root || !Directory.Exists(root)) return;
        string? oldDir = Path.GetDirectoryName(from), newDir = Path.GetDirectoryName(vpxPath);
        var moved = oldDir is not null && newDir is not null && VpxSetups.IsUnder(seen.NvPath, oldDir)
            ? seen with { NvPath = Path.Combine(newDir, Path.GetRelativePath(oldDir, seen.NvPath)) }
            : seen;
        state.Observed.Remove(from);
        state.Observed[vpxPath] = moved;
        try
        {
            LocalState.Update(st =>
            {
                if (st.Observed.ContainsKey(vpxPath) || !st.Observed.Remove(from)) return false;
                st.Observed[vpxPath] = moved;
                return true;
            });
            Log.Info($"[tables] {name} moved from {oldDir} to {newDir}: what PinBot learned about it ({seen.Rom}) goes with it");
        }
        catch (IOException ex) { Log.Warn($"[tables] {name} moved, and that could not be saved ({ex.Message}); it is found again at the next start"); }
    }

    /// <summary>
    /// The tables as the server knows them: one per name. Copies of a table in several VPX installs (one folder and
    /// 10.9's own) are one table there, so its competition covers every copy's NVRAM file (one local competition per file).
    /// The preferred copy comes first: the one outside a VPX setup's own folders (what the server knew first). A
    /// table without a ROM in a VPX setup's own folders (e.g. a frontend placeholder for another game) is not PinBot's.
    /// </summary>
    public static List<List<TableInfo>> SharedByName(IEnumerable<TableInfo> tables) =>
        tables.Where(t => !(t.InVpxSetupFolder && t.Rom is null))
            .OrderBy(t => t.InVpxSetupFolder) // stable: within each group the input order is kept
            .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.ToList())
            .ToList();

    /// <summary>
    /// Whether PinMAME has a colorization (altcolor\&lt;rom&gt;) or alternative sound (altsound\&lt;rom&gt;) for this ROM, in
    /// any PinMAME folder this table uses (the parent of each NVRAM folder). Shown on table-update posts only.
    /// </summary>
    public static (bool AltColor, bool AltSound) Extras(string rom, string vpxPath, Installations inst)
    {
        bool color = false, sound = false;
        foreach (var nv in NvramDirsFor(vpxPath, inst))
        {
            if (Path.GetDirectoryName(nv) is not { } pinmame) continue;
            color |= Directory.Exists(Path.Combine(pinmame, "altcolor", rom));
            sound |= Directory.Exists(Path.Combine(pinmame, "altsound", rom));
        }
        return (color, sound);
    }

    /// <summary>
    /// Folders PinMAME may write &lt;rom&gt;.nv to for this table. A table in a VPX setup's own table folders (VPX 10.9's
    /// [Frontend] TableFolders) uses exactly that setup's folder, and none at all while any setup listing it can't tell
    /// its folder for certain. With the PinMAME plugin a table's own pinmame folder is always certain
    /// (<see cref="VpxSetup.NvramFor"/>): no shared PinMAME folder and no registered VPinMAME is needed for it. Any
    /// other table: a per-table pinmame\nvram folder, then the global ones, and only when there is none of those, the
    /// folder any VPX found here would use for it. Which of several candidates it is, a watched game decides
    /// (<see cref="LocalState.Observed"/>); competitions only use a file in a folder listed here.
    /// </summary>
    public static IReadOnlyList<string> NvramDirsFor(string vpxPath, Installations inst)
    {
        var owners = inst.Setups.Where(s => s.Claims(vpxPath)).ToList();
        if (owners.Count > 0)
        {
            var own = owners.Select(s => s.NvramFor(vpxPath)).ToList();
            return own.Any(d => d is null) ? [] : own.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        var dirs = new List<string>();
        var tableDir = Path.GetDirectoryName(vpxPath);
        if (tableDir != null)
        {
            var local = Path.Combine(tableDir, "pinmame", "nvram");
            if (Directory.Exists(local)) dirs.Add(local);
        }
        dirs.AddRange(inst.GlobalNvramDirs);
        // nothing nearer: wherever a VPX found on this PC would keep this table's NVRAM (the table's own pinmame folder
        // before it was ever played, or a PinMAMEPath folder). A source that is not there adds nothing; this only ever
        // adds folders where there were none.
        if (dirs.Count == 0) dirs.AddRange(inst.Setups.Select(s => s.NvramFor(vpxPath)).OfType<string>());
        return dirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Exactly one existing file -> Resolved. None -> NotCreatedYet (path PinMAME will create in the only folder),
    /// or Ambiguous if several folders could receive it. Several existing files -> Ambiguous until a game is observed.
    /// </summary>
    public static (string? Path, NvState State, IReadOnlyList<string> Candidates) ResolveNv(
        string rom, string vpxPath, Installations inst, string? nvFileName = null)
    {
        var dirs = NvramDirsFor(vpxPath, inst);
        if (dirs.Count == 0) return (null, NvState.NoNvramFolder, []);
        var paths = dirs.Select(d => Path.Combine(d, nvFileName ?? NvFileName(rom, 0))).ToList();
        var existing = paths.Where(File.Exists).ToList();
        return existing.Count switch
        {
            1 => (existing[0], NvState.Resolved, paths),
            > 1 => (null, NvState.Ambiguous, existing),
            _ => dirs.Count == 1 ? (paths[0], NvState.NotCreatedYet, paths) : (null, NvState.Ambiguous, paths),
        };
    }

    /// <summary>"afm_113b.nv", or "afm_113b v2.nv" when the table sets NVOffset 2.</summary>
    public static string NvFileName(string rom, int nvOffset) => nvOffset > 0 ? $"{rom} v{nvOffset}.nv" : $"{rom}.nv";

    internal static IEnumerable<string> SafeEnumerate(string dir) =>
        Directory.EnumerateFiles(dir, "*.vpx", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 3,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
        });
}
