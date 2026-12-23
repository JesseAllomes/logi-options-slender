using Slender.Engine.Devices;

namespace Slender.Tray;

/// <summary>Menu status-line wording, kept pure so it can be tested.</summary>
public static class TrayText
{
    public const string Paused = "Paused — Logi Options+ is running";

    public const string OptionsPlusBalloonTitle = "Slender is paused";

    /// <summary>Windows cuts a balloon at 255 characters. "Squash Options+" is the button on Settings' General page.</summary>
    public const string OptionsPlusBalloon = "Logi Options+ is running, so Slender has let go of your mouse and keyboard. "
        + "It takes them back by itself when you close it. If it keeps running, use Squash Options+ in Slender Settings, General.";

    /// <summary>The pause balloon while a firmware update's record exists: Options+ must not be quit or squashed then.</summary>
    public const string OptionsPlusFirmwareBalloon = "Options+ is open for your firmware update, so Slender has let go of your mouse and keyboard. "
        + "When the update has finished, go back to Slender Settings.";

    public const string FirmwareUnfinishedTitle = "Firmware update not finished";

    public const string FirmwareUnfinishedBalloon = "A firmware update was not finished. Open Slender Settings, General, to carry on or undo it.";

    public const string ConfigNoticeTitle = "Slender settings";

    public const string FirmwarePageTitle = "MX Master 4 firmware";

    public static string FirmwarePageBalloon(Slender.Engine.Firmware.FirmwarePageNews news) =>
        $"Version {news.Version} is out. Your mouse has {news.Installed}. Click to open Slender Settings.";

    /// <summary>The balloon for menu clicks that could not be saved.</summary>
    internal static string NotSaved(ClickKind kinds)
    {
        string name = kinds switch
        {
            ClickKind.Haptics => "Haptics",
            ClickKind.Launch => "Launch at login",
            _ => "Haptics and Launch at login",
        };
        return $"Could not save your {name} change. Another program is probably holding the settings file. Nothing was changed; try again.";
    }

    /// <summary>The log line for one change of the Options+ guard.</summary>
    public static string GuardLog(GuardChange change) => change switch
    {
        GuardChange.HeldAtStart => "Options+ is running: waiting before taking the mouse and keyboard",
        GuardChange.Started => "Options+ is not running: taking the mouse and keyboard",
        GuardChange.LetGo => "Options+ started: let go of the mouse and keyboard",
        GuardChange.TookBack => "Options+ has gone: taking the mouse and keyboard back",
        _ => string.Empty,
    };

    /// <summary>The headset submenu's detail line from the base's report: battery and charging, docked, out of range. Null when the base has said none of it.</summary>
    public static string? Headset(Slender.Engine.HeadsetState? h)
    {
        if (h is null || h.Registered == false) return null;
        var parts = new List<string>(3);
        if (h.BatteryPercent is { } p) parts.Add(h.Charging == true ? $"Battery {p}% charging" : $"Battery {p}%");
        if (h.Docked is { } docked) parts.Add(docked ? "Docked" : "Off the base");
        if (h.InRange == false) parts.Add("Out of range");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    /// <summary>The buds battery line: "L 100% · R 98% · Case 95%". Null when none of it is known.</summary>
    public static string? BudsBattery(Slender.Engine.BudsState? b)
    {
        if (b is null) return null;
        var parts = new List<string>(3);
        if (b.BatteryLeft is { } l) parts.Add($"L {l}%");
        if (b.BatteryRight is { } r) parts.Add($"R {r}%");
        if (b.BatteryCase is { } c) parts.Add($"Case {c}%");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    /// <summary>Lowest battery among the earbuds that are connected (a bud reported disconnected is left out); null when none is known.</summary>
    public static int? BudsLowest(Slender.Engine.BudsState? b)
    {
        if (b is null) return null;
        int? low = null;
        if (b.BatteryLeft is { } l && b.PlacementLeft != "disconnected") low = l;
        if (b.BatteryRight is { } r && b.PlacementRight != "disconnected") low = low is { } x ? Math.Min(x, r) : r;
        return low;
    }

    public static string Device(string name, bool connected, int? percent, bool charging, string? estimateShort = null) =>
        !connected
            ? $"{name} — not connected"
            : percent is { } p
                ? $"{name} — connected, {p}%{(charging ? " charging" : string.IsNullOrEmpty(estimateShort) ? string.Empty : $", {estimateShort} left")}"
                : $"{name} — connected";

    /// <summary>
    /// The line for a device given the registry's word (null = no registry: today's text). Hidden has no line (null). Asleep and
    /// disconnected only while the device is not connected; Active keeps the connected/not-connected wording.
    /// </summary>
    public static string? Line(string name, DevicePresence? presence, bool connected, int? percent, bool charging, string? estimateShort = null) =>
        presence switch
        {
            DevicePresence.Hidden => null,
            DevicePresence.Sleeping when !connected => $"{name} — asleep",
            DevicePresence.Disconnected when !connected => $"{name} — disconnected",
            _ => Device(name, connected, percent, charging, estimateShort),
        };
}
