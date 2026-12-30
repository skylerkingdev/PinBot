using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PinBot.Contracts;

/// <summary>What a file is to its table (docs/LIBRARY.md). Each role allows only its own extensions.</summary>
public static class LibraryRoles
{
    /// <summary>The <c>.vpx</c>. Its place is relative to the library folder.</summary>
    public const string Table = "table";
    /// <summary>Next to the table, same base name: <c>.directb2s</c> or <c>.vbs</c>.</summary>
    public const string Sidecar = "sidecar";
    /// <summary>The table's <c>.ini</c> (view and options): placed only when the follower has none (its settings travel apart, <see cref="LibraryTable.Settings"/>).</summary>
    public const string Ini = "ini";
    /// <summary>
    /// The table's own score display layout for VPX 10.9 (<c>.nix</c>, same base name). A game with two displays shows
    /// nothing on the score screen without it. Listed apart (<see cref="LibraryTable.Display"/>).
    /// </summary>
    public const string Display = "display";
    /// <summary>The ROM <c>.zip</c> the table uses. Its place is only its file name: each VPin puts it where its own PinMAME looks.</summary>
    public const string Rom = "rom";
    /// <summary>A colour file for that ROM (altcolor, Serum). Its place is <c>&lt;rom&gt;/&lt;file&gt;</c> under PinMAME's altcolor folder.</summary>
    public const string Color = "color";
    /// <summary>
    /// A playlist file (<c>*.multiball-playlist.json</c>) anywhere under the library folder. It belongs to no table and
    /// is listed apart from them (<see cref="LibraryList.Files"/>). PinBot never reads it: it is one more file to place.
    /// </summary>
    public const string Playlist = "playlist";
    /// <summary>What a playlist file's name ends with.</summary>
    public const string PlaylistSuffix = ".multiball-playlist.json";

    /// <summary>PinMAME's files: placed by role where the VPin's PinMAME looks, not under the library folder.</summary>
    public static bool InPinMame(string? role) => role is Rom or Color;

    /// <summary>The extensions a role may have, or null for a role this PinBot doesn't know.</summary>
    public static IReadOnlyList<string>? Extensions(string role) => role switch
    {
        Table => [".vpx"],
        Sidecar => [".directb2s", ".vbs"],
        Ini => [".ini"],
        Display => [".nix"],
        Rom => [".zip"],
        Color => [".pal", ".vni", ".pac", ".crz", ".cromc"],
        _ => null,
    };
}

/// <param name="Place">where the file goes under the library folder: relative, with <c>/</c> between folders</param>
/// <param name="Sha256">lower-case hex SHA-256 of the file</param>
public sealed record LibraryFile(string Role, string Place, long Size, string Sha256);

/// <summary>One table of the library and the files that belong to it.</summary>
/// <param name="Levels">how loud the curator has set this table; left out of the text when they set nothing</param>
/// <param name="Settings">the curator's views and options for this table (<see cref="TableSettings"/>); left out when there are none, ignored by a PinBot from before this</param>
/// <param name="Display">the table's score display layout (<see cref="LibraryRoles.Display"/>), or null. Not among <paramref name="Files"/>: a PinBot from before this refuses a list with a kind of file it does not know there, and ignores this</param>
/// <param name="Eye">where the eye is for the cabinet view in <paramref name="Settings"/>, and the screen it was made for (<see cref="TableSettings.EyeOf"/>); null: no cabinet view, or the eye is not known. Apart from the settings: a PinBot from before this refuses a list with a setting it does not know, and ignores this</param>
/// <param name="Parents">the <c>.zip</c> files (<see cref="LibraryRoles.Rom"/>) PinMAME also reads for this table's ROM: a revision's <c>.zip</c> may hold only what differs from its parent. Not among <paramref name="Files"/>: a PinBot from before this refuses a table with more than one ROM there, and ignores this</param>
public sealed record LibraryTable(string Name, IReadOnlyList<LibraryFile> Files,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    LibraryLevels? Levels = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, string>? Settings = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    LibraryFile? Display = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, string>? Eye = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<LibraryFile>? Parents = null)
{
    /// <summary>Every file of the table, its display layout and its ROM's parents included.</summary>
    public IEnumerable<LibraryFile> AllFiles() => (Display is null ? Files : Files.Append(Display)).Concat(Parents ?? []);
}

/// <summary>
/// A table's own volume settings in VPX (its <c>.ini</c>). Null: not set, so VPX plays that part at its full level.
/// A PinBot from before this ignores them.
/// </summary>
/// <param name="Rom">the ROM's sound, 1 = as it is (0 to 2)</param>
/// <param name="Playfield">sounds from the playfield, in percent</param>
/// <param name="Backglass">sounds from the backglass, in percent</param>
public sealed record LibraryLevels(
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] double? Rom = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] double? Playfield = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] double? Backglass = null);

