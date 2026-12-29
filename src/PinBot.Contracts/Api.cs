namespace PinBot.Contracts;

/// <summary>Agent ↔ server wire format, API version 1. JSON with camelCase names; all times UTC.</summary>
public static class ApiV1
{
    public const string Prefix = "/api/v1";
}

/// <param name="Replaces">the credential this PinBot holds from an earlier pairing with this server, if any: the VPin then stays the one it was</param>
public sealed record PairRedeemRequest(string Code, string CabinetName, string? Replaces = null);

/// <summary>The credential is shown once; the server keeps only its hash.</summary>
public sealed record PairRedeemResponse(string CabinetId, string Credential);

/// <param name="Volume">whether PinBot can set this table's volume there; null from a PinBot that can't say</param>
public sealed record InventoryTable(string Table, string RomId, bool Eligible, string? Reason, bool? Volume = null);

/// <summary>
/// One table file on the cabinet as it describes itself, with or without a ROM: what table-update posts are made of.
/// Name, Version and Authors are the table's own TableInfo; ScriptHash is the SHA-256 of the script VPX runs for it.
/// </summary>
public sealed record TableFile(
    string Table, string? RomId, string? Name, string? Version, string? Authors, string? ScriptHash,
    string? BackglassName = null, string? BackglassAuthor = null, int? BackglassDmdType = null,
    bool AltColor = false, bool AltSound = false,
    // the table's view (POV) for the VPin's view mode ("desktop", "cabinet", "fss"): "Key = value" lines of View… keys
    string? PovMode = null, string? Pov = null,
    // the script changed and the version didn't: the script hash it changed from, and the changed lines (unified diff)
    string? ScriptBase = null, string? ScriptDiff = null,
    // the file is as the library placed it (docs/LIBRARY.md): the server starts no question and no post for it
    bool FromLibrary = false,
    // the table's options and volume levels (TableSettings.Text without the view); null: a PinBot that doesn't say, or
    // could not read them now
    string? Options = null,
    // the names of the settings (the view's too) that are as the library set them: not changes of the member's own
    string? Placed = null);

/// <summary>
/// Replaces the cabinet's whole inventory. <see cref="Files"/> (newer agents) lists every table file, including tables
/// without a ROM; servers that predate it ignore it, and a missing list leaves the server's copy as it was.
/// <see cref="Vpx"/> is the VPX there (null: none found, or an agent that doesn't say). <see cref="Frame"/>: what became of the
/// last <see cref="FrameWish"/> (null: none yet).
/// </summary>
public sealed record InventoryRequest(IReadOnlyList<InventoryTable> Tables, string AgentVersion, IReadOnlyList<TableFile>? Files = null, VpxReport? Vpx = null, FrameReport? Frame = null);

public sealed record InventoryResponse(int Tables, int EligibleRoms);

/// <summary>
/// A competition this cabinet should know about: running, or ended but still inside the delivery window
/// (so the agent can still upload late-arriving results and restore NVRAM).
/// <see cref="RomIds"/> are the ROM revisions installed on this cabinet that belong to the competition's game.
/// </summary>
public sealed record AgentCompetition(
    long Id, string CanonicalGameId, string Title, IReadOnlyList<string> RomIds,
    DateTime StartsAtUtc, DateTime EndsAtUtc, string Status, Standings? Standings = null);

/// <summary>How a competition stands, for showing at the VPin.</summary>
/// <param name="Weekly">the weekly competition; otherwise a challenge a member started</param>
/// <param name="Mine">the member this VPin belongs to started it, so they may end it</param>
/// <param name="Players">how many have a counting score</param>
/// <param name="Top">everyone with a counting score, highest first (a server before 2026-12-29: the best few)</param>
/// <param name="Me">the best line of the VPin's member, when they have a score</param>
public sealed record Standings(bool Weekly, bool Mine, int Players, IReadOnlyList<Standing> Top, Standing? Me);

/// <param name="Mine">a line of the member this VPin belongs to: one for each of their initials</param>
public sealed record Standing(int Rank, string Name, long Score, bool Mine = false);

/// <summary>From the VPin: its member starts a challenge on the game of a ROM installed there.</summary>
/// <param name="Anyway">they were told that nobody else has the game, and said yes</param>
public sealed record ChallengeRequest(string Rom, int Hours, bool Anyway = false)
{
    /// <summary>The lengths a challenge can have, in hours.</summary>
    public static readonly IReadOnlyList<int> Lengths = [1, 2, 4, 24, 72, 168];
}

/// <param name="Message">what to tell the member, in plain text</param>
/// <param name="Ask">not done: <paramref name="Message"/> is a question, and yes is the same request with Anyway</param>
public sealed record ChallengeAnswer(bool Ok, string Message, bool Ask = false);

