using System.Text;

namespace Slender.Engine.Config;

/// <summary>
/// Watches config.json and reloads it through the store when another process changes it. Writes made by this process
/// (reported with NoteOwnWrite) and repeated events for unchanged content are ignored. Changed is raised on a thread-pool
/// thread; marshal as needed. No timer exists while nothing is changing and the file can be read; a file that cannot be read is
/// looked at again every 2 s.
/// </summary>
public sealed class ConfigFileWatcher : IDisposable
{
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Again = TimeSpan.FromSeconds(2);

    private readonly JsonConfigStore _store;
    private readonly FileSystemWatcher? _watcher;
    private readonly object _gate = new();
    private Timer? _timer;
    private string? _lastText;
    private bool _handedOn; // Changed was raised and the program does not run on it yet
    private bool _disposed;

    public ConfigFileWatcher(JsonConfigStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _lastText = store.Known ? store.KnownText : ReadTextOrNull();
        string dir = Path.GetDirectoryName(store.FilePath)!;
        Directory.CreateDirectory(dir);
        _watcher = new FileSystemWatcher(dir, Path.GetFileName(store.FilePath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
        };
        _watcher.Changed += OnFsEvent;
        _watcher.Created += OnFsEvent;
        _watcher.Renamed += OnFsEvent;
        _watcher.EnableRaisingEvents = true;
        if (store.Known)
        {
            Schedule(store.Unread ? Again : Settle); // one look for a change made since the settings were loaded
        }
    }

    /// <summary>Raised with the freshly loaded config after an external change. Call <see cref="Taken"/> once the program runs on it.</summary>
    public event EventHandler<SlenderConfig>? Changed;

    /// <summary>
    /// Raised when a broken file was moved aside while the program runs on good settings: save those, or the next start finds no file
    /// and uses defaults. Not raised while the program itself runs on defaults.
    /// </summary>
    public event EventHandler? PutAside;

    /// <summary>Raised when the store has something to tell the user (<see cref="JsonConfigStore.TakeNotice"/>).</summary>
    public event EventHandler? Noticed;

    /// <summary>Call right after this process saved, so the resulting file event is not treated as an external change.</summary>
    public void NoteOwnWrite()
    {
        string? text = ReadTextOrNull();
        lock (_gate)
        {
            _lastText = text;
        }
    }

    /// <summary>The program runs on the config of the last <see cref="Changed"/>: from now on it may save.</summary>
    public void Taken()
    {
        lock (_gate)
        {
            _handedOn = false;
            _store.Adopted();
        }
    }

    /// <summary>
    /// True when config.json is missing (with no restore waiting) or says what the program runs on, so a save by the program itself replaces nothing newer. False while a
    /// change waits to be taken up, and when the file cannot be read now.
    /// </summary>
    public bool RunsOnFile()
    {
        string? text;
        try
        {
            text = ReadText();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        // A missing file says nothing newer, unless the user's settings are still waiting to be put there.
        bool waiting = text is null && _store.OnDefaults && _store.RestoreWaits();

        lock (_gate)
        {
            return !_handedOn && (text is null ? !waiting : text == _lastText);
        }
    }

    /// <summary>Checks the file now (the debounce target). Public so tests need no real file events.</summary>
    public void CheckNow()
    {
        string? text;
        try
        {
            text = ReadText();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _store.Hold(); // what it says now is not known, so it is not written over
            Schedule(Again); // letting go of it raises no event
            return;
        }

        lock (_gate)
        {
            // No file, while on defaults: the store may still have a restore to finish.
            if (_disposed || (text is null && !_store.OnDefaults))
            {
                return;
            }

            if (text is not null && text == _lastText)
            {
                if (!_handedOn)
                {
                    _store.Adopted(); // the file says again what the program runs on
                }

                return;
            }
        }

        ConfigRead read = _store.Read(out SlenderConfig config, out string? now);
        if (read == ConfigRead.Unread)
        {
            _store.Hold();
            Schedule(Again);
            if (_store.HasNotice)
            {
                Noticed?.Invoke(this, EventArgs.Empty);
            }

            return;
        }

        bool handOn, running;
        lock (_gate)
        {
            running = _lastText is not null && !_store.OnDefaults; // the program runs on a real file's settings
            // A good copy put back is only news to a program that does not run on settings of its own.
            handOn = read == ConfigRead.Read || (read == ConfigRead.Broken && now is not null && !running);
            _lastText = now ?? text; // what was put back is not a change made elsewhere
            _handedOn |= handOn;
        }

        // Broken or gone: what is running stays. Defaults are never handed on as the user's settings.
        if (handOn)
        {
            Changed?.Invoke(this, config);
        }
        else if (read == ConfigRead.Broken && !_store.OnDefaults)
        {
            if (running)
            {
                _store.NoteRunningKept();
            }

            PutAside?.Invoke(this, EventArgs.Empty);
        }

        if (_store.HasNotice)
        {
            Noticed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }

        _watcher?.Dispose();
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e) => Schedule(Settle);

    private void Schedule(TimeSpan due)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // One-shot timer, restarted by each event in a burst; disposed after it fires.
            _timer?.Dispose();
            _timer = new Timer(_ =>
            {
                lock (_gate)
                {
                    _timer?.Dispose();
                    _timer = null;
                }

                try
                {
                    CheckNow();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Half-written or locked; the next event retries.
                }
            }, null, due, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Null when there is no file; throws when it stays held or refused.</summary>
    private string? ReadText()
    {
        try
        {
            return File.Exists(_store.FilePath) ? RetryingFile.Run(() => File.ReadAllText(_store.FilePath, Encoding.UTF8), _store.Wait) : null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private string? ReadTextOrNull()
    {
        try
        {
            return ReadText();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
