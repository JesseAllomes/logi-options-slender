namespace Slender.Engine.Ringer;

/// <summary>What started a ring, for the log.</summary>
internal enum RingFrom { Extension, HeadsetBase }

/// <summary>Why a ring ended, for the log. None of them is 0: that means "no ring button took this ring".</summary>
internal enum RingEnd { CallStopped = 1, AnswerButton, RejectButton, MouseClick, Limit, BuzzOff, Closing }

/// <summary>
/// One ringing call on the mouse. A start signal plays the ringer cue, then again every cue length plus its pause, until a stop
/// signal, any mouse button press or <see cref="MaxRingMs"/> (a ring that never got its stop must not buzz forever). Nothing exists while
/// idle: the click watch (the mouse hook's button notice) and both timers are on only between start and end. A second start while
/// ringing changes nothing. All work runs on the engine's work queue. The log gets one line at the start and one at the end of a ring,
/// built from enums and a duration only, so no caller, number or page text can reach it.
/// </summary>
internal sealed class RingerSession : IDisposable
{
    /// <summary>The longest one ring buzzes.</summary>
    public const int MaxRingMs = 90_000;

    private readonly IHoldTimer _timer;
    private readonly IWorkQueue _queue;
    private readonly Func<HapticCue?> _cue;
    private readonly Action<HapticCue> _play;
    private readonly Action _cancelPlay;
    private readonly Action<bool> _watchClicks;
    private readonly ILog _log;
    private readonly Func<bool>? _wantsSound;
    private readonly Action? _startSound, _stopSound;
    private bool _soundOn;            // queue thread only
    private IDisposable? _next, _cap; // queue thread only
    private int _round;               // queue thread only: bumped at every start and end, so stale timers do nothing
    private volatile bool _ringing;
    private int _consumed;            // the RingEnd of the ring button that took this ring, else 0
    private int _open;                // 1 from the start line until the end line
    private long _startedAt;
    private readonly Func<long> _clock;
    private volatile bool _disposed;

    /// <param name="cue">The ringer cue to play now (expanded and clamped), or null when haptics or the ringer are off.</param>
    /// <param name="play">Plays a cue on the mouse.</param>
    /// <param name="cancelPlay">Stops the cue still playing.</param>
    /// <param name="watchClicks">Turns the mouse hook's any-button notice on or off.</param>
    /// <param name="wantsSound">True when a ring sound is chosen: the ring then runs even with the buzz cue off.</param>
    /// <param name="startSound">Starts the looping ring sound at the start of a ring.</param>
    /// <param name="stopSound">Stops it when the ring ends.</param>
    public RingerSession(IHoldTimer timer, IWorkQueue queue, Func<HapticCue?> cue, Action<HapticCue> play, Action cancelPlay, Action<bool> watchClicks, ILog log,
        Func<bool>? wantsSound = null, Action? startSound = null, Action? stopSound = null, Func<long>? clock = null)
    {
        _clock = clock ?? (() => Environment.TickCount64);
        _wantsSound = wantsSound;
        _startSound = startSound;
        _stopSound = stopSound;
        _timer = timer;
        _queue = queue;
        _cue = cue;
        _play = play;
        _cancelPlay = cancelPlay;
        _watchClicks = watchClicks;
        _log = log;
    }

    /// <summary>True from the first start until the ring ends. Read by the engine to drop ordinary buzzes. Any thread.</summary>
    public bool IsRinging => _ringing;

    /// <summary>A ring signal arrived (any thread, returns at once).</summary>
    public void Signal(bool start, RingFrom from = RingFrom.Extension, RingEnd reason = RingEnd.CallStopped) =>
        Post(() => { if (start) Begin(from); else End(reason); });

    /// <summary>
    /// A ring button (answer or reject) was pressed: true for the first press of this ring, which ends it. False when nothing rings or
    /// a press already took it. Any thread, returns at once.
    /// </summary>
    public bool TryConsume(RingCommand command = RingCommand.Answer)
    {
        var reason = command == RingCommand.Answer ? RingEnd.AnswerButton : RingEnd.RejectButton;
        if (!_ringing || Interlocked.CompareExchange(ref _consumed, (int)reason, 0) != 0) return false;
        Post(() => End(reason));
        return true;
    }

