using System.Globalization;
using Slender.Engine.Config;

namespace Slender.Engine.Firmware;

/// <summary>The version a device runs, since when Slender has seen it, and the one before (null: the first ever seen).</summary>
public sealed record FirmwareSeen(string DeviceId, string Version, DateTimeOffset Since, string? Previous);

/// <summary>
/// firmware-history.txt in the state folder, one line per device: id TAB version TAB since (UTC ticks) TAB previous. A missing
/// or damaged file reads as empty or loses only the bad lines. A file that cannot be opened is never written over.
/// </summary>
public sealed class FirmwareHistoryStore(string stateDirectory, ILog? log = null)
{
    public const string FileName = "firmware-history.txt";

    private Dictionary<string, FirmwareSeen>? _seen;
    private bool _unsaved;
    private readonly object _gate = new();

    public string Path => System.IO.Path.Combine(stateDirectory, FileName);

    public FirmwareSeen? Find(string deviceId)
    {
        lock (_gate) return Load()?.GetValueOrDefault(Field(deviceId));
    }

    /// <summary>Notes a version read from a device. The file is written only when it differs from the one known.</summary>
    public FirmwareSeen Record(string deviceId, string version, DateTimeOffset at)
    {
        deviceId = Field(deviceId);
        version = Field(version);
        lock (_gate)
        {
            var seen = Load();
            if (seen is null) return new FirmwareSeen(deviceId, version, at, null);
            var known = seen.GetValueOrDefault(deviceId);
            if (known?.Version != version)
            {
                known = seen[deviceId] = new FirmwareSeen(deviceId, version, at, known?.Version);
                _unsaved = true;
            }

            if (_unsaved) Save(seen);
            return known;
        }
    }

    private static string Field(string value) => value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();

    /// <summary>The history; null when the file is there but cannot be opened now (tried again on the next call).</summary>
    private Dictionary<string, FirmwareSeen>? Load()
    {
        if (_seen is not null) return _seen;
        var result = new Dictionary<string, FirmwareSeen>();
        try
        {
            foreach (string line in RetryingFile.Run(() => File.ReadAllLines(Path)))
            {
                var f = line.Split('\t');
                if (f.Length != 4 || f[0].Length == 0 || f[1].Length == 0) continue;
                if (!long.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
                    || ticks > DateTimeOffset.MaxValue.Ticks) continue;
                result[f[0]] = new FirmwareSeen(f[0], f[1], new DateTimeOffset(ticks, TimeSpan.Zero), f[3].Length == 0 ? null : f[3]);
            }
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Error("firmware history unreadable", e);
            return null;
        }

        return _seen = result;
    }

    private void Save(Dictionary<string, FirmwareSeen> seen)
    {
        try
        {
            Directory.CreateDirectory(stateDirectory);
            RetryingFile.Replace(Path, temp => File.WriteAllLines(temp, seen.Values.Select(s =>
                string.Join('\t', s.DeviceId, s.Version, s.Since.UtcTicks, s.Previous))));
            _unsaved = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Error("firmware history save failed", e);
        }
    }
}
