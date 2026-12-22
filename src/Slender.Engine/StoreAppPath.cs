using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Slender.Engine;

/// <summary>
/// Follows a Store app's exe path across updates: the package folder under WindowsApps is named after the version, so a saved
/// path goes stale with every update. WindowsApps cannot be listed without admin rights; Windows is asked for the packages of
/// the same family instead.
/// </summary>
public static partial class StoreAppPath
{
    private const string Marker = @"\WindowsApps\";

    /// <summary>
    /// The same file in the newest installed version (same architecture) of the package the path points into, else the path
    /// unchanged. Paths outside a package folder cost one string search. Never throws.
    /// </summary>
    [return: NotNullIfNotNull(nameof(target))]
    public static string? Current(string? target) => Current(target, Installed, File.Exists);

    /// <summary><see cref="Current(string?)"/> with the Windows call and the file check replaceable.</summary>
    [return: NotNullIfNotNull(nameof(target))]
    public static string? Current(string? target, Func<string, IReadOnlyList<(string FullName, string Path)>> packages, Func<string, bool> exists)
    {
        int marker = target?.IndexOf(Marker, StringComparison.OrdinalIgnoreCase) ?? -1;
        if (marker < 0) return target;
        try
        {
            int start = marker + Marker.Length;
            int slash = target!.IndexOf('\\', start);
            if (slash < 0 || slash == target.Length - 1 || !TryParse(target[start..slash], out var stored)) return target;

            (string FullName, string Path) newest = ("", "");
            Version? best = null;
            foreach (var package in packages(stored.Name + "_" + stored.Publisher))
            {
                if (!TryParse(package.FullName, out var p) || !Same(p.Arch, stored.Arch) || !Same(p.Resource, stored.Resource)) continue;
                if (best is null || p.Version > best) (newest, best) = (package, p.Version);
            }

            if (best is null || Same(newest.FullName, target[start..slash])) return target;
            string moved = newest.Path.TrimEnd('\\') + target[slash..];
            return exists(moved) ? moved : target;
        }
        catch (Exception) { return target; } // a launch or an icon must never fail because of this lookup
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>A package full name: Name_Version_Arch_ResourceId_PublisherId, the resource id often empty.</summary>
    private static bool TryParse(string fullName, out (string Name, Version Version, string Arch, string Resource, string Publisher) package)
    {
        package = default;
        string[] parts = fullName.Split('_');
        if (parts.Length != 5 || parts[0].Length == 0 || parts[2].Length == 0 || parts[4].Length != 13) return false;
        if (!Version.TryParse(parts[1], out var version) || version.Revision < 0) return false;
        package = (parts[0], version, parts[2], parts[3], parts[4]);
        return true;
    }

    private const int ErrorSuccess = 0;
    private const int ErrorInsufficientBuffer = 122;

    /// <summary>The current user's installed packages of a family, with their folders.</summary>
    internal static unsafe IReadOnlyList<(string FullName, string Path)> Installed(string family)
    {
        uint count = 0, length = 0;
        // No packages: success with a zero count. Otherwise the first call only reports the sizes.
        if (GetPackagesByPackageFamily(family, ref count, null, ref length, null) != ErrorInsufficientBuffer || count == 0 || length == 0) return [];
        var names = new nint[count];
        var buffer = new char[length];
        var found = new List<(string, string)>();
        fixed (nint* namePointers = names)
        fixed (char* characters = buffer)
        {
            if (GetPackagesByPackageFamily(family, ref count, namePointers, ref length, characters) != ErrorSuccess) return [];
            for (int i = 0; i < count; i++)
            {
                string fullName = new((char*)namePointers[i]);
                if (PathOf(fullName) is { } path) found.Add((fullName, path));
            }
        }

        return found;
    }

    private static unsafe string? PathOf(string fullName)
    {
        uint length = 0; // includes the terminating null
        if (GetPackagePathByFullName(fullName, ref length, null) != ErrorInsufficientBuffer || length == 0) return null;
        var buffer = new char[length];
        fixed (char* path = buffer)
        {
            return GetPackagePathByFullName(fullName, ref length, path) == ErrorSuccess ? new string(path) : null;
        }
    }

    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int GetPackagesByPackageFamily(string packageFamilyName, ref uint count, nint* packageFullNames, ref uint bufferLength, char* buffer);

    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int GetPackagePathByFullName(string packageFullName, ref uint pathLength, char* path);
}
