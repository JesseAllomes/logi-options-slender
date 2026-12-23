using System.Globalization;
using Slender.Engine.Config;

namespace Slender.Engine.Devices;

/// <summary>
/// The devices that have ever been installed on this computer, kept in known-devices.txt in the state folder (one line per
/// device: id TAB firstSeenUtcTicks TAB lastSeenUtcTicks). A device not listed here stays hidden in the app. A missing or damaged
/// file reads as empty or loses only the bad lines; IO errors are logged and swallowed so the tray never fails on it. A file that
/// is there but cannot be read is not written over: it is read again at the next change and merged. The tray is the only writer.
/// </summary>
public sealed class KnownDeviceStore(string stateDirectory, ILog? log = null)
{
    public const string FileName = "known-devices.txt";
    public const int MaxIdLength = 64;

    private readonly Dictionary<string, (DateTimeOffset First, DateTimeOffset Last)> _map = [];
    private readonly HashSet<string> _removed = []; // forgotten while the file was unread: the merge must not bring them back
    private bool _merged; // the file's devices are in _map, so _map may be written over it
    private bool _owed; // the start read failed: the caller has not had the file's devices yet
    private Dictionary<string, (DateTimeOffset First, DateTimeOffset Last)>? _late; // those devices, once a read succeeded
    private readonly object _gate = new();

    public string Path => System.IO.Path.Combine(stateDirectory, FileName);

    /// <summary>The pause between tries at a held file (tests replace it).</summary>
    internal Action<int> Wait { get; init; } = Thread.Sleep;

    public static bool IsValidId(string id) =>
        id.Length is > 0 and <= MaxIdLength && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

    public static IReadOnlyDictionary<string, (DateTimeOffset First, DateTimeOffset Last)> Read(string stateDirectory) =>
        ReadOrNull(stateDirectory, null) ?? [];

    /// <summary>Null when the file is there but cannot be read.</summary>
    private static Dictionary<string, (DateTimeOffset First, DateTimeOffset Last)>? ReadOrNull(string stateDirectory, Action<int>? wait,
        bool retry = true)
    {
        var result = new Dictionary<string, (DateTimeOffset First, DateTimeOffset Last)>();
        try
        {
            string path = System.IO.Path.Combine(stateDirectory, FileName);
            foreach (string line in retry ? RetryingFile.Run(() => File.ReadAllLines(path), wait) : File.ReadAllLines(path))
            {
                var f = line.Split('\t');
                if (f.Length != 3 || !IsValidId(f[0]) || result.ContainsKey(f[0])) continue;
                if (!TryTicks(f[1], out var first) || !TryTicks(f[2], out var last)) continue;
                result[f[0]] = (first, last);
            }
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }

        return result;
    }

    private static bool TryTicks(string s, out DateTimeOffset value)
    {
        value = default;
        if (!long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out long t) || t > DateTime.MaxValue.Ticks) return false;
        value = new DateTimeOffset(t, TimeSpan.Zero);
        return true;
    }

    /// <summary>Replaces the in-memory copy with the file's contents and returns it; a file that cannot be read leaves it as it was.</summary>
    public IReadOnlyDictionary<string, (DateTimeOffset First, DateTimeOffset Last)> Load()
    {
        lock (_gate)
        {
            _merged = false;
            _owed = false;
            _late = null;
            if (ReadOrNull(stateDirectory, Wait) is { } read)
            {
                _map.Clear();
                _removed.Clear();
                Merge(read);
            }
            else
            {
                _owed = true;
                log?.Error("known devices not readable now");
            }

            return new Dictionary<string, (DateTimeOffset First, DateTimeOffset Last)>(_map);
        }
    }

    /// <summary>
    /// The file's devices, once, after a <see cref="Load"/> that could not read it; otherwise null. Tries the file once and does
    /// not wait for it: the caller holds its own lock, and asks again at the next device change.
    /// </summary>
    public IReadOnlyDictionary<string, (DateTimeOffset First, DateTimeOffset Last)>? TakeLate()
    {
        lock (_gate)
        {
            if (!_owed) return null;
            if (!_merged && ReadOrNull(stateDirectory, null, retry: false) is { } read)
            {
                bool unsaved = _map.Count > 0 || _removed.Count > 0; // changes made while the file was held
                Merge(read);
                if (unsaved) Save();
            }

            var late = _late;
            if (late is null) return null;
            _late = null;
            _owed = false;
            return late;
        }
    }

    /// <summary>Adds the device (first-seen = firstIfNew) or moves its last-seen; first-seen of a known device never changes.</summary>
    public void Upsert(string id, DateTimeOffset firstIfNew, DateTimeOffset last)
    {
        if (!IsValidId(id)) { log?.Error($"known devices: bad id '{id}'"); return; }
        lock (_gate)
        {
            bool merged = TryMerge();
            var first = _map.TryGetValue(id, out var old) ? old.First : firstIfNew;
            _map[id] = (first, last);
            if (merged) Save();
        }
    }

    /// <summary>Forgets the device. While the file cannot be read, false means only that it is not known to be there.</summary>
    public bool Remove(string id)
    {
        lock (_gate)
        {
            bool merged = TryMerge();
            bool had = _map.Remove(id);
            _late?.Remove(id);
            if (!merged) _removed.Add(id);
            else if (had) Save();
            return had;
        }
    }

    private bool TryMerge()
    {
        if (_merged) return true;
        if (ReadOrNull(stateDirectory, Wait) is { } read) Merge(read);
        else log?.Error("known devices not readable now; not saved"); // writing would lose the list
        return _merged;
    }

    private void Merge(Dictionary<string, (DateTimeOffset First, DateTimeOffset Last)> read)
    {
        if (_owed) _late = [];
        foreach (var (id, file) in read)
        {
            if (_removed.Contains(id)) continue;
            _late?.Add(id, file);
            _map[id] = _map.TryGetValue(id, out var mine) ? (file.First, mine.Last > file.Last ? mine.Last : file.Last) : file;
        }

        _removed.Clear();
        _merged = true;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(stateDirectory);
            RetryingFile.Replace(Path, temp =>
                File.WriteAllLines(temp, _map.Select(kv => string.Join('\t', kv.Key, kv.Value.First.UtcTicks, kv.Value.Last.UtcTicks))), Wait);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Error("known devices save failed", e);
        }
    }
}
