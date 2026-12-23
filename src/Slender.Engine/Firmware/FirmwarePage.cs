using System.Globalization;
using System.Net;
using System.Text;

namespace Slender.Engine.Firmware;

/// <summary>The newest release on Logitech's notes page.</summary>
public sealed record FirmwareRelease(string Version, DateOnly ReleasedOn);

/// <summary>Logitech's MX Master 4 firmware notes page: its address and how its text is read and compared.</summary>
public static class FirmwarePage
{
    public const string Url = "https://support.logi.com/hc/en-sg/articles/34173840299031-MX-Master-4-Firmware-Release-Notes";

    /// <summary>What <c>Slender.Settings --device</c> takes to open General at the Firmware section.</summary>
    public const string SettingsTarget = "firmware";

    private static readonly string[] DateFormats = ["MMMM d yyyy", "MMM d yyyy", "d MMMM yyyy", "d MMM yyyy"];

    /// <summary>
    /// The first "Version x.y.z" and the "Released on" date that follows it. Null when there is no version, or no date that can be
    /// read before the next release begins: an older release is never passed off as the newest.
    /// </summary>
    public static FirmwareRelease? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        string[] words = Words(text);
        string? version = null;
        for (int i = 0; i + 1 < words.Length; i++)
        {
            if (Is(words[i], "Version") && Numbers(Bare(words[i + 1])) is not null)
            {
                if (version is not null && version != Bare(words[i + 1])) return null;
                version = Bare(words[i + 1]);
                i++;
            }
            else if (version is not null && Is(words[i], "Released") && Is(words[i + 1], "on"))
            {
                return Date(words, i + 2) is { } date ? new FirmwareRelease(version, date) : null;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the page's version is newer than the installed one; null when either is not x.y.z. They are the same kind of number:
    /// the mouse reports its running firmware (HID++ 0x0003) as name, major, minor and build in BCD, which
    /// <c>LogiDeviceBase.GetFirmwareVersionAsync</c> prints in hex ("RBM 27.03.0019", the active entity in
    /// docs/devices/mx-master-4-2b042.inventory.md). <see cref="FirmwareText.Friendly"/> drops the name and leading zeros ("27.3.19"),
    /// which is how Logitech writes it. A byte that is not BCD prints as A-F, comes back from Friendly unchanged and gives null here.
    /// </summary>
    public static bool? IsNewer(string? page, string? installed)
    {
        if (Numbers(page) is not { } a || Numbers(FirmwareText.Friendly(installed)) is not { } b) return null;
        return a.CompareTo(b) > 0;
    }

    /// <summary>A newest release more than a year old says nothing: the page has probably been left behind.</summary>
    public static bool IsStale(DateOnly releasedOn, DateTimeOffset now) => releasedOn < DateOnly.FromDateTime(now.UtcDateTime).AddYears(-1);

    /// <summary>A bot check instead of the page. Only asked of a page that could not be read: a good page may carry such scripts too.</summary>
    internal static bool LooksLikeChallenge(string body) =>
        new[] { "Just a moment...", "cf_chl_opt", "cf-chl-", "challenge-form", "captcha-delivery" }
            .Any(mark => body.Contains(mark, StringComparison.OrdinalIgnoreCase));

    private static (int, int, int)? Numbers(string? version)
    {
        if (version?.Split('.') is not [var a, var b, var c]) return null;
        return Number(a) is { } x && Number(b) is { } y && Number(c) is { } z ? (x, y, z) : null;

        static int? Number(string s) => s.Length is >= 1 and <= 9 && s.All(char.IsAsciiDigit) ? int.Parse(s, CultureInfo.InvariantCulture) : null;
    }

    private static string Bare(string word) => word.Trim(':', '.', ',', ';', '(', ')');

    private static bool Is(string word, string wanted) => Bare(word).Equals(wanted, StringComparison.OrdinalIgnoreCase);

    private static DateOnly? Date(string[] words, int at)
    {
        if (at >= words.Length) return null;
        if (DateOnly.TryParseExact(Bare(words[at]), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly iso)) return iso;
        if (at + 3 > words.Length) return null;
        string joined = string.Join(' ', words.Skip(at).Take(3).Select(w => NoOrdinal(Bare(w))));
        return DateOnly.TryParseExact(joined, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date) ? date : null;

        static string NoOrdinal(string w) =>
            w.Length > 2 && char.IsAsciiDigit(w[0]) && w[^2..].ToLowerInvariant() is "st" or "nd" or "rd" or "th" ? w[..^2] : w;
    }

    /// <summary>The page's visible words: tags, scripts and styles out, entities decoded. No Regex, as in <see cref="FirmwareText"/>.</summary>
    private static string[] Words(string html)
    {
        var text = new StringBuilder(html.Length);
        int i = 0;
        while (i < html.Length)
        {
            if (html[i] != '<')
            {
                text.Append(html[i++]);
                continue;
            }

            string? skip = Opens("<script") ? "</script" : Opens("<style") ? "</style" : null;
            int from = skip is null ? i : html.IndexOf(skip, i, StringComparison.OrdinalIgnoreCase);
            int end = from < 0 ? -1 : html.IndexOf('>', from);
            if (end < 0) break;
            i = end + 1;
            text.Append(' ');
        }

        return WebUtility.HtmlDecode(text.ToString()).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        bool Opens(string tag) => string.Compare(html, i, tag, 0, tag.Length, StringComparison.OrdinalIgnoreCase) == 0;
    }
}
