using System.Diagnostics.CodeAnalysis;

namespace Slender.Engine.Firmware;

public static class FirmwareText
{
    /// <summary>
    /// "RBM 27.03.0019" (name, then major.minor.build as read from the device) as Logitech writes it, "27.3.19". The digits are
    /// BCD, so dropping leading zeros is all it takes. Anything unexpected (null too) comes back unchanged.
    /// </summary>
    [return: NotNullIfNotNull(nameof(raw))]
    public static string? Friendly(string? raw)
    {
        // No Regex: nothing else in the tray needs it.
        if (raw?.Split(' ') is not [{ Length: >= 1 and <= 3 } name, var version] || !name.All(char.IsAsciiLetterOrDigit)) return raw;
        return version.Split('.') is [{ Length: 2 } major, { Length: 2 } minor, { Length: 4 } build]
            && Digits(major) && Digits(minor) && Digits(build)
            ? $"{Number(major)}.{Number(minor)}.{Number(build)}"
            : raw;
    }

    private static bool Digits(string s) => s.All(char.IsAsciiDigit);

    private static string Number(string digits) => digits.TrimStart('0') is { Length: > 0 } n ? n : "0";
}
