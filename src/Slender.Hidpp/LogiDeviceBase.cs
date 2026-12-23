using System.Diagnostics;

namespace Slender.Hidpp;

public class LogiDeviceOptions
{
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMilliseconds(2000);
    public int MaxRetries { get; init; } = 3;
    public TimeSpan RetryDelayBase { get; init; } = TimeSpan.FromMilliseconds(100);
    public int ReadPollMs { get; init; } = 250;
    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan BackoffInitial { get; init; } = TimeSpan.FromMilliseconds(1500);
    public TimeSpan BackoffMax { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>How often the monitor pings when no report has arrived in between.</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(5);
    public int AsleepAfterTimeouts { get; init; } = 3;
    public TimeSpan AsleepReconnectAfter { get; init; } = TimeSpan.FromSeconds(300);
    public TimeSpan DisposeUndivertBudget { get; init; } = TimeSpan.FromMilliseconds(1500);
    /// <summary>Device indices tried in order by the ping probe (docs/protocol.md: PROBE).</summary>
    public byte[] DeviceIndexCandidates { get; init; } = [0xFF, 0x01];
    /// <summary>Millisecond clock for the notification log limiter and the config-change echo guard. Tests inject one.</summary>
    public Func<long> Clock { get; init; } = () => Environment.TickCount64;
    /// <summary>Minimum gap between two logged notifications of the same feature.</summary>
    public TimeSpan NotificationLogInterval { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>A 0x0020 config-change event this soon after a re-apply is taken for the echo of our own writes and ignored.</summary>
    public TimeSpan ConfigChangeEchoWindow { get; init; } = TimeSpan.FromSeconds(3);
}

/// <summary>Lets one line per key through per interval (keeps unknown-notification logs from flooding).</summary>
public sealed class NotificationLogLimiter(TimeSpan interval)
{
    private readonly Dictionary<ushort, long> _last = [];

    public bool Allow(ushort key, long nowMs)
    {
        lock (_last)
        {
            if (_last.TryGetValue(key, out var t) && nowMs - t < (long)interval.TotalMilliseconds) return false;
            _last[key] = nowMs;
            return true;
        }
    }
}

/// <summary>
/// Shared HID++ 2.0 device lifecycle for the mouse and the keyboard: connect/backoff loop, sleep detection, re-apply of
/// volatile state, 0x1B04 divert bookkeeping (temporary flags only), held-control tracking, battery and shutdown.
/// Events fire on background threads; handlers must not call back synchronously.
/// </summary>
public abstract class LogiDeviceBase : IDisposable
{
    private const byte DivertFlags = 0x03;   // temporary divert only; never the persistent bit (0x04)
    private const byte UndivertFlags = 0x02;
    // Raw XY (gesture button only, see HidppAllowlist): bit4 raw XY + bit5 its valid bit. 0x33 = divert + raw XY, 0x22 = undivert + raw XY off.
    private const byte DivertRawXyFlags = 0x33;
    private const byte UndivertRawXyFlags = 0x22;

    /// <summary>One open channel plus its device index.</summary>
    protected sealed class Session(HidppChannel channel, HidppDevice device)
    {
        public HidppChannel Channel { get; } = channel;
        public HidppDevice Device { get; } = device;
        public int Ended;
        /// <summary>Cancelled by stand-down (or shutdown) as well as ending this connection.</summary>
        public CancellationToken Token;
        public Task? Undo; // under State: the one undo of this session, shared by stand-down and dispose
    }

    private readonly IHidppTransportFactory _factory;
    private readonly LogiDeviceOptions _options;
    private readonly CancellationTokenSource _cts = new();
    private HashSet<ushort> _desiredDiverts = [];
    private readonly HashSet<ushort> _appliedDiverts = [];
    private HashSet<ushort> _desiredRawXy = [];
    private readonly HashSet<ushort> _appliedRawXy = []; // subset of _appliedDiverts whose divert also carries raw XY
    /// <summary>Under State: controls whose divert on the device may be ours. Added before the write, removed only when an undivert was accepted; this is what an undo covers.</summary>
    private readonly HashSet<ushort> _mayBeDiverted = [];
    /// <summary>
    /// Under State: controls another program has diverted since our own last write. An undo and an app switch leave these alone; only a
    /// full re-apply (a connect, a wake) takes them again.
    /// </summary>
    private readonly HashSet<ushort> _takenByOther = [];
    private HashSet<ushort> _held = [];
    private volatile Session? _session;
    private volatile bool _connected;
    private int _activity;
    private int _started;
    private int _disposed;
    private Task? _runTask;
    private volatile HostsInfo? _hosts;
    private readonly NotificationLogLimiter _logLimiter;
    private long _lastApplyEnd = long.MinValue / 2;
    private int _reapplyPending;
    private long _otherSeenAt = long.MinValue / 2; // reader thread only
    private readonly object _standLock = new();
    private volatile bool _standDown;
    private TaskCompletionSource? _resume;            // under _standLock: the loop waiting for TakeBack
    private CancellationTokenSource? _iterationCts;   // under _standLock: the current connect/monitor pass

    protected LogiDeviceBase(IHidppTransportFactory factory, LogiDeviceOptions options)
    {
        _factory = factory;
        _options = options;
        _logLimiter = new NotificationLogLimiter(options.NotificationLogInterval);
    }

    public abstract string Name { get; }
    public bool IsConnected => _connected;

    public event EventHandler<bool>? ConnectionChanged;

    /// <summary>
    /// Raised after the device announced a reconnect/wake (0x1D4B) or a configuration change (0x0020) and its volatile state was
    /// re-applied. SlenderEngine re-sends its diverts and the thumb wheel divert on this.
    /// </summary>
    public event EventHandler? Reconfigured;

    /// <summary>Receives diagnostic lines (unhandled notifications, config changes). Null = Debug output only.</summary>
    public Action<string>? LogSink { get; set; }

    /// <summary>Easy-Switch channels as last read from 0x1814/0x1815; null until read, when unsupported or disconnected.</summary>
    public HostsInfo? Hosts => _hosts;

    /// <summary>Raised when <see cref="Hosts"/> was read and differs from the previous value.</summary>
    public event EventHandler? HostsChanged;

    /// <summary>Serialises device writes. Held while applying state.</summary>
    protected SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>Guards the bookkeeping sets and any subclass state that is read under it.</summary>
    protected object State { get; } = new();

    protected LogiDeviceOptions Options => _options;
    /// <summary>The open session, or null when there is none or the device is let go (nothing may be sent then).</summary>
    protected Session? CurrentSession => _standDown ? null : _session;

    /// <summary>
    /// The running firmware: the active firmware entity of 0x0003 as "NAME major.minor.build" (Solaar hidpp20.py get_firmware
    /// layout: p[0] kind, p[1-3] name, p[4-5] version BCD, p[6-7] build, p[8] bit0 active). Null when disconnected or unreadable.
    /// </summary>
    public async Task<string?> GetFirmwareVersionAsync(CancellationToken ct)
    {
        var s = CurrentSession;
        if (s == null) return null;
        try
        {
            int count = (await s.Device.CallAsync(FeatureId.DeviceFwVersion, 0, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false)).Params[0];
            string? first = null;
            for (int i = 0; i < Math.Min(count, 8); i++)
            {
                var r = (await s.Device.CallAsync(FeatureId.DeviceFwVersion, 1, new byte[] { (byte)i }, ct).ConfigureAwait(false)).Params;
                if ((r[0] & 0x0F) != 0) continue; // 0 = main firmware (bootloader and hardware entities are skipped)
                string name = System.Text.Encoding.ASCII.GetString(r.Slice(1, 3)).Trim('\0', ' ');
                string version = $"{name} {r[4]:X2}.{r[5]:X2}.{r[6]:X2}{r[7]:X2}".Trim();
                if ((r[8] & 1) != 0) return version;
                first ??= version;
            }
            return first;
        }
        catch (HidppException) { return null; }
        catch (ObjectDisposedException) { return null; }
    }

    /// <summary>Controls that may be left diverted by another driver; reset to native on every connect unless wanted.</summary>
    protected abstract IReadOnlyCollection<ushort> KnownDivertableControls { get; }

    /// <summary>Raises the subclass's button/key event. Exceptions are caught by the caller.</summary>
    protected abstract void DispatchControl(ButtonEvent e);

    /// <summary>Runs inside the apply gate before diverts are written.</summary>
    protected virtual Task ApplyBeforeDivertsAsync(Session s, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Runs inside the apply gate after diverts are written.</summary>
    protected virtual Task ApplyAfterDivertsAsync(Session s, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Called under <see cref="State"/> when device-side state is lost (new connect, end of session).</summary>
    protected virtual void ResetAppliedState() { }

    /// <summary>Notifications other than 0x1B04 diverted-control events, 0x1D4B and 0x0020. Returns true when the subclass handled it.</summary>
    protected virtual bool HandleOtherNotification(Session s, HidppMessage msg) => false;

    /// <summary>A reply to another program's request on a feature the base does not know (reader thread).</summary>
    protected virtual void NoteOtherProgramElsewhere(Session s, HidppMessage msg) { }

    /// <summary>Called after a session ended (device state is gone), outside the state lock.</summary>
    protected virtual void OnSessionEnded() { }

    /// <summary>
    /// Best-effort extra undo on dispose, within the budget token. <paramref name="answers"/> false: the device did not answer an
    /// undivert, send without waiting.
    /// </summary>
    protected virtual Task UndoOnDisposeAsync(Session s, bool answers, CancellationToken ct) => Task.CompletedTask;

    public Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);
            _runTask = Task.Run(() => RunAsync(linked.Token));
        }
        return Task.CompletedTask;
    }

    // ---- stand down ---------------------------------------------------------------------------

    /// <summary>
    /// Lets go of the device: diverts are undone, the HID handle closed and nothing more is sent until <see cref="TakeBack"/>.
    /// Thread-safe, repeatable, returns at once (the run loop does the work).
    /// </summary>
    public void StandDown()
    {
        CancellationTokenSource? iteration;
        lock (_standLock)
        {
            if (_disposed != 0 || _standDown) return;
            _standDown = true;
            iteration = _iterationCts;
        }
        // Not Cancel(): the loop's continuation (the undo writes) must not run on the caller's thread.
        try { _ = iteration?.CancelAsync(); }
        catch (ObjectDisposedException) { } // that pass has just ended; the loop sees the flag next
    }

    /// <summary>Ends <see cref="StandDown"/>: the loop connects again at once and re-applies everything. Thread-safe, repeatable.</summary>
    public void TakeBack()
    {
        lock (_standLock)
        {
            _standDown = false;
            _resume?.TrySetResult();
            _resume = null;
        }
    }

    // ---- connect / monitor loop -------------------------------------------------------------

    private async Task RunAsync(CancellationToken ct)
    {
        var backoff = _options.BackoffInitial;
        while (!ct.IsCancellationRequested)
        {
            CancellationTokenSource? iteration = null;
            Task? resume = null;
            lock (_standLock)
            {
                if (_standDown) resume = (_resume ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                else _iterationCts = iteration = CancellationTokenSource.CreateLinkedTokenSource(ct);
            }
            if (iteration == null)
            {
                try { await resume!.WaitAsync(ct).ConfigureAwait(false); } // no timer; Wake() does not end this
                catch (OperationCanceledException) { break; }
                backoff = _options.BackoffInitial;
                continue;
            }

            using var pass = iteration;
            var token = pass.Token;
            Session? session = null;
            bool established = false;
            try
            {
                session = await ConnectAsync(token).ConfigureAwait(false);
                if (session != null)
                {
                    established = true;
                    await MonitorAsync(session, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Debug.WriteLine($"{Name} loop: {ex.Message}"); }
            finally
            {
                if (session != null) await CloseAsync(session).ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested) break;
            var wait = established ? _options.BackoffInitial : backoff;
            backoff = established ? _options.BackoffInitial : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, _options.BackoffMax.Ticks));
            try
            {
                if (await WaitBackoffAsync(wait, token).ConfigureAwait(false)) backoff = _options.BackoffInitial;
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) break;
                backoff = _options.BackoffInitial; // stood down during the wait
            }
        }
    }

    /// <summary>Ends a session, first undoing the diverts when it ends because the device is being let go.</summary>
    private async Task CloseAsync(Session s)
    {
        if (s.Ended == 0 && (_standDown || s.Token.IsCancellationRequested))
        {
            try
            {
                // Under the gate, and the channel closed before it is released: a write already queued cannot follow the undo.
                await Gate.WaitAsync(_cts.Token).ConfigureAwait(false);
                try
                {
                    await UndoAsync(s).ConfigureAwait(false);
                    s.Channel.Dispose();
                }
                finally { Gate.Release(); }
            }
            catch (OperationCanceledException) { } // disposing: Dispose undoes
        }
        EndSession(s);
    }

    /// <summary>Undoes what was applied to the device, best effort within the budget. Once per session.</summary>
    private Task UndoAsync(Session s)
    {
        lock (State) return s.Undo ??= Task.Run(async () =>
        {
            try
            {
                using var budget = new CancellationTokenSource(_options.DisposeUndivertBudget);
                ushort[] applied;
                lock (State) applied = [.. _mayBeDiverted];
                bool answers = true;
                foreach (var cid in applied)
                {
                    lock (State) if (_takenByOther.Contains(cid)) continue;
                    if (answers)
                    {
                        try
                        {
                            using var step = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                            step.CancelAfter(_options.DisposeUndivertBudget / 3);
                            if (await TrySetDivertAsync(s, cid, false, step.Token).ConfigureAwait(false))
                                lock (State) _mayBeDiverted.Remove(cid);
                            continue;
                        }
                        catch (OperationCanceledException) { answers = false; } // no answer: send this one again and the rest without waiting
                    }
                    await SendUndivertAsync(s, cid, budget.Token).ConfigureAwait(false);
                }
                await UndoOnDisposeAsync(s, answers, budget.Token).ConfigureAwait(false);
            }
            catch (Exception ex) { Debug.WriteLine($"{Name} undivert: {ex.Message}"); }
        });
    }

    private readonly object _wakeLock = new();
    private TaskCompletionSource? _wakeWaiter;

    /// <summary>
    /// Ends the connect loop's backoff wait now and resets backoff, for a caller that knows the device's HID interfaces just
    /// arrived. No-op while connected or before start (the loop is not waiting then). Thread-safe.
    /// </summary>
    public void Wake()
    {
        TaskCompletionSource? w;
        lock (_wakeLock) { w = _wakeWaiter; _wakeWaiter = null; }
        w?.TrySetResult();
    }

    /// <summary>Waits out the backoff; returns true when <see cref="Wake"/> ended it early. Throws on cancellation.</summary>
    private async Task<bool> WaitBackoffAsync(TimeSpan wait, CancellationToken ct)
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_wakeLock) _wakeWaiter = waiter;
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(wait, delayCts.Token);
        try
        {
            var first = await Task.WhenAny(delay, waiter.Task).ConfigureAwait(false);
            if (first == waiter.Task)
            {
                delayCts.Cancel();
                return true;
            }
            await delay.ConfigureAwait(false);
            return false;
        }
        finally
        {
            lock (_wakeLock) { if (ReferenceEquals(_wakeWaiter, waiter)) _wakeWaiter = null; }
        }
    }

    private async Task<Session?> ConnectAsync(CancellationToken ct)
    {
        var transport = _factory.TryOpen();
        if (transport == null) return null;

        var channel = new HidppChannel(transport, new HidppChannelOptions
        {
            RequestTimeout = _options.RequestTimeout,
            MaxRetries = _options.MaxRetries,
            RetryDelayBase = _options.RetryDelayBase,
            ReadPollMs = _options.ReadPollMs,
        });
        channel.ReportReceived += (_, _) => Volatile.Write(ref _activity, 1);
        channel.Start();

        Session? session = null;
        try
        {
            HidppDevice? device = null;
            foreach (var idx in _options.DeviceIndexCandidates)
            {
                var candidate = new HidppDevice(channel, idx);
                if (await candidate.PingAsync(_options.ProbeTimeout, ct).ConfigureAwait(false) == PingResult.Answered)
                {
                    device = candidate;
                    break;
                }
            }
            if (device == null)
            {
                channel.Dispose(); // no session owns it yet; left open it keeps a handle and a reader for good
                return null;
            }

            session = new Session(channel, device) { Token = ct };
            channel.Notification += OnNotification;
            _session = session;
            await ResolveEventFeaturesAsync(session, ct).ConfigureAwait(false);
            await ApplyAllAsync(session, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            _connected = true;
            RaiseConnection(true);
            return session;
        }
        catch (Exception ex) when (ex is HidppException or ObjectDisposedException)
        {
            Debug.WriteLine($"{Name} connect: {ex.Message}");
            if (session != null) await CloseAsync(session).ConfigureAwait(false); else channel.Dispose();
            return null;
        }
        catch
        {
            if (session != null) await CloseAsync(session).ConfigureAwait(false); else channel.Dispose();
            throw;
        }
    }

    private async Task MonitorAsync(Session s, CancellationToken ct)
    {
        int timeouts = 0;
        DateTime? asleepSince = null;
        while (true)
        {
            await Task.WhenAny(Task.Delay(_options.HeartbeatInterval, ct), s.Channel.Faulted).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (s.Channel.Faulted.IsCompleted) return;

            bool alive = Interlocked.Exchange(ref _activity, 0) == 1; // any report = awake
            if (!alive)
            {
                var ping = await s.Device.PingAsync(_options.ProbeTimeout, ct).ConfigureAwait(false);
                alive = ping != PingResult.Timeout;
            }

            if (alive)
            {
                timeouts = 0;
                if (asleepSince != null)
                {
                    asleepSince = null;
                    await ApplyAllAsync(s, ct).ConfigureAwait(false); // state may be lost across sleep
                    _connected = true;
                    RaiseConnection(true);
                }
            }
            else
            {
                timeouts++;
                if (asleepSince == null && timeouts >= _options.AsleepAfterTimeouts)
                {
                    asleepSince = DateTime.UtcNow;
                    _connected = false;
                    RaiseConnection(false);
                }
            }

            if (asleepSince != null && DateTime.UtcNow - asleepSince >= _options.AsleepReconnectAfter) return;
        }
    }

    private void EndSession(Session s)
    {
        if (Interlocked.Exchange(ref s.Ended, 1) != 0) return;
        bool wasConnected = _connected;
        _connected = false;
        if (ReferenceEquals(_session, s)) _session = null;
        s.Channel.Notification -= OnNotification;
        s.Channel.Dispose();

        lock (State)
        {
            _appliedDiverts.Clear();
            _appliedRawXy.Clear();
            ResetAppliedState();
        }
        _hosts = null;
        OnSessionEnded();
        ReleaseHeldControls();
        if (wasConnected) RaiseConnection(false);
    }

    private void RaiseConnection(bool connected)
    {
        try { ConnectionChanged?.Invoke(this, connected); }
        catch (Exception ex) { Debug.WriteLine($"ConnectionChanged handler threw: {ex.Message}"); }
    }

    // ---- applying device state --------------------------------------------------------------

    /// <summary>Re-applies everything that is volatile on the device. Best effort per step.</summary>
    private async Task ApplyAllAsync(Session s, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_standDown) return;
            await ApplyBeforeDivertsAsync(s, ct).ConfigureAwait(false);

            ushort[] desired;
            HashSet<ushort> rawWanted;
            lock (State)
            {
                _appliedDiverts.Clear();
                _appliedRawXy.Clear();
                _takenByOther.Clear();
                ResetAppliedState();
                desired = [.. _desiredDiverts];
                rawWanted = [.. _desiredRawXy];
            }
            foreach (var cid in desired)
                await ApplyDivertAsync(s, cid, rawWanted.Contains(cid), ct).ConfigureAwait(false);
            // Another driver (Options+) may have left controls diverted; a diverted control we do not handle is
            // dead, so put everything we do not want back to native.
            foreach (var cid in KnownDivertableControls)
                if (Array.IndexOf(desired, cid) < 0 && await TrySetDivertAsync(s, cid, false, ct).ConfigureAwait(false))
                    lock (State) _mayBeDiverted.Remove(cid);

            await ApplyAfterDivertsAsync(s, ct).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _lastApplyEnd, _options.Clock());
            Gate.Release();
        }
    }

    protected static async Task<bool> TrySetDivertAsync(Session s, ushort cid, bool divert, CancellationToken ct, bool rawXy = false)
    {
        var flags = divert ? (rawXy ? DivertRawXyFlags : DivertFlags) : UndivertFlagsFor(cid);
        try
        {
            await s.Device.CallAsync(FeatureId.ReprogControlsV4, 3,
                new byte[] { (byte)(cid >> 8), (byte)cid, flags, 0, 0 }, ct).ConfigureAwait(false);
            return true;
        }
        catch (HidppException) { return false; }
    }

    /// <summary>The undivert write of <see cref="TrySetDivertAsync"/>, without waiting for the answer.</summary>
    private static async Task SendUndivertAsync(Session s, ushort cid, CancellationToken ct)
    {
        try
        {
            await s.Device.SendAsync(FeatureId.ReprogControlsV4, 3,
                new byte[] { (byte)(cid >> 8), (byte)cid, UndivertFlagsFor(cid), 0, 0 }, ct).ConfigureAwait(false);
        }
        catch (HidppException) { }
    }

    // Undiverting a raw-XY-capable control also clears raw XY (valid bit set, value 0), so a raw divert can never be left behind.
    private static byte UndivertFlagsFor(ushort cid) => HidppAllowlist.RawXyControls.Contains(cid) ? UndivertRawXyFlags : UndivertFlags;

    /// <summary>
    /// Diverts one control, with raw XY when wanted and allowed. A failed raw-XY divert falls back to the plain divert so the
    /// button still works (the engine then uses the mouse-hook gesture path). Records the applied state.
    /// </summary>
    private async Task ApplyDivertAsync(Session s, ushort cid, bool rawXy, CancellationToken ct)
    {
        rawXy &= HidppAllowlist.RawXyControls.Contains(cid);
        lock (State) { _mayBeDiverted.Add(cid); _takenByOther.Remove(cid); }
        if (rawXy && await TrySetDivertAsync(s, cid, true, ct, rawXy: true).ConfigureAwait(false))
        {
            lock (State) { _appliedDiverts.Add(cid); _appliedRawXy.Add(cid); }
        }
        else if (await TrySetDivertAsync(s, cid, true, ct).ConfigureAwait(false))
        {
            lock (State) { _appliedDiverts.Add(cid); _appliedRawXy.Remove(cid); }
        }
    }

    /// <summary>True while the control is diverted WITH raw XY on the current connection (its movement arrives as raw XY events).</summary>
    public bool IsRawXyActive(ushort controlId)
    {
        lock (State) return _connected && _appliedRawXy.Contains(controlId);
    }

    /// <summary>Records the desired set and applies the difference when connected (otherwise applied on (re)connect).</summary>
    protected async Task SetDivertedCoreAsync(IReadOnlyCollection<ushort> controlIds, CancellationToken ct, IReadOnlyCollection<ushort>? rawXyControlIds = null)
    {
        var wanted = new HashSet<ushort>(controlIds);
        var rawWanted = new HashSet<ushort>((rawXyControlIds ?? []).Where(c => wanted.Contains(c) && HidppAllowlist.RawXyControls.Contains(c)));
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ushort[] toUndivert, toDivert;
            lock (State)
            {
                _desiredDiverts = wanted;
                _desiredRawXy = rawWanted;
                toUndivert = [.. _appliedDiverts.Where(c => !wanted.Contains(c) && !_takenByOther.Contains(c))];
                // Also re-divert a control whose raw-XY state must change (plain <-> raw XY).
                toDivert = [.. wanted.Where(c => !_takenByOther.Contains(c)
                    && (!_appliedDiverts.Contains(c) || _appliedRawXy.Contains(c) != rawWanted.Contains(c)))];
            }
            var s = CurrentSession;
            if (s == null || !_connected) return;
            foreach (var cid in toUndivert)
            {
                if (_standDown) return;
                if (await TrySetDivertAsync(s, cid, false, ct).ConfigureAwait(false))
                    lock (State) { _appliedDiverts.Remove(cid); _appliedRawXy.Remove(cid); _mayBeDiverted.Remove(cid); }
            }
            foreach (var cid in toDivert)
                if (!_standDown) await ApplyDivertAsync(s, cid, rawWanted.Contains(cid), ct).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    // ---- battery ------------------------------------------------------------------------------

    public async Task<BatteryStatus?> GetBatteryAsync(CancellationToken ct)
    {
        var s = CurrentSession;
        if (s == null || !_connected) return null;
        try
        {
            if (await s.Device.GetFeatureIndexAsync(FeatureId.UnifiedBattery, ct).ConfigureAwait(false) != null)
                return ParseUnifiedBattery((await s.Device.CallAsync(FeatureId.UnifiedBattery, 1, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false)).Params);
            if (await s.Device.GetFeatureIndexAsync(FeatureId.Battery, ct).ConfigureAwait(false) != null)
                return ParseBatteryStatus((await s.Device.CallAsync(FeatureId.Battery, 0, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false)).Params);
        }
        catch (HidppException) { }
        catch (ObjectDisposedException) { }
        return null;
    }

    /// <summary>
    /// 0x1004 getStatus (fn1) and its fn0 event: p[0] = percent, p[2] = charging status (0 discharging, 1 charging, 2 charging slow,
    /// 3 complete, 4 error).
    /// </summary>
    public static BatteryStatus ParseUnifiedBattery(ReadOnlySpan<byte> p)
    {
        int pct = Math.Min((int)p[0], 100);
        return p[2] switch
        {
            1 or 2 => new(pct, true, ChargeState.Charging),
            3 => new(pct, true, ChargeState.Full),
            4 => new(pct, false, ChargeState.Error),
            _ => new(pct, false, ChargeState.Discharging),
        };
    }

    /// <summary>
    /// 0x1000 getBatteryLevelStatus (fn0) and its fn0 event: p[0] = level, p[2] = status (0 discharging, 1 recharging, 2 almost full,
    /// 3 charged, 4 slow recharge, 5 invalid battery, 6 thermal error, 7 other error).
    /// </summary>
    public static BatteryStatus ParseBatteryStatus(ReadOnlySpan<byte> p)
    {
        int pct = Math.Min((int)p[0], 100);
        return p[2] switch
        {
            1 or 2 or 4 => new(pct, true, ChargeState.Charging),
            3 => new(pct, true, ChargeState.Full),
            5 or 6 or 7 => new(pct, false, ChargeState.Error),
            _ => new(pct, false, ChargeState.Discharging),
        };
    }

    /// <summary>Kept for the probe tool: parses with the 0x1004 layout.</summary>
    public static BatteryStatus ParseBattery(ReadOnlySpan<byte> p) => ParseUnifiedBattery(p);

    /// <summary>Raised (background thread) when the device announces a battery change itself (0x1004 / 0x1000 fn0 event).</summary>
    public event EventHandler<BatteryStatus>? BatteryChanged;

    private int _lastChargeState = -1;

    private bool HandleBatteryEvent(Session s, HidppMessage msg)
    {
        if (msg.Function != 0) return false;
        BatteryStatus st;
        if (s.Device.TryGetCachedIndex(FeatureId.UnifiedBattery, out var ub) && ub != 0 && msg.FeatureIndex == ub)
            st = ParseUnifiedBattery(msg.Params);
        else if (s.Device.TryGetCachedIndex(FeatureId.Battery, out var bs) && bs != 0 && msg.FeatureIndex == bs)
            st = ParseBatteryStatus(msg.Params);
        else
            return false;
        if (Interlocked.Exchange(ref _lastChargeState, (int)st.State) != (int)st.State)
            Log($"battery event: {st.Percent}% {st.State}");
        try { BatteryChanged?.Invoke(this, st); }
        catch (Exception ex) { Debug.WriteLine($"{Name} battery handler threw: {ex.Message}"); }
        return true;
    }

    // ---- notifications ------------------------------------------------------------------------

    private void OnNotification(object? sender, HidppMessage msg)
    {
        var s = _session;
        if (s == null || msg.SwId == s.Channel.SwId) return; // our own late response, not an event
        if (msg.SwId != 0)
        {
            NoteOtherProgram(s, msg); // a reply to another program's request, never an event
            RaiseOtherProgramSeen();
            return;
        }
        if (_standDown) return; // nothing may be sent in answer; ending the session releases what is held

        if (s.Device.TryGetCachedIndex(FeatureId.ReprogControlsV4, out var reprog) && msg.FeatureIndex == reprog && msg.Function == 0)
            HandleControls(ParseDivertedControls(msg));
        else if (reprog != 0 && msg.FeatureIndex == reprog && msg.Function == 1)
            RaiseRawXy(ParseRawXy(msg));
        else if (s.Device.TryGetCachedIndex(FeatureId.WirelessDeviceStatus, out var wds) && msg.FeatureIndex == wds)
            HandleWirelessStatus(s, msg);
        else if (s.Device.TryGetCachedIndex(FeatureId.ConfigChange, out var cfg) && msg.FeatureIndex == cfg)
            HandleConfigChange(s, msg);
        else if (HandleBatteryEvent(s, msg)) { }
        else if (!HandleOtherNotification(s, msg))
            LogUnhandled(s, msg);
    }

    /// <summary>
    /// Raised (reader thread, at most once a second) when another program talks to this device: Options+ may just have started, so the
    /// tray looks at once instead of at its next check.
    /// </summary>
    public event EventHandler? OtherProgramSeen;

    private void RaiseOtherProgramSeen()
    {
        long now = _options.Clock();
        if (_standDown || now - _otherSeenAt < 1000) return;
        _otherSeenAt = now;
        try { OtherProgramSeen?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { Debug.WriteLine($"{Name} OtherProgramSeen handler threw: {ex.Message}"); }
    }

    /// <summary>
    /// Undo only what is still ours: a setter reply of another program that comes after our own last write means that program
    /// has the control, so an undo leaves it (0x1B04 fn3 repeats the request in its reply: cid hi, cid lo, flags). Reader thread.
    /// </summary>
    private void NoteOtherProgram(Session s, HidppMessage msg)
    {
        if (!s.Device.TryGetCachedIndex(FeatureId.ReprogControlsV4, out var reprog) || reprog == 0 || msg.FeatureIndex != reprog)
        {
            NoteOtherProgramElsewhere(s, msg);
            return;
        }
        if (msg.Function != 3) return;
        ushort cid = (ushort)((msg.Params[0] << 8) | msg.Params[1]);
        byte flags = msg.Params[2];
        bool changed;
        lock (State)
        {
            // It must have set every bit we set (valid bits 0x02 divert, 0x20 raw XY), or part of ours would be left behind.
            byte need = _desiredRawXy.Contains(cid) ? UndivertRawXyFlags : UndivertFlags;
            if ((flags & need) != need) return;
            changed = (flags & 0x01) != 0 ? _takenByOther.Add(cid) : _takenByOther.Remove(cid);
        }
        if (changed) Log($"another program set control 0x{cid:X4} (flags 0x{flags:X2})");
    }

    /// <summary>
    /// 0x1D4B fn0 (Solaar): p[0] status (1 = reconnection), p[1] request (1 = software reconfiguration needed), p[2] reason
    /// (1 = power switch). A reconnection, or a device asking to be reconfigured, re-applies all volatile state.
    /// </summary>
    public static (bool Reconnected, bool ReconfigureRequested, byte Reason) ParseWirelessStatus(HidppMessage msg)
    {
        var p = msg.Params;
        return (p[0] == 1, p[1] == 1, p[2]);
    }

    private void HandleWirelessStatus(Session s, HidppMessage msg)
    {
        if (msg.Function != 0)
        {
            LogUnhandled(s, msg);
            return;
        }
        var (reconnected, request, reason) = ParseWirelessStatus(msg);
        Log($"wireless status event: reconnected={reconnected} reconfigure={request} reason={reason}");
        if (reconnected || request) QueueReapply(s, "wireless status", echoGuard: false);
    }

    private void HandleConfigChange(Session s, HidppMessage msg)
    {
        if (_logLimiter.Allow(FeatureId.ConfigChange, _options.Clock()))
            Log($"config change event {Convert.ToHexString(msg.Raw.AsSpan(3))}");
        QueueReapply(s, "config change", echoGuard: true);
    }

    private void LogUnhandled(Session s, HidppMessage msg)
    {
        if (msg.IsError) return;
        // Limited per feature index (one index is one feature), so a flood costs one dictionary hit and never a device read.
        if (!_logLimiter.Allow((ushort)(0xFF00 | msg.FeatureIndex), _options.Clock())) return;
        string hex = Convert.ToHexString(msg.Raw.AsSpan(2));
        byte index = msg.FeatureIndex;
        if (s.Device.TryGetFeatureId(index, out var known))
        {
            Log($"unhandled notification feature 0x{known:X4}: {hex}");
            return;
        }
        // The feature id behind an index Slender never looked up comes from IFeatureSet (0x0001 fn1, allowlisted). The read must not
        // block the notification thread, so the line is written when it answers.
        _ = Task.Run(async () =>
        {
            ushort? id = null;
            try
            {
                if (await s.Device.GetFeatureIndexAsync(FeatureId.FeatureSet, _cts.Token).ConfigureAwait(false) != null)
                {
                    var p = (await s.Device.CallAsync(FeatureId.FeatureSet, 1, new byte[] { index }, _cts.Token).ConfigureAwait(false)).Params;
                    id = (ushort)((p[0] << 8) | p[1]);
                }
            }
            catch (Exception ex) when (ex is HidppException or ObjectDisposedException or OperationCanceledException) { }
            Log(id is { } v ? $"unhandled notification feature 0x{v:X4}: {hex}" : $"unhandled notification feature 0x????: {hex}");
        });
    }

    private void Log(string line)
    {
        Debug.WriteLine($"{Name}: {line}");
        try { LogSink?.Invoke($"{Name}: {line}"); }
        catch (Exception ex) { Debug.WriteLine($"{Name} log sink threw: {ex.Message}"); }
    }

    /// <summary>Looks up the indices of the event-only features so their notifications can be told apart (IRoot fn0, allowlisted).</summary>
    private async Task ResolveEventFeaturesAsync(Session s, CancellationToken ct)
    {
        foreach (var id in new[] { FeatureId.WirelessDeviceStatus, FeatureId.ConfigChange, FeatureId.UnifiedBattery, FeatureId.Battery })
        {
            try { await s.Device.GetFeatureIndexAsync(id, ct).ConfigureAwait(false); }
            catch (HidppException) { }
        }
    }

    /// <summary>
    /// Re-applies everything volatile in the background (the notification thread must not block), then raises
    /// <see cref="Reconfigured"/> and, when the device had been marked away, <see cref="ConnectionChanged"/>. One re-apply at a time:
    /// an event arriving while one is queued is folded into it. A config-change event right after an apply is the echo of our own
    /// writes and is ignored, so a device that reports every write cannot make us write forever.
    /// </summary>
    private void QueueReapply(Session s, string reason, bool echoGuard)
    {
        if (echoGuard && _options.Clock() - Volatile.Read(ref _lastApplyEnd) < (long)_options.ConfigChangeEchoWindow.TotalMilliseconds) return;
        if (Interlocked.Exchange(ref _reapplyPending, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (_disposed != 0 || _standDown || !ReferenceEquals(_session, s) || s.Ended != 0) return;
                Interlocked.Exchange(ref _reapplyPending, 0); // an event from here on queues one more pass
                await ApplyAllAsync(s, s.Token).ConfigureAwait(false);
                if (_standDown) return;
                bool wasAway = !_connected;
                _connected = true;
                Log($"re-applied device state ({reason})");
                if (wasAway) RaiseConnection(true);
                RaiseReconfigured();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is HidppException or ObjectDisposedException) { Debug.WriteLine($"{Name} re-apply ({reason}): {ex.Message}"); }
            finally { Interlocked.Exchange(ref _reapplyPending, 0); }
        });
    }

    private void RaiseReconfigured()
    {
        try { Reconfigured?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { Debug.WriteLine($"Reconfigured handler threw: {ex.Message}"); }
    }

    // ---- Easy-Switch channels (read only) -----------------------------------------------------

    private const int MaxHosts = 8;
    private const int MaxNameBytes = 64;

    /// <summary>0x1814 fn0 getHostInfo (Solaar ChangeHost): p[0] host count, p[1] current host.</summary>
    public static (int Count, int Current) ParseChangeHost(ReadOnlySpan<byte> p) => (p[0], p[1]);

    /// <summary>0x1815 fn0 (Solaar get_host_names): p[0] capability flags, p[2] host count, p[3] current host.</summary>
    public static (int Count, int Current) ParseHostsCapabilities(ReadOnlySpan<byte> p) => (p[2], p[3]);

    /// <summary>0x1815 fn1 getHostInfo(host): p[1] status (0 = empty slot), p[2] bus type, p[4] friendly name length.</summary>
    public static (bool Paired, int NameLength) ParseHostInfo(ReadOnlySpan<byte> p) => (p[1] != 0, p[4]);

    /// <summary>
    /// Reads Easy-Switch channels: the current host from 0x1814 fn0 (else 0x1815 fn0), then per host 0x1815 fn1 and, for a paired host
    /// with a name, fn3 [host, offset] chunks (name bytes start at p[2]). Read only. Null when the device has neither feature or a
    /// read failed.
    /// </summary>
    protected async Task<HostsInfo?> ReadHostsAsync(Session s, CancellationToken ct)
    {
        try
        {
            int count = 0, current = -1;
            if (await s.Device.GetFeatureIndexAsync(FeatureId.ChangeHost, ct).ConfigureAwait(false) != null)
                (count, current) = ParseChangeHost((await s.Device.CallAsync(FeatureId.ChangeHost, 0, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false)).Params);
            var entries = new List<HostEntry>();
            if (await s.Device.GetFeatureIndexAsync(FeatureId.HostsInfo, ct).ConfigureAwait(false) != null)
            {
                var (n, cur) = ParseHostsCapabilities((await s.Device.CallAsync(FeatureId.HostsInfo, 0, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false)).Params);
                if (count <= 0) count = n;
                if (current < 0) current = cur;
                for (int host = 0; host < Math.Min(count, MaxHosts); host++)
                {
                    var (paired, nameLength) = ParseHostInfo((await s.Device.CallAsync(FeatureId.HostsInfo, 1, new byte[] { (byte)host }, ct).ConfigureAwait(false)).Params);
                    string? name = null;
                    if (paired && nameLength > 0) name = await ReadHostNameAsync(s, host, nameLength, ct).ConfigureAwait(false);
                    entries.Add(new HostEntry(host, name, paired));
                }
            }
            else
            {
                for (int host = 0; host < Math.Min(count, MaxHosts); host++) entries.Add(new HostEntry(host, null, true));
            }
            if (entries.Count == 0) return null;
            if (current < 0 || current >= entries.Count) current = -1;
            var info = new HostsInfo(current, entries);
            var before = _hosts;
            _hosts = info;
            if (before is null || !before.Equals(info)) RaiseHostsChanged();
            return info;
        }
        catch (HidppException) { return null; }
        catch (ObjectDisposedException) { return null; }
    }

    /// <summary>0x1815 fn3 chunks: request [host, offset], reply p[0-1] echo, p[2..] up to 14 name bytes (NUL ends the name).</summary>
    public static async Task<string?> ReadHostNameChunksAsync(Func<byte[], Task<byte[]>> readChunk, int host, int nameLength)
    {
        var buf = new List<byte>();
        int want = Math.Min(nameLength, MaxNameBytes);
        for (int guard = 0; buf.Count < want && guard < 8; guard++)
        {
            var piece = await readChunk([(byte)host, (byte)buf.Count]).ConfigureAwait(false);
            int take = Math.Min(want - buf.Count, piece.Length - 2);
            if (take <= 0) break;
            int before = buf.Count;
            for (int i = 0; i < take; i++)
            {
                if (piece[2 + i] == 0) { want = buf.Count; break; }
                buf.Add(piece[2 + i]);
            }
            if (buf.Count == before) break;
        }
        return buf.Count == 0 ? null : System.Text.Encoding.UTF8.GetString([.. buf]).Trim();
    }

    private static Task<string?> ReadHostNameAsync(Session s, int host, int nameLength, CancellationToken ct) =>
        ReadHostNameChunksAsync(async req => (await s.Device.CallAsync(FeatureId.HostsInfo, 3, req, ct).ConfigureAwait(false)).Params.ToArray(), host, nameLength);

    private void RaiseHostsChanged()
    {
        try { HostsChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { Debug.WriteLine($"HostsChanged handler threw: {ex.Message}"); }
    }

    /// <summary>0x1B04 fn0 diverted-button event: u16 BE CID pairs, terminated by 0x0000 (all zero = all released).</summary>
    public static HashSet<ushort> ParseDivertedControls(HidppMessage msg)
    {
        var set = new HashSet<ushort>();
        var p = msg.Params;
        for (int i = 0; i + 1 < p.Length; i += 2)
        {
            ushort cid = (ushort)((p[i] << 8) | p[i + 1]);
            if (cid == 0) break;
            set.Add(cid);
        }
        return set;
    }

    /// <summary>0x1B04 event 1 (divertedRawMouseXY): p[0-1] dx int16 BE, p[2-3] dy int16 BE; positive dy = down. Layout per docs/protocol.md.</summary>
    public static RawXyEvent ParseRawXy(HidppMessage msg)
    {
        var p = msg.Params;
        return new RawXyEvent((short)((p[0] << 8) | p[1]), (short)((p[2] << 8) | p[3]));
    }

    private void RaiseRawXy(RawXyEvent e)
    {
        try { DispatchRawXy(e); }
        catch (Exception ex) { Debug.WriteLine($"{Name} raw XY handler threw: {ex.Message}"); }
    }

    /// <summary>Raw XY deltas while a raw-XY-diverted control is held. Default: ignored.</summary>
    protected virtual void DispatchRawXy(RawXyEvent e) { }

    private void HandleControls(HashSet<ushort> now)
    {
        List<ButtonEvent> events = [];
        lock (State)
        {
            foreach (var cid in _held) if (!now.Contains(cid)) events.Add(new ButtonEvent(cid, false));
            foreach (var cid in now) if (!_held.Contains(cid)) events.Add(new ButtonEvent(cid, true));
            _held = now;
        }
        foreach (var e in events) Raise(e);
    }

    private void ReleaseHeldControls()
    {
        ushort[] held;
        lock (State) { held = [.. _held]; _held = []; }
        foreach (var cid in held) Raise(new ButtonEvent(cid, false));
    }

    private void Raise(ButtonEvent e)
    {
        try { DispatchControl(e); }
        catch (Exception ex) { Debug.WriteLine($"{Name} control handler threw: {ex.Message}"); }
    }

    // ---- shutdown -----------------------------------------------------------------------------

    /// <summary>Undiverts everything best-effort (bounded), then stops. Do not call from an event handler.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        var s = _session;
        if (s != null && _connected)
        {
            try
            {
                UndoAsync(s).Wait(_options.DisposeUndivertBudget + TimeSpan.FromMilliseconds(500));
            }
            catch (Exception ex) { Debug.WriteLine($"{Name} dispose undivert: {ex.Message}"); }
        }

        _cts.Cancel();
        if (s != null) EndSession(s);
        try { _runTask?.Wait(TimeSpan.FromSeconds(1)); } catch (Exception) { }
    }
}
