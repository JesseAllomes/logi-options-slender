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
}
