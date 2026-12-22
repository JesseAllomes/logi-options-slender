namespace Slender.Tray;

/// <summary>What one check changed; the tray logs each and tells the user about the first two.</summary>
public enum GuardChange
{
    None,

    /// <summary>Options+ was already running at start: the engines wait.</summary>
    HeldAtStart,

    /// <summary>The engines started (at once, or after the wait).</summary>
    Started,

    /// <summary>Options+ appeared while running: the engines stood down.</summary>
    LetGo,

    /// <summary>Options+ has gone: the engines took the devices back.</summary>
    TookBack,
}

/// <summary>
/// Keeps Slender off the mouse and keyboard while Logi Options+ runs. Evaluate() is called at startup and then every
/// <see cref="PollInterval"/> for the life of the tray, because an updater can start Options+ hours later. The first sighting acts
/// at once; gone means absent on <see cref="AbsentChecksForGone"/> checks running, so a quick restart does not flap. The probe
/// answers null when it could not look: that keeps the state. Nothing here throws, and it never touches Options+. UI thread only.
/// </summary>
public sealed class OptionsPlusGuard : IDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);
    private const int AbsentChecksForGone = 2;

    private readonly Func<bool?> _optionsPlusRunning;
    private readonly Action _startEngines;
    private readonly Action? _standDown;
    private readonly Action? _takeBack;
    private readonly Action<Exception>? _onError;
    private int _absent;
    private bool _unknownAtStart;
    private bool _disposed;

    public OptionsPlusGuard(Func<bool?> optionsPlusRunning, Action startEngines, Action? standDown = null, Action? takeBack = null,
        Action<Exception>? onError = null)
    {
        _optionsPlusRunning = optionsPlusRunning ?? throw new ArgumentNullException(nameof(optionsPlusRunning));
        _startEngines = startEngines ?? throw new ArgumentNullException(nameof(startEngines));
        _standDown = standDown;
        _takeBack = takeBack;
        _onError = onError;
    }

    public bool Paused { get; private set; }

    public bool Started { get; private set; }

    /// <summary>Probes once and acts on it.</summary>
    public GuardChange Evaluate()
    {
        if (_disposed)
        {
            return GuardChange.None;
        }

        bool? running = null;
        try
        {
            running = _optionsPlusRunning();
        }
        catch (Exception e)
        {
            _onError?.Invoke(e);
        }

        // The state always changes before the action runs: a throwing action must not tell the user again every 30 s.
        if (running == true)
        {
            _absent = 0;
            if (Paused)
            {
                return GuardChange.None;
            }

            Paused = true;
            if (!Started)
            {
                return GuardChange.HeldAtStart;
            }

            Run(_standDown);
            return GuardChange.LetGo;
        }

        if (!Paused)
        {
            if (Started)
            {
                return GuardChange.None;
            }

            // Never seen: a clear answer starts at once. An unknown one waits for one more check only, then counts as not
            // running, or a PC where the check always fails would never get its mouse and keyboard.
            if (running is null && !_unknownAtStart)
            {
                _unknownAtStart = true;
                return GuardChange.None;
            }

            return Start();
        }

        if (running is null || ++_absent < AbsentChecksForGone)
        {
            return GuardChange.None;
        }

        Paused = false;
        if (!Started)
        {
            return Start();
        }

        Run(_takeBack);
        return GuardChange.TookBack;
    }

    /// <summary>
    /// A check between two polls, because another program was seen talking to the devices. Only while Slender holds them: extra checks
    /// while waiting for Options+ to go would cut the two-checks rule short.
    /// </summary>
    public GuardChange EvaluateNow() => Started && !Paused ? Evaluate() : GuardChange.None;

    /// <summary>Runs both sides: the mouse side failing must not leave the keyboard side undone.</summary>
    internal static void Both(Action mouseSide, Action keyboardSide, Action<Exception> onMouseError)
    {
        try { mouseSide(); }
        catch (Exception e) { onMouseError(e); }
        keyboardSide();
    }

    /// <summary>The tray is closing: later checks do nothing.</summary>
    public void Dispose() => _disposed = true;

    private GuardChange Start()
    {
        Started = true;
        Run(_startEngines);
        return GuardChange.Started;
    }

    private void Run(Action? action)
    {
        try
        {
            action?.Invoke();
        }
        catch (Exception e)
        {
            _onError?.Invoke(e);
        }
    }
}

/// <summary>The one Options+ notice of a pause: due when the pause begins, held until there is an icon to hang it on, shown once. UI thread only.</summary>
internal struct PauseNotice
{
    private bool _due;

    /// <summary>The pause began (due) or ended (a notice not shown yet is dropped).</summary>
    public void PausedChanged(bool paused) => _due = paused;

    /// <summary>True once per pause, as soon as there is an icon.</summary>
    public bool Take(bool iconAdded)
    {
        if (!_due || !iconAdded) return false;
        _due = false;
        return true;
    }
}
