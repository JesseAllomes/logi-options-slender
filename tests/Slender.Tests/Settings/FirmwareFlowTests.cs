using Slender.Engine;
using Slender.Engine.Firmware;
using Slender.Settings.Logic;
using A = Slender.Settings.Logic.FirmwareAction;

namespace Slender.Tests.Settings;

public class FirmwareFlowTests
{
    private const string Mouse = "mx-master-4";
    private const string Keyboard = "ergo-k860";

    private static readonly OptionsPlusFacts Absent = new(false, false, false, true, false, false, true);
    private static readonly OptionsPlusFacts SwitchedOff = new(true, false, false, true, false, false, true);
    private static readonly OptionsPlusFacts Open = new(true, true, false, false, false, false, true);

    /// <summary>One PC, its record file and what was called on it; a second <see cref="Reopen"/> is Settings opened again.</summary>
    private sealed class Rig : IOptionsPlusPc, IOptionsPlusActions, IFirmwareRecords
    {
        public OptionsPlusFacts Facts;
        public FirmwareUpdateRecord? Record;
        public SlenderStatus? Status;
        public DateTimeOffset Now = new(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);
        public readonly List<string> Calls = [];
        public readonly Dictionary<string, ActionResult> Results = [];
        public readonly HashSet<string> NoEffect = [], Throws = [];
        public TaskCompletionSource? Gate;
        public bool FailSave, FailClear;
        public Action<string>? OnCall;
        /// <summary>Set when an action has been called; holds a read back while it is not set.</summary>
        public readonly TaskCompletionSource Acted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim? ReadGate;
        public int Reads;
        public Action<int>? OnRead;
        public FirmwareFlow Flow;

        public Rig(OptionsPlusFacts facts)
        {
            Facts = facts;
            Status = StatusOf(Now.AddHours(-1), "RBM 27.01.0016", "MPK 10.00.0010");
            Flow = Reopen();
        }

        public FirmwareFlow Reopen() => Flow = new FirmwareFlow(this, this, this, () => Status, () => Now);

        public OptionsPlusFacts Read()
        {
            int read = Interlocked.Increment(ref Reads);
            ReadGate?.Wait(TimeSpan.FromSeconds(30));
            OnRead?.Invoke(read);
            return Facts;
        }

        public FirmwareUpdateRecord? Load() => Record;

        public bool Save(FirmwareUpdateRecord r)
        {
            if (FailSave) return false;
            Record = r;
            return true;
        }

        public bool Clear()
        {
            if (FailClear) return false;
            Record = null;
            return true;
        }

        private async Task<ActionResult> Act(string name, Func<OptionsPlusFacts, OptionsPlusFacts> effect)
        {
            Calls.Add(name);
            OnCall?.Invoke(name);
            Acted.TrySetResult();
            if (Gate is not null) await Gate.Task;
            if (Throws.Contains(name)) throw new InvalidOperationException("boom");
            var result = Results.GetValueOrDefault(name, new ActionResult(ActionOutcome.Ok));
            if (result.Outcome == ActionOutcome.Ok && !NoEffect.Contains(name)) Facts = effect(Facts);
            return result;
        }

        public Task<ActionResult> InstallAsync() => Act("install", f => f with { Installed = true, ServiceDisabled = false, PluginServiceInstalled = true });
        public Task<ActionResult> SwitchOnAsync() => Act("on", f => f with { ServiceDisabled = false });
        public Task<ActionResult> OpenAsync() => Act("open", f => f with { Running = true });
        public Task<ActionResult> SwitchOffAsync() => Act("off", f => f with { Running = false, ServiceDisabled = true });
        public Task<ActionResult> UninstallAsync() => Act("uninstall", f => f with { Installed = false, Running = false, ServiceDisabled = true });
        public Task<ActionResult> RemovePluginServiceAsync() => Act("plugin", f => f with { PluginServiceInstalled = false });

        public FirmwareView View(bool tray = true) => Flow.View(Status, tray, Facts);
        public Task Run(A action, bool confirmed = true) => Flow.RunAsync(action, confirmed);

        /// <summary>Clicks a button the screen offers, saying yes to its question.</summary>
        public async Task Click(A action)
        {
            var view = View();
            Assert.True(view.Buttons.Any(b => b.Action == action), $"{action} not offered: {view.Title} [{Names(view)}]");
            await Run(action);
        }
    }

    private static string Names(FirmwareView v) => string.Join(",", v.Buttons.Select(b => b.Action));

    private static SlenderStatus StatusOf(DateTimeOffset readAt, string? mouse, string? keyboard, int? mouseBattery = 80, int? keyboardBattery = 80, bool paused = true) =>
        new(
        [
            new DeviceState(Mouse, "MX Master 4", true, mouseBattery, false) { Firmware = mouse, FirmwareReadAt = readAt },
            new DeviceState(Keyboard, "ERGO K860", true, keyboardBattery, false) { Firmware = keyboard, FirmwareReadAt = readAt },
            new DeviceState("yealink-wh64", "Yealink WH64", true, 50, false),
        ], false, "", readAt, PausedForOptionsPlus: paused);

