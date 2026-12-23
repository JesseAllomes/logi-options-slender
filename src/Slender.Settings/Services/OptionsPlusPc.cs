using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Slender.Settings.Logic;

namespace Slender.Settings.Services;

/// <summary>The real PC for the firmware update: registry and process list, no admin rights, never throws.</summary>
internal sealed class OptionsPlusPc : IOptionsPlusPc
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const uint QueryLimitedInformation = 0x1000;

    internal static string WingetPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\winget.exe");

    // A read that fails answers the careful way: installed and running, so nothing is installed and every ending click asks first.
    public OptionsPlusFacts Read() => new(
        Installed: Safe(() => OptionsPlusEntry() is not null, true),
        Running: Safe(StatusMonitor.IsOptionsPlusRunning, true),
        InstallerRunning: Safe(InstallerRunning, false),
        ServiceDisabled: Safe(OptionsPlusState.ServiceDisabled, false),
        PluginServiceInstalled: Safe(() => PluginServiceEntry() is not null, false),
        DownloadAssistantInstalled: Safe(() => Entry("Logi Download Assistant", null, RegistryView.Registry64) is not null
            || Entry("Logi Download Assistant", null, RegistryView.Registry32) is not null, false),
        WingetAvailable: Safe(() => File.Exists(WingetPath), false));

    /// <summary>The registered uninstall command of Logi Options+, or null when it is not installed.</summary>
    internal static (string KeyName, string? UninstallString)? OptionsPlusEntry() => Entry("Logi Options+", "Logitech", RegistryView.Registry64);

    internal static (string KeyName, string? UninstallString)? PluginServiceEntry() =>
        Entry("Logi Plugin Service", null, RegistryView.Registry64) ?? Entry("Logi Plugin Service", null, RegistryView.Registry32);

    private static (string KeyName, string? UninstallString)? Entry(string displayName, string? publisher, RegistryView view)
    {
        using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using RegistryKey? uninstall = root.OpenSubKey(UninstallKey);
        foreach (string name in uninstall?.GetSubKeyNames() ?? [])
        {
            using RegistryKey? key = uninstall!.OpenSubKey(name);
            if (key?.GetValue("DisplayName") as string == displayName && (publisher is null || key.GetValue("Publisher") as string == publisher))
            {
                return (name, key.GetValue("UninstallString") as string);
            }
        }

        return null;
    }

    private static bool InstallerRunning()
    {
        string folder = Path.GetDirectoryName(OptionsPlusState.AppPath)!;
        bool found = false;
        foreach (Process p in Process.GetProcesses())
        {
            using (p)
            {
                string name = p.ProcessName;
                found |= (name.StartsWith("logioptionsplus_", StringComparison.OrdinalIgnoreCase) || name.Equals("winget", StringComparison.OrdinalIgnoreCase))
                    && FirmwareCommands.IsInstaller(name, ImagePath(p.Id), folder, CommandLine(p.Id));
            }
        }

        return found;
    }

    /// <summary>The program a process runs, also for an elevated one; null when Windows will not say.</summary>
    internal static string? ImagePath(int processId)
    {
        nint handle = OpenProcess(QueryLimitedInformation, false, processId);
        if (handle == 0) return null;
        try
        {
            var path = new char[1024];
            int length = path.Length;
            return QueryFullProcessImageNameW(handle, 0, path, ref length) ? new string(path, 0, length) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>What a process was started with; null when Windows will not say.</summary>
    internal static string? CommandLine(int processId)
    {
        const int commandLineInformation = 60, size = 65536 + 16; // a UNICODE_STRING, then its text: never longer than this
        nint handle = OpenProcess(QueryLimitedInformation, false, processId);
        if (handle == 0) return null;
        nint buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (NtQueryInformationProcess(handle, commandLineInformation, buffer, size, out _) < 0) return null;
            nint text = Marshal.ReadIntPtr(buffer, 8);
            return text == 0 ? null : Marshal.PtrToStringUni(text, (ushort)Marshal.ReadInt16(buffer) / 2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            CloseHandle(handle);
        }
    }

    private static bool Safe(Func<bool> read, bool otherwise)
    {
        try
        {
            return read();
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            return otherwise;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern nint OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(nint process, uint flags, [Out] char[] path, ref int length);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int kind, nint buffer, int size, out int length);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
