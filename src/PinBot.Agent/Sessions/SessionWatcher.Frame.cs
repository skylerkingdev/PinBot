using System.Text;
using PinBot.Agent.Discovery;
using PinBot.Contracts;

namespace PinBot.Agent.Sessions;

/// <summary>/pinbot utils frame on the VPin (<see cref="ScoreFrame"/>): between games, never while a VPX is open.</summary>
public sealed partial class SessionWatcher
{
    /// <summary>Looked at once at start, when it is asked for, and after a VPX closed or was updated.</summary>
    volatile bool _frameLook = true;

    /// <summary>Keeps what was asked, once per press. From the waiting connection and the main loop.</summary>
    void NoteFrame(FrameWish? asked)
    {
        if (asked is null) return; // never asked for, or a server from before /pinbot utils frame
        bool noted = false;
        LocalState.Update(s =>
        {
            // paired again meanwhile: this answer is for the pairing before
            if (s.Frame?.Id == asked.Id || s.Server?.ProtectedCredential != _link?.ProtectedCredential) return false;
            (s.Frame, s.FrameState) = (asked, null);
            return noted = true;
        });
        if (!noted) return;
        _frameLook = true;
        Wake();
    }

    void KeepFrame()
    {
        if (!_frameLook || !Quiet || !NoVpx()) return;
        _frameLook = false;
        var s = LocalState.Load();
        // done once when asked; after that only a frame that is on is looked after
        if (s.Frame is not { } wish || s.FrameState is not (null or ScoreFrame.On)) return;
        string? became;
        try { became = ScoreFrame.Apply(wish.On, asked: s.FrameState is null, inst.Setups, NoVpx); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { became = ex.Message; }
        if (became is null) { _frameLook = true; return; } // a VPX opened this moment
        if (became == s.FrameState) return;
        LocalState.Update(x => { if (x.Frame?.Id != wish.Id) return false; x.FrameState = became; return true; });
        _inventorySent = _inventoryAsked = false; // the server hears it with the tables, at once: somebody waits for it
        _inventoryNotBefore = DateTime.MinValue;
        if (became is ScoreFrame.On or ScoreFrame.Off) Log.Good($"[frame] the frame around the score display is {became}");
        else Log.Warn($"[frame] not changed: {became}");
    }
}
