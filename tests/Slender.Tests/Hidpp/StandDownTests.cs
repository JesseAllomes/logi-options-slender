using Slender.Hidpp;

namespace Slender.Tests.Hidpp;

public class StandDownTests
{
    private const byte Dpi = 12;

    private static LogiMouseOptions NoEchoGuard()
    {
        var o = Wait.FastOptions();
        return new LogiMouseOptions
        {
            RequestTimeout = o.RequestTimeout, MaxRetries = o.MaxRetries, RetryDelayBase = o.RetryDelayBase, ReadPollMs = o.ReadPollMs,
            ProbeTimeout = o.ProbeTimeout, BackoffInitial = o.BackoffInitial, BackoffMax = o.BackoffMax,
            HeartbeatInterval = o.HeartbeatInterval, AsleepReconnectAfter = o.AsleepReconnectAfter,
            DisposeUndivertBudget = o.DisposeUndivertBudget, ConfigChangeEchoWindow = TimeSpan.Zero,
        };
    }

    private static FakeDevice Device()
    {
        var d = new FakeDevice();
        d.Features[FeatureId.WirelessDeviceStatus] = 13;
        d.Features[FeatureId.ConfigChange] = 14;
        d.Handlers[(FakeDevice.Reprog, 3)] = p => p;
        d.Handlers[(FakeDevice.Thumb, 1)] = _ => [0, 0, 0];
        d.Handlers[(FakeDevice.Thumb, 2)] = p => p;
        d.Features[FeatureId.AdjustableDpi] = Dpi;
        d.Handlers[(Dpi, 2)] = _ => [0, 0x03, 0xE8];
        d.Handlers[(Dpi, 3)] = p => p;
        return d;
    }

    private static int Diverts(FakeTransport t, ushort cid, bool on) => t.Writes.Count(w => w[2] == FakeDevice.Reprog && w[3] >> 4 == 3
        && w[4] == (byte)(cid >> 8) && w[5] == (byte)cid && (w[6] & 0x01) == (on ? 1 : 0));

    private static int ThumbDiverts(FakeTransport t, byte on) => t.Writes.Count(w => w[2] == FakeDevice.Thumb && w[3] >> 4 == 2 && w[4] == on);

