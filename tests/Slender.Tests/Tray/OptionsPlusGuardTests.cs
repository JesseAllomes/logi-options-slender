using Slender.Engine;
using Slender.Tray;

namespace Slender.Tests.Tray;

public sealed class OptionsPlusGuardTests
{
    private sealed class Rig
    {
        public bool? Running = false;
        public int Probes, Starts, StandDowns, TakeBacks;
        public readonly List<Exception> Errors = new();
        public readonly OptionsPlusGuard Guard;

        public Rig() => Guard = new OptionsPlusGuard(() => { Probes++; return Running; },
            () => Starts++, () => StandDowns++, () => TakeBacks++, Errors.Add);

        public GuardChange Check(bool? running) { Running = running; return Guard.Evaluate(); }
    }

    [Fact]
    public void Clear_at_start_starts_at_once_then_options_plus_appearing_stands_down_once()
    {
        var r = new Rig();
        Assert.Equal(GuardChange.Started, r.Check(false));
        Assert.Equal(1, r.Starts);
        Assert.Equal(GuardChange.LetGo, r.Check(true));
        Assert.True(r.Guard.Paused);
        Assert.Equal(GuardChange.None, r.Check(true));
        Assert.Equal((1, 1, 0), (r.Starts, r.StandDowns, r.TakeBacks));
    }

    [Fact]
    public void A_quick_restart_stays_let_go_with_no_second_notice()
    {
        var r = new Rig();
        r.Check(false);
        r.Check(true);
        Assert.Equal(GuardChange.None, r.Check(false));
        Assert.Equal(GuardChange.None, r.Check(true));
        Assert.Equal(GuardChange.None, r.Check(false));
        Assert.True(r.Guard.Paused);
        Assert.Equal((1, 0), (r.StandDowns, r.TakeBacks));
    }

    [Fact]
    public void Gone_on_two_checks_takes_back_and_a_return_tells_again()
    {
        var r = new Rig();
        r.Check(false);
        r.Check(true);
        r.Check(false);
        Assert.Equal(GuardChange.TookBack, r.Check(false));
        Assert.False(r.Guard.Paused);
        Assert.Equal(GuardChange.None, r.Check(false));
        Assert.Equal(GuardChange.LetGo, r.Check(true));
        Assert.Equal((1, 2, 1), (r.Starts, r.StandDowns, r.TakeBacks));
    }

    [Fact]
    public void Running_at_start_waits_tells_once_and_starts_after_two_clear_checks()
    {
        var r = new Rig();
        Assert.Equal(GuardChange.HeldAtStart, r.Check(true));
        Assert.Equal(GuardChange.None, r.Check(true));
        Assert.Equal(GuardChange.None, r.Check(false));
        Assert.Equal(0, r.Starts);
        Assert.Equal(GuardChange.Started, r.Check(false));
        Assert.False(r.Guard.Paused);
        Assert.Equal((1, 0, 0), (r.Starts, r.StandDowns, r.TakeBacks));
    }

    [Fact]
    public void Unknown_keeps_the_state()
    {
        var r = new Rig();
        r.Check(false);
        r.Check(true);
        r.Check(false);
        Assert.Equal(GuardChange.None, r.Check(null)); // neither counts as gone nor forgets the first clear check
        Assert.True(r.Guard.Paused);
        Assert.Equal(GuardChange.TookBack, r.Check(false));
        Assert.Equal(GuardChange.None, r.Check(null));
        Assert.False(r.Guard.Paused);
    }

    [Fact]
    public void Unknown_at_start_waits_one_check_only()
    {
        var r = new Rig();
        Assert.Equal(GuardChange.None, r.Check(null));
        Assert.False(r.Guard.Paused);
        Assert.Equal(0, r.Starts);
        Assert.Equal(GuardChange.Started, r.Check(null));
        Assert.Equal(1, r.Starts);
    }

    [Theory]
    [InlineData(false, GuardChange.Started)]
    [InlineData(true, GuardChange.HeldAtStart)]
    public void The_check_after_an_unknown_start_decides_at_once(bool running, GuardChange expected)
    {
        var r = new Rig();
        r.Check(null);
        Assert.Equal(expected, r.Check(running));
    }

    [Fact]
    public void Disposed_while_let_go_touches_nothing_on_a_late_tick()
    {
        var r = new Rig();
        r.Check(false);
        r.Check(true);
        r.Guard.Dispose();
        int probes = r.Probes;
        Assert.Equal(GuardChange.None, r.Check(false));
        Assert.Equal(GuardChange.None, r.Check(false));
        Assert.Equal((probes, 0), (r.Probes, r.TakeBacks));
    }

    [Fact]
    public void A_throwing_probe_counts_as_unknown()
    {
        bool fail = false, running = false;
        var errors = new List<Exception>();
        int downs = 0;
        var guard = new OptionsPlusGuard(() => fail ? throw new InvalidOperationException() : running, () => { }, () => downs++, onError: errors.Add);
        guard.Evaluate();
        running = true;
        guard.Evaluate();
        fail = true;
        Assert.Equal(GuardChange.None, guard.Evaluate());
        Assert.True(guard.Paused);
        Assert.Single(errors);
        Assert.Equal(1, downs);
    }

    [Fact]
    public void A_throwing_action_does_not_escape_or_repeat_the_notice()
    {
        bool running = false;
        var errors = new List<Exception>();
        var guard = new OptionsPlusGuard(() => running, () => throw new InvalidOperationException(),
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException(), errors.Add);
        Assert.Equal(GuardChange.Started, guard.Evaluate());
        running = true;
        Assert.Equal(GuardChange.LetGo, guard.Evaluate());
        Assert.Equal(GuardChange.None, guard.Evaluate());
        running = false;
        guard.Evaluate();
        Assert.Equal(GuardChange.TookBack, guard.Evaluate());
        Assert.Equal(3, errors.Count);
    }