    private static FirmwareUpdateRecord Rec(FirmwareStep step, bool had = true) =>
        new(step, new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 23, 0, 30, 0, TimeSpan.Zero),
            had, new Dictionary<string, string> { [Mouse] = "RBM 27.01.0016", [Keyboard] = "MPK 10.00.0010" });

    // ---- the two full runs ----

    [Fact]
    public async Task Full_run_with_Options_plus_already_there_keeps_it_switched_off()
    {
        var rig = new Rig(SwitchedOff);
        var start = rig.View().Main!;
        Assert.Equal(A.Start, start.Action);
        Assert.True(start.BringsAdminPrompt);
        Assert.False(start.NeedsConfirm);

        await rig.Click(A.Start);
        Assert.Equal(["on", "open"], rig.Calls);
        Assert.Equal(FirmwareStep.Updating, rig.Record!.Step);
        Assert.True(rig.Record.HadOptionsPlus);
        Assert.Equal("RBM 27.01.0016", rig.Record.Before[Mouse]);
        Assert.False(rig.Record.Before.ContainsKey("yealink-wh64"));
        Assert.Equal(FirmwareStepState.Now, rig.View().Steps[1].State);

        rig.Now = rig.Now.AddMinutes(10);
        Assert.True(rig.View().Main!.NeedsConfirm);
        await rig.Click(A.Finished);
        Assert.Equal(FirmwareStep.Checking, rig.Record!.Step);
        Assert.Equal(rig.Now, rig.Record.StepAt);
        Assert.Equal("off", rig.Calls[^1]);
        Assert.DoesNotContain(rig.View().Lines, l => l.Contains("27.3.19"));

        rig.Status = StatusOf(rig.Now.AddSeconds(20), "RBM 27.03.0019", "MPK 10.00.0010");
        var check = rig.View();
        Assert.Contains("MX Master 4: 27.1.16 to 27.3.19", check.Lines);
        Assert.Contains("ERGO K860: No change: still 10.0.10", check.Lines);
        Assert.Equal(A.Remove, check.Main!.Action);

        await rig.Click(A.Keep);
        Assert.Null(rig.Record);
        Assert.True(rig.Facts.Installed);
        Assert.DoesNotContain("uninstall", rig.Calls);
        Assert.Equal(A.Start, rig.View().Main!.Action);
    }

    [Fact]
    public async Task Full_run_from_nothing_installs_and_removes_again()
    {
        var rig = new Rig(Absent);
        await rig.Click(A.Start);
        Assert.Equal(["install", "open"], rig.Calls);
        Assert.False(rig.Record!.HadOptionsPlus);
        await rig.Click(A.Finished);
        await rig.Click(A.Remove);
        Assert.Equal(FirmwareStep.Removing, rig.Record!.Step);
        Assert.False(rig.Facts.Installed);
        Assert.Equal(A.RemovePluginService, rig.View().Main!.Action);
        Assert.True(rig.View().Main!.BringsAdminPrompt);
        await rig.Click(A.RemovePluginService);
        Assert.Equal(A.Done, rig.View().Main!.Action);
        await rig.Click(A.Done);
        Assert.Null(rig.Record);
        Assert.Equal(["install", "open", "off", "uninstall", "plugin"], rig.Calls);
    }

    [Fact]
    public async Task Record_is_written_before_every_action()
    {
        var rig = new Rig(Absent);
        var seen = new List<string>();
        rig.OnCall = c => seen.Add($"{c}:{rig.Record?.Step}");
        await rig.Run(A.Start);
        await rig.Run(A.Finished);
        await rig.Run(A.Remove);
        await rig.Run(A.RemovePluginService);
        Assert.Equal(["install:Installing", "open:Installing", "off:Checking", "uninstall:Removing", "plugin:Removing"], seen);
    }

    // ---- restart, undo ----

    [Theory]
    [InlineData(FirmwareStep.Installing, true)]
    [InlineData(FirmwareStep.Installing, false)]
    [InlineData(FirmwareStep.Updating, true)]
    [InlineData(FirmwareStep.Updating, false)]
    [InlineData(FirmwareStep.Checking, true)]
    [InlineData(FirmwareStep.Checking, false)]
    [InlineData(FirmwareStep.Removing, true)]
    [InlineData(FirmwareStep.Removing, false)]
    [InlineData(FirmwareStep.Undoing, true)]
    [InlineData(FirmwareStep.Undoing, false)]
    public async Task Undo_after_a_restart_leaves_the_PC_as_it_was(FirmwareStep step, bool had)
    {
        foreach (var facts in new[] { SwitchedOff, Open })
        {
            var rig = new Rig(facts) { Record = Rec(step, had) };
            rig.Reopen();
            await rig.Click(A.Undo);

            if (had)
            {
                Assert.True(rig.Facts.Installed);
                Assert.False(rig.Facts.Running);
                Assert.True(rig.Facts.ServiceDisabled);
                Assert.Null(rig.Record);
                Assert.DoesNotContain("uninstall", rig.Calls);
            }
            else
            {
                Assert.False(rig.Facts.Installed);
                await rig.Click(A.Done);
                Assert.Null(rig.Record);
            }
        }
    }

    [Theory]
    [InlineData(FirmwareStep.Installing)]
    [InlineData(FirmwareStep.Updating)]
    [InlineData(FirmwareStep.Checking)]
    [InlineData(FirmwareStep.Removing)]
    [InlineData(FirmwareStep.Undoing)]
    public async Task Carry_on_after_a_restart_keeps_how_things_were_before(FirmwareStep step)
    {
        var rig = new Rig(SwitchedOff) { Record = Rec(step, false) };
        rig.Reopen();
        var main = rig.View().Main!;
        await rig.Click(main.Action);
        Assert.False(rig.Record!.HadOptionsPlus);
        Assert.Equal(Rec(step).StartedAt, rig.Record.StartedAt);
        Assert.Equal("RBM 27.01.0016", rig.Record.Before[Mouse]);
        Assert.DoesNotContain("install", rig.Calls);
    }

    [Fact]
    public async Task Opened_but_not_yet_noted_only_needs_noting_and_is_confirm_protected()
    {
        var rig = new Rig(Open) { Record = Rec(FirmwareStep.Installing, false) };
        rig.Reopen();
        Assert.Equal(FirmwareStepState.Done, rig.View().Steps[0].State);
        Assert.True(rig.View().Undo!.NeedsConfirm);
        await rig.Run(A.Undo, confirmed: false);
        Assert.Empty(rig.Calls);
        await rig.Click(A.CarryOn);
        Assert.Empty(rig.Calls);
        Assert.Equal(FirmwareStep.Updating, rig.Record!.Step);
    }

    [Fact]
    public async Task Undo_with_nothing_installed_only_clears()
    {
        var rig = new Rig(Absent) { Record = Rec(FirmwareStep.Installing, false) };
        Assert.False(rig.View().Undo!.BringsAdminPrompt);
        await rig.Click(A.Undo);
        Assert.Null(rig.Record);
        Assert.Empty(rig.Calls);
    }

    [Fact]
    public async Task Undo_switches_off_an_Options_plus_that_runs_without_its_uninstall_entry()
    {
        var rig = new Rig(Open with { Installed = false }) { Record = Rec(FirmwareStep.Updating, false) };
        Assert.True(rig.View().Undo!.BringsAdminPrompt);
        await rig.Click(A.Undo);
        Assert.Equal(["off"], rig.Calls);
        Assert.False(rig.Facts.Running);
        Assert.Null(rig.Record);
    }

    [Fact]
    public async Task That_undo_can_be_tried_again_when_it_was_declined()
    {
        var rig = new Rig(Open with { Installed = false }) { Record = Rec(FirmwareStep.Updating, false) };
        rig.Results["off"] = new ActionResult(ActionOutcome.Declined);
        await rig.Click(A.Undo);
        Assert.Equal(FirmwareStep.Undoing, rig.Record!.Step);
        Assert.DoesNotContain(rig.View().Buttons, b => b.Action == A.Done);
        rig.Results.Remove("off");
        await rig.Click(A.Undo);
        Assert.False(rig.Facts.Running);
        Assert.Null(rig.Record);
    }

    // ---- the confirm, and one click at a time ----

    [Theory]
    [InlineData(FirmwareStep.Installing)]
    [InlineData(FirmwareStep.Updating)]
    [InlineData(FirmwareStep.Checking)]
    [InlineData(FirmwareStep.Removing)]
    [InlineData(FirmwareStep.Undoing)]
    [InlineData(FirmwareStep.Unknown)]
    public async Task Nothing_that_ends_or_removes_runs_without_the_confirm(FirmwareStep step)
    {
        foreach (var facts in new[] { SwitchedOff, Open, Open with { Installed = false, PluginServiceInstalled = true } })
        foreach (bool had in new[] { true, false })
        foreach (A action in Enum.GetValues<A>())
        {
            bool risky = step is FirmwareStep.Updating or FirmwareStep.Unknown || facts.Running;
            var rig = new Rig(facts) { Record = Rec(step, had) };
            await rig.Run(action, confirmed: false);
            string what = $"{step} had={had} installed={facts.Installed} running={facts.Running} {action}: {string.Join(",", rig.Calls)}";
            if (action == A.Finished) Assert.True(rig.Calls.Count == 0 && rig.Record!.Step == step, what);
            if (risky) Assert.True(!rig.Calls.Any(c => c is "off" or "uninstall" or "plugin"), what);
            if (risky && action is A.Keep or A.Undo or A.Remove) Assert.True(rig.Record is not null && rig.Record.Step == step, what);
        }
    }

    [Fact]
    public async Task A_click_the_screen_no_longer_offers_does_nothing()
    {
        var rig = new Rig(SwitchedOff);
        foreach (A action in Enum.GetValues<A>().Where(a => a != A.Start))
        {
            await rig.Run(action);
        }

        Assert.Empty(rig.Calls);
        Assert.Null(rig.Record);
    }

    [Fact]
    public async Task A_second_click_while_one_runs_is_ignored_and_a_throw_is_a_failure()
    {
        var rig = new Rig(Absent) { Gate = new TaskCompletionSource() };
        rig.Throws.Add("install");
        Task first = rig.Run(A.Start);
        await rig.Acted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var busy = rig.View();
        Assert.NotNull(busy.Running);
        Assert.Empty(busy.Buttons);
        await rig.Run(A.CarryOn);
        await rig.Run(A.Undo);
        Assert.Equal(["install"], rig.Calls);
        Assert.NotNull(rig.Record);
        rig.Gate.SetResult();
        await first;
        var after = rig.View();
        Assert.Null(after.Running);
        Assert.NotNull(after.Message);
        Assert.Equal(A.CarryOn, after.Main!.Action);
    }

    [Fact]
    public async Task A_second_click_while_the_first_still_reads_the_PC_does_nothing()
    {
        var rig = new Rig(SwitchedOff) { ReadGate = new ManualResetEventSlim() };
        // The read is off the caller's thread, so the click comes back while the PC is still being looked at.
        Task first = rig.Run(A.Start);
        Assert.False(first.IsCompleted);
        Assert.NotNull(rig.View().Running);
        Task second = rig.Run(A.Start);
        Assert.True(second.IsCompletedSuccessfully);
        Assert.Empty(rig.Calls);
        rig.ReadGate.Set();
        await first;
        Assert.Equal(["on", "open"], rig.Calls);
    }

    // ---- declined, failed, not saved ----

    [Theory]
    [InlineData("on")]
    [InlineData("open")]
    [InlineData("off")]
    [InlineData("uninstall")]
    [InlineData("plugin")]
    [InlineData("install")]
    public async Task Declined_or_failed_stays_on_the_screen_says_so_and_can_be_tried_again(string failing)
    {
        foreach (var outcome in new[] { ActionOutcome.Declined, ActionOutcome.Failed })
        {
            var rig = new Rig(failing is "on" ? SwitchedOff : Absent);
            rig.Results[failing] = new ActionResult(outcome, 7);
            await rig.Run(A.Start);
            if (failing is "off" or "uninstall" or "plugin") await rig.Run(A.Finished);
            if (failing is "uninstall" or "plugin") await rig.Run(A.Remove);
            if (failing is "plugin") await rig.Run(A.RemovePluginService);

            var view = rig.View();
            Assert.NotNull(view.Message);
            Assert.NotEmpty(view.Buttons);
            Assert.NotNull(rig.Record);
            if (failing is "install" or "on" or "open") Assert.Equal(FirmwareStep.Installing, rig.Record!.Step);

            rig.Results.Clear();
            await rig.Click(view.Main!.Action);
            Assert.Null(rig.View().Message);
        }
    }

    [Theory]
    [InlineData("off", FirmwareStep.Updating, A.Keep)]
    [InlineData("off", FirmwareStep.Updating, A.Undo)]
    [InlineData("uninstall", FirmwareStep.Removing, A.Undo)]
    public async Task A_declined_keep_or_undo_keeps_the_record(string failing, FirmwareStep step, A action)
    {
        var rig = new Rig(Open) { Record = Rec(step, had: failing == "off") };
        rig.Results[failing] = new ActionResult(ActionOutcome.Declined);
        if (action == A.Keep) rig.Record = Rec(FirmwareStep.Checking);
        await rig.Click(action);
        Assert.NotNull(rig.Record);
        Assert.NotNull(rig.View().Message);
        Assert.NotEmpty(rig.View().Buttons);
    }

    [Theory]
    [InlineData(FirmwareStep.Installing)]
    [InlineData(FirmwareStep.Updating)]
    [InlineData(FirmwareStep.Checking)]
    [InlineData(FirmwareStep.Removing)]
    [InlineData(FirmwareStep.Undoing)]
    [InlineData(FirmwareStep.Unknown)]
    public async Task When_the_record_cannot_be_saved_nothing_runs(FirmwareStep step)
    {
        foreach (var facts in new[] { SwitchedOff with { ServiceDisabled = false }, Open, Absent with { PluginServiceInstalled = true } })
        foreach (bool had in new[] { true, false })
        foreach (A action in Enum.GetValues<A>())
        {
            var rig = new Rig(facts) { Record = Rec(step, had), FailSave = true };
            await rig.Run(action);
            Assert.True(rig.Calls.Count == 0, $"{step} had={had} {action} ran {string.Join(",", rig.Calls)}");
        }

        var none = new Rig(Absent) { FailSave = true };
        await none.Run(A.Start);
        Assert.Empty(none.Calls);
        Assert.NotNull(none.View().Message);
    }

    [Fact]
    public async Task A_save_that_fails_after_opening_leaves_Options_plus_protected()
    {
        var rig = new Rig(SwitchedOff);
        rig.OnCall = c => rig.FailSave = c == "open";
        await rig.Run(A.Start);
        Assert.Equal(FirmwareStep.Installing, rig.Record!.Step);
        Assert.NotNull(rig.View().Message);
        Assert.True(rig.View().Undo!.NeedsConfirm);
    }

    [Fact]
    public async Task A_record_that_cannot_be_removed_keeps_the_button()
    {
        var rig = new Rig(Absent) { Record = Rec(FirmwareStep.Removing, false), FailClear = true };
        await rig.Click(A.Done);
        Assert.NotNull(rig.View().Message);
        Assert.Equal(A.Done, rig.View().Main!.Action);
    }

    [Fact]
    public void Looking_runs_and_writes_nothing()
    {
        var rig = new Rig(Open) { Record = Rec(FirmwareStep.Updating), FailSave = true, FailClear = true };
        var before = rig.Record;
        rig.Reopen();
        rig.View();
        rig.View();
        Assert.Empty(rig.Calls);
        Assert.Same(before, rig.Record);
    }

    // ---- step by step ----

    [Fact]
    public async Task Options_plus_closed_or_replaced_by_something_else_stays_at_update()
    {
        var rig = new Rig(SwitchedOff) { Record = Rec(FirmwareStep.Updating) };
        var view = rig.View();
        Assert.Contains("something else", view.Text);
        Assert.Equal(A.OpenAgain, view.Main!.Action);
        Assert.Equal(A.Finished, view.Second!.Action);
        Assert.True(view.Undo!.NeedsConfirm);
        Assert.Equal(FirmwareStep.Updating, rig.Record!.Step);
        await rig.Click(A.OpenAgain);
        Assert.Equal(["on", "open"], rig.Calls);
        Assert.Equal(FirmwareStep.Updating, rig.Record.Step);
    }

    [Fact]
    public void Finished_is_offered_before_Slender_has_let_go()
    {
        var rig = new Rig(Open) { Record = Rec(FirmwareStep.Updating) };
        rig.Status = StatusOf(rig.Now, null, null, paused: false);
        var waiting = rig.View();
        rig.Status = StatusOf(rig.Now, null, null);
        var ready = rig.View();
        Assert.NotEqual(waiting.Text, ready.Text);
        Assert.Equal(A.Finished, waiting.Main!.Action);
        Assert.Equal(A.Finished, ready.Main!.Action);
    }

    [Fact]
    public async Task Switching_off_again_moves_the_finished_time()
    {
        var rig = new Rig(Open) { Record = Rec(FirmwareStep.Checking) };
        var main = rig.View().Main!;
        Assert.Equal(A.Finished, main.Action);
        Assert.True(main.NeedsConfirm);
        Assert.Empty(rig.View().Lines);
        await rig.Click(A.Finished);
        Assert.Equal(rig.Now, rig.Record!.StepAt);
        Assert.Equal(["off"], rig.Calls);
    }

    [Fact]
    public void A_version_read_before_finished_is_not_a_result()
    {
        var rig = new Rig(SwitchedOff) { Record = Rec(FirmwareStep.Checking) };
        rig.Status = StatusOf(Rec(FirmwareStep.Checking).StepAt, "RBM 27.03.0019", "MPK 10.00.0010");
        var view = rig.View();
        Assert.Contains("MX Master 4: Move the mouse to read the version. It can take up to 5 minutes.", view.Lines);
        Assert.Contains("ERGO K860: Press a key to read the version. It can take up to 10 minutes.", view.Lines);
        Assert.Equal(2, view.Lines.Count);
        Assert.Contains("Slender isn't running. Start it to see the versions.", rig.View(tray: false).Lines);
        Assert.Contains(rig.View(tray: false).Buttons, b => b.Action == A.Keep);
    }

    [Fact]
    public void A_device_with_no_version_from_before_only_shows_the_new_one()
    {
        var rig = new Rig(SwitchedOff) { Record = Rec(FirmwareStep.Checking) with { Before = new Dictionary<string, string>() } };
        rig.Status = StatusOf(rig.Now, "RBM 27.03.0019", "MPK 10.00.0010");
        Assert.Equal(["MX Master 4: now 27.3.19", "ERGO K860: now 10.0.10"], rig.View().Lines);
    }

    [Theory]
    [InlineData(false, "MX Master 4: 27.1.16 to 27.3.19")]
    [InlineData(true, "MX Master 4: Move the mouse to read the version. It can take up to 5 minutes.")]
    public async Task What_the_tray_read_before_the_click_counts_only_when_it_had_taken_the_devices_back(bool paused, string line)
    {
        var rig = new Rig(SwitchedOff with { ServiceDisabled = false }) { Record = Rec(FirmwareStep.Updating) };
        rig.Status = StatusOf(Rec(FirmwareStep.Updating).StepAt.AddMinutes(10), "RBM 27.03.0019", "MPK 10.00.0010", paused: paused);
        await rig.Click(A.Finished);
        Assert.Equal(FirmwareStep.Checking, rig.Record!.Step);
        Assert.Contains(line, rig.View().Lines);
    }

    [Fact]
    public async Task Uninstaller_that_returns_early_is_not_over()
    {
        var rig = new Rig(SwitchedOff) { Record = Rec(FirmwareStep.Checking, false) };
        rig.NoEffect.Add("uninstall");
        await rig.Click(A.Remove);
        Assert.Equal(A.Remove, rig.View().Main!.Action);
        Assert.NotNull(rig.View().Message);
        Assert.DoesNotContain(rig.View().Buttons, b => b.Action == A.Done);

        rig.Facts = Absent; // Logitech's window was answered
        Assert.Null(rig.View().Message);
        Assert.Equal(A.Done, rig.View().Main!.Action);
    }

    [Fact]
    public async Task Still_running_is_not_said_once_Options_plus_has_ended()
    {
        var rig = new Rig(Open) { Record = Rec(FirmwareStep.Checking) };
        rig.NoEffect.Add("off");
        await rig.Click(A.Keep);
        Assert.NotNull(rig.View().Message);
        rig.Facts = SwitchedOff;
        Assert.Null(rig.View().Message);
    }

    [Fact]
    public async Task Options_plus_running_without_its_uninstall_entry_still_goes_on()
    {
        var rig = new Rig(Open with { Installed = false }) { Record = Rec(FirmwareStep.Installing, false) };
        await rig.Click(A.CarryOn);
        Assert.Empty(rig.Calls);
        Assert.Equal(FirmwareStep.Updating, rig.Record!.Step);
    }

    [Fact]
    public async Task An_uninstaller_that_is_not_Logitechs_says_so_and_keeps_a_way_on()
    {
        var rig = new Rig(SwitchedOff) { Record = Rec(FirmwareStep.Checking) };
        rig.Results["uninstall"] = new ActionResult(ActionOutcome.Failed, FirmwareCommands.UninstallerNotFound);
        await rig.Click(A.Remove);
        Assert.Equal("Slender couldn't find Logitech's uninstaller. Remove Logi Options+ in Windows Settings, Apps.", rig.View().Message);
        Assert.Contains(rig.View().Buttons, b => b.Action == A.Keep);
    }

    [Fact]
    public void Plugin_service_left_behind_has_its_own_button_and_a_way_out()
    {
        var rig = new Rig(Absent with { PluginServiceInstalled = true }) { Record = Rec(FirmwareStep.Removing, false) };
        Assert.Equal(A.RemovePluginService, rig.View().Main!.Action);
        Assert.Equal(A.Done, rig.View().Second!.Action);
    }

    [Fact]
    public void An_unreadable_record_reads_the_PC()
    {
        var running = new Rig(Open) { Record = Rec(FirmwareStep.Unknown) };
        Assert.Equal(A.Finished, running.View().Main!.Action);
        var off = new Rig(SwitchedOff) { Record = Rec(FirmwareStep.Unknown) };
        Assert.Equal(A.Remove, off.View().Main!.Action);
        Assert.Empty(off.View().Lines);
        var gone = new Rig(Absent with { PluginServiceInstalled = true }) { Record = Rec(FirmwareStep.Unknown) };
        Assert.Equal([A.Done], gone.View().Buttons.Select(b => b.Action));
        Assert.Equal((FirmwareFlowText.OverTitle, FirmwareFlowText.Over), (gone.View().Title, gone.View().Text));
    }

    // ---- Logitech's installer ----

    [Theory]
    [InlineData(FirmwareStep.Installing)]
    [InlineData(FirmwareStep.Updating)]
    [InlineData(FirmwareStep.Checking)]
    [InlineData(FirmwareStep.Removing)]
    [InlineData(FirmwareStep.Undoing)]
    [InlineData(FirmwareStep.Unknown)]
    public async Task While_the_installer_runs_nothing_runs_and_after_15_minutes_one_way_out(FirmwareStep step)
    {
        var rig = new Rig(Open with { InstallerRunning = true }) { Record = Rec(step, false) };
        var view = rig.View();
        Assert.Empty(view.Buttons);
        Assert.Contains("restart the PC", view.Text);
        foreach (A action in Enum.GetValues<A>()) await rig.Run(action);
        Assert.Empty(rig.Calls);
        Assert.NotNull(rig.Record);

        rig.Now = rig.Now.AddMinutes(14.9);
        Assert.Empty(rig.View().Buttons);
        rig.Now = rig.Now.AddMinutes(0.1);
        var stuck = rig.View();
        Assert.Equal([A.StopFollowing], stuck.Buttons.Select(b => b.Action));
        Assert.True(stuck.Main!.NeedsConfirm);
        await rig.Run(A.StopFollowing, confirmed: false);
        Assert.NotNull(rig.Record);
        await rig.Run(A.StopFollowing);
        Assert.Null(rig.Record);
        Assert.Empty(rig.Calls);
    }

    [Fact]
    public void The_15_minutes_start_again_when_the_installer_has_ended()
    {
        var rig = new Rig(Open with { InstallerRunning = true }) { Record = Rec(FirmwareStep.Updating) };
        rig.View();
        rig.Now = rig.Now.AddMinutes(14);
        rig.Facts = Open;
        rig.View();
        rig.Facts = Open with { InstallerRunning = true };
        rig.View();
        rig.Now = rig.Now.AddMinutes(14);
        Assert.Empty(rig.View().Buttons);
    }

    [Fact]
    public async Task An_installer_that_appears_mid_way_stops_the_chain()
    {
        var rig = new Rig(Absent);
        rig.OnCall = _ => rig.Facts = rig.Facts with { InstallerRunning = true };
        await rig.Run(A.Start);
        Assert.Equal(["install"], rig.Calls);
        Assert.Equal(FirmwareStep.Installing, rig.Record!.Step);
    }

    [Fact]
    public async Task An_installer_that_starts_between_the_click_and_the_step_stops_it()
    {
        var rig = new Rig(Absent);
        rig.OnRead = read => { if (read == 2) rig.Facts = rig.Facts with { InstallerRunning = true }; };
        await rig.Run(A.Start);
        Assert.Empty(rig.Calls);
        Assert.Equal(FirmwareStep.Installing, rig.Record!.Step);
    }

    [Fact]
    public async Task An_installer_that_appears_during_the_switch_on_keeps_Options_plus_closed()
    {
        var rig = new Rig(SwitchedOff);
        rig.OnCall = _ => rig.Facts = rig.Facts with { InstallerRunning = true };
        await rig.Run(A.Start);
        Assert.Equal(["on"], rig.Calls);
        Assert.Equal(FirmwareStep.Installing, rig.Record!.Step);
    }

    [Fact]
    public async Task A_switch_on_that_says_fine_but_did_nothing_is_a_failure()
    {
        var rig = new Rig(SwitchedOff);
        rig.NoEffect.Add("on");
        await rig.Run(A.Start);
        Assert.Equal(["on"], rig.Calls);
        Assert.Equal(FirmwareFlowText.SwitchOnFailed, rig.View().Message);
        Assert.Equal(FirmwareStep.Installing, rig.Record!.Step);
    }

    [Fact]
    public async Task A_stuck_installer_with_nothing_followed_offers_only_the_download()
    {
        var rig = new Rig(Absent with { InstallerRunning = true });
        Assert.Empty(rig.View().Buttons);
        rig.Now = rig.Now.AddMinutes(15);
        Assert.Equal([A.DownloadFromLogitech], rig.View().Buttons.Select(b => b.Action));
        await rig.Run(A.DownloadFromLogitech);
        Assert.Empty(rig.Calls);
        Assert.Null(rig.Record);
    }

    [Fact]
    public async Task An_install_still_running_when_the_wait_ends_is_not_called_a_failure()
    {
        var rig = new Rig(Absent);
        rig.Results["install"] = new ActionResult(ActionOutcome.Failed);
        rig.OnCall = _ => rig.Facts = rig.Facts with { InstallerRunning = true };
        rig.View();
        await rig.Run(A.Start);
        Assert.Null(rig.View().Message);
        rig.Now = rig.Now.AddMinutes(15);
        Assert.Equal([A.StopFollowing], rig.View().Buttons.Select(b => b.Action));
    }

    // ---- install failures, battery ----

    [Theory]
    [InlineData(ActionOutcome.Failed, unchecked((int)0x8A150011), true, "doesn't match")]
    [InlineData(ActionOutcome.Failed, unchecked((int)0x80072EE7), true, "internet")]
    [InlineData(ActionOutcome.Failed, 1234, true, "0x000004D2")]
    [InlineData(ActionOutcome.Failed, null, false, "winget")]
    [InlineData(ActionOutcome.Declined, 1223, true, "declined")]
    public async Task Each_install_failure_has_its_words_and_offers_Logitechs_download(ActionOutcome outcome, int? code, bool winget, string words)
    {
        var rig = new Rig(Absent with { WingetAvailable = winget });
        rig.Results["install"] = new ActionResult(outcome, code);
        await rig.Run(A.Start);
        var view = rig.View();
        Assert.Contains(words, view.Message);
        Assert.Contains(view.Buttons, b => b.Action == A.DownloadFromLogitech);
        Assert.Contains("licence", view.Text);
        await rig.Run(A.DownloadFromLogitech);
        Assert.Equal(winget ? ["install"] : [], rig.Calls);

        rig.Facts = SwitchedOff; // installed by hand from the download
        Assert.DoesNotContain(rig.View().Buttons, b => b.Action == A.DownloadFromLogitech);
        await rig.Click(A.CarryOn);
        Assert.Equal(FirmwareStep.Updating, rig.Record!.Step);
    }

    [Fact]
    public async Task An_install_that_says_fine_but_is_not_there_is_a_failure()
    {
        var rig = new Rig(Absent);
        rig.NoEffect.Add("install");
        await rig.Run(A.Start);
        Assert.Equal(["install"], rig.Calls);
        Assert.NotNull(rig.View().Message);
        Assert.Equal(FirmwareStep.Installing, rig.Record!.Step);
    }

    [Theory]
    [InlineData(29, true)]
    [InlineData(30, false)]
    [InlineData(null, false)]
    public void Battery_warning_is_under_30(int? percent, bool warns)
    {
        foreach (var record in new[] { null, Rec(FirmwareStep.Installing), Rec(FirmwareStep.Updating) })
        {
            var rig = new Rig(SwitchedOff) { Record = record };
            rig.Status = StatusOf(rig.Now, null, null, percent, percent);
            var view = rig.View();
            Assert.Equal(warns, view.Warnings.Contains("Plug the mouse in first."));
            Assert.Equal(warns, view.Warnings.Contains("Charge the keyboard or put in fresh batteries first."));
            if (percent is { } p) Assert.Contains($"MX Master 4 battery: {p}%", view.Lines);
            Assert.NotNull(view.Main);
        }
    }

    [Theory]
    [InlineData(true, false, "Switch Options+ off")]
    [InlineData(false, true, "Remove Logi Options+")]
    public async Task Undo_that_needs_an_admin_prompt_can_be_left(bool had, bool keep, string main)
    {
        var rig = new Rig(SwitchedOff with { ServiceDisabled = false }) { Record = Rec(FirmwareStep.Undoing, had) };
        var view = rig.View();
        Assert.Equal(main, view.Main!.Label);
        Assert.Equal(keep, view.Buttons.Any(b => b.Action == A.Keep));
        var leave = Assert.Single(view.Buttons, b => b.Action == A.StopFollowing);
        Assert.False(leave.BringsAdminPrompt);
        Assert.Equal(FirmwareFlowText.ConfirmStop, leave.ConfirmQuestion);
        await rig.Run(A.StopFollowing, confirmed: false);
        Assert.NotNull(rig.Record);
        await rig.Run(A.StopFollowing);
        Assert.Null(rig.Record);
        Assert.Empty(rig.Calls);
    }

    [Theory]
    [InlineData(FirmwareStep.Installing, true)]
    [InlineData(FirmwareStep.Updating, true)]
    [InlineData(FirmwareStep.Checking, true)]
    [InlineData(FirmwareStep.Removing, true)]
    [InlineData(FirmwareStep.Undoing, false)]
    [InlineData(FirmwareStep.Unknown, true)]
    public void The_bar_names_the_step_and_carries_the_screens_own_Undo(FirmwareStep step, bool undo)
    {
        var view = new Rig(SwitchedOff) { Record = Rec(step) }.View();
        var bar = FirmwareRows.Bar(view.UnderWay, view)!;
        Assert.Equal("Firmware update not finished", bar.Title);
        Assert.Equal(view.Title, bar.Message);
        Assert.Equal("Carry on", bar.CarryOn);
        Assert.Equal(undo, bar.Undo is not null);
        Assert.Same(view.Undo, bar.Undo);
    }

    [Fact]
    public void No_record_no_bar()
    {
        var view = new Rig(SwitchedOff).View();
        Assert.Null(FirmwareRows.Bar(view.UnderWay, view));
    }

    // ---- the sweep ----

    [Fact]
    public async Task Every_screen_has_words_and_a_way_on()
    {
        var records = new List<FirmwareUpdateRecord?> { null };
        foreach (var step in Enum.GetValues<FirmwareStep>())
        foreach (bool had in new[] { true, false })
            records.Add(Rec(step, had));

        foreach (var record in records)
        for (int bits = 0; bits < 128; bits++)
        foreach (bool tray in new[] { true, false })
        {
            var facts = new OptionsPlusFacts((bits & 1) != 0, (bits & 2) != 0, (bits & 4) != 0, (bits & 8) != 0,
                (bits & 16) != 0, (bits & 32) != 0, (bits & 64) != 0);
            var rig = new Rig(facts) { Record = record };
            var view = rig.View(tray);
            string what = $"{record?.Step} had={record?.HadOptionsPlus} tray={tray} {facts}";
            Assert.False(string.IsNullOrWhiteSpace(view.Title), what);
            Assert.False(string.IsNullOrWhiteSpace(view.Text), what);
            Assert.True(view.Steps.Count == 4, what);
            Assert.True(view.Buttons.Any() || facts.InstallerRunning, what);
            foreach (var b in view.Buttons)
            {
                Assert.False(string.IsNullOrWhiteSpace(b.Label), what);
                if (record?.Step is FirmwareStep.Updating or FirmwareStep.Unknown || (record is not null && facts.Running))
                {
                    if (b.Action is A.Finished or A.Keep or A.Undo or A.Remove or A.RemovePluginService) Assert.True(b.NeedsConfirm, what + b.Action);
                }
            }

            // While an update is followed, somebody who cannot answer an admin prompt still has a button to press.
            if (record is not null && view.Buttons.Any()) Assert.True(view.Buttons.Any(b => !b.BringsAdminPrompt), what + " only admin: " + Names(view));

            // No click without the yes ends or removes anything while an update may be running.
            if (record?.Step is FirmwareStep.Updating or FirmwareStep.Unknown || facts.Running)
            {
                foreach (A action in Enum.GetValues<A>())
                {
                    var unasked = new Rig(facts) { Record = record };
                    await unasked.Run(action, confirmed: false);
                    Assert.DoesNotContain(unasked.Calls, c => c is "off" or "uninstall" or "plugin");
                }
            }

            // Every button offered does something when clicked, and leaves a screen with words.
            foreach (var b in view.Buttons.Where(b => b.Action != A.DownloadFromLogitech))
            {
                var click = new Rig(facts) { Record = record };
                await click.Run(b.Action);
                Assert.True(click.Calls.Count > 0 || click.Record?.Step != record?.Step || click.View().Message is not null,
                    what + " " + b.Action + " did nothing");
                if (facts.Running) Assert.DoesNotContain("install", click.Calls);
                if (facts.Installed) Assert.DoesNotContain("install", click.Calls);
            }
        }
    }
}