/// <param name="Version">changes whenever a competition starts or ends; pass it back as known= to wait for the next change</param>
/// <param name="LatestRelease">the signed release the server offers (0: none), so cabinets check for updates only when there is one</param>
/// <param name="Setups">installs waiting for this cabinet (shared POVs): fetch them from agent/setups when no table runs</param>
/// <param name="Library">the number of the library's current list (docs/LIBRARY.md); 0: off, or none published yet</param>
/// <param name="LibraryRole">this cabinet's part in the library: "curator", "follower", or null (off, or not following)</param>
/// <param name="LibraryNote">changes when this cabinet should look at the library again (its mode, an answer given in Discord)</param>
/// <param name="Volume">what its member asked for with /pinbot setup (Volume)</param>
/// <param name="Frame">what its member asked for with /pinbot setup (Frame) (null: nothing yet)</param>
/// <param name="Ended">over since less than a day, with final standings: only to show. Apart from the others, so nothing prepares or restores a file for them</param>
public sealed record AgentCompetitionsResponse(DateTime ServerTimeUtc, IReadOnlyList<AgentCompetition> Competitions, long Version = 0, long LatestRelease = 0,
    int Setups = 0, long Library = 0, string? LibraryRole = null, string? LibraryNote = null, VolumeSettings? Volume = null, IReadOnlyList<AgentCompetition>? Ended = null,
    FrameWish? Frame = null);

/// <summary>/pinbot setup (Frame): whether the VPin is to have the frame. Another <paramref name="Id"/>: asked again.</summary>
/// <param name="Replace">also where VPX has a frame or layouts of the member's own: they said yes to that. Off brings those back</param>
public sealed record FrameWish(long Id, bool On, bool Replace = false);

/// <param name="State">"on", "off", <see cref="Own"/>, or why it could not be done</param>
public sealed record FrameReport(long Id, string State)
{
    /// <summary>Not turned on: VPX there has a frame or layouts of the member's own, and they are asked first.</summary>
    public const string Own = "own";
}

/// <param name="Level">the volume (0-100) for score files PinBot makes from now on; null: the ROM's own</param>
/// <param name="Changes">tables to set once, oldest first, sent until the VPin asks with volume=&lt;the highest id it has taken&gt;</param>
public sealed record VolumeSettings(int? Level, IReadOnlyList<VolumeChange> Changes);

/// <param name="Table">the table's name; null: every table here whose volume PinBot can set, in place of all that still waits</param>
/// <param name="Level">0-100; null: nothing is to be set any more</param>
public sealed record VolumeChange(long Id, string? Table, int? Level);

public static class LibraryVPin
{
    public const string Curator = "curator", Follower = "follower";
}

/// <summary>Something a member chose to install on this VPin from another member's share. Kind "pov": <paramref name="Content"/>
/// is the view keys for <paramref name="Mode"/> ("" puts the table's own view back).
/// Kind "settings": <paramref name="Content"/> is <see cref="TableSettings"/> text, options and volume levels, and the view for <paramref name="Mode"/> if any.
/// Kind "fix": <paramref name="Content"/> is a unified diff from script <paramref name="Base"/> to <paramref name="Target"/>.
/// Kind "vpx": <paramref name="Content"/> is the <see cref="VpxBuild"/> to update VPX itself to (no table).
/// An undo names the install it takes back (<paramref name="UndoOf"/>).</summary>
public sealed record SetupInstall(long Id, string Kind, string Table, string? Mode, string Content, string? Base = null, string? Target = null,
    long? UndoOf = null);

/// <summary>What the VPin did: "installed" or "refused" (with why), and the table's view, settings or script before and after.</summary>
public sealed record SetupInstallResult(string State, string? Detail = null, string? Previous = null, string? Now = null);

/// <summary>A table started (the cabinet is busy, not offline) or no table runs any more.</summary>
public sealed record AgentActivity(bool Playing);

/// <summary>Where a cabinet stands with a competition: ready (competition file in place), waiting (with why), or refused.</summary>
public sealed record CompetitionState(long CompetitionId, string State, string? Detail);

public static class CompetitionStates
{
    public const string Ready = "ready", Waiting = "waiting", Refused = "refused";

    /// <summary>
    /// Inventory reason for a ROM that reset its high scores on a competition file on that cabinet: the card shows the
    /// cabinet as unable to run the game there, rather than leaving it out silently.
    /// </summary>
    public const string RomRejected = "this ROM reset its high scores on a competition file: not offered here until a PinBot update fixes it";
}

public sealed record CompetitionStatesRequest(IReadOnlyList<CompetitionState> States);

/// <summary>
/// One newly qualifying high-score entry. <see cref="EventId"/> is generated once per detected entry and replayed
/// unchanged on every retry; the server deduplicates on it.
/// </summary>
public sealed record ResultEvent(
    Guid EventId, long CompetitionId, string SessionId, string RomId,
    string Initials, long Score, DateTime SessionExitedAtUtc, string ParserVersion);

public sealed record ResultsRequest(IReadOnlyList<ResultEvent> Events);

public static class ResultStatus
{
    /// <summary>Counted for the leaderboard under one Discord member.</summary>
    public const string Accepted = "accepted";
    /// <summary>Valid, but the initials match no member or more than one: not counted.</summary>
    public const string Unattributed = "unattributed";
    /// <summary>Not valid for this competition (late, wrong game, bad data). Final.</summary>
    public const string Rejected = "rejected";
}

/// <summary>Every outcome is final: the agent removes the event from its outbox. Only transport errors are retried.</summary>
public sealed record ResultOutcome(Guid EventId, string Status, string? Reason);

public sealed record ResultsResponse(IReadOnlyList<ResultOutcome> Outcomes);
