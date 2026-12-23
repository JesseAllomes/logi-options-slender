using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Slender.Settings.Logic;

namespace Slender.Settings.Services;

/// <summary>
/// The real actions of the firmware update; the command lines are built in <see cref="FirmwareCommands"/>. Nothing here ends a
/// process: a wait that runs out only stops waiting, and closing Settings leaves winget and the uninstaller running.
/// </summary>
internal sealed class OptionsPlusActions : IOptionsPlusActions
{
    private static string System32 => Environment.GetFolderPath(Environment.SpecialFolder.System);

    public Task<ActionResult> InstallAsync() => RunAsync(new ProcessStartInfo(OptionsPlusPc.WingetPath, FirmwareCommands.InstallArguments)
    {
        UseShellExecute = false, // normal user: the installer asks for admin itself. No redirected output to break on closing.
        CreateNoWindow = true,
    }, TimeSpan.FromMinutes(15)); // not longer than FirmwareFlow's way out from an installer that never ends

    public Task<ActionResult> SwitchOnAsync() => PowerShellAsync(FirmwareCommands.SwitchOnScript);

    public Task<ActionResult> SwitchOffAsync() => PowerShellAsync(OptionsPlusState.SquashScript);

    public Task<ActionResult> OpenAsync()
    {
        try
        {
            if (!File.Exists(OptionsPlusState.AppPath)) return Task.FromResult(new ActionResult(ActionOutcome.Failed));
            // Through Explorer, so it starts as the normal user.
            using Process? p = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{OptionsPlusState.AppPath}\"") { UseShellExecute = true });
            return Task.FromResult(new ActionResult(ActionOutcome.Ok));
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
        {
            CrashLog.Write(e);
            return Task.FromResult(new ActionResult(ActionOutcome.Failed));
        }
    }

    public Task<ActionResult> UninstallAsync()
    {
        var command = FirmwareCommands.UninstallCommand(OptionsPlusPc.OptionsPlusEntry()?.UninstallString,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), FinalPath);
        return command is not { } c
            ? Task.FromResult(new ActionResult(ActionOutcome.Failed, FirmwareCommands.UninstallerNotFound))
            : RunAsync(Elevated(c.Exe, c.Arguments, ProcessWindowStyle.Normal), TimeSpan.FromMinutes(15));
    }

    public Task<ActionResult> RemovePluginServiceAsync()
    {
        var entry = OptionsPlusPc.PluginServiceEntry();
        return entry is { } e && FirmwareCommands.ProductCode(e.KeyName, e.UninstallString) is { } code
            ? RunAsync(Elevated(Path.Combine(System32, "msiexec.exe"), FirmwareCommands.MsiRemoveArguments(code), ProcessWindowStyle.Normal),
                TimeSpan.FromMinutes(10))
            : Task.FromResult(new ActionResult(ActionOutcome.Failed));
    }

    private static Task<ActionResult> PowerShellAsync(string script) => RunAsync(
        Elevated(Path.Combine(System32, @"WindowsPowerShell\v1.0\powershell.exe"), FirmwareCommands.PowerShellArguments(script),
            ProcessWindowStyle.Hidden), TimeSpan.FromMinutes(5));

    private static ProcessStartInfo Elevated(string exe, string arguments, ProcessWindowStyle window) =>
        new(exe, arguments) { UseShellExecute = true, Verb = "runas", WindowStyle = window };

    private static async Task<ActionResult> RunAsync(ProcessStartInfo start, TimeSpan wait)
    {
        try
        {
            // Off the screen's thread: starting an elevated program returns only when the admin prompt is answered.
            using Process? p = await Task.Run(() => Process.Start(start));
            if (p is null) return new ActionResult(ActionOutcome.Failed);
            using var timeout = new CancellationTokenSource(wait);
            await p.WaitForExitAsync(timeout.Token);
            return FirmwareCommands.ElevatedResult(p.ExitCode);
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            return new ActionResult(ActionOutcome.Declined, 1223);
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException or OperationCanceledException)
        {
            CrashLog.Write(e);
            return new ActionResult(ActionOutcome.Failed);
        }
    }

    /// <summary>Where a path really leads, through every link and junction on the way; null when it cannot be told.</summary>
    private static string? FinalPath(string path)
    {
        try
        {
            using SafeFileHandle file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var final = new char[1024];
            int length = GetFinalPathNameByHandleW(file, final, final.Length, 0);
            return length > 0 && length < final.Length ? new string(final, 0, length) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            CrashLog.Write(e);
            return null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, int size, int flags);
}
