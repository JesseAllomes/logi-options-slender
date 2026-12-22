using Slender.Engine;
using Slender.Engine.Ringer;
using Slender.Hidpp;
using Slender.Tests.Engine;

namespace Slender.Tests.Ringer;

/// <summary>The extension's poll with the headset base as ring source, and a command that was never fetched.</summary>
public class RingAlwaysOnTests
{
    private sealed class Channel : IRingCommandChannel
    {
        public bool Armed;
        public int Arms;
        public List<RingCommand> Offers { get; } = [];
        public bool NewCall;
        public void Arm(bool newCall = false) { Armed = true; Arms++; NewCall = newCall; }
        public void Disarm() => Armed = false;
        public void Offer(RingCommand command) => Offers.Add(command);
        public void Dispose() => Armed = false;
    }

    private sealed record Rig(SlenderEngine Engine, FakeMouse Mouse, FakeHook Hook, Channel Channel, List<RingerSignalSource> Seen) : IDisposable
    {
        public void Dispose() => Engine.Dispose();
        public void Signal(bool start, RingerSignalSource from) => Engine.SignalRing(new RingSignal(start, from));
    }

    private static Rig Make(CallRingSource source, ushort answer = ControlId.Middle, bool haptics = true)
    {
        var mouse = new FakeMouse();
        var hook = new FakeHook();
        var settings = new HapticSettings(Enabled: haptics)
        {
            Ringer = new HapticCue(true, 9, 1, 150, 100, 1, 1500), RingSource = source, RingAnswerButton = answer,
        };
        var engine = new SlenderEngine(mouse, hook, new FakeForeground(), new FakeExcel(), new FakeExecutor(),
            SlenderConfig.Default with { Haptics = settings }, new ListLog(), new InlineQueue(), () => 0, new FakeHoldTimer());
        var channel = new Channel();
        engine.RingChannel = channel; // never the real pipe: an installed Slender may be running
        engine.Start();
        var seen = new List<RingerSignalSource>();
        engine.RingSignalReceived += (_, e) => seen.Add(e.Source);
        return new Rig(engine, mouse, hook, channel, seen);
    }

    [Theory]
    [InlineData(RingerSignalSource.Headset)]
    [InlineData(RingerSignalSource.Notification)]
    public void With_the_base_as_ring_source_the_extension_arms_the_channel_and_nothing_else(RingerSignalSource extension)
    {
        using var r = Make(CallRingSource.Base);
        r.Signal(true, extension);
        Assert.True(r.Channel.Armed);
        Assert.False(r.Engine.Ringing);
        Assert.Empty(r.Mouse.Haptics);
        Assert.Empty(r.Seen);
        Assert.Equal(0, r.Hook.ClickSubscribers); // no ringer was made

        r.Signal(true, RingerSignalSource.Base);
        Assert.True(r.Engine.Ringing);
        Assert.Equal([RingerSignalSource.Base], r.Seen);
        Assert.True(r.Hook.Button(HookButton.Middle, true).Handled);
        Assert.Equal([RingCommand.Answer], r.Channel.Offers);

        r.Signal(false, extension);
        Assert.False(r.Channel.Armed);
    }

    [Fact]
    public void A_dropped_extension_stop_leaves_the_channel_open_while_the_base_rings()
    {
        using var r = Make(CallRingSource.Base);
        r.Signal(true, RingerSignalSource.Base);
        r.Signal(true, RingerSignalSource.Headset);
        r.Signal(true, RingerSignalSource.Notification);
        r.Signal(false, RingerSignalSource.Notification); // the page's other signal still says ringing
        Assert.True(r.Channel.Armed);
        Assert.True(r.Engine.Ringing);
        Assert.True(r.Hook.Button(HookButton.Middle, true).Handled);
        Assert.Equal([RingCommand.Answer], r.Channel.Offers);
        r.Signal(false, RingerSignalSource.Base);
        Assert.False(r.Channel.Armed);
    }

    [Fact]
    public void A_dropped_extension_stop_disarms_when_the_base_never_rang()
    {
        using var r = Make(CallRingSource.Base);
        r.Signal(true, RingerSignalSource.Headset);
        r.Signal(false, RingerSignalSource.Headset);
        Assert.False(r.Channel.Armed);
    }

    [Theory]
    [InlineData((ushort)0, true)]
    [InlineData(ControlId.Middle, false)]
    public void A_dropped_extension_start_does_not_arm_without_a_button_or_a_ring(ushort answer, bool haptics)
    {
        using var r = Make(CallRingSource.Base, answer, haptics);
        r.Signal(true, RingerSignalSource.Headset);
        Assert.Equal(0, r.Channel.Arms);
    }

    [Fact]
    public void With_the_extension_as_ring_source_a_base_signal_is_dropped_whole()
    {
        using var r = Make(CallRingSource.Extension);
        r.Signal(true, RingerSignalSource.Base);
        Assert.Equal(0, r.Channel.Arms);
        Assert.False(r.Engine.Ringing);
        r.Signal(true, RingerSignalSource.Headset);
        r.Signal(false, RingerSignalSource.Base);
        Assert.True(r.Channel.Armed);
        Assert.True(r.Engine.Ringing);
    }

