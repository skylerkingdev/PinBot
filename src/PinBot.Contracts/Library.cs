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
    /// <summary>The table's <c>.ini</c> (view and options): placed only when the follower has none.</summary>
    public const string Ini = "ini";

    /// <summary>The extensions a role may have, or null for a role this PinBot doesn't know.</summary>
    public static IReadOnlyList<string>? Extensions(string role) => role switch
    {
        Table => [".vpx"],
        Sidecar => [".directb2s", ".vbs"],
        Ini => [".ini"],
        _ => null,
    };
}

/// <param name="Place">where the file goes under the library folder: relative, with <c>/</c> between folders</param>
/// <param name="Sha256">lower-case hex SHA-256 of the file</param>
public sealed record LibraryFile(string Role, string Place, long Size, string Sha256);

/// <summary>One table of the library and the files that belong to it.</summary>
public sealed record LibraryTable(string Name, IReadOnlyList<LibraryFile> Files);

/// <summary>Everything in the library, as the curator's VPin found it.</summary>
public sealed record LibraryList(IReadOnlyList<LibraryTable> Tables)
{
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
/// <paramref name="Problem"/>, when a list was held back. Shown by <c>/pinbot library</c>.
/// </summary>
/// <param name="ToGet">tables the VPin doesn't have</param>
/// <param name="Differ">tables it has with other content</param>
/// <param name="Same">tables it already has exactly (nothing to download)</param>
public sealed record LibraryReport(long Number, int ToGet = 0, int Differ = 0, int Same = 0, string? Problem = null);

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
