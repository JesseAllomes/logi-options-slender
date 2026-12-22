using Slender.Engine.Firmware;

namespace Slender.Tray;

/// <summary>
/// Whether the record of a firmware update still needs the user. The tray only reads it: it never writes or deletes the record
/// and nothing here reaches the guard or the engines.
/// </summary>
internal static class FirmwareNotice
{
    /// <summary>Over only when a removal or undo can be seen to have ended; anything in doubt is unfinished.</summary>
    public static bool IsUnfinished(FirmwareUpdateRecord? record, Func<bool> installed, Func<bool?> running) => record switch
    {
        null => false,
        { Step: FirmwareStep.Removing } => installed(),
        { Step: FirmwareStep.Undoing, HadOptionsPlus: true } => running() != false,
        { Step: FirmwareStep.Undoing } => installed(),
        _ => true,
    };

    public static bool OptionsPlusInstalled(string? programFiles = null) => File.Exists(Path.Combine(
        programFiles ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "LogiOptionsPlus", StatusPublisher.OptionsPlusProcess + ".exe"));
}

/// <summary>
/// The balloons about Options+: one per pause, and at start one for an unfinished firmware update, never both at start:
/// whichever is ready first. Each waits for the tray icon. UI thread only.
/// </summary>
internal struct StartNotices
{
    private PauseNotice _pause;
    private bool _pauseDue, _pauseShown, _unfinishedDue, _unfinishedReady;

    public void PausedChanged(bool paused, bool atStart)
    {
        if (paused && atStart && _unfinishedReady) return;
        _pauseDue = paused;
        _pause.PausedChanged(paused);
    }

    public void UnfinishedFound()
    {
        if (_pauseDue || _pauseShown) return;
        _unfinishedDue = _unfinishedReady = true;
    }

    /// <summary>The balloon to show now, or null. recordExists is asked only when the pause balloon is about to show.</summary>
    public (string Title, string Text)? Take(bool iconAdded, Func<bool> recordExists)
    {
        if (!iconAdded) return null;
        if (_unfinishedDue)
        {
            _unfinishedDue = false;
            _pauseDue = false;
            _pause.PausedChanged(false);
            return (TrayText.FirmwareUnfinishedTitle, TrayText.FirmwareUnfinishedBalloon);
        }

        if (!_pause.Take(true)) return null;
        _pauseDue = false;
        _pauseShown = true;
        return (TrayText.OptionsPlusBalloonTitle, recordExists() ? TrayText.OptionsPlusFirmwareBalloon : TrayText.OptionsPlusBalloon);
    }
}
