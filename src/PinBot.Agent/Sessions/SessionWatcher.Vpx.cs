using PinBot.Agent.Discovery;
using PinBot.Agent.Sync;
using PinBot.Contracts;

namespace PinBot.Agent.Sessions;

/// <summary>/pinbot setup (Visual Pinball) on the VPin: updating VPX when its owner asked for it, between games (<see cref="VpxUpdater"/>).</summary>
public sealed partial class SessionWatcher
{
    /// <summary>A VPX's own full version, from its exe.</summary>
    internal Func<string, string?> VpxBuildOf { get; init; } = VpxProgram.BuildOf;

    VpxUpdater? _vpxUpdater;
    VpxUpdater VpxUpdates => _vpxUpdater ??= new(github ?? new HttpClient(), NoVpx, VpxBuildOf);

    /// <summary>The update being downloaded and prepared, in a task of its own: games are read meanwhile as ever.</summary>
    (long Id, Task<VpxUpdater.Job> Work)? _vpxComing;

    bool _vpxUnfinished = true; // looked at once at start
    DateTime _vpxNext = DateTime.MinValue;

    VpxProgram? VpxHere() => VpxProgram.Find(inst, VpxBuildOf);

    /// <summary>An update that was cut off in the middle is taken back before anything else is done with VPX.</summary>
    void RecoverVpx()
    {
        if (!_vpxUnfinished || !Quiet || Now() < _vpxNext) return;
        _vpxNext = Now() + RetryInterval;
        try
        {
            bool half = VpxUpdates.Unfinished;
            _vpxUnfinished = !VpxUpdates.Recover();
            // VPX is back: it and its tables are looked for again (without its exe there was none), and the server hears its version
            if (half && !VpxUpdates.Unfinished) _rediscover = _vpxLook = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn($"[vpx] {ex.Message}"); }
    }

    /// <summary>The next step of an update or of taking one back. Null while there is nothing to report yet.</summary>
    SetupInstallResult? UpdateVpx(SetupInstall s, CancellationToken ct)
    {
        try
        {
            if (_vpxUnfinished) return VpxUpdates.Unfinished
                ? new("refused", "an earlier change of its VPX is not finished yet: a file is in use, or its drive is away. PinBot keeps trying") : null;
            if (VpxUpdates.Outcome(s) is { } known) return known; // done before, and the report did not get through
            if (s.UndoOf is { } undo) return VpxUpdates.Undo(undo, s.Id) ? Done(s) : null;
            if (_vpxComing is not { } coming)
            {
                var work = Task.Run(() => VpxUpdates.PrepareAsync(s.Id, s.Content, VpxHere(), ct), ct);
                _vpxComing = (s.Id, work);
                work.ContinueWith(_ => { _setupsPending = true; Wake(); }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                return null;
            }
            if (!coming.Work.IsCompleted) return null;
            if (coming.Id != s.Id) { _vpxComing = null; _setupsPending = true; return null; } // asked for before, and no longer wanted
            if (coming.Work.IsCanceled) return null;
            if (coming.Work.IsFaulted) { _vpxComing = null; coming.Work.GetAwaiter().GetResult(); }
            if (!VpxUpdates.Install(coming.Work.Result)) return null; // a VPX opened this moment: after it closes
            _vpxComing = null;
            return Done(s);
        }
        catch (VpxUpdater.Refused ex) { _vpxComing = null; _vpxUnfinished = true; return new("refused", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _vpxComing = null;
            _vpxUnfinished = true;
            return new("refused", ex.Message);
        }
    }

    SetupInstallResult? Done(SetupInstall s)
    {
        _vpxLook = _frameLook = true;
        return VpxUpdates.Outcome(s);
    }

    bool _vpxLook;

    /// <summary>After a VPX closed: another build than the server knows (updated by hand, or by PinBot) goes there with the next inventory.</summary>
    void LookAtVpx()
    {
        if (!_vpxLook || sync is null || !_inventorySent) return;
        _vpxLook = false;
        if (VpxHere()?.Report != sync.VpxSent) _inventorySent = _inventoryAsked = false;
    }
}