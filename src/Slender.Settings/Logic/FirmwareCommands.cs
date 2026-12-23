namespace Slender.Settings.Logic;

/// <summary>Command lines and the checks on what they are given. Pure, so the tests can read all of it.</summary>
public static class FirmwareCommands
{
    public const string DownloadUrl = "https://www.logitech.com/software/logi-options-plus";

    /// <summary>A default: what Logitech's installer is told. /dfu keeps firmware updates on.</summary>
    public const string InstallerSwitches = "/quiet /analytics No /flow No /sso No /update Yes /dfu Yes /backlight No /logivoice No "
        + "/aipromptbuilder No /device-recommendation No /smartactions No /actions-ring No";

    private const string WingetId = "Logitech.OptionsPlus";

    public const string InstallArguments = "install --id " + WingetId + " --exact --source winget --silent --accept-package-agreements "
        + "--accept-source-agreements --disable-interactivity --override \"" + InstallerSwitches + "\"";

    /// <summary>Run elevated: the updater service to Manual, then started. Exit code 1 when either fails.</summary>
    public const string SwitchOnScript = "$ErrorActionPreference = 'Stop'\n"
        + "try { Set-Service '" + OptionsPlusState.ServiceName + "' -StartupType Manual; Start-Service '" + OptionsPlusState.ServiceName
        + "' } catch { exit 1 }";

    public static string PowerShellArguments(string script) =>
        "-NoProfile -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));

    /// <summary>The code of <see cref="ActionResult"/> when the registered uninstaller is not one Slender will run.</summary>
    public const int UninstallerNotFound = -1;

    public const int HashMismatch = unchecked((int)0x8A150011);

    /// <summary>A default, not checked against a real failure: winget and Windows codes for "the download could not be reached".</summary>
    public static bool IsNoInternet(int code) => unchecked((uint)code) is 0x8A150008 or 0x80072EE7 or 0x80072EFD or 0x80072EE2;

    /// <summary>What an installer's or script's exit code means. 3010 = done, restart wanted; 1223 and 1602 = refused.</summary>
    public static ActionResult ElevatedResult(int exitCode) => exitCode switch
    {
        0 or 3010 => new ActionResult(ActionOutcome.Ok),
        1223 or 1602 or unchecked((int)0x800704C7) => new ActionResult(ActionOutcome.Declined, exitCode),
        _ => new ActionResult(ActionOutcome.Failed, exitCode),
    };

    /// <summary>
    /// The registered uninstall command ("exe" then arguments), only when the exe, both as written and where
    /// <paramref name="resolveFinalPath"/> says it really is, lies inside <paramref name="programFiles"/>. Null = do not run it.
    /// The path returned is the resolved one; the arguments are exactly as registered.
    /// </summary>
    public static (string Exe, string Arguments)? UninstallCommand(string? registered, string programFiles, Func<string, string?> resolveFinalPath)
    {
        if (registered is null || !registered.StartsWith('"')) return null;
        int end = registered.IndexOf('"', 1);
        if (end < 0 || (end + 1 < registered.Length && registered[end + 1] != ' ')) return null;
        string exe = registered[1..end];
        if (!IsProgramFilesExe(exe, programFiles)) return null;
        string? final = resolveFinalPath(exe);
        if (final?.StartsWith(@"\\?\", StringComparison.Ordinal) == true) final = final[4..];
        if (final is null || !IsProgramFilesExe(final, programFiles)) return null;
        return (final, end + 2 <= registered.Length ? registered[(end + 2)..] : "");
    }

    private static bool IsProgramFilesExe(string path, string programFiles)
    {
        string root = programFiles.TrimEnd('\\') + "\\";
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        // No "..", no short (8.3) name, no stream, no other separator, and no part Windows would quietly trim.
        return !path[root.Length..].Split('\\').Any(part =>
            part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(['~', ':', '/']) >= 0);
    }

    /// <summary>The MSI product code of an uninstall entry: its key name, or the one in "MsiExec.exe /X{...}". Null unless a GUID.</summary>
    public static string? ProductCode(string keyName, string? uninstallString)
    {
        if (IsBracedGuid(keyName)) return keyName;
        if (uninstallString is null || !uninstallString.StartsWith("MsiExec.exe /", StringComparison.OrdinalIgnoreCase)) return null;
        int brace = uninstallString.IndexOf('{');
        return brace >= 0 && IsBracedGuid(uninstallString[brace..].TrimEnd()) ? uninstallString[brace..].TrimEnd() : null;
    }

    private static bool IsBracedGuid(string s) => Guid.TryParseExact(s, "B", out _) && s.Length == 38;

    public static string MsiRemoveArguments(string productCode) => "/x " + productCode;

    /// <summary>
    /// Logitech's installer or uninstaller at work: the installer by name, winget fetching or running it, or the updater program
    /// with its uninstall switch or running from outside the Options+ folder (its temporary copy). The service's own updater runs
    /// from inside it all the time, often unreadable.
    /// </summary>
    public static bool IsInstaller(string processName, string? imagePath, string installFolder, string? commandLine = null) =>
        processName.StartsWith("logioptionsplus_installer", StringComparison.OrdinalIgnoreCase)
        || (processName.Equals("winget", StringComparison.OrdinalIgnoreCase) && commandLine?.Contains(WingetId, StringComparison.OrdinalIgnoreCase) == true)
        || (processName.Equals("logioptionsplus_updater", StringComparison.OrdinalIgnoreCase)
            && (commandLine?.Split(' ').Contains("--uninstall", StringComparer.OrdinalIgnoreCase) == true
                || (imagePath is not null && !imagePath.StartsWith(installFolder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))));
}
