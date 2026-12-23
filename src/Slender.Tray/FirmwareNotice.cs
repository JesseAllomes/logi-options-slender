using Slender.Engine.Firmware;

namespace Slender.Tray;

/// <summary>
/// Whether the record of a firmware update still needs the user. The tray only reads it: it never writes or deletes the record
/// and nothing here reaches the guard or the engines.
/// </summary>
internal static class FirmwareNotice
{
    /// <summary>
    /// Over only when a removal or undo can be seen to have ended: Options+ is gone. An undo that keeps it removes the record itself, so
    /// a record that is still there with Options+ installed is unfinished. Anything in doubt is unfinished.
    /// </summary>
    public static bool IsUnfinished(FirmwareUpdateRecord? record, Func<bool> installed) => record switch
    {
        null => false,
        { Step: FirmwareStep.Removing or FirmwareStep.Undoing } => installed(),
        _ => true,
    };

    public static bool OptionsPlusInstalled(string? programFiles = null) => File.Exists(Path.Combine(
        programFiles ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "LogiOptionsPlus", StatusPublisher.OptionsPlusProcess + ".exe"));
}

/// <summary>
/// The balloons about Options+: one per pause, and at start one for an unfinished firmware update, which takes the place of the
/// pause balloon. While the look for a record is under way (CheckBegun to CheckEnded) nothing shows. Each waits for the tray
/// icon. UI thread only.
/// </summary>
internal struct StartNotices
{
    private PauseNotice _pause;
    private bool _checking, _unfinishedDue, _unfinishedFound;

    public void PausedChanged(bool paused, bool atStart)
    {
        if (paused && atStart && _unfinishedFound) return;
        _pause.PausedChanged(paused);
    }

    public void CheckBegun() => _checking = true;

    public void CheckEnded(bool unfinished)
    {
        _checking = false;
        _unfinishedDue = _unfinishedFound = unfinished;
    }

    /// <summary>The balloon to show now, or null. recordExists is asked only when the pause balloon is about to show.</summary>
    public (string Title, string Text)? Take(bool iconAdded, Func<bool> recordExists)
    {
        if (!iconAdded || _checking) return null;
        if (_unfinishedDue)
        {
            _unfinishedDue = false;
            _pause.PausedChanged(false);
            return (TrayText.FirmwareUnfinishedTitle, TrayText.FirmwareUnfinishedBalloon);
        }

        return _pause.Take(true)
            ? (TrayText.OptionsPlusBalloonTitle, recordExists() ? TrayText.OptionsPlusFirmwareBalloon : TrayText.OptionsPlusBalloon)
            : null;
    }
}
