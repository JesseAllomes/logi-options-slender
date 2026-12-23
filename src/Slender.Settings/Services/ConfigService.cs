using Microsoft.UI.Dispatching;
using Slender.Engine;
using Slender.Engine.Config;
using Slender.Settings.Logic;

namespace Slender.Settings.Services;

/// <summary>
/// Holds the live config for the UI. Every edit updates the in-memory config at once and saves through JsonConfigStore
/// after 300 ms of quiet. Edits made to config.json by another process (the tray menu) are reloaded. All members run on the UI thread.
/// </summary>
public sealed class ConfigService : IDisposable
{
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan SaveRetry = TimeSpan.FromSeconds(2);

    private readonly JsonConfigStore _store;
    private readonly DispatcherQueue _queue;
    private readonly ConfigFileWatcher _watcher;
    private DispatcherQueueTimer? _timer;
    private bool _dirty;
    private bool _saveFailed;
    private bool _closing;
    private SlenderConfig? _base; // the config the pending local edit started from
    private bool _defaults; // config.json could not be read yet: Config are only defaults, and so is the base of any edit

    public ConfigService(JsonConfigStore store, DispatcherQueue queue)
    {
        _store = store;
        _queue = queue;
        store.Log = (message, e) => CrashLog.Write(new IOException(message, e));
        Config = store.Load();
        _defaults = store.Unread;
        _watcher = new ConfigFileWatcher(store);
        _watcher.Changed += (_, config) => _queue.TryEnqueue(() => OnExternal(config));
        _watcher.PutAside += (_, _) => _queue.TryEnqueue(SaveAgain);
        _watcher.Noticed += (_, _) => _queue.TryEnqueue(() => Noticed?.Invoke());
    }

    /// <summary>Raised when config.json was moved aside while the window is open: <see cref="TakeNotice"/>.</summary>
    public event Action? Noticed;

    /// <summary>What to tell the user, given once; null when this program moved nothing aside.</summary>
    public ConfigNotice? TakeNotice() => _store.TakeNotice();

    public SlenderConfig Config { get; private set; }

    /// <summary>Raised after every edit and after an external reload.</summary>
    public event Action? Changed;

    public void Update(Func<SlenderConfig, SlenderConfig> edit)
    {
        SlenderConfig next = edit(Config);
        if (ReferenceEquals(next, Config))
        {
            return;
        }

        if (!_dirty)
        {
            _base = Config;
        }

        Config = next;
        _dirty = true;
        SaveIn(SaveDelay);
        Changed?.Invoke();
    }

    /// <summary>Saves any pending edit now (window closing).</summary>
    public void Flush()
    {
        _timer?.Stop();
        Save();
    }

    public void Dispose()
    {
        _closing = true;
        Flush();
        _watcher.Dispose();
    }

    private DispatcherQueueTimer CreateTimer()
    {
        DispatcherQueueTimer timer = _queue.CreateTimer();
        timer.IsRepeating = false;
        timer.Tick += (_, _) => Save();
        return timer;
    }

    private void SaveIn(TimeSpan delay)
    {
        _timer ??= CreateTimer();
        _timer.Stop();
        _timer.Interval = delay;
        _timer.Start();
    }

    /// <summary>The file is gone (it was broken and moved aside): write the settings this window runs on.</summary>
    private void SaveAgain()
    {
        if (!_dirty)
        {
            _base = Config;
            _dirty = true;
        }

        Save();
    }

    private void Save()
    {
        if (!_dirty)
        {
            return;
        }

        _dirty = false;
        try
        {
            _store.Save(Config);
            _defaults = false;
            _saveFailed = false;
            _watcher.NoteOwnWrite();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!_saveFailed)
            {
                CrashLog.Write(e); // once, not at every try
            }

            _saveFailed = true;
            _dirty = true;
            if (!_closing)
            {
                SaveIn(SaveRetry);
            }
        }
    }

    private void OnExternal(SlenderConfig config)
    {
        _watcher.Taken(); // on this thread, so no save can fall between this and the lines below
        if (_defaults)
        {
            // The user's own settings could be read at last; they win over an edit made on top of defaults.
            _defaults = false;
            _dirty = false;
            _base = null;
            _timer?.Stop();
            Config = config;
            Changed?.Invoke();
            return;
        }

        if (_dirty)
        {
            // An unsaved local edit wins; it is written within 300 ms. Fn lock values it did not touch come from the file (the tray saves
            // Fn+Esc there), so the save never writes a stale Fn lock back to the keyboard.
            KeyboardSettings merged = KeyboardOps.AdoptFnLock(Config.Keyboard, _base?.Keyboard ?? Config.Keyboard, config.Keyboard);
            _base = config;
            if (merged != Config.Keyboard)
            {
                Config = Config with { Keyboard = merged };
                Changed?.Invoke();
            }

            return;
        }

        Config = config;
        Changed?.Invoke();
    }
}
