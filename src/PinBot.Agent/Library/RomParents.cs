using System.Diagnostics;
using System.Runtime.InteropServices;
using PinBot.Agent.Nvram;

namespace PinBot.Agent.Library;

/// <summary>
/// Which ROM is whose parent, asked of VPX's own PinMAME: it is what reads the files, and no list of PinBot's own has to
/// be kept up. PinMAME looks for a ROM's files in its own <c>.zip</c> and then in its parent's, and many <c>.zip</c>
/// files hold only what differs from the parent. No game is started. Always in a process of its own
/// ("pinbot rom-parents", a command nobody types), as in <see cref="RomStart"/>: PinMAME's file is not kept in use, and
/// a PinMAME that crashes or never answers ends that process and nothing else.
/// </summary>
static class RomParents
{
    public const string Command = "rom-parents";

    /// <summary>The most parents one ROM has in a list. PinMAME's own have one, or a parent's parent.</summary>
    public const int Most = 4;

    static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The parents of each ROM PinMAME knows, nearest first (none for a ROM that has no parent), or null when it gave no
    /// answer. The names and the answer go through a file: waiting for a pipe could not be cut short.
    /// </summary>
    public static async Task<Dictionary<string, IReadOnlyList<string>>?> InOwnProcessAsync(string pinmame, IReadOnlyCollection<string> roms, CancellationToken ct)
    {
        var file = Path.Combine(LocalState.Dir, "rom-parents.txt");
        try
        {
            Directory.CreateDirectory(LocalState.Dir);
            await File.WriteAllLinesAsync(file, roms, ct);
            if (await RomStart.RunAsync(new ProcessStartInfo(Environment.ProcessPath!, [Command, pinmame, file, $"{Environment.ProcessId}"]), Limit, ct))
                return Read(await File.ReadAllTextAsync(file, ct), roms);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // written anew next time
        }
        Log.Warn("[library] PinMAME did not say which ROMs belong together: PinBot asks again later");
        return null;
    }

    /// <summary>The answer: a line for each ROM, <c>rom|parent|its parent</c>. Any other line, or a ROM not asked about, is left out.</summary>
    internal static Dictionary<string, IReadOnlyList<string>> Read(string said, IReadOnlyCollection<string> roms)
    {
        var asked = roms.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var answer = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in said.Split('\n', StringSplitOptions.TrimEntries))
            if (line.Split('|') is [var rom, .. var parents] && asked.Contains(rom) && parents.All(p => LibraryCheck.PlaceProblem(p) is null))
                answer[rom] = parents;
        return answer;
    }

    // ---------------- inside that process ----------------

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void OnGame(nint game, nint data);

    public static int Run(string[] args)
    {
        if (args is not [_, var dll, var file, var starter]) return 1;
        SetErrorMode(0x8003); // no Windows message box when PinMAME crashes
        RomStart.EndWith(int.Parse(starter));
        nint pinmame = NativeLibrary.Load(dll);
        NativeLibrary.SetDllImportResolver(typeof(RomParents).Assembly, (name, _, _) => name == PinMame ? pinmame : 0);
        // PinmameConfig (libpinmame.h): it answers nothing before it has one. No callbacks, and a folder it never uses
        nint config = Marshal.AllocHGlobal(1024);
        Marshal.Copy(new byte[1024], 0, config, 1024);
        Marshal.WriteInt32(config, 4, 44100);
        Marshal.Copy(".\\"u8.ToArray(), 0, config + 8, 2);
        PinmameSetConfig(config);

        var answer = new List<string>();
        foreach (var rom in File.ReadAllLines(file))
        {
            var family = new List<string> { rom };
            for (string? next = rom; family.Count <= Most; family.Add(next))
            {
                string? parent = null;
                // PinmameGame: the name, then the name of what it is a clone of ("" for none)
                OnGame game = (g, _) => parent = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(g, 8));
                if (PinmameGetGame(next, game, 0) != 0)
                {
                    if (next == rom) family.Clear(); // a ROM this PinMAME doesn't know: no answer
                    break;
                }
                GC.KeepAlive(game);
                next = parent;
                if (string.IsNullOrEmpty(next) || family.Contains(next, StringComparer.OrdinalIgnoreCase)) break;
            }
            if (family.Count > 0) answer.Add(string.Join('|', family));
        }
        File.WriteAllLines(file, answer);
        return 0;
    }

    const string PinMame = "pinmame64.dll";
    [DllImport(PinMame)] static extern void PinmameSetConfig(nint config);
    [DllImport(PinMame, CharSet = CharSet.Ansi)] static extern int PinmameGetGame(string name, OnGame game, nint data);
    [DllImport("kernel32.dll")] static extern uint SetErrorMode(uint mode);
}
