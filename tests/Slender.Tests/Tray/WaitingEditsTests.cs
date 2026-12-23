using Slender.Engine;
using Slender.Tray;

namespace Slender.Tests.Tray;

public sealed class WaitingEditsTests
{
    private SlenderConfig _config = SlenderConfig.Default;
    private readonly List<SlenderConfig> _saved = [];
    private bool _free = true, _saves = true;
    private long _now = 1000;

    private WaitingEdits Create() => new(
        () => _free,
        () => _config,
        next =>
        {
            if (!_saves) return false;
            _saved.Add(next);
            _config = next;
            return true;
        },
        () => _now);

    private static SlenderConfig HapticsOff(SlenderConfig c) => c with { Haptics = c.Haptics with { Enabled = false } };

    private static SlenderConfig LaunchOff(SlenderConfig c) => c with { LaunchAtLogin = false };

    [Fact]
    public void A_free_file_is_saved_at_once()
    {
        Assert.Equal(new EditResult(false), Create().Click(ClickKind.Haptics, HapticsOff));
        Assert.False(Assert.Single(_saved).Haptics.Enabled);
    }

    [Fact]
    public void An_edit_goes_on_top_of_newer_settings()
    {
        var edits = Create();
        _free = false;
        Assert.Equal(new EditResult(true), edits.Click(ClickKind.Haptics, HapticsOff));
        Assert.Empty(_saved);

        _config = _config with { Pointer = new PointerSettings(Dpi: 1600) }; // the newer settings are taken up
        _free = true;
        Assert.Equal(new EditResult(false), edits.Look());

        var saved = Assert.Single(_saved);
        Assert.False(saved.Haptics.Enabled);
        Assert.Equal(1600, saved.Pointer.Dpi);
    }

    [Fact]
    public void Two_edits_go_in_order_in_one_save_and_empty_the_queue()
    {
        var edits = Create();
        _free = false;
        edits.Click(ClickKind.Haptics, HapticsOff);
        _free = true; // a later click joins the queue although the file is free again
        Assert.Equal(new EditResult(true), edits.Click(ClickKind.Haptics, c => c with { Haptics = c.Haptics with { Enabled = true } }));
        Assert.Empty(_saved);

        edits.Look();
        Assert.Equal(new EditResult(false), edits.Look());
        Assert.True(Assert.Single(_saved).Haptics.Enabled);
    }

    [Fact]
    public void Giving_up_after_ten_seconds_is_told_once()
    {
        var edits = Create();
        _free = false;
        edits.Click(ClickKind.Haptics, HapticsOff);
        _now += 9_999;
        Assert.Equal(new EditResult(true), edits.Look());
        _now += 1;
        Assert.Equal(new EditResult(false, ClickKind.Haptics), edits.Look());
        Assert.Equal(new EditResult(false), edits.Look());

        _free = true;
        edits.Look();
        Assert.Empty(_saved); // given up, so not done later either
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_waited_launch_click_syncs_the_startup_entry(bool givenUp)
    {
        var edits = Create();
        _free = false;
        Assert.False(edits.Click(ClickKind.Launch, LaunchOff).SyncStartup); // not before the end of the wait
        edits.Click(ClickKind.Haptics, HapticsOff);
        if (givenUp) _now += 10_000;
        else _free = true;

        Assert.Equal(new EditResult(false, givenUp ? ClickKind.Launch | ClickKind.Haptics : ClickKind.None, SyncStartup: true), edits.Look());
        Assert.False(edits.Look().SyncStartup);
    }

    [Theory]
    [InlineData(ClickKind.Haptics, false)]
    [InlineData(ClickKind.Launch, true)]
    public void A_click_that_fails_at_once_is_told(ClickKind kind, bool sync)
    {
        _saves = false;
        Assert.Equal(new EditResult(false, kind, sync), Create().Click(kind, HapticsOff));
    }

    [Fact]
    public void A_click_saved_at_once_leaves_the_startup_entry_alone() =>
        Assert.Equal(new EditResult(false), Create().Click(ClickKind.Launch, LaunchOff));

    [Fact]
    public void A_save_that_fails_while_an_edit_waits_is_tried_again()
    {
        var edits = Create();
        _free = false;
        edits.Click(ClickKind.Haptics, HapticsOff);
        _free = true;
        _saves = false; // the store is still on hold for a moment
        Assert.Equal(new EditResult(true), edits.Look());
        _saves = true;
        Assert.Equal(new EditResult(false), edits.Look());
        Assert.Single(_saved);
    }

    [Fact]
    public void A_save_that_keeps_failing_is_told_once_after_ten_seconds()
    {
        var edits = Create();
        _free = false;
        edits.Click(ClickKind.Launch, LaunchOff);
        _free = true;
        _saves = false;
        _now += 10_000;
        Assert.Equal(new EditResult(false, ClickKind.Launch, SyncStartup: true), edits.Look());
        _saves = true;
        Assert.Equal(new EditResult(false), edits.Look());
        Assert.Empty(_saved);
    }

    [Theory]
    [InlineData(ClickKind.Haptics, "Haptics")]
    [InlineData(ClickKind.Launch, "Launch at login")]
    [InlineData(ClickKind.Haptics | ClickKind.Launch, "Haptics and Launch at login")]
    public void The_balloon_names_what_was_not_saved_and_fits(ClickKind kinds, string name)
    {
        string text = TrayText.NotSaved(kinds);
        Assert.StartsWith($"Could not save your {name} change.", text);
        Assert.True(text.Length <= 255);
    }

    // ---- Fn lock ----

    private static readonly KeyboardSettings Before = new(FnLock: false, FnLockChannel2: false);

    // The value read was "on", on channel 2 (index 1).
    private static (bool, int?)? Decide(long age, KeyboardSettings after, bool connected = true, bool? now = true, int? current = 1, int? channel = 1) =>
        FnLockWaiting.Decide(true, channel, age, Before, after, connected, now, current);

    [Fact]
    public void A_young_read_is_saved_as_read() =>
        Assert.Equal((true, (int?)1), Decide(4_999, Before with { FnLock = true }, connected: false, now: null, current: 2));

    [Fact]
    public void An_old_read_gives_way_to_the_keyboards_value_now_when_the_new_settings_left_Fn_lock_alone()
    {
        Assert.Equal((true, (int?)1), Decide(5_000, Before with { ShowLockKeyChanges = false }));
        Assert.Equal((false, (int?)1), Decide(60_000, Before, now: false));
        Assert.Equal((false, (int?)1), Decide(60_000, Before with { FnLockChannel1 = true }, now: false)); // another channel's value
    }

    [Fact]
    public void An_old_read_loses_to_new_settings_that_changed_the_Fn_lock()
    {
        Assert.Null(Decide(5_000, Before with { FnLock = true }));
        Assert.Null(Decide(5_000, Before with { FnLockChannel2 = true }));
    }

    [Fact]
    public void An_old_read_is_dropped_when_the_keyboard_cannot_answer_for_that_channel()
    {
        Assert.Null(Decide(5_000, Before, current: 2));
        Assert.Null(Decide(5_000, Before, current: null));
        Assert.Null(Decide(5_000, Before, connected: false));
        Assert.Null(Decide(5_000, Before, now: null));
    }

    [Fact]
    public void A_channel_unknown_both_times_counts_as_the_same()
    {
        Assert.Equal((true, (int?)null), Decide(5_000, Before, current: null, channel: null));
        Assert.Null(Decide(5_000, Before, current: 1, channel: null));
    }
}
