using Slender.Engine;
using Slender.Engine.Devices;

namespace Slender.GalaxyBuds;

/// <summary>
/// The Galaxy Buds4 Pro device module. While stopped it holds nothing: no socket, thread, timer or notification. While started it
/// has one connection attempt or reader thread at a time and, only while the link is down, one 60 s timer that asks Windows whether
/// the buds are connected and dials only then; dials that fail while connected back off (60 s, doubling to 5 min). When Windows
/// cannot be asked it dials blind, backing off to 1 hour. A Windows push (Wake, or a Bluetooth/audio arrival through the connect
/// hint) or Refresh tries at once. The link is reported up when
/// the first frame arrives and down when the socket ends. Start, Stop and Wake never block: connecting happens on the worker, and no
/// registry callback is made while the module lock is held. Settings go out only through <see cref="BudsAllowlist"/>.
/// On link up it sends three read requests: multipoint info (118) and the model (34) every time, battery cycles (206) only when the
/// last ask is older than <see cref="CycleReadEvery"/> (checked again on status frames, so a long link is asked again without a timer).
/// </summary>
public sealed class BudsModule : IDeviceModule, IDisposable
{
    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(5);
    /// <summary>The longest wait between dials when Windows cannot say whether the buds are connected.</summary>
    public static readonly TimeSpan MaxBlindRetry = TimeSpan.FromHours(1);
    public static readonly TimeSpan FindLimit = TimeSpan.FromSeconds(30);

    /// <summary>Battery cycles change slowly: ask at most this often (across reconnects).</summary>
    public static readonly TimeSpan CycleReadEvery = TimeSpan.FromHours(6);

    private readonly IBudsTransport _transport;
    private readonly Func<ulong?> _address;
    private readonly Action<string, bool> _reportLink;
    private readonly Action<string, Exception> _reportFault;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly Func<Action, IDisposable?>? _connectHint;
    private readonly Func<ulong, bool?>? _isConnected;

    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private readonly object _setGate = new();

    private bool _started, _linkUp, _attempt, _findActive;
    private bool _stopFindOnLink;
    private int _gen;
    private IBudsLink? _link;
    private IDisposable? _hint;
    private ITimer? _retry, _findTimer;
    private TimeSpan _backoff = FirstRetry;
    private TimeSpan _wait, _waited; // the wait owed before the next timed dial, and how much of it has passed
    private int _watch;              // moves whenever an earlier timer tick (or its pending question) is out of date
    private bool _unknownLogged;
    private BudsModel _model = new();
    private string? _writeProblem;
    private int _pendingAck = -1;
    private string? _expectKey;
    private int _expectRaw;
    private bool _acked;
    private int _threads;
    private DateTimeOffset? _cyclesAskedAt;

    public BudsModule(IBudsTransport transport, Func<ulong?> address, Action<string, bool> reportLink, Action<string, Exception> reportFault,
        Action<string>? log = null, TimeProvider? time = null, Func<Action, IDisposable?>? connectHint = null,
        Func<ulong, bool?>? isConnected = null)
    {
        _transport = transport;
        _address = address;
        _reportLink = reportLink;
        _reportFault = reportFault;
        _log = log ?? (static _ => { });
        _time = time ?? TimeProvider.System;
        _connectHint = connectHint;
        _isConnected = isConnected;
    }

    public string DeviceId => DeviceCatalog.GalaxyBuds4Pro;

    /// <summary>How long a change waits for the buds' acknowledgement or a status update.</summary>
    public TimeSpan AckTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The state changed (link, status, a change, a refusal). May come from any thread; return quickly.</summary>
    public event Action? StateChanged;

    /// <summary>Threads of ours alive right now (a connection attempt or the reader); 0 once stopped.</summary>
    internal int LiveThreads => Volatile.Read(ref _threads);

    /// <summary>True while a watch or find timer exists.</summary>
    internal bool HasTimers { get { lock (_gate) return _retry is not null || _findTimer is not null; } }

    public bool LinkUp { get { lock (_gate) return _linkUp; } }