/// <summary>Everything in the library, as the curator's VPin found it.</summary>
/// <param name="Files">files that belong to no table (playlists); left out of the text when there are none</param>
public sealed record LibraryList(IReadOnlyList<LibraryTable> Tables,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<LibraryFile>? Files = null)
{
    /// <summary>Every file the list names: each table's, then those that belong to none.</summary>
    public IEnumerable<LibraryFile> AllFiles() => Tables.SelectMany(t => t.AllFiles()).Concat(Files ?? []);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The exact text that is hashed and signed. It is sent as it is, never written again from the parsed list.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>The list in <paramref name="json"/>, or null when it is not one.</summary>
    public static LibraryList? Parse(string json)
    {
        try { return JsonSerializer.Deserialize<LibraryList>(json, Json) is { Tables: not null } list ? list : null; }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// The library list with the curator's signature. A follower accepts it only when the signature matches the curator's
/// key and the number is not lower than the highest it has seen, so an older list can't be brought back.
/// </summary>
/// <param name="Number">goes up with every list the curator publishes</param>
/// <param name="List">the list as JSON text (<see cref="LibraryList.ToJson"/>)</param>
/// <param name="Signature">base64 ECDSA P-256 / SHA-256 signature over <see cref="UpdateSigning.LibraryPayload"/></param>
public sealed record SignedLibraryList(long Number, string List, string Signature)
{
    /// <summary>Lower-case hex SHA-256 of the list's text.</summary>
    public string ListSha256 => UpdateSigning.Sha256Hex(List);
}

/// <summary>The curator's VPin publishes a new list. The key is the one the list is signed with.</summary>
public sealed record LibraryPublishRequest(string PublicKey, SignedLibraryList List);

/// <summary>The current list and the curator's public key (base64 SPKI). <see cref="List"/> is null until one is published.</summary>
public sealed record LibraryListResponse(string? PublicKey, SignedLibraryList? List);

/// <summary>
/// What a VPin found. A follower: how its tables compare with list <paramref name="Number"/>. The curator: only
/// <paramref name="Problem"/>, when a list was held back. Shown by Library on <c>/pinbot setup</c>.
/// </summary>
/// <param name="ToGet">tables the VPin doesn't have</param>
/// <param name="Differ">tables it has with other content</param>
/// <param name="Same">tables it already has exactly (nothing to download)</param>
/// <param name="Confirm">the curator's VPin: the hash of the list it holds back because much was lost; the curator can confirm exactly that list</param>
/// <param name="Added">tables this VPin just got from the library</param>
/// <param name="Updated">tables it just replaced with the library's version</param>
/// <param name="Removed">tables it just moved to its backups, because they left the library</param>
/// <param name="Own">tables the member changed: the library has another version, offered instead of installed</param>
/// <param name="Waiting">a follower in manual mode: tables that would be added, updated or removed once the member says so</param>
/// <param name="RomMissing">tables whose ROM could not be placed, because it is not certain where this VPin's PinMAME keeps ROMs</param>
/// <param name="RomKept">tables for which a ROM or colour file of the member's own, with other content, was left as it is</param>
/// <param name="Folders">with a <paramref name="Problem"/>: the VPin has these table folders and can't tell which is the library's; its owner is asked to choose one</param>
public sealed record LibraryReport(long Number, int ToGet = 0, int Differ = 0, int Same = 0, string? Problem = null, string? Confirm = null,
    int Added = 0, int Updated = 0, int Removed = 0, IReadOnlyList<LibraryOwn>? Own = null, int Waiting = 0, int RomMissing = 0, int RomKept = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Folders = null);

/// <summary>The folder a VPin's owner chose in Discord for the library, from those the VPin named. Null: no answer yet.</summary>
public sealed record LibraryFolderAnswer(string? Folder);

/// <summary>A table the member changed. <paramref name="Sha256"/> is the library's .vpx, so an offer names one exact version.</summary>
public sealed record LibraryOwn(string Place, string Name, string Sha256);

/// <summary>What the server still needs of a list before it can be published: for each file, how many bytes it already has.</summary>
public sealed record LibraryUploadPlan(IReadOnlyList<LibraryNeed> Files);

public sealed record LibraryNeed(string Sha256, long Size, long Have);

/// <summary>How much of a file the server has after a part arrived, or when a part did not fit where it was sent.</summary>
public sealed record LibraryPartResult(long Have);

/// <summary>What a member said yes to in Discord, for their VPin to do when no table runs (docs/LIBRARY.md).</summary>
public static class LibraryInstallModes
{
    /// <summary>Install the curator's version of these tables (their places), over the member's own.</summary>
    public const string Own = "own";
    /// <summary>A follower in manual mode: install what list <see cref="LibraryInstall.Number"/> changed.</summary>
    public const string Changes = "changes";
    /// <summary>Put the member's own version of the tables of install <see cref="LibraryInstall.Id"/> back.</summary>
    public const string Undo = "undo";
}

public sealed record LibraryInstall(long Id, string Mode, IReadOnlyList<string> Places, long Number);

public sealed record LibraryInstallsResponse(IReadOnlyList<LibraryInstall> Installs);

/// <summary>What became of it on the VPin. Not sent while it is still trying (a table running, a download that stopped).</summary>
public sealed record LibraryInstallResult(bool Ok, string? Message = null);

public static partial class UpdateSigning
{
    /// <summary>What a library list's signature covers: its number and the exact text of the list.</summary>
    public static byte[] LibraryPayload(long number, string listSha256) =>
        Encoding.UTF8.GetBytes($"pinbot-library|{number}|{listSha256.ToLowerInvariant()}");

    public static SignedLibraryList SignLibrary(string privateKeyPem, long number, string listJson)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(privateKeyPem);
        var signature = key.SignData(LibraryPayload(number, Sha256Hex(listJson)), HashAlgorithmName.SHA256);
        return new SignedLibraryList(number, listJson, Convert.ToBase64String(signature));
    }

    /// <summary>True when the list was signed by the private key matching <paramref name="publicKeyBase64"/> (SPKI).</summary>
    public static bool VerifyLibrary(SignedLibraryList l, string publicKeyBase64)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);
            return key.VerifyData(LibraryPayload(l.Number, l.ListSha256), Convert.FromBase64String(l.Signature), HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException) { return false; }
    }

    public static string Sha256Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>A key short enough to read out and compare, e.g. "3f9a-c21d": the start of the SHA-256 of the public key.</summary>
    public static string ShortKey(string publicKeyBase64)
    {
        var hex = Sha256Hex(publicKeyBase64.Trim());
        return $"{hex[..4]}-{hex[4..8]}";
    }
}
