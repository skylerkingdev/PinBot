using System.Net.Http.Json;
using System.Text.Json;
using PinBot.Agent.Discovery;
using PinBot.Contracts;

namespace PinBot.Agent.Sync;

/// <summary>
/// competitions.json in PinBot's folder: what runs on this VPin's tables (or ended there within a day) and how it stands, for another program on this
/// PC to show (a frontend). PinBot writes it and never reads anything back: a program that wants to start or end a
/// challenge runs <c>pinbot challenge</c> (docs/VPIN.md). Nothing here is needed for PinBot itself to work.
/// </summary>
public static class CabinetStatus
{
    public const string FileName = "competitions.json";
    static string FilePath => Path.Combine(LocalState.Dir, FileName);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <param name="Format">1; higher only when a reader of 1 would get it wrong</param>
    /// <param name="Hours">the lengths a challenge can have</param>
    /// <param name="Tables">the tables a challenge can be started on, by .vpx, each with its ROM</param>
    public sealed record Status(int Format, IReadOnlyList<int> Hours, IReadOnlyList<Competition> Competitions, IReadOnlyDictionary<string, string> Tables);

    /// <param name="StartsUtc">by this PC's clock, like <paramref name="EndsUtc"/>: a program that shows the time left reads that clock, right or wrong</param>
    /// <param name="Tables">the .vpx files here it is played on</param>
    public sealed record Competition(long Id, string Title, bool Weekly, bool Mine, DateTime StartsUtc, DateTime EndsUtc, int Players,
        IReadOnlyList<Standing> Top, Standing? Me, IReadOnlyList<string> Tables);

    public static Status Build(IEnumerable<AgentCompetition> offered, IReadOnlyList<TableInfo> tables, LocalState state, TimeSpan clock = default)
    {
        var usable = tables.Where(t => t is { Eligible: true, Rom: not null } && !RejectedRom.Applies(state, t.Rom, AutoUpdate.Version)).ToList();
        var byTable = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in usable) byTable[t.TablePath] = t.Rom!;
        return new Status(1, ChallengeRequest.Lengths,
            offered.Where(c => c.Standings is not null) // a server from before standings: nothing to show
                .Select(c => new Competition(c.Id, c.Title, c.Standings!.Weekly, c.Standings.Mine, c.StartsAtUtc - clock, c.EndsAtUtc - clock, c.Standings.Players, c.Standings.Top, c.Standings.Me,
                    byTable.Where(t => c.RomIds.Contains(t.Value, StringComparer.OrdinalIgnoreCase)).Select(t => t.Key).ToList()))
                .Where(c => c.Tables.Count > 0).OrderBy(c => c.EndsUtc).ToList(),
            byTable);
    }

    static readonly Lock Writing = new();
    static (string? Offered, IReadOnlyList<TableInfo>? Tables, TimeSpan Clock) _written;

    /// <summary>Writes the file when something in it changed. Called with every answer of the server; a file that can't be written now is tried at the next.</summary>
    /// <param name="serverMinusPc">how far the server's clock is ahead of this PC's</param>
    public static void Write(IReadOnlyList<AgentCompetition> offered, IReadOnlyList<TableInfo> tables, TimeSpan serverMinusPc = default)
    {
        var clock = TimeSpan.FromSeconds(Math.Round(serverMinusPc.TotalSeconds)); // whole seconds: not written again for less
        lock (Writing)
        {
            // most answers bring nothing new: seen without touching the disk
            var said = JsonSerializer.Serialize(offered, Json);
            if (said == _written.Offered && ReferenceEquals(tables, _written.Tables) && clock == _written.Clock) return;
            try
            {
                var text = JsonSerializer.Serialize(Build(offered, tables, LocalState.Load(), clock), Json);
                if (!File.Exists(FilePath) || File.ReadAllText(FilePath) != text)
                {
                    Directory.CreateDirectory(LocalState.Dir);
                    File.WriteAllText(FilePath + ".tmp", text);
                    File.Move(FilePath + ".tmp", FilePath, overwrite: true);
                }
                _written = (said, tables, clock);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // being read this instant
        }
    }

    /// <summary>Not paired (any more): there is nothing to show.</summary>
    public static void Remove()
    {
        lock (Writing)
        {
            _written = default;
            try { File.Delete(FilePath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---------------- pinbot challenge ----------------

    public const string Command = "challenge";

    /// <summary>
    /// <c>pinbot challenge start TABLE.vpx HOURS [--anyway]</c> and <c>pinbot challenge end ID</c>: asks the server, and
    /// writes its answer (<see cref="ChallengeAnswer"/>) as one line of JSON. 0: done; 1: not done, and why.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, HttpClient? client = null)
    {
        ChallengeAnswer answer;
        try { answer = await AskAsync(args, client); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException or UnauthorizedAccessException
                                   or System.Security.Cryptography.CryptographicException or ArgumentException or FormatException)
        {
            answer = new(false, ex is ArgumentException or FormatException ? "PinBot can't do this: open 'PinBot report' in the Start menu if it keeps happening."
                : Setup.NoLongerPaired(ex) ? "This VPin is not paired any more. Run /pinbot setup in Discord to pair it."
                : ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } ? "The PinBot server can't do this yet."
                : "The PinBot server can't be reached right now. Try again in a moment.");
        }
        output.WriteLine(JsonSerializer.Serialize(answer, JsonSerializerOptions.Web));
        return answer.Ok ? 0 : 1;
    }

    static async Task<ChallengeAnswer> AskAsync(string[] args, HttpClient? client)
    {
        string path;
        object body = new { };
        switch (args)
        {
            case [_, "end", var id] when long.TryParse(id, out var n): path = $"challenges/{n}/end"; break;
            case [_, "start", var table, var hours, .. var rest] when int.TryParse(hours, out var h) && rest is [] or ["--anyway"]:
                var status = File.Exists(FilePath) ? JsonSerializer.Deserialize<Status>(File.ReadAllText(FilePath), Json) : null;
                var rom = status?.Tables.FirstOrDefault(t => t.Key.Equals(Path.GetFullPath(table), StringComparison.OrdinalIgnoreCase)).Value;
                if (rom is null) return new(false, "PinBot can't use this table for a challenge.");
                (path, body) = ("challenges", new ChallengeRequest(rom, h, rest.Length > 0));
                break;
            default: return new(false, "Use: pinbot challenge start TABLE.vpx HOURS [--anyway], or pinbot challenge end ID");
        }
        if (client is null && LocalState.Load().Server is not { }) return new(false, "This VPin is not paired with a PinBot server.");
        using var http = client ?? LocalState.Load().Server!.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(15);
        var r = await http.PostAsJsonAsync("api/v1/agent/" + path, body);
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadFromJsonAsync<ChallengeAnswer>() ?? throw new JsonException("empty answer");
    }
}