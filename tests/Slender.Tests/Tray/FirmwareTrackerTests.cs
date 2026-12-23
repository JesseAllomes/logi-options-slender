using System.Collections.Concurrent;
using Slender.Engine;
using Slender.Engine.Firmware;
using Slender.Tray;

namespace Slender.Tests.Tray;

public sealed class FirmwareTrackerTests : IDisposable
{
    private const string Old = "RBM 27.01.0016", New = "RBM 27.03.0019";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "slender-tests", Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<Action> _ui = new();
    private DateTimeOffset _now = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);
    private Func<Task<string?>> _answer = () => Task.FromResult<string?>(Old);
    private int _reads, _changes;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private FirmwareTracker Create(FirmwareHistoryStore? history = null) => new("mx-master-4",
        _ => { _reads++; return _answer(); }, history ?? new FirmwareHistoryStore(_dir), _ui.Enqueue, () => _changes++,
        NullLog.Instance, () => _now);

    /// <summary>Waits for the work off the UI thread, then runs what it posted, as the message loop would.</summary>
    private async Task Settle(FirmwareTracker t)
    {
        do
        {
            await t.Running;
            while (_ui.TryDequeue(out var action)) action();
        }
        while (!t.Running.IsCompleted || !_ui.IsEmpty);
    }

    [Fact]
    public async Task The_read_time_is_taken_before_the_read_and_moves_on_a_second_connect_with_the_same_version()
    {
        var t = Create();
        var start = _now;
        _answer = () => { _now = start.AddSeconds(5); return Task.FromResult<string?>(Old); };
        t.Connected(default);
        await Settle(t);
        Assert.Equal(new FirmwareInfo(Old, start, start, null), t.Info); // first version: no change date to speak of

        t.Disconnected();
        Assert.Equal(start, t.Info!.ReadAt);
        _now = start.AddHours(1);
        _answer = () => Task.FromResult<string?>(Old);
        t.Connected(default);
        await Settle(t);
        Assert.Equal(new FirmwareInfo(Old, start.AddHours(1), start, null), t.Info);
        Assert.Equal(2, _changes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_read_is_tried_again_on_the_next_tick_until_one_works(bool throws)
    {
        var t = Create();
        _answer = () => throws ? throw new InvalidOperationException() : Task.FromResult<string?>(null);
        t.Connected(default);
        await Settle(t);
        t.Retry(default);
        await Settle(t);
        Assert.Null(t.Info);
        Assert.Equal(2, _reads);

        _answer = () => Task.FromResult<string?>(Old);
        t.Retry(default);
        await Settle(t);
        t.Retry(default);
        await Settle(t);
        Assert.Equal(Old, t.Info!.Version);
        Assert.Equal(3, _reads);
    }

    [Fact]
    public async Task A_cancelled_read_publishes_nothing_and_can_be_tried_again()
    {
        var t = Create();
        _answer = () => throw new OperationCanceledException();
        t.Connected(default);
        await Settle(t);
        Assert.Null(t.Info);
        Assert.Equal(0, _changes);
        _answer = () => Task.FromResult<string?>(Old);
        t.Retry(default);
        await Settle(t);
        Assert.Equal(Old, t.Info!.Version);
    }

    [Fact]
    public async Task No_retry_while_disconnected()
    {
        var t = Create();
        _answer = () => Task.FromResult<string?>(null);
        t.Connected(default);
        await Settle(t);
        t.Disconnected();
        t.Retry(default);
        await Settle(t);
        Assert.Equal(1, _reads);
    }

    [Fact]
    public async Task A_reconnect_during_a_read_reads_once_more_afterwards_and_never_two_at_once()
    {
        var first = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = Create();
        _answer = () => first.Task;
        t.Connected(default);
        t.Disconnected();
        t.Connected(default);
        t.Retry(default);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _reads) > 0, TimeSpan.FromSeconds(10)));
        await Task.Delay(50); // time for a second read to start, were one let through
        Assert.Equal(1, Volatile.Read(ref _reads));
        _answer = () => Task.FromResult<string?>(New);
        first.SetResult(Old);
        await Settle(t);
        Assert.Equal(2, _reads);
        Assert.Equal((New, Old), (t.Info!.Version, t.Info.Previous));
    }

    [Fact]
    public async Task Once_let_go_an_earlier_reading_has_no_read_time_until_the_device_is_back_and_read_again()
    {
        var start = _now;
        var t = Create();
        t.Connected(default);
        await Settle(t);
        t.LetGo(true);
        t.LetGo(true);
        Assert.Equal(new FirmwareInfo(Old, null, start, null), t.Info);
        Assert.Equal(2, _changes); // the read and the first let-go

        t.Disconnected();
        t.LetGo(false);
        Assert.Null(t.Info!.ReadAt);
        _now = start.AddMinutes(20);
        _answer = () => Task.FromResult<string?>(New);
        t.Connected(default);
        await Settle(t);
        Assert.Equal(new FirmwareInfo(New, _now, _now, Old), t.Info);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_read_under_way_while_Slender_lets_go_gives_no_read_time(bool backAlready)
    {
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = () => answer.Task;
        var t = Create();
        t.Connected(default);
        t.LetGo(true);
        if (backAlready) t.LetGo(false);
        answer.SetResult(Old);
        await Settle(t);
        Assert.Equal((Old, null), (t.Info!.Version, t.Info.ReadAt));
    }

    [Fact]
    public async Task At_start_the_history_is_shown_without_a_read_time()
    {
        var since = _now.AddDays(-9);
        new FirmwareHistoryStore(_dir).Record("mx-master-4", Old, since.AddDays(-9));
        new FirmwareHistoryStore(_dir).Record("mx-master-4", New, since);
        var t = Create();
        t.LoadHistory();
        await Settle(t);
        Assert.Equal(new FirmwareInfo(New, null, since, Old), t.Info);
        Assert.Equal(1, _changes);
    }

    [Fact]
    public async Task A_late_history_load_does_not_replace_a_real_read()
    {
        new FirmwareHistoryStore(_dir).Record("mx-master-4", Old, _now.AddDays(-1));
        var t = Create();
        _answer = () => Task.FromResult<string?>(New);
        t.LoadHistory();
        await t.Running;
        var late = new List<Action>();
        while (_ui.TryDequeue(out var a)) late.Add(a); // the history answer, held back
        t.Connected(default);
        await Settle(t);
        late.ForEach(a => a());
        Assert.Equal(new FirmwareInfo(New, _now, _now, Old), t.Info);
    }

    [Fact]
    public async Task A_history_that_cannot_be_written_still_publishes_the_read()
    {
        Directory.CreateDirectory(_dir);
        string blocked = Path.Combine(_dir, "a-file");
        File.WriteAllText(blocked, "");
        var t = Create(new FirmwareHistoryStore(blocked));
        t.Connected(default);
        await Settle(t);
        Assert.Equal((Old, _now), (t.Info!.Version, t.Info.ReadAt!.Value));
    }

    [Fact]
    public void Status_carries_the_firmware_fields()
    {
        var written = new List<SlenderStatus>();
        var at = _now;
        using var publisher = new StatusPublisher(
            () => new StatusSnapshot(false, null, false, null,
                MouseFirmware: new FirmwareInfo(New, at, at.AddDays(-1), Old),
                KeyboardFirmware: new FirmwareInfo("MPK 10.00.0010", null, at, null)),
            write: written.Add, optionsPlusRunning: () => false);

        publisher.PublishNow();

        DeviceState mouse = written.Single().Devices[0], keyboard = written.Single().Devices[1];
        Assert.Equal((New, at, at.AddDays(-1), Old), (mouse.Firmware, mouse.FirmwareReadAt!.Value, mouse.FirmwareSince!.Value, mouse.FirmwarePrevious));
        Assert.Equal(("MPK 10.00.0010", null, at, null), (keyboard.Firmware, keyboard.FirmwareReadAt, keyboard.FirmwareSince!.Value, keyboard.FirmwarePrevious));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, false, false)]
    public void The_pause_flag_says_let_go_only_once_both_devices_are_closed(bool paused, bool mouse, bool keyboard, bool expected)
    {
        var written = new List<SlenderStatus>();
        using var publisher = new StatusPublisher(
            () => new StatusSnapshot(mouse, null, false, null, KeyboardConnected: keyboard, PausedForOptionsPlus: paused),
            write: written.Add, optionsPlusRunning: () => false);

        publisher.PublishNow();

        Assert.Equal(expected, written.Single().PausedForOptionsPlus);
        Assert.Equal(paused, written.Single().OptionsPlusRunning);
    }
}
