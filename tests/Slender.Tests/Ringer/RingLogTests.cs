using Slender.Engine;
using Slender.Engine.Ringer;
using Slender.Hidpp;
using Slender.Tests.Engine;

namespace Slender.Tests.Ringer;

/// <summary>One log line when a ring starts and one when it ends, whatever ends it.</summary>
public class RingLogTests
{
    private sealed class Log : ILog
    {
        public List<string> Lines { get; } = [];
        public void Info(string message) => Lines.Add(message);
        public void Error(string message, Exception? ex = null) => Lines.Add(message);
    }

    private sealed class Timer : IHoldTimer
    {
        private sealed class Handle : IDisposable { public void Dispose() { } }
        public Dictionary<int, Action> Fire { get; } = [];
        public IDisposable Schedule(int delayMs, Action fire)
        {
            Fire[delayMs] = fire;
            return new Handle();
        }
    }

    private sealed class Rig
    {
        public Log Log { get; } = new();
        public Timer Timer { get; } = new();
        public long Now = 1000;
        public HapticCue? Cue = new HapticCue(true, 14, 2, 250, 100, 1, 1500);
        public RingerSession Session { get; }

        public Rig() => Session = new RingerSession(Timer, new InlineQueue(), () => Cue, _ => { }, () => { }, _ => { }, Log, clock: () => Now);

        public int RoundMs => Cue!.TotalMs + Cue.RepeatGapMs;
    }

    [Theory]
    [InlineData("call stopped")]
    [InlineData("answer button")]
    [InlineData("reject button")]
    [InlineData("mouse click")]
    [InlineData("90 s limit")]
    [InlineData("buzz switched off")]
    [InlineData("Slender closing")]
    public void A_ring_logs_one_start_line_and_one_end_line(string why)
    {
        var r = new Rig();
        r.Session.Signal(true, RingFrom.HeadsetBase);
        r.Session.Signal(true, RingFrom.Extension); // already ringing
        int round = r.RoundMs;
        r.Now += 12_900;
        switch (why)
        {
            case "call stopped": r.Session.Signal(false); break;
            case "answer button": Assert.True(r.Session.TryConsume(RingCommand.Answer)); break;
            case "reject button": Assert.True(r.Session.TryConsume(RingCommand.Reject)); break;
            case "mouse click": r.Session.OnClick(); break;
            case "90 s limit": r.Timer.Fire[RingerSession.MaxRingMs](); break;
            case "buzz switched off": r.Cue = null; r.Timer.Fire[round](); break;
            default: r.Session.Dispose(); break;
        }

        r.Session.Signal(false); // a later stop or click adds nothing
        r.Session.OnClick();
        r.Session.Dispose();
        Assert.Equal(["ring started (headset base)", $"ring ended after 12 s ({why})"], r.Log.Lines);
    }

    private sealed class HeldQueue : IWorkQueue
    {
        public Queue<Action> Work { get; } = new();
        public void Post(Action work) => Work.Enqueue(work);
        public void Drain() { while (Work.Count > 0) Work.Dequeue()(); }
        public void Dispose() { }
    }

    [Fact]
    public void A_button_press_wins_over_a_stop_already_queued()
    {
        var log = new Log();
        var queue = new HeldQueue();
        var session = new RingerSession(new Timer(), queue, () => new HapticCue(true, 14), _ => { }, () => { }, _ => { }, log, clock: () => 0);
        session.Signal(true);
        queue.Drain();
        session.Signal(false); // queued, not run yet
        Assert.True(session.TryConsume(RingCommand.Answer));
        queue.Drain();
        Assert.Equal(["ring started (extension)", "ring ended after 0 s (answer button)"], log.Lines);
    }

    [Fact]
    public void A_start_that_rings_nothing_and_a_stop_with_no_ring_log_nothing()
    {
        var r = new Rig { Cue = null };
        r.Session.Signal(true);
        r.Session.Signal(false);
        r.Session.OnClick();
        r.Session.Dispose();
        Assert.Empty(r.Log.Lines);
    }

    [Fact]
    public void The_engine_names_the_source_and_the_button_that_ended_the_ring()
    {
        var log = new Log();
        long now = 0;
        var hook = new FakeHook();
        var haptics = new HapticSettings { Ringer = new HapticCue(true, 9, 1, 150, 100, 1, 1500), RingRejectButton = ControlId.Middle };
        using var engine = new SlenderEngine(new FakeMouse(), hook, new FakeForeground(), new FakeExcel(), new FakeExecutor(),
            SlenderConfig.Default with { Haptics = haptics }, log, new InlineQueue(), () => now, new FakeHoldTimer());
        engine.RingChannel = new NoChannel(); // never the real pipe
        engine.Start();
        log.Lines.Clear();

        engine.SignalRing(new RingSignal(true, RingerSignalSource.Notification));
        now = 3000;
        hook.Button(HookButton.Middle, true);
        engine.SignalRing(new RingSignal(false, RingerSignalSource.Notification));

        Assert.Equal(["ring started (extension)", "ring ended after 3 s (reject button)"], log.Lines.Where(l => l.StartsWith("ring ", StringComparison.Ordinal)));
    }

    private sealed class NoChannel : IRingCommandChannel
    {
        public void Arm(bool newCall = false) { }
        public void Disarm() { }
        public void Offer(RingCommand command) { }
        public void Dispose() { }
    }
}