    [Fact]
    public void Nothing_is_armed_after_dispose()
    {
        var r = Make(CallRingSource.Base);
        r.Dispose();
        r.Signal(true, RingerSignalSource.Headset);
        r.Signal(true, RingerSignalSource.Base);
        Assert.Equal(0, r.Channel.Arms);
    }

    [Fact]
    public void With_two_page_signals_only_the_last_stop_disarms()
    {
        using var r = Make(CallRingSource.Base);
        r.Signal(true, RingerSignalSource.Headset);
        r.Signal(true, RingerSignalSource.Notification);
        r.Signal(false, RingerSignalSource.Notification);
        Assert.True(r.Channel.Armed);
        r.Signal(false, RingerSignalSource.Headset);
        Assert.False(r.Channel.Armed);
    }

    [Fact]
    public void A_new_page_call_is_marked_and_the_second_signal_is_not()
    {
        using var r = Make(CallRingSource.Base);
        r.Signal(true, RingerSignalSource.Base);
        Assert.False(r.Channel.NewCall);
        r.Signal(true, RingerSignalSource.Headset);
        Assert.True(r.Channel.NewCall);
        r.Signal(true, RingerSignalSource.Notification);
        Assert.False(r.Channel.NewCall);
    }

    // ---- the pipe: a command nobody fetched ----

    private static string PipeName() => "Slender.Test." + Guid.NewGuid().ToString("N");

    /// <summary>The first real reply: a pipe still closing from the last ring may read "off" for a moment.</summary>
    private static string Reply(string name)
    {
        string reply = RingCommandPipe.Off;
        SpinWait.SpinUntil(() => (reply = RingCommandPipe.Poll(name, 500)) != RingCommandPipe.Off, 3000);
        return reply;
    }

    [Fact]
    public void A_start_after_a_stop_never_serves_the_last_rings_command()
    {
        string name = PipeName();
        using var server = new RingCommandServer(name, graceMs: 150);
        server.Arm();
        Assert.Equal(RingCommandPipe.None, Reply(name));
        server.Offer(RingCommand.Answer);
        server.Disarm();
        server.Arm();
        Assert.Equal(RingCommandPipe.None, Reply(name));
        Assert.False(SpinWait.SpinUntil(() => !server.IsArmed, 400)); // the old grace does not end the new ring
        Assert.Equal(RingCommandPipe.None, Reply(name));
        server.Offer(RingCommand.Reject);
        Assert.Equal(RingCommandPipe.Reject, Reply(name));
    }

    [Fact]
    public void A_press_before_the_pages_call_is_never_handed_to_it()
    {
        string name = PipeName();
        using var server = new RingCommandServer(name);
        server.Arm();
        server.Offer(RingCommand.Answer);
        server.Arm(newCall: true);
        Assert.Equal(RingCommandPipe.None, Reply(name));
        server.Offer(RingCommand.Reject);
        server.Arm();
        Assert.Equal(RingCommandPipe.Reject, Reply(name));
    }

    [Fact]
    public void An_unfetched_command_is_dropped_after_a_short_grace_and_a_second_stop_does_not_extend_it()
    {
        string name = PipeName();
        using var server = new RingCommandServer(name, graceMs: 300);
        server.Arm();
        server.Offer(RingCommand.Answer);
        server.Disarm();
        Assert.True(server.IsArmed);
        server.Disarm();
        server.Offer(RingCommand.Reject); // the ring is over: ignored
        Assert.True(SpinWait.SpinUntil(() => !server.IsArmed, 2000));
        Assert.Equal(RingCommandPipe.Off, RingCommandPipe.Poll(name, 100));
    }

    [Fact]
    public void A_second_start_in_the_same_ring_keeps_the_waiting_command_and_a_fetched_one_never_returns()
    {
        string name = PipeName();
        using var server = new RingCommandServer(name);
        server.Arm();
        server.Offer(RingCommand.Answer);
        server.Arm();
        Assert.Equal(RingCommandPipe.Answer, Reply(name));
        Assert.True(SpinWait.SpinUntil(() => !server.IsArmed, 2000));
        server.Disarm();
        server.Arm();
        Assert.Equal(RingCommandPipe.None, Reply(name));
    }

    [Fact]
    public void A_press_nobody_fetched_in_five_seconds_is_dropped()
    {
        string name = PipeName();
        long now = 0;
        using var server = new RingCommandServer(name, clock: () => now);
        server.Arm();
        server.Offer(RingCommand.Answer);
        now += 5001;
        server.Arm(); // the ring stop was lost: the next call arrives as the same ring
        Assert.Equal(RingCommandPipe.None, Reply(name));
        server.Offer(RingCommand.Reject);
        now += 4999;
        Assert.Equal(RingCommandPipe.Reject, Reply(name));
    }
}
