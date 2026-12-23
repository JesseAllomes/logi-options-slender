namespace Slender.Settings.Logic;

/// <summary>Every word of the guided firmware update.</summary>
public static class FirmwareFlowText
{
    public static readonly string[] Steps = ["Get Options+ ready", "Update", "Check", "Remove"];

    public const string ConfirmFinished = "Has the firmware update finished?";
    public const string ConfirmStop = "Stop following this update? Nothing is started, ended or removed.";

    public const string Start = "Update firmware";
    public const string CarryOn = "Carry on";
    public const string OpenOptions = "Open Options+";
    public const string OpenAgain = "Open Options+ again";
    public const string Finished = "I've finished";
    public const string SwitchOff = "Switch Options+ off";
    public const string Remove = "Remove Logi Options+";
    public const string RemoveAgain = "Try removing again";
    public const string RemovePluginService = "Remove Logi Plugin Service";
    public const string Keep = "Keep it, switched off";
    public const string Done = "Done";
    public const string Undo = "Undo";
    public const string Download = "Download from Logitech";
    public const string StopFollowing = "Stop following this update";

    public const string StartTitle = "Update firmware";
    private const string Licence = "Carrying on accepts Logitech's licence.";
    public const string StartInstalled = "Slender switches Logi Options+ on and opens it. You update the firmware there.";
    public const string StartAbsent = "Slender installs Logi Options+ and opens it. You update the firmware there, and can remove it again afterwards. " + Licence;

    public const string ReadyTitle = "Get Options+ ready";
    public const string ReadyInstalled = "Logi Options+ is installed. Carry on to open it.";
    public const string ReadyAbsent = "Carry on installs Logi Options+. " + Licence
        + " You can also download it from Logitech and install it yourself; Slender will notice.";

    public const string UpdateTitle = "Update the firmware";
    private const string UpdateHow = "In Options+, update one device at a time. Keep the other one connected (a device can stop answering "
        + "for a few minutes) and leave the PC on. Then press I've finished.";
    public const string UpdateWait = "Wait until Slender has let go of your mouse and keyboard. " + UpdateHow;
    public const string UpdateReady = "Slender has let go. " + UpdateHow;
    public const string UpdateClosed = "Options+ isn't running: it was updated or closed by something else. If you have only just opened "
        + "it, give it a moment. If the firmware update has finished, press I've finished.";
    public const string UpdateGone = "Logi Options+ was removed by something else.";

    public const string CheckTitle = "Check";
    public const string CheckRunning = "Options+ is still running, so Slender can't read the versions yet. Switch it off when the update has finished.";
    public const string CheckInstalled = "These are the versions now. Remove Logi Options+, or keep it switched off. An overnight updater "
        + "can switch a kept Options+ on again.";
    public const string CheckGone = "These are the versions now. Logi Options+ is no longer installed.";

    public const string RemoveTitle = "Remove";
    public const string RemovePending = "Logi Options+ is still installed. Answer Logitech's window if it is open. You can also try again, "
        + "keep it, or remove it in Windows Settings, Apps.";
    public const string Removed = "Logi Options+ is removed. Its settings folder stays.";
    public const string AssistantStays = " Logi Download Assistant stays too; it has its own uninstaller.";
    public const string PluginLeft = " Logi Plugin Service is still there.";

    public const string UndoTitle = "Undo";
    public const string UndoOff = "Slender switches Logi Options+ off again, as it was before.";
    public const string UndoRemove = "Logi Options+ wasn't installed before, so Undo removes it. Answer Logitech's window if it is open.";

    public const string OverTitle = "Update over";
    public const string Over = "Logi Options+ is not installed. There is nothing left to do.";

    public const string InstallerTitle = "Logitech's installer is still running";
    public const string InstallerText = "Wait for it to end. If this doesn't end, restart the PC and open this page again.";

    public const string Busy = "Working";
    public const string Installing = "Installing Logi Options+. This can take a few minutes.";
    public const string SwitchingOff = "Switching Options+ off.";
    public const string Removing = "Removing. Answer Logitech's window if one opens.";

    public const string NotSaved = "Slender couldn't write its note about this update, so nothing was done. Try again.";
    public const string NotCleared = "Slender couldn't remove its note about this update. Try again.";
    public const string Declined = "The admin prompt was declined, so nothing changed.";
    public const string NoWinget = "Windows' installer tool (winget) isn't on this PC. Download Logi Options+ from Logitech instead.";
    public const string HashMismatch = "Logitech's download doesn't match what winget expects yet. That happens just after a new version. "
        + "Download it from Logitech, or try again later.";
    public const string NoInternet = "The download didn't work. Check the internet connection and try again.";
    public const string NotInstalled = "The installer ended, but Logi Options+ isn't there. Try again, or download it from Logitech.";
    public const string SwitchOnFailed = "Options+ couldn't be switched on. Try again.";
    public const string OpenFailed = "Options+ couldn't be opened. Try again, or open it from the Start menu.";
    public const string StillRunning = "Options+ is still running. Try again.";
    public const string NotYetRemoved = "Logi Options+ isn't removed yet. Answer Logitech's window, or try again.";
    public const string UninstallerNotFound = "Slender couldn't find Logitech's uninstaller. Remove Logi Options+ in Windows Settings, Apps.";
    public const string PluginNotRemoved = "Logi Plugin Service is still there. Try again, or remove it in Windows Settings, Apps.";

    public static string InstallFailed(int? code) => code is { } c
        ? $"Logitech's installer didn't finish (code 0x{c:X8}). Try again, or download it from Logitech."
        : "Logitech's installer didn't finish. Try again, or download it from Logitech.";

    public const string TrayNotRunning = "Slender isn't running. Start it to see the versions.";
    public const string MoveMouse = "Move the mouse to read the version. It can take up to 5 minutes.";
    public const string PressKey = "Press a key to read the version. It can take up to 10 minutes.";
    public const string PlugMouse = "Plug the mouse in first.";
    public const string ChargeKeyboard = "Charge the keyboard or put in fresh batteries first.";
}
