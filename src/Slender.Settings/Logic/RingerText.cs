using System.Globalization;
using Slender.Engine;
using Slender.Engine.Ringer;

namespace Slender.Settings.Logic;

/// <summary>The words of the Haptics page's 3CX ringer section. Pure, so they are tested.</summary>
public static class RingerText
{
    public const string Steps =
        "1. In Edge open edge://extensions\n2. Turn on Developer mode\n3. Choose Load unpacked and pick the folder Slender opened";

    public const string AddressTip = "The web address you open the 3CX web client at, for example https://pbx.example.com (https only, no path).";

    /// <summary>"Not set up", "Set up - waiting for the first call", or the last ring signal in the user's local time.</summary>
    public static string Status(bool setUp, DateTimeOffset? lastSignal, string? source)
    {
        bool fromBase = source == "base" && lastSignal is not null; // the base needs no extension, so it counts even when not set up
        if (!setUp && !fromBase) return "Not set up";
        if (lastSignal is not { } at) return "Set up — waiting for the first call";
        string time = at.ToLocalTime().ToString("d MMM, h:mm tt", CultureInfo.InvariantCulture);
        return $"Last ring signal: {time} ({source switch { "notification" => "notification", "base" => "headset base", _ => "headset" }})";
    }

    /// <summary>
    /// When the Edge extension last said it was on a 3CX page, and what to do about an old version or a page without a ringing headset.
    /// <paramref name="shipped"/> is the version this Slender ships, <paramref name="installed"/> the one in the folder Edge loads.
    /// Versions are compared as versions; one that can't be read says nothing.
    /// </summary>
    public static string Extension(DateTimeOffset? seen, string? version, bool? headset, string? shipped, string? installed)
    {
        // Old files in the folder: reloading would only load them again, so Set up comes first.
        var ready = ReadVersion(installed);
        string? notInPlace = ready is not null && ReadVersion(shipped) is { } wanted && ready < wanted
            ? "\nThe new extension files are not in place yet. Press Set up." : null;
        if (seen is not { } at) return "Edge extension: not seen yet. Reload the 3CX tab; if this stays, reload the extension in edge://extensions first." + notInPlace;
        string text = $"Edge extension: last seen {at.ToLocalTime().ToString("d MMM, h:mm tt", CultureInfo.InvariantCulture)} (version {version})";
        if (notInPlace is not null) text += notInPlace;
        else if (ready is not null && ReadVersion(shipped) is not null && ReadVersion(version) is { } loaded && loaded < ready) text += "\nReload it in Edge: edge://extensions, Reload, then reload the 3CX tab.";
        if (headset == false) text += "\nEdge hasn't given the 3CX page a headset that can ring, so from that page only notifications can start the buzz.";
        return text;
    }

    /// <summary>One to four numbers with dots between, as Edge writes them; a missing one is zero (1.2 is 1.2.0). Null for anything else.</summary>
    private static Version? ReadVersion(string? text)
    {
        string[] parts = text?.Split('.') ?? [];
        if (parts.Length is < 1 or > 4) return null;
        Span<int> numbers = stackalloc int[4];
        for (int i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return null;
        return new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
    }

    public const string SourceHelp = "The headset base works with any phone app and needs no setup. 3CX in Edge needs the extension set up below.";

    /// <summary>The three choices for what starts the buzz, in RingSource order of the picker: base, Edge extension, either.</summary>
    public static readonly string[] SourceChoices = ["The headset base rings", "3CX rings in Edge", "Either one"];

    public static int SourceIndex(CallRingSource source) => source switch { CallRingSource.Base => 0, CallRingSource.Extension => 1, _ => 2 };

    public static CallRingSource SourceAt(int index) => index switch { 0 => CallRingSource.Base, 1 => CallRingSource.Extension, _ => CallRingSource.Either };

    public const string RingButtonsHelp = "While a 3CX call is ringing, this mouse button answers or rejects it from any app. Off leaves the button alone. "
        + "Outside a ringing call the button does what it always does. Needs the Ringer buzz on.";

    /// <summary>"Off", then the mouse buttons that can answer or reject a call, named as on the Mouse page.</summary>
    public static List<string> RingButtonChoices() =>
        ["Off", .. RingButtons.Choices.Select(id => ControlCatalog.MouseControls.First(c => c.Id == id).Name)];

    /// <summary>The picker row for a stored button id (0 or anything unknown = Off).</summary>
    public static int RingButtonIndex(ushort id)
    {
        int at = RingButtons.Choices.ToList().IndexOf(id);
        return at < 0 ? 0 : at + 1;
    }

    /// <summary>The button id for a picker row (0 = Off).</summary>
    public static ushort RingButtonAt(int index) => index >= 1 && index <= RingButtons.Choices.Count ? RingButtons.Choices[index - 1] : (ushort)0;

    /// <summary>Why the address box cannot be used yet; null when it is a good address.</summary>
    public static string? AddressProblem(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Type your 3CX web address first, for example https://pbx.example.com";
        return RingerOrigin.Normalize(text) is null ? "Use the address as https://your-pbx-address, with no path after it." : null;
    }

    /// <summary>What to tell the user after Set up or Remove ran.</summary>
    public static string Describe(RingerInstallResult result) => result.Message;
}