    /// <summary>A mouse button went down (the hook thread; only called while the click watch is on).</summary>
    public void OnClick() => Post(() => End(RingEnd.MouseClick));

    private void Post(Action work)
    {
        if (_disposed) return;
        try { _queue.Post(() => { if (!_disposed) Safe(work); }); }
        catch (Exception ex) { try { _log.Error("ringer could not be queued", ex); } catch { } }
    }

    private void Safe(Action work)
    {
        try { work(); }
        catch (Exception ex) { try { _log.Error("ringer failed", ex); } catch { } }
    }

    private void Begin(RingFrom from)
    {
        if (_ringing) return;
        var cue = _cue();
        bool sound = _wantsSound?.Invoke() == true;
        if (cue is null && !sound) return;
        Volatile.Write(ref _consumed, 0);
        _ringing = true;
        _startedAt = _clock();
        Volatile.Write(ref _open, 1);
        Line(from == RingFrom.HeadsetBase ? "ring started (headset base)" : "ring started (extension)");
        int round = ++_round;
        _watchClicks(true);
        _cap = _timer.Schedule(MaxRingMs, () => PostIfCurrent(round, () => End(RingEnd.Limit)));
        if (sound)
        {
            _soundOn = true;
            Sound(_startSound);
        }

        if (cue is { } first) Ring(round, first);
    }

    private void Sound(Action? action)
    {
        try { action?.Invoke(); }
        catch (Exception ex) { try { _log.Error("ring sound failed", ex); } catch { } }
    }

    private void Ring(int round, HapticCue cue)
    {
        _play(cue);
        int period = Math.Max(cue.TotalMs + cue.RepeatGapMs, HapticCue.RepeatGapMin);
        _next = _timer.Schedule(period, () => PostIfCurrent(round, () =>
        {
            _next?.Dispose();
            _next = null;
            // The cue may have changed in Settings during the ring; the next round plays the new one (null: buzz switched off; the ring ends unless its sound plays on).
            if (_cue() is { } now) Ring(round, now); else if (!_soundOn) End(RingEnd.BuzzOff);
        }));
    }

    private void PostIfCurrent(int round, Action work) => Post(() => { if (_ringing && round == _round) work(); });

    private void End(RingEnd reason)
    {
        if (!_ringing) return;
        // A ring button pressed before this end was queued or run wins: the press came first.
        int taken = Volatile.Read(ref _consumed);
        LogEnd(taken != 0 ? (RingEnd)taken : reason);
        _ringing = false;
        _round++;
        _next?.Dispose();
        _cap?.Dispose();
        _next = _cap = null;
        _watchClicks(false);
        _cancelPlay();
        StopSound();
    }

    private void LogEnd(RingEnd reason)
    {
        if (Interlocked.Exchange(ref _open, 0) == 0) return;
        string why = reason switch
        {
            RingEnd.CallStopped => "call stopped",
            RingEnd.AnswerButton => "answer button",
            RingEnd.RejectButton => "reject button",
            RingEnd.MouseClick => "mouse click",
            RingEnd.Limit => "90 s limit",
            RingEnd.BuzzOff => "buzz switched off",
            _ => "Slender closing",
        };
        Line($"ring ended after {(_clock() - _startedAt) / 1000} s ({why})");
    }

    private void Line(string line)
    {
        try { _log.Info(line); }
        catch { } // a log that cannot write must not stop the ring
    }

    private void StopSound()
    {
        if (!_soundOn) return;
        _soundOn = false;
        Sound(_stopSound);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        LogEnd(Volatile.Read(ref _consumed) is int taken and not 0 ? (RingEnd)taken : RingEnd.Closing);
        _ringing = false;
        _next?.Dispose();
        _cap?.Dispose();
        try { _watchClicks(false); } catch { }
        StopSound();
    }
}
