using System.Globalization;
using Slender.Engine;
using Slender.Engine.Firmware;
using T = Slender.Settings.Logic.FirmwareFlowText;

namespace Slender.Settings.Logic;

/// <summary>A device's version row. <paramref name="Raw"/> is the version as the device reports it, for the tooltip.</summary>
public sealed record FirmwareDeviceRow(string Title, string Text, string Raw);

/// <summary>The bar at the top while an update is followed. <paramref name="Undo"/> is the screen's own button, null when it has none.</summary>
public sealed record FirmwareBar(string Title, string Message, string CarryOn, FirmwareButton? Undo);

/// <summary>The "Squash Options+" row when it is shown.</summary>
public sealed record SquashRow(string Title, string Help, string Label, bool Enabled, bool NeedsConfirm);

/// <summary>What the firmware screen draws besides <see cref="FirmwareView"/>: words and choices only, no controls.</summary>
public static class FirmwareRows
{
    public const string Section = "FIRMWARE";
    public const string OptionsSection = "LOGI OPTIONS+";
    public const string ReleaseNotesTitle = "Release notes";
    public const string ReleaseNotesText = "MX Master 4. Logitech has no such page for the ERGO K860 that we could find.";
    public const string ReleaseNotesButton = "Release notes";
    public const string ReleaseNotesUrl = "https://support.logi.com/hc/articles/34173840299031-MX-Master-4-Firmware-Release-Notes";
    public const string AdminNote = "Windows asks for admin permission first.";
    public const string Reading = "Reading this PC";
    public const string BarTitle = "Firmware update not finished";

    private const string Mouse = "mx-master-4";
    private const string Keyboard = "ergo-k860";

    /// <summary>One row per device the tray has a version for, mouse first. Dates are in <paramref name="zone"/>.</summary>
    public static IReadOnlyList<FirmwareDeviceRow> Devices(SlenderStatus? status, TimeZoneInfo zone)
    {
        var rows = new List<FirmwareDeviceRow>();
        foreach (string id in new[] { Mouse, Keyboard })
        {
            var device = status?.Devices.FirstOrDefault(d => d.Id == id);
            if (device?.Firmware is not { Length: > 0 } raw) continue;
            string text = $"Version {FirmwareText.Friendly(raw)}";
            if (device.FirmwareSince is { } since)
            {
                string date = TimeZoneInfo.ConvertTime(since, zone).ToString("d MMM yyyy", CultureInfo.InvariantCulture);
                text += device.FirmwarePrevious is { } previous
                    ? $". Changed {date}, was {FirmwareText.Friendly(previous)}"
                    : $". No change seen since {date}";
            }

            rows.Add(new FirmwareDeviceRow($"Firmware · {device.Name}", text, raw));
        }

        return rows;
    }

    public static string StepMark(FirmwareStepState state) => state switch
    {
        FirmwareStepState.Done => "✓",
        FirmwareStepState.Now => "●",
        _ => "○",
    };

    /// <summary>A step as a screen reader says it.</summary>
    public static string StepSpoken(FirmwareStepRow step) => $"{step.Name}, {step.State.ToString().ToLowerInvariant()}";

    /// <summary>The two answers to a button's question. The second one is the default.</summary>
    public static (string Yes, string No) Answers(FirmwareAction action) =>
        ("Yes", action == FirmwareAction.StopFollowing ? "No" : "Not yet");

    /// <summary>The unfinished-update bar while a record exists; <paramref name="view"/> is null until the PC has been read.</summary>
    public static FirmwareBar? Bar(bool recordExists, FirmwareView? view) =>
        recordExists ? new FirmwareBar(BarTitle, view?.Title ?? Reading, T.CarryOn, view?.Undo) : null;

    /// <summary>The "Logi Options+ is running" bar with its Quit button: never while an update is followed.</summary>
    public static bool ShowRunningBar(bool recordExists, bool optionsRunning) => optionsRunning && !recordExists;

    /// <summary>The Squash row; null hides it. Off while Logitech's installer runs.</summary>
    public static SquashRow? Squash(OptionsPlusStatus status, bool recordExists, bool installerRunning) =>
        status == OptionsPlusStatus.NotInstalled || recordExists ? null : new SquashRow("Logi Options+",
            OptionsPlusState.Describe(status),
            status == OptionsPlusStatus.Off ? "Squashed" : "Squash Options+",
            status != OptionsPlusStatus.Off && !installerRunning,
            status == OptionsPlusStatus.Running);

    /// <summary>After the answer to the question: whether Squash may still run.</summary>
    public static bool MaySquash(bool confirmed, OptionsPlusStatus status, bool recordExists, bool installerRunning) =>
        Squash(status, recordExists, installerRunning) is { Enabled: true } row && (confirmed || !row.NeedsConfirm);

    /// <summary>After the answer to the question: whether Quit Options+ may still run.</summary>
    public static bool MayQuit(bool confirmed, bool recordExists) => confirmed && !recordExists;

    /// <summary>Whether Quit Options+ may end this process: never Logitech's installer or uninstaller.</summary>
    public static bool QuitMayEnd(string processName, string? imagePath, string installFolder, string? commandLine = null) =>
        processName.StartsWith("logioptionsplus", StringComparison.OrdinalIgnoreCase)
        && !FirmwareCommands.IsInstaller(processName, imagePath, installFolder, commandLine);

    /// <summary>Whether the PC is read again every few seconds.</summary>
    public static bool Poll(bool onScreen, bool underWay, bool acting, bool installerRunning) =>
        onScreen && (underWay || acting || installerRunning);

    /// <summary>Everything a view shows, as one string: records compare their lists by reference.</summary>
    public static string Signature(FirmwareView view) => string.Join('\n',
    [
        view.Title, view.Text, view.Message, view.Running, view.UnderWay.ToString(),
        view.Main?.ToString(), view.Second?.ToString(), view.Undo?.ToString(), view.Leave?.ToString(),
        .. view.Steps.Select(s => s.ToString()),
        "lines", .. view.Lines,
        "warnings", .. view.Warnings,
    ]);
}
