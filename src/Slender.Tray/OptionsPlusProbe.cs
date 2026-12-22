using System.Diagnostics;

namespace Slender.Tray;

/// <summary>
/// Whether the Options+ agent is running. Only the agent owns the devices; the updater and its service do not count
/// (GetProcessesByName compares the whole name, ignoring case). Stateless, so any thread may ask. A Toolhelp snapshot was
/// measured and took twice as long for the 2 KB it saved (docs/memory.md).
/// </summary>
internal static class OptionsPlusProbe
{
    /// <summary>True or false; null when Windows would not say.</summary>
    public static bool? IsRunning(string processName = StatusPublisher.OptionsPlusProcess, Func<string, Process[]>? list = null)
    {
        try
        {
            Process[] found = (list ?? Process.GetProcessesByName)(processName);
            foreach (Process p in found)
            {
                p.Dispose();
            }

            return found.Length > 0;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
