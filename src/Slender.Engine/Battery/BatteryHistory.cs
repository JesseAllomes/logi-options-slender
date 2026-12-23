using System.Text.Json;
using System.Text.Json.Serialization;

namespace Slender.Engine.Battery;

/// <summary>
/// Battery readings per device, kept in battery-history.json under the local Slender folder for BatteryEstimator. A reading is
/// kept when the level or charging state changed, or an hour has passed since the last kept one (and never twice within a minute);
/// anything older than 60 days is dropped. A missing or corrupt file starts empty. A file that cannot be read or written now is
/// tried once more at the next reading, the new readings staying in memory until then; it is called on the tray's UI thread, so
/// it never waits.
/// </summary>
public sealed class BatteryHistory
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(60);
    public static readonly TimeSpan Heartbeat = TimeSpan.FromHours(1);
    public static readonly TimeSpan MinGap = TimeSpan.FromMinutes(1);

    private readonly string _path;
    private readonly Func<DateTimeOffset> _now;
    private readonly ILog _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, List<BatterySample>> _devices = [];
    private bool _loaded; // the file's readings are in _devices, so _devices may be written over it
    private bool _unsaved;
    private bool _refused; // the trouble is logged once, not at every reading

    // The two file steps a try consists of, so the tests can count the tries.
    internal Func<string, string> Read { get; init; } = File.ReadAllText;
    internal Action<string, string> Move { get; init; } = static (from, to) => File.Move(from, to, overwrite: true);

    public BatteryHistory(string? path = null, Func<DateTimeOffset>? now = null, ILog? log = null)
    {
        _path = path ?? Path.Combine(SlenderPaths.LocalDirectory, "battery-history.json");
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _log = log ?? NullLog.Instance;
    }

    /// <summary>Notes a reading; returns whether it was kept (in the file, or in memory until the file can be written).</summary>
    public bool Record(string deviceId, int percent, bool charging)
    {
        lock (_gate)
        {
            DateTimeOffset now = _now();
            var devices = Load();
            bool keep = Add(devices, deviceId, new BatterySample(now, Math.Clamp(percent, 0, 100), charging));
            if (_unsaved && _loaded) Save(devices);
            return keep;
        }
    }

    private bool Add(Dictionary<string, List<BatterySample>> devices, string deviceId, BatterySample sample)
    {
        if (!devices.TryGetValue(deviceId, out var list)) devices[deviceId] = list = [];
        if (list.Count > 0)
        {
            BatterySample prev = list[^1];
            TimeSpan since = sample.At - prev.At;
            bool changed = prev.Percent != sample.Percent || prev.Charging != sample.Charging;
            if (since >= TimeSpan.Zero && since < MinGap) return false;
            if (since >= TimeSpan.Zero && !changed && since < Heartbeat) return false;
        }

        list.Add(sample);
        list.RemoveAll(s => sample.At - s.At > Retention);
        _unsaved = true;
        return true;
    }

    /// <summary>The kept readings for a device, oldest first.</summary>
    public IReadOnlyList<BatterySample> Samples(string deviceId)
    {
        lock (_gate) return Load().TryGetValue(deviceId, out var list) ? [.. list] : [];
    }

    public BatteryEstimate Estimate(string deviceId) => BatteryEstimator.Estimate(Samples(deviceId));

    private Dictionary<string, List<BatterySample>> Load()
    {
        if (_loaded) return _devices;
        try
        {
            var file = JsonSerializer.Deserialize(Read(_path), BatteryJsonContext.Default.BatteryHistoryFile);
            DateTimeOffset now = _now();
            var read = new Dictionary<string, List<BatterySample>>();
            foreach (var (id, rows) in file?.Devices ?? [])
            {
                read[id] = (rows ?? []).Where(r => r is not null && r.P is >= 0 and <= 100)
                    .Select(r => new BatterySample(DateTimeOffset.FromUnixTimeSeconds(r.T), r.P, r.C))
                    .ToList();
            }

            Merge(read, now);
            _loaded = true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _loaded = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Refused("battery history not readable now", ex);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            _log.Error("battery history unreadable; starting empty", ex);
            _loaded = true;
        }

        if (_loaded) _refused = false; // the trouble is over, so the next one is news; Load returns early from now on
        return _devices;
    }

    private void Merge(Dictionary<string, List<BatterySample>> read, DateTimeOffset now)
    {
        foreach (string id in read.Keys.Union(_devices.Keys).ToList())
        {
            var file = read.GetValueOrDefault(id) ?? [];
            // A reading made while the file was unread gives way to one in the file from the same minute.
            var mine = (_devices.GetValueOrDefault(id) ?? []).Where(m => !file.Exists(f => (m.At - f.At).Duration() < MinGap));
            var list = file.Concat(mine).Where(s => now - s.At <= Retention).OrderBy(s => s.At).ToList();
            if (list.Count > 0) _devices[id] = list;
            else _devices.Remove(id);
        }
    }

    private void Save(Dictionary<string, List<BatterySample>> devices)
    {
        string temp = $"{_path}.{Environment.ProcessId}.tmp";
        try
        {
            var file = new BatteryHistoryFile
            {
                Devices = devices.ToDictionary(kv => kv.Key, kv => (List<SampleRow>?)kv.Value.Select(s => new SampleRow { T = s.At.ToUnixTimeSeconds(), P = s.Percent, C = s.Charging }).ToList()),
            };
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(temp, JsonSerializer.Serialize(file, BatteryJsonContext.Default.BatteryHistoryFile));
            Move(temp, _path);
            _unsaved = false;
            _refused = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

            Refused("battery history not saved", ex);
        }
    }

    private void Refused(string message, Exception ex)
    {
        if (!_refused) _log.Error(message, ex);
        _refused = true;
    }

    internal sealed class BatteryHistoryFile
    {
        public Dictionary<string, List<SampleRow>?>? Devices { get; set; }
    }

    internal sealed class SampleRow
    {
        public long T { get; set; }
        public int P { get; set; }
        public bool C { get; set; }
    }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.Never, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BatteryHistory.BatteryHistoryFile))]
internal sealed partial class BatteryJsonContext : JsonSerializerContext
{
}