    public BudsState GetState()
    {
        lock (_gate) return _model.ToState(_linkUp, _findActive, _writeProblem);
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_started) return;
            _started = true;
            _gen++;
            _backoff = FirstRetry;
            _unknownLogged = false;
            _writeProblem = null;
            try { _hint = _connectHint?.Invoke(OnHint); }
            catch (Exception e) { _log("buds: connect hint unavailable: " + e.Message); }
            BeginAttempt();
        }
    }

    public void Stop()
    {
        bool wasUp;
        IDisposable? hint;
        lock (_gate)
        {
            if (!_started) return;
            _started = false;
            _gen++;
            _watch++;
            if (_findActive && _linkUp && _link is { } l) TrySend(l, BudsIds.FindStop, []);
            _findActive = false;
            _stopFindOnLink = false;
            _link?.Dispose();
            _link = null;
            _attempt = false;
            DisposeTimers();
            hint = _hint;
            _hint = null;
            wasUp = _linkUp;
            _linkUp = false;
            _model = KeepIdentity(_model);
            _pendingAck = -1;
            _expectKey = null;
            Monitor.PulseAll(_gate);
        }

        hint?.Dispose();
        if (wasUp) _reportLink(DeviceId, false);
        StateChanged?.Invoke();
    }

    /// <summary>The device's interfaces arrived: try now if the link is down.</summary>
    public void Wake() => TryNow();

    /// <summary>
    /// The Buds page opened: connect now when the link is down, otherwise ask the multipoint info (a read) again so the page line is
    /// current. Never blocks for an answer.
    /// </summary>
    public void Refresh()
    {
        IBudsLink? link;
        lock (_gate) link = _linkUp ? _link : null;
        if (link is null) TryNow();
        else TrySend(link, BudsIds.MultipointInfo, []);
    }

    public void Dispose() => Stop();

    private void OnHint() => TryNow();

    private void TryNow()
    {
        lock (_gate)
        {
            if (!_started || _linkUp || _attempt) return;
            _backoff = FirstRetry;
            _retry?.Dispose();
            _retry = null;
            BeginAttempt();
        }
    }

    /// <summary>What survives a link drop: identity, and the battery cycles (asked only every few hours).</summary>
    private static BudsModel KeepIdentity(BudsModel old) =>
        new() { Firmware = old.Firmware, Model = old.Model, CyclesLeft = old.CyclesLeft, CyclesRight = old.CyclesRight };

    /// <summary>Caller holds the lock. True (and the ask time recorded) when battery cycles should be asked now.</summary>
    private bool TakeCycleAsk()
    {
        var now = _time.GetUtcNow();
        if (_cyclesAskedAt is { } at && now - at < CycleReadEvery) return false;
        _cyclesAskedAt = now;
        return true;
    }

    private void DisposeTimers()
    {
        _retry?.Dispose();
        _retry = null;
        _findTimer?.Dispose();
        _findTimer = null;
    }

    /// <summary>Caller holds the lock.</summary>
    private void BeginAttempt()
    {
        if (!_started || _attempt) return;
        _attempt = true;
        _watch++;
        int gen = _gen;
        Interlocked.Increment(ref _threads);
        var t = new Thread(() => Run(gen)) { IsBackground = true, Name = "Slender.GalaxyBuds" };
        try { t.Start(); }
        catch
        {
            _attempt = false;
            Interlocked.Decrement(ref _threads);
            throw;
        }
    }

    private void Run(int gen)
    {
        IBudsLink? link = null;
        Exception? fault = null;
        try
        {
            ulong? address = _address();
            if (address is null) return;
            link = _transport.Create(address.Value);
            lock (_gate)
            {
                if (gen != _gen) return;
                _link = link;
            }

            link.Connect();
            var reader = new BudsFrameReader();
            var frames = new List<BudsFrame>(8);
            var buf = new byte[1024];
            while (true)
            {
                int n = link.Read(buf);
                if (n <= 0) break;
                frames.Clear();
                reader.Feed(buf.AsSpan(0, n), frames);
                foreach (var f in frames)
                    if (!HandleFrame(gen, link, f)) return;
            }
        }
        catch (IOException e)
        {
            _log("buds: " + e.Message);
        }
        catch (Exception e)
        {
            fault = e;
        }
        finally
        {
            try { link?.Dispose(); }
            catch { }
            try { Ended(gen, link, fault); }
            finally { Interlocked.Decrement(ref _threads); }
        }
    }

    /// <summary>False when this connection was stopped meanwhile.</summary>
    private bool HandleFrame(int gen, IBudsLink link, BudsFrame f)
    {
        bool up = false, changed = false, stopFind = false, askCycles = false, stopStale = false;
        lock (_gate)
        {
            if (gen != _gen) return false;
            if (!_linkUp)
            {
                _linkUp = true;
                stopStale = _stopFindOnLink;
                _stopFindOnLink = false;
                _backoff = FirstRetry;
                up = changed = true;
                askCycles = TakeCycleAsk();
            }
            else if (f.Id is BudsIds.StatusUpdated or BudsIds.ExtendedStatusUpdated)
            {
                askCycles = TakeCycleAsk();
            }

            if (f.Id == BudsIds.Ack)
            {
                if (f.Payload.Length >= 1 && f.Payload[0] == _pendingAck) _acked = true;
                Monitor.PulseAll(_gate);
            }
            else if (BudsStatusParser.Apply(_model, f))
            {
                changed = true;
                if (_pendingAck >= 0 && _expectKey is { } key && _model.Get(key) == _expectRaw)
                {
                    _acked = true;
                    Monitor.PulseAll(_gate);
                }

                if (_findActive && _model.AnyWorn) stopFind = true;
            }
        }

        if (up)
        {
            if (stopStale) TrySend(link, BudsIds.FindStop, []);
            // Read requests once per link (the model last); everything else the buds push on their own.
            TrySend(link, BudsIds.MultipointInfo, []);
            if (askCycles) TrySend(link, BudsIds.BatteryCycles, []);
            TrySend(link, BudsIds.DebugSku, []);
            bool still;
            lock (_gate) still = gen == _gen && _linkUp;
            if (still)
            {
                _reportLink(DeviceId, true);
                bool wentDown;
                lock (_gate) wentDown = !_linkUp;
                if (wentDown) _reportLink(DeviceId, false);
            }
        }
        else if (askCycles)
        {
            TrySend(link, BudsIds.BatteryCycles, []);
        }

        if (stopFind)
        {
            lock (_gate) _writeProblem = "Find stopped: an earbud was put in.";
            StopFind();
        }

        if (changed) StateChanged?.Invoke();
        return true;
    }

    private void Ended(int gen, IBudsLink? link, Exception? fault)
    {
        bool wasUp;
        lock (_gate)
        {
            if (gen != _gen) return;
            _attempt = false;
            if (ReferenceEquals(_link, link)) _link = null;
            wasUp = _linkUp;
            _linkUp = false;
            if (_findActive) _stopFindOnLink = true;
            _findActive = false;
            _findTimer?.Dispose();
            _findTimer = null;
            _model = KeepIdentity(_model);
            _pendingAck = -1;
            _expectKey = null;
            Monitor.PulseAll(_gate);
            if (_started && fault is null)
            {
                _wait = _backoff;
                _waited = TimeSpan.Zero;
                _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, MaxBlindRetry.Ticks));
                int watch = ++_watch;
                _retry?.Dispose();
                _retry = _time.CreateTimer(_ => OnTick(watch), null, FirstRetry, Timeout.InfiniteTimeSpan);
            }
        }

        if (wasUp) _reportLink(DeviceId, false);
        StateChanged?.Invoke();
        if (fault is not null)
        {
            _log("buds: fault: " + fault.Message);
            _reportFault(DeviceId, fault);
        }
    }

    /// <summary>The 60 s timer while the link is down: ask Windows (outside the lock), then dial or wait another 60 s.</summary>
    private void OnTick(int watch)
    {
        lock (_gate)
            if (watch != _watch || !_started || _attempt || _linkUp) return;

        bool? connected = AskWindows();
        bool logUnknown = false;
        lock (_gate)
        {
            // A push, Refresh or Stop while we were asking has taken over.
            if (watch != _watch || !_started || _attempt || _linkUp) return;
            if (connected is null)
            {
                logUnknown = !_unknownLogged;
                _unknownLogged = true;
            }
            else _unknownLogged = false;

            if (connected == false)
            {
                _backoff = _wait = FirstRetry;
                _waited = TimeSpan.Zero;
            }
            else
            {
                _waited += FirstRetry;
            }

            var owed = connected == true && _wait > MaxRetry ? MaxRetry : _wait;
            if (connected != false && _waited >= owed)
            {
                _retry?.Dispose();
                _retry = null;
                BeginAttempt();
            }
            else _retry?.Change(FirstRetry, Timeout.InfiniteTimeSpan);
        }

        if (logUnknown) _log("buds: Windows cannot say whether they are connected; trying less and less often");
    }

    /// <summary>Null when Windows could not be asked. No paired buds counts as not connected.</summary>
    private bool? AskWindows()
    {
        if (_isConnected is null) return null;
        try
        {
            return _address() is { } address ? _isConnected(address) : false;
        }
        catch
        {
            return null; // the message could name the device, so it is not logged
        }
    }

    // ---- sending ----

    /// <summary>Sends one allowlisted message. Returns false (never throws) when it is refused or the write failed.</summary>
    private bool TrySend(IBudsLink link, byte id, byte[] payload)
    {
        if (!BudsAllowlist.IsAllowed(id, payload.Length))
        {
            _log($"buds: refused to send message {id}");
            return false;
        }

        try
        {
            var frame = BudsCodec.Encode(id, payload);
            lock (_writeGate) link.Write(frame);
            return true;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>Sends and waits for the ack of this id, or for a status update that reports the expected value. Caller must hold _setGate.</summary>
    private bool SendAndWait(byte id, byte[] payload, string? expectKey = null, int expectRaw = 0)
    {
        IBudsLink link;
        lock (_gate)
        {
            if (!_linkUp || _link is null) return false;
            link = _link;
            _pendingAck = id;
            _expectKey = expectKey;
            _expectRaw = expectRaw;
            _acked = false;
        }

        if (!TrySend(link, id, payload))
        {
            lock (_gate) { _pendingAck = -1; _expectKey = null; }
            return false;
        }

        lock (_gate)
        {
            long timeoutMs = (long)AckTimeout.TotalMilliseconds;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!_acked && _linkUp && sw.ElapsedMilliseconds < timeoutMs)
                Monitor.Wait(_gate, (int)Math.Max(1, timeoutMs - sw.ElapsedMilliseconds));
            bool ok = _acked;
            _pendingAck = -1;
            _expectKey = null;
            return ok;
        }
    }

    private void Problem(string? text)
    {
        lock (_gate) _writeProblem = text;
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Changes the setting at <paramref name="index"/> in GalaxyBudsSettingsCatalog.All to the logical <paramref name="raw"/> value.
    /// Blocks up to <see cref="AckTimeout"/> for the buds' answer; call it off the UI thread. A refusal or failure is in the state's WriteProblem.
    /// </summary>
    public void Set(int index, long raw)
    {
        if (index < 0 || index >= GalaxyBudsSettingsCatalog.All.Count || raw < int.MinValue || raw > int.MaxValue)
        {
            Problem("That setting or value is not allowed.");
            return;
        }

        var def = GalaxyBudsSettingsCatalog.All[index];
        if (!def.Accepts((int)raw))
        {
            Problem("That setting or value is not allowed.");
            return;
        }

        lock (_setGate)
        {
            byte id;
            byte[] payload;
            string? problem;
            lock (_gate)
            {
                if (!_linkUp)
                {
                    _writeProblem = "The earbuds are not connected.";
                    problem = _writeProblem;
                    id = 0;
                    payload = [];
                }
                else if (!BudsCommands.TryBuild(def.Key, (int)raw, _model, out id, out payload, out problem))
                {
                    _writeProblem = problem;
                }
                else problem = null;
            }

            if (problem is not null)
            {
                StateChanged?.Invoke();
                return;
            }

            if (!SendAndWait(id, payload, def.Key, (int)raw))
            {
                Problem("The earbuds did not take that change.");
                return;
            }

            lock (_gate)
            {
                _model.Set(def.Key, (int)raw);
                _writeProblem = null;
            }

            StateChanged?.Invoke();
        }
    }

    /// <summary>Starts or stops the find-my-earbuds beep. Start is refused while either bud is worn; it stops by itself after 30 s.</summary>
    public void Find(bool start)
    {
        if (!start)
        {
            StopFind();
            return;
        }

        lock (_setGate)
        {
            string? refusal = null;
            lock (_gate)
            {
                if (!_linkUp) refusal = "The earbuds are not connected.";
                else if (_model.AnyWorn) refusal = "Take the earbuds out first; the beep is loud.";
                else if (!_model.PlacementKnown) refusal = "The earbuds have not said where they are yet.";
                else if (_findActive) return;
            }

            if (refusal is not null)
            {
                Problem(refusal);
                return;
            }

            if (!SendAndWait(BudsIds.FindStart, []))
            {
                IBudsLink? unanswered;
                lock (_gate) unanswered = _linkUp ? _link : null;
                if (unanswered is not null) TrySend(unanswered, BudsIds.FindStop, []);
                Problem("The earbuds did not start the beep.");
                return;
            }

            IBudsLink? stopLink = null;
            lock (_gate)
            {
                if (_model.AnyWorn)
                {
                    _writeProblem = "Find stopped: an earbud was put in.";
                    stopLink = _linkUp ? _link : null;
                }
                else
                {
                    _findActive = true;
                    _writeProblem = null;
                    _findTimer?.Dispose();
                    int gen = _gen;
                    _findTimer = _time.CreateTimer(_ => OnFindLimit(gen), null, FindLimit, Timeout.InfiniteTimeSpan);
                }
            }

            if (stopLink is not null) TrySend(stopLink, BudsIds.FindStop, []);
            StateChanged?.Invoke();
        }
    }

    /// <summary>Sends the stop without waiting for an answer (it can run on the reader thread); safe to repeat.</summary>
    private void StopFind()
    {
        IBudsLink? link = null;
        lock (_gate)
        {
            bool wasActive = _findActive;
            _findActive = false;
            _findTimer?.Dispose();
            _findTimer = null;
            if (wasActive && _linkUp) link = _link;
        }

        if (link is not null) TrySend(link, BudsIds.FindStop, []);
        StateChanged?.Invoke();
    }

    private void OnFindLimit(int gen)
    {
        lock (_gate)
            if (gen != _gen || !_findActive) return;
        StopFind();
    }
}