    [Fact]
    public void A_check_in_between_lets_go_at_once_but_never_shortens_the_wait_for_gone()
    {
        bool running = false;
        int probes = 0;
        var guard = new OptionsPlusGuard(() => { probes++; return running; }, () => { }, () => { }, () => { });
        Assert.Equal(GuardChange.None, guard.EvaluateNow()); // the engines have not started: only a poll may start them
        Assert.Equal(0, probes);
        guard.Evaluate();
        Assert.Equal(GuardChange.None, guard.EvaluateNow());
        running = true;
        Assert.Equal(GuardChange.LetGo, guard.EvaluateNow());
        running = false;
        for (int i = 0; i < 5; i++) Assert.Equal(GuardChange.None, guard.EvaluateNow());
        Assert.Equal(GuardChange.None, guard.Evaluate());
        Assert.Equal(GuardChange.TookBack, guard.Evaluate());
    }

    [Fact]
    public void Balloon_says_what_happened_and_fits_windows()
    {
        Assert.Equal("Logi Options+ is running, so Slender has let go of your mouse and keyboard. It takes them back by itself when you close it. "
            + "If it keeps running, use Squash Options+ in Slender Settings, General.", TrayText.OptionsPlusBalloon);
        Assert.True(TrayText.OptionsPlusBalloon.Length <= 255);
        Assert.True(TrayText.OptionsPlusBalloonTitle.Length <= 63);
    }

    [Fact]
    public void Every_change_has_its_own_log_line()
    {
        string[] lines = [.. Enum.GetValues<GuardChange>().Where(c => c != GuardChange.None).Select(TrayText.GuardLog)];
        Assert.Equal(lines.Length, lines.Distinct().Count());
        Assert.All(lines, l => Assert.NotEmpty(l));
    }

    [Fact]
    public void Probe_finds_a_running_process_by_its_whole_name_only()
    {
        string own = Path.GetFileNameWithoutExtension(Environment.ProcessPath!);
        Assert.True(OptionsPlusProbe.IsRunning(own.ToUpperInvariant()));
        Assert.False(OptionsPlusProbe.IsRunning(own[..^1])); // a prefix is another program, as the Options+ updater is
        Assert.False(OptionsPlusProbe.IsRunning("no-such-process-for-slender-tests"));
        Assert.Equal("logioptionsplus_agent", StatusPublisher.OptionsPlusProcess);
    }

    [Fact]
    public void Status_drops_its_cached_answer_when_the_guard_state_changes()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var written = new List<SlenderStatus>();
        bool paused = true;
        bool? running = true;
        using var publisher = new StatusPublisher(() => new StatusSnapshot(false, null, false, null, PausedForOptionsPlus: paused),
            write: written.Add, optionsPlusRunning: () => running, now: () => now);
        publisher.PublishNow();

        now += TimeSpan.FromSeconds(5);
        paused = false;
        running = false;
        publisher.PublishNow();
        Assert.False(written[^1].OptionsPlusRunning);
    }

    [Fact]
    public void Status_keeps_the_last_answer_when_the_check_is_unknown()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var written = new List<SlenderStatus>();
        bool? running = true;
        using var publisher = new StatusPublisher(() => new StatusSnapshot(false, null, false, null),
            write: written.Add, optionsPlusRunning: () => running, now: () => now);
        publisher.PublishNow();

        now += StatusPublisher.OptionsPlusCacheTime;
        running = null;
        publisher.PublishNow();
        Assert.True(written[^1].OptionsPlusRunning);
    }

    [Fact]
    public void Probe_answers_unknown_when_windows_will_not_list_processes()
    {
        Assert.Null(OptionsPlusProbe.IsRunning(list: _ => throw new InvalidOperationException()));
        Assert.Null(OptionsPlusProbe.IsRunning(list: _ => throw new System.ComponentModel.Win32Exception()));
    }

    [Fact]
    public void A_failing_mouse_side_does_not_stop_the_keyboard_side()
    {
        var errors = new List<Exception>();
        var ran = new List<string>();
        var failure = new InvalidOperationException();
        OptionsPlusGuard.Both(() => throw failure, () => ran.Add("keyboard"), errors.Add);
        Assert.Same(failure, Assert.Single(errors));
        Assert.Equal(["keyboard"], ran);

        errors.Clear();
        ran.Clear();
        OptionsPlusGuard.Both(() => ran.Add("mouse"), () => ran.Add("keyboard"), errors.Add);
        Assert.Empty(errors);
        Assert.Equal(["mouse", "keyboard"], ran);
    }

    [Fact]
    public void The_pause_notice_waits_for_the_icon_and_shows_once_per_pause()
    {
        var notice = new PauseNotice();
        Assert.False(notice.Take(iconAdded: true)); // nothing due

        notice.PausedChanged(true);
        Assert.False(notice.Take(iconAdded: false));
        Assert.True(notice.Take(iconAdded: true));
        Assert.False(notice.Take(iconAdded: true));

        notice.PausedChanged(false);
        notice.PausedChanged(true);
        Assert.True(notice.Take(iconAdded: true));

        notice.PausedChanged(false);
        notice.PausedChanged(true);
        notice.PausedChanged(false); // gone before there was an icon
        Assert.False(notice.Take(iconAdded: true));
    }
}