    private static async Task<(LogiMouse Mouse, FakeTransport First, FakeTransport Second, FakeFactory Factory)> ConnectedAsync()
    {
        var dev = Device();
        var first = dev.NewTransport();
        var second = dev.NewTransport();
        var f = new FakeFactory();
        f.Enqueue(first);
        f.Enqueue(second);
        f.Enqueue(dev.NewTransport());
        var mouse = new LogiMouse(f, NoEchoGuard());
        await mouse.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => mouse.IsConnected);
        await mouse.SetDivertedControlsAsync([ControlId.Gesture], CancellationToken.None);
        await mouse.SetThumbWheelDivertedAsync(true, CancellationToken.None);
        return (mouse, first, second, f);
    }

    [Fact]
    public async Task StandDown_undoes_diverts_closes_and_stays_silent_until_TakeBack()
    {
        var (mouse, first, second, f) = await ConnectedAsync();
        using var _ = mouse;
        ILogiMouse api = mouse; // the base methods must bind, not the interface's do-nothing defaults
        int offBefore = Diverts(first, ControlId.Gesture, on: false); // the connect resets what it does not want
        int thumbOffBefore = ThumbDiverts(first, 0);
        int onBefore = Diverts(first, ControlId.Gesture, on: true);
        var answer = first.OnWrite!;
        first.OnWrite = w =>
        {
            bool thumbUndo = w[2] == FakeDevice.Thumb && w[3] >> 4 == 2 && w[4] == 0;
            // A config change arriving mid-undo, with the handle still open.
            return thumbUndo ? [.. answer(w), FakeDevice.Frame(0xFF, 14, 0, 0, 1)] : answer(w);
        };
        api.StandDown();
        api.StandDown();
        await Wait.UntilAsync(() => first.Disposed && !mouse.IsConnected);
        Assert.Equal(offBefore + 1, Diverts(first, ControlId.Gesture, on: false));
        Assert.Equal(thumbOffBefore + 1, ThumbDiverts(first, 0));
        int writes = first.Writes.Count;

        Assert.Equal(onBefore, Diverts(first, ControlId.Gesture, on: true));
        await mouse.SetDivertedControlsAsync([ControlId.Gesture], CancellationToken.None);
        await mouse.SetDpiAsync(1600, CancellationToken.None);
        mouse.Wake();
        await Task.Delay(150);
        Assert.Equal(writes, first.Writes.Count);
        Assert.Empty(second.Writes);
        Assert.Equal(1, f.OpenCalls);

        api.TakeBack();
        api.TakeBack();
        await Wait.UntilAsync(() => mouse.IsConnected);
        Assert.Equal(2, f.OpenCalls);
        Assert.Equal(1, Diverts(second, ControlId.Gesture, on: true));
        Assert.Equal(1, ThumbDiverts(second, 1));
        Assert.Single(second.Writes, w => w[2] == Dpi && w[3] >> 4 == 3); // asked for while away
    }

    [Fact]
    public async Task StandDown_before_start_holds_the_loop()
    {
        var f = new FakeFactory();
        using var mouse = new LogiMouse(f, Wait.FastOptions());
        mouse.StandDown();
        await mouse.StartAsync(CancellationToken.None);
        mouse.Wake();
        await Task.Delay(150);
        Assert.Equal(0, f.OpenCalls);
        mouse.TakeBack();
        await Wait.UntilAsync(() => f.OpenCalls >= 1);
    }

    [Fact]
    public async Task StandDown_during_a_connect_undoes_what_was_written_and_nothing_more()
    {
        var dev = Device();
        var t = dev.NewTransport();
        var f = new FakeFactory();
        f.Enqueue(t);
        using var mouse = new LogiMouse(f, Wait.FastOptions());
        dev.Handlers[(FakeDevice.Reprog, 3)] = p =>
        {
            if ((p[2] & 0x01) == 0) return p;
            mouse.StandDown(); // mid-apply, with the divert on the wire and unanswered
            return null;
        };
        await mouse.SetDivertedControlsAsync([ControlId.Gesture], CancellationToken.None);
        await mouse.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => t.Disposed);
        Assert.True(Diverts(t, ControlId.Gesture, on: false) >= 1);
        var last = t.Writes[^1];
        Assert.False(last[2] == FakeDevice.Reprog && last[3] >> 4 == 3 && (last[6] & 0x01) == 1);
        Assert.False(mouse.IsConnected);
    }

    [Fact]
    public async Task A_thumb_wheel_divert_cut_off_mid_write_is_undone()
    {
        var dev = Device();
        var t = dev.NewTransport();
        var f = new FakeFactory();
        f.Enqueue(t);
        using var mouse = new LogiMouse(f, Wait.FastOptions());
        var answered = dev.Handlers[(FakeDevice.Thumb, 2)];
        int off = 0;
        dev.Handlers[(FakeDevice.Thumb, 2)] = p =>
        {
            if (p[0] == 0) { Interlocked.Increment(ref off); return answered(p); }
            mouse.StandDown(); // the divert is on the wire and unanswered
            return null;
        };
        await mouse.SetThumbWheelDivertedAsync(true, CancellationToken.None);
        await mouse.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => t.Disposed);
        Assert.True(Volatile.Read(ref off) >= 1);
    }

    [Fact]
    public async Task Quick_toggles_end_stood_down_and_a_TakeBack_is_not_lost()
    {
        var (mouse, first, second, f) = await ConnectedAsync();
        using var _ = mouse;
        mouse.StandDown();
        mouse.TakeBack(); // before the loop has reached its wait
        await Wait.UntilAsync(() => f.OpenCalls == 2 && mouse.IsConnected);
        mouse.StandDown();
        mouse.TakeBack();
        mouse.StandDown();
        await Wait.UntilAsync(() => first.Disposed && second.Disposed && !mouse.IsConnected);
        await Task.Delay(150);
        Assert.False(mouse.IsConnected);
        mouse.TakeBack();
        await Wait.UntilAsync(() => mouse.IsConnected);
    }

    [Fact]
    public async Task Dispose_while_standing_down_returns_promptly()
    {
        var (mouse, first, _, _) = await ConnectedAsync();
        mouse.StandDown();
        await Wait.UntilAsync(() => first.Disposed);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        mouse.Dispose();
        Assert.True(sw.ElapsedMilliseconds < 500, $"{sw.ElapsedMilliseconds} ms");
        mouse.StandDown();
        mouse.TakeBack();
    }

    [Fact]
    public async Task A_stand_down_in_the_middle_of_a_re_apply_undoes_every_divert()
    {
        var dev = Device();
        var t = dev.NewTransport();
        var f = new FakeFactory();
        f.Enqueue(t);
        using var mouse = new LogiMouse(f, NoEchoGuard());
        await mouse.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => mouse.IsConnected);
        await mouse.SetDivertedControlsAsync([ControlId.Gesture, ControlId.ModeShift], CancellationToken.None);
        await mouse.SetThumbWheelDivertedAsync(true, CancellationToken.None);
        dev.Handlers[(FakeDevice.Reprog, 3)] = p =>
        {
            if ((p[2] & 0x01) == 0) return p;
            mouse.StandDown(); // the first re-divert is on the wire and unanswered
            return null;
        };
        int before = t.Writes.Count;

        t.Inject(FakeDevice.Frame(0xFF, 14, 0, 0, 1)); // config change
        await Wait.UntilAsync(() => t.Disposed);

        var after = t.Writes.Skip(before).ToList();
        foreach (var cid in new[] { ControlId.Gesture, ControlId.ModeShift })
            Assert.Contains(after, w => w[2] == FakeDevice.Reprog && w[3] >> 4 == 3 && w[4] == (byte)(cid >> 8) && w[5] == (byte)cid && (w[6] & 0x01) == 0);
        Assert.Contains(after, w => w[2] == FakeDevice.Thumb && w[3] >> 4 == 2 && w[4] == 0);
    }

    [Fact]
    public async Task Replies_to_another_program_are_never_events()
    {
        var (mouse, first, _, _) = await ConnectedAsync();
        using var _ = mouse;
        var battery = new List<int>();
        int wheel = 0;
        mouse.BatteryChanged += (_, e) => { lock (battery) battery.Add(e.Percent); };
        mouse.ThumbWheelMoved += (_, _) => Interlocked.Increment(ref wheel);
        int before = first.Writes.Count;

        first.Inject(FakeDevice.Frame(0xFF, 14, 2, 0x0E, 1));                             // config change, fn2
        first.Inject(FakeDevice.Frame(0xFF, 14, 0, 0x0E, 1));                             // config change, fn0
        first.Inject(FakeDevice.Frame(0xFF, FakeDevice.Thumb, 0, 0x0E, 0, 20, 0, 120, 0, 3)); // wheel getInfo
        first.Inject(FakeDevice.Frame(0xFF, FakeDevice.Battery, 0, 0x0E, 15, 3, 0));      // battery capabilities
        first.Inject(FakeDevice.Frame(0xFF, FakeDevice.Battery, 0, 0, 60, 0, 0));         // marker: a real event
        await Wait.UntilAsync(() => { lock (battery) return battery.Contains(60); });
        await Task.Delay(150);

        lock (battery) Assert.Equal(60, Assert.Single(battery));
        Assert.Equal(0, Volatile.Read(ref wheel));
        Assert.DoesNotContain(first.Writes.Skip(before), w => w[2] != 0); // index 0 = the heartbeat ping
    }

    /// <summary>Returns once the reader has handled everything injected so far.</summary>
    private static async Task HandledAsync(LogiMouse mouse, FakeTransport t)
    {
        int seen = 0;
        EventHandler<BatteryStatus> marker = (_, _) => Interlocked.Increment(ref seen);
        mouse.BatteryChanged += marker;
        t.Inject(FakeDevice.Frame(0xFF, FakeDevice.Battery, 0, 0, 60, 0, 0));
        await Wait.UntilAsync(() => Volatile.Read(ref seen) >= 1);
        mouse.BatteryChanged -= marker;
    }

    /// <summary>Stands down and returns what was written from then on.</summary>
    private static async Task<List<byte[]>> LetGoAsync(LogiMouse mouse, FakeTransport t)
    {
        int before = t.Writes.Count;
        mouse.StandDown();
        await Wait.UntilAsync(() => t.Disposed);
        return [.. t.Writes.Skip(before)];
    }

    private static int GestureUndiverts(List<byte[]> writes) => writes.Count(w => w[2] == FakeDevice.Reprog && w[3] >> 4 == 3
        && w[4] == (byte)(ControlId.Gesture >> 8) && w[5] == unchecked((byte)ControlId.Gesture) && (w[6] & 0x01) == 0);

    private static bool IsThumbWrite(byte[] w) => w[2] == FakeDevice.Thumb && w[3] >> 4 == 2;

    private static void InjectTakenByOther(FakeTransport t)
    {
        t.Inject(FakeDevice.Frame(0xFF, FakeDevice.Reprog, 3, 0x0E, 0x00, 0xC3, 0x03, 0, 0));
        t.Inject(FakeDevice.Frame(0xFF, FakeDevice.Thumb, 2, 0x0E, 1, 0, 0));
    }

    [Fact]
    public async Task A_let_go_leaves_what_another_program_has_set()
    {
        var (mouse, first, _, _) = await ConnectedAsync();
        using var _ = mouse;
        InjectTakenByOther(first);
        await HandledAsync(mouse, first);

        var writes = await LetGoAsync(mouse, first);

        Assert.Equal(0, GestureUndiverts(writes));
        Assert.DoesNotContain(writes, IsThumbWrite);
    }

    [Theory]
    [InlineData(0x02, false)]
    [InlineData(0x03, true)]
    public async Task A_let_go_undoes_what_another_program_only_set_native_or_half(int flags, bool rawXy)
    {
        var (mouse, first, _, _) = await ConnectedAsync();
        using var _ = mouse;
        if (rawXy) await mouse.SetDivertedControlsAsync([ControlId.Gesture], [ControlId.Gesture], CancellationToken.None);
        first.Inject(FakeDevice.Frame(0xFF, FakeDevice.Reprog, 3, 0x0E, 0x00, 0xC3, (byte)flags, 0, 0));
        await HandledAsync(mouse, first);

        var writes = await LetGoAsync(mouse, first);

        Assert.Equal(1, GestureUndiverts(writes));
    }

    [Fact]
    public async Task A_control_we_took_again_is_ours_to_undo()
    {
        var (mouse, first, _, _) = await ConnectedAsync();
        using var _ = mouse;
        InjectTakenByOther(first);
        await HandledAsync(mouse, first);
        int gestureOn = Diverts(first, ControlId.Gesture, on: true);
        int thumbOn = ThumbDiverts(first, 1);
        first.Inject(FakeDevice.Frame(0xFF, 14, 0, 0, 1)); // a real config change: we take both again
        await Wait.UntilAsync(() => Diverts(first, ControlId.Gesture, on: true) > gestureOn && ThumbDiverts(first, 1) > thumbOn);

        var writes = await LetGoAsync(mouse, first);

        Assert.Equal(1, GestureUndiverts(writes));
        Assert.Contains(writes, w => IsThumbWrite(w) && w[4] == 0);
    }

    [Fact]
    public async Task An_app_switch_leaves_what_another_program_has_set_until_we_take_it_all_back()
    {
        var (mouse, first, second, _) = await ConnectedAsync();
        using var _ = mouse;
        InjectTakenByOther(first);
        first.Inject(FakeDevice.Frame(0xFF, FakeDevice.Reprog, 3, 0x0E, 0x00, 0xC4, 0x03, 0, 0)); // mode shift, not ours so far
        await HandledAsync(mouse, first);
        int count = first.Writes.Count;

        await mouse.SetDivertedControlsAsync([ControlId.ModeShift], CancellationToken.None); // an app that uses other buttons
        Assert.True(await mouse.TrySetThumbWheelDivertedAsync(false, CancellationToken.None));
        Assert.True(await mouse.TrySetThumbWheelDivertedAsync(true, CancellationToken.None));
        Assert.DoesNotContain(first.Writes.Skip(count), w => IsThumbWrite(w) || (w[2] == FakeDevice.Reprog && w[3] >> 4 == 3));
        await LetGoAsync(mouse, first);

        mouse.TakeBack();
        await Wait.UntilAsync(() => mouse.IsConnected);
        Assert.Equal(1, Diverts(second, ControlId.ModeShift, on: true));
        Assert.Equal(1, ThumbDiverts(second, 1));
        await mouse.SetDivertedControlsAsync([ControlId.Gesture], CancellationToken.None); // the marks are gone: both are ours again
        Assert.Equal(1, Diverts(second, ControlId.Gesture, on: true));
        Assert.Equal(1, Diverts(second, ControlId.ModeShift, on: false));
    }

    [Fact]
    public async Task Another_program_is_reported_once_a_second_at_most_and_never_for_events_or_our_own_replies()
    {
        var (mouse, first, _, _) = await ConnectedAsync();
        using var _ = mouse;
        int seen = 0;
        mouse.OtherProgramSeen += (_, _) => Interlocked.Increment(ref seen);
        first.Inject(FakeDevice.Frame(0xFF, FakeDevice.Reprog, 2, HidppChannel.DefaultSwId, 0));
        await HandledAsync(mouse, first);
        Assert.Equal(0, Volatile.Read(ref seen));

        for (int i = 0; i < 5; i++) first.Inject(FakeDevice.Frame(0xFF, FakeDevice.Thumb, 1, 0x0E, 0)); // any reply counts, a read too
        await HandledAsync(mouse, first);
        Assert.InRange(Volatile.Read(ref seen), 1, 2); // 2 only when the PC stalls for a second in between
    }

    /// <summary>Connected, nothing diverted: the wheel is native.</summary>
    private static async Task<(LogiMouse Mouse, FakeDevice Device, FakeTransport Transport)> NativeWheelAsync()
    {
        var dev = Device();
        var t = dev.NewTransport();
        var f = new FakeFactory();
        f.Enqueue(t);
        var mouse = new LogiMouse(f, NoEchoGuard());
        await mouse.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => mouse.IsConnected);
        return (mouse, dev, t);
    }

    [Fact]
    public async Task A_runtime_wheel_divert_whose_replies_are_lost_is_undone()
    {
        var (mouse, dev, t) = await NativeWheelAsync();
        using var _ = mouse;
        dev.Handlers[(FakeDevice.Thumb, 2)] = p => p[0] == 1 ? null : p; // applied, but the reply never arrives
        Assert.False(await mouse.TrySetThumbWheelDivertedAsync(true, CancellationToken.None));

        var writes = await LetGoAsync(mouse, t);

        Assert.Contains(writes, w => IsThumbWrite(w) && w[4] == 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_silent_mouse_still_gets_every_undivert(bool dispose)
    {
        var (mouse, dev, t) = await NativeWheelAsync();
        using var _ = mouse;
        await mouse.SetDivertedControlsAsync([ControlId.Gesture, ControlId.ModeShift], CancellationToken.None);
        Assert.True(await mouse.TrySetThumbWheelDivertedAsync(true, CancellationToken.None));
        dev.Handlers[(FakeDevice.Reprog, 3)] = _ => null;
        dev.Handlers[(FakeDevice.Thumb, 1)] = _ => null;
        dev.Handlers[(FakeDevice.Thumb, 2)] = _ => null;
        int before = t.Writes.Count;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (dispose) mouse.Dispose();
        else mouse.StandDown();
        await Wait.UntilAsync(() => t.Disposed);
        sw.Stop();

        var writes = t.Writes.Skip(before).ToList();
        foreach (var cid in new[] { ControlId.Gesture, ControlId.ModeShift })
            Assert.Contains(writes, w => w[2] == FakeDevice.Reprog && w[3] >> 4 == 3 && w[4] == (byte)(cid >> 8) && w[5] == (byte)cid && (w[6] & 0x01) == 0);
        Assert.Contains(writes, w => IsThumbWrite(w) && w[4] == 0);
        var limit = NoEchoGuard().DisposeUndivertBudget + TimeSpan.FromSeconds(1);
        Assert.True(sw.Elapsed < limit, $"{sw.ElapsedMilliseconds} ms");
    }
}
