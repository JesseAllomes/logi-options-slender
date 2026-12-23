using Slender.Engine;
using Slender.Engine.Firmware;
using T = Slender.Settings.Logic.FirmwareFlowText;

namespace Slender.Settings.Logic;

/// <summary>
/// The guided firmware update. Nothing happens except on a click: every screen is worked out from the record file and the PC as
/// it is now, so closing Settings, a crash or a restart anywhere needs no special case. A click writes the record, runs one short
/// action and looks at the PC again. Call it from one thread (the screen's).
/// </summary>
public sealed class FirmwareFlow(IOptionsPlusPc pc, IOptionsPlusActions actions, IFirmwareRecords records,
    Func<SlenderStatus?> status, Func<DateTimeOffset>? clock = null)
{
    private const string Mouse = "mx-master-4";
    private const string Keyboard = "ergo-k860";
    private const int LowBattery = 30;
    private static readonly TimeSpan InstallerStuck = TimeSpan.FromMinutes(15);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private bool _busy;
    private string? _running;
    // What went wrong, and what must still be true of the PC for it to be worth saying.
    private (string Text, Func<OptionsPlusFacts, bool> Holds)? _message;
    private DateTimeOffset? _installerSince;

    /// <summary>The screen for what is true now. Runs and writes nothing.</summary>
    public FirmwareView View(SlenderStatus? status, bool trayRunning, OptionsPlusFacts facts) =>
        View(records.Load(), status, trayRunning, facts);

    /// <summary>The same for a record already read, so the screen's thread never waits for the file.</summary>
    public FirmwareView View(FirmwareUpdateRecord? record, SlenderStatus? status, bool trayRunning, OptionsPlusFacts facts)
    {
        var view = Build(record, status, trayRunning, facts);
        return _busy ? view with { Main = null, Second = null, Undo = null, Leave = null, Message = null, Running = _running } : view;
    }

    /// <summary>
    /// A click. It does nothing when another one is running, when the screen for the facts as they are now does not offer it, or
    /// when that screen asks a question and <paramref name="confirmed"/> is false.
    /// </summary>
    public async Task RunAsync(FirmwareAction action, bool confirmed)
    {
        if (_busy) return;
        _busy = true;
        _running = T.Busy;
        try
        {
            var facts = await ReadAsync();
            var record = records.Load();
            var button = Build(record, status(), true, facts).Buttons.FirstOrDefault(b => b.Action == action);
            if (button is null || (button.NeedsConfirm && !confirmed) || action == FirmwareAction.DownloadFromLogitech) return;
            _message = null;
            await (action switch
            {
                FirmwareAction.Start => StartAsync(facts),
                FirmwareAction.CarryOn => CarryOnAsync(record!),
                FirmwareAction.OpenAgain => OpenAgainAsync(record!, facts),
                FirmwareAction.Finished => FinishedAsync(record!, facts),
                FirmwareAction.Remove => RemoveAsync(record!),
                FirmwareAction.RemovePluginService => RemovePluginServiceAsync(record!),
                FirmwareAction.Keep => KeepAsync(record!, facts),
                FirmwareAction.Undo => UndoAsync(record!, facts),
                _ => ClearAsync(), // Done, StopFollowing
            });
        }
        finally
        {
            _busy = false;
            _running = null;
        }
    }

    // ---- the actions. Each writes the record first and judges by what the PC looks like afterwards. ----

    private async Task StartAsync(OptionsPlusFacts facts)
    {
        var before = status()?.Devices
            .Where(d => d.Id is Mouse or Keyboard && d.Firmware is not null)
            .ToDictionary(d => d.Id, d => d.Firmware!) ?? [];
        var now = _clock();
        if (Save(new FirmwareUpdateRecord(FirmwareStep.Installing, now, now, facts.Installed, before)) is { } record)
        {
            await GetReadyAsync(record);
        }
    }

    private async Task CarryOnAsync(FirmwareUpdateRecord record)
    {
        if (Save(record with { StepAt = _clock() }) is { } saved) await GetReadyAsync(saved);
    }

    /// <summary>Step 1: only what is still missing of install, switch on and open; then on to Update.</summary>
    private async Task GetReadyAsync(FirmwareUpdateRecord record)
    {
        var facts = await ReadAsync();
        if (facts.InstallerRunning) return;
        // Running means it is there, whatever its uninstall entry says: nothing to install or open.
        if (!facts.Installed && !facts.Running)
        {
            if (!facts.WingetAvailable)
            {
                Say(T.NoWinget, f => !f.Installed);
                return;
            }

            var result = await Try(actions.InstallAsync, T.Installing);
            facts = await ReadAsync();
            if (facts.InstallerRunning) return; // only the wait is over: the screen says it still runs
            if (result.Outcome != ActionOutcome.Ok || !facts.Installed)
            {
                Say(InstallMessage(result, facts), f => !f.Installed);
                return;
            }
        }

        if (!facts.Running && !await OpenOptionsAsync()) return;
        Save(record with { Step = FirmwareStep.Updating, StepAt = _clock() });
    }

    private static string InstallMessage(ActionResult result, OptionsPlusFacts facts) => result switch
    {
        { Outcome: ActionOutcome.Declined } => T.Declined,
        _ when !facts.WingetAvailable => T.NoWinget,
        { Outcome: ActionOutcome.Ok } => T.NotInstalled,
        { Code: FirmwareCommands.HashMismatch } => T.HashMismatch,
        { Code: { } code } when FirmwareCommands.IsNoInternet(code) => T.NoInternet,
        _ => T.InstallFailed(result.Code),
    };

    /// <summary>Switches the service on when it is disabled, then opens Options+. False when that did not work.</summary>
    private async Task<bool> OpenOptionsAsync()
    {
        var facts = await ReadAsync();
        if (facts.InstallerRunning) return false;
        if (!facts.Running && facts.ServiceDisabled)
        {
            var on = await Try(actions.SwitchOnAsync, T.Busy);
            facts = await ReadAsync();
            if (on.Outcome != ActionOutcome.Ok || facts.ServiceDisabled)
            {
                Say(on.Outcome == ActionOutcome.Declined ? T.Declined : T.SwitchOnFailed, f => !f.Running);
                return false;
            }

            if (facts.InstallerRunning) return false;
        }

        if ((await Try(actions.OpenAsync, T.Busy)).Outcome == ActionOutcome.Ok) return true;
        Say(T.OpenFailed, f => !f.Running);
        return false;
    }

    private async Task OpenAgainAsync(FirmwareUpdateRecord record, OptionsPlusFacts facts)
    {
        if (Save(record with { StepAt = _clock() }) is not null) await OpenOptionsAsync();
    }

    private async Task FinishedAsync(FirmwareUpdateRecord record, OptionsPlusFacts facts)
    {
        // StepAt is "the user said finished": only a version read after it is a result. When Options+ has ended by itself and the
        // tray has taken the devices back already, what it read since the update began counts: it reads again only on a new connection.
        bool takenBack = record.Step == FirmwareStep.Updating && !facts.Running && status() is { PausedForOptionsPlus: false };
        if (Save(record with { Step = FirmwareStep.Checking, StepAt = takenBack ? record.StepAt : _clock() }) is null) return;
        if (!facts.Installed && !facts.Running) return;
        var result = await Try(actions.SwitchOffAsync, T.SwitchingOff);
        if (result.Outcome == ActionOutcome.Declined) Say(T.Declined, f => !IsOff(f));
        else if ((await ReadAsync()).Running) Say(T.StillRunning, f => f.Running);
    }

    private async Task RemoveAsync(FirmwareUpdateRecord record)
    {
        if (Save(record with { Step = FirmwareStep.Removing, StepAt = _clock() }) is not null) await UninstallAsync();
    }

    private async Task UninstallAsync()
    {
        var result = await Try(actions.UninstallAsync, T.Removing);
        if (!(await ReadAsync()).Installed) return; // only the entry being gone proves it
        Say(result switch
        {
            { Outcome: ActionOutcome.Declined } => T.Declined,
            { Code: FirmwareCommands.UninstallerNotFound } => T.UninstallerNotFound,
            _ => T.NotYetRemoved,
        }, f => f.Installed);
    }

    private async Task RemovePluginServiceAsync(FirmwareUpdateRecord record)
    {
        var step = record.Step == FirmwareStep.Undoing ? FirmwareStep.Undoing : FirmwareStep.Removing;
        if (Save(record with { Step = step, StepAt = _clock() }) is null) return;
        var result = await Try(actions.RemovePluginServiceAsync, T.Removing);
        if ((await ReadAsync()).PluginServiceInstalled)
        {
            Say(result.Outcome == ActionOutcome.Declined ? T.Declined : T.PluginNotRemoved, f => f.PluginServiceInstalled);
        }
    }

    private async Task KeepAsync(FirmwareUpdateRecord record, OptionsPlusFacts facts)
    {
        // The record is written back unchanged: it keeps its time, so versions already read stay results if this is declined.
        if (!IsOff(facts) && (Save(record) is null || !await SwitchOffAsync())) return;
        await ClearAsync();
    }

    private async Task UndoAsync(FirmwareUpdateRecord record, OptionsPlusFacts facts)
    {
        var undoing = record with { Step = FirmwareStep.Undoing, StepAt = _clock() };
        // Running without its uninstall entry: it cannot be removed, but it must not be left running either.
        if (record.HadOptionsPlus || (!facts.Installed && facts.Running))
        {
            if (!IsOff(facts) && (Save(undoing) is null || !await SwitchOffAsync())) return;
            await ClearAsync();
        }
        else if (!facts.Installed)
        {
            await ClearAsync();
        }
        else if (Save(undoing) is not null)
        {
            await UninstallAsync();
        }
    }

    /// <summary>The PC, read off the screen's thread.</summary>
    private Task<OptionsPlusFacts> ReadAsync() => Task.Run(pc.Read);

    private static bool IsOff(OptionsPlusFacts facts) => !facts.Running && facts.ServiceDisabled;

    private async Task<bool> SwitchOffAsync()
    {
        var result = await Try(actions.SwitchOffAsync, T.SwitchingOff);
        if (IsOff(await ReadAsync())) return true;
        Say(result.Outcome == ActionOutcome.Declined ? T.Declined : T.StillRunning, f => !IsOff(f));
        return false;
    }

    private Task ClearAsync()
    {
        if (!records.Clear()) Say(T.NotCleared, _ => true);
        return Task.CompletedTask;
    }

    /// <summary>The record when it was written; null when it was not, and then nothing may run.</summary>
    private FirmwareUpdateRecord? Save(FirmwareUpdateRecord record)
    {
        if (records.Save(record)) return record;
        Say(T.NotSaved, _ => true);
        return null;
    }

    private void Say(string text, Func<OptionsPlusFacts, bool> holds) => _message = (text, holds);

    private async Task<ActionResult> Try(Func<Task<ActionResult>> action, string running)
    {
        _running = running;
        try
        {
            return await action();
        }
        catch (Exception)
        {
            return new ActionResult(ActionOutcome.Failed);
        }
    }

    // ---- the screen ----

    private FirmwareView Build(FirmwareUpdateRecord? record, SlenderStatus? status, bool trayRunning, OptionsPlusFacts facts)
    {
        _installerSince = facts.InstallerRunning ? _installerSince ?? _clock() : null;
        var view = record switch
        {
            null => NotStarted(status, facts),
            { Step: FirmwareStep.Installing } => GetReady(record, status, facts),
            { Step: FirmwareStep.Updating } => Update(record, status, trayRunning, facts),
            { Step: FirmwareStep.Checking } => Check(record, status, trayRunning, facts),
            { Step: FirmwareStep.Removing } => Removing(record, facts),
            { Step: FirmwareStep.Undoing } => Undoing(record, facts),
            // Unreadable record: only the PC can be believed.
            _ when facts.Running => Update(record, status, trayRunning, facts),
            _ when facts.Installed => Check(record, status, trayRunning, facts),
            _ => Screen(T.OverTitle, T.Over, 4) with { Main = new(T.Done, FirmwareAction.Done) },
        };
        view = view with { Message = _message is { } m && m.Holds(facts) ? m.Text : null, UnderWay = record is not null };
        // Somebody who cannot answer an admin prompt is never stuck with an update being followed.
        if (record is not null && view.Buttons.Any() && view.Buttons.All(b => b.BringsAdminPrompt)) view = WithWayOut(view);
        if (!facts.InstallerRunning) return view;

        // Nothing may be started, ended or removed under Logitech's installer. After a long while there is one way out.
        var stuck = _clock() - _installerSince >= InstallerStuck;
        return view with
        {
            Title = T.InstallerTitle,
            Text = T.InstallerText,
            Main = !stuck ? null
                : record is null ? new(T.Download, FirmwareAction.DownloadFromLogitech)
                : new(T.StopFollowing, FirmwareAction.StopFollowing, T.ConfirmStop),
            Second = null,
            Undo = null,
            Leave = null,
        };
    }

    private static FirmwareView WithWayOut(FirmwareView view)
    {
        var stop = new FirmwareButton(T.StopFollowing, FirmwareAction.StopFollowing, T.ConfirmStop);
        return view.Second is null ? view with { Second = stop } : view with { Leave = stop };
    }

    /// <param name="now">The step under way, 0 to 3; -1 = none yet, 4 = all done.</param>
    private static FirmwareView Screen(string title, string text, int now) => new(title, text,
        T.Steps.Select((name, i) => new FirmwareStepRow(name,
            i < now ? FirmwareStepState.Done : i == now ? FirmwareStepState.Now : FirmwareStepState.Waiting)).ToList());

    /// <summary>A button that ends or removes Options+ (or its parts): it asks first while an update may be running.</summary>
    private static FirmwareButton Ending(string label, FirmwareAction action, FirmwareUpdateRecord record, OptionsPlusFacts facts, bool admin) =>
        new(label, action, record.Step is FirmwareStep.Updating or FirmwareStep.Unknown || facts.Running ? T.ConfirmFinished : null, admin);

    private static FirmwareButton Finish(string label, OptionsPlusFacts facts) =>
        new(label, FirmwareAction.Finished, T.ConfirmFinished, facts.Installed || facts.Running);

    private static FirmwareButton KeepButton(FirmwareUpdateRecord record, OptionsPlusFacts facts) =>
        Ending(T.Keep, FirmwareAction.Keep, record, facts, !IsOff(facts));

    private static FirmwareButton UndoButton(string label, FirmwareUpdateRecord record, OptionsPlusFacts facts) =>
        Ending(label, FirmwareAction.Undo, record, facts, record.HadOptionsPlus ? !IsOff(facts) : facts.Installed || facts.Running);

    private static FirmwareView NotStarted(SlenderStatus? status, OptionsPlusFacts facts) =>
        WithBatteries(Screen(T.StartTitle, facts.Installed ? T.StartInstalled : T.StartAbsent, -1), status) with
        {
            Main = new(T.Start, FirmwareAction.Start, BringsAdminPrompt: !facts.Installed || facts.ServiceDisabled),
        };

    private static FirmwareView GetReady(FirmwareUpdateRecord record, SlenderStatus? status, OptionsPlusFacts facts) =>
        WithBatteries(Screen(T.ReadyTitle, facts.Installed ? T.ReadyInstalled : T.ReadyAbsent, facts.Installed ? 1 : 0), status) with
        {
            Main = new(T.CarryOn, FirmwareAction.CarryOn, BringsAdminPrompt: !facts.Running && (!facts.Installed || facts.ServiceDisabled)),
            Second = facts.Installed ? null : new(T.Download, FirmwareAction.DownloadFromLogitech),
            Undo = UndoButton(T.Undo, record, facts),
        };

    private static FirmwareView Update(FirmwareUpdateRecord record, SlenderStatus? status, bool trayRunning, OptionsPlusFacts facts)
    {
        string text = facts.Running ? trayRunning && status?.PausedForOptionsPlus == true ? T.UpdateReady : T.UpdateWait
            : facts.Installed ? T.UpdateClosed : T.UpdateGone;
        var open = new FirmwareButton(facts.Running ? T.OpenOptions : T.OpenAgain, FirmwareAction.OpenAgain,
            BringsAdminPrompt: !facts.Running && facts.ServiceDisabled);
        var finish = Finish(T.Finished, facts);
        bool closed = !facts.Running && facts.Installed;
        return WithBatteries(Screen(T.UpdateTitle, text, 1), status) with
        {
            Main = closed ? open : finish,
            Second = closed ? finish : facts.Installed ? open : null,
            Undo = UndoButton(T.Undo, record, facts),
        };
    }

    private static FirmwareView Check(FirmwareUpdateRecord record, SlenderStatus? status, bool trayRunning, OptionsPlusFacts facts)
    {
        if (facts.Running)
        {
            return Screen(T.CheckTitle, T.CheckRunning, 2) with
            {
                Main = Finish(T.SwitchOff, facts),
                Second = KeepButton(record, facts),
                Undo = UndoButton(T.Undo, record, facts),
            };
        }

        var view = facts.Installed
            ? Screen(T.CheckTitle, T.CheckInstalled, 2) with
            {
                Main = Ending(T.Remove, FirmwareAction.Remove, record, facts, true),
                Second = KeepButton(record, facts),
                Undo = UndoButton(T.Undo, record, facts),
            }
            : Gone(Screen(T.CheckTitle, T.CheckGone, 2), record, facts);
        return record.Step == FirmwareStep.Checking ? view with { Lines = Results(record, status, trayRunning) } : view;
    }

    private static FirmwareView Removing(FirmwareUpdateRecord record, OptionsPlusFacts facts) => facts.Installed
        ? Screen(T.RemoveTitle, T.RemovePending, 3) with
        {
            Main = Ending(T.RemoveAgain, FirmwareAction.Remove, record, facts, true),
            Second = KeepButton(record, facts),
            Undo = UndoButton(T.Undo, record, facts),
        }
        : Gone(Screen(T.RemoveTitle, Removed(facts), facts.PluginServiceInstalled ? 3 : 4), record, facts);

    private static FirmwareView Undoing(FirmwareUpdateRecord record, OptionsPlusFacts facts)
    {
        if (!facts.Installed && !facts.Running) return Gone(Screen(T.UndoTitle, Removed(facts), facts.PluginServiceInstalled ? 3 : 4), record, facts);
        return record.HadOptionsPlus || !facts.Installed // running without its uninstall entry can only be switched off
            ? Screen(T.UndoTitle, T.UndoOff, 3) with { Main = UndoButton(T.SwitchOff, record, facts) }
            : Screen(T.UndoTitle, T.UndoRemove, 3) with { Main = UndoButton(T.Remove, record, facts), Second = KeepButton(record, facts) };
    }

    /// <summary>Options+ is not installed: the plug-in service if it is left, and always Done.</summary>
    private static FirmwareView Gone(FirmwareView view, FirmwareUpdateRecord record, OptionsPlusFacts facts)
    {
        var done = new FirmwareButton(T.Done, FirmwareAction.Done);
        return facts.PluginServiceInstalled
            ? view with { Main = Ending(T.RemovePluginService, FirmwareAction.RemovePluginService, record, facts, true), Second = done }
            : view with { Main = done };
    }

    private static string Removed(OptionsPlusFacts facts) =>
        T.Removed + (facts.DownloadAssistantInstalled ? T.AssistantStays : "") + (facts.PluginServiceInstalled ? T.PluginLeft : "");

    private static FirmwareView WithBatteries(FirmwareView view, SlenderStatus? status)
    {
        var lines = new List<string>();
        var warnings = new List<string>();
        foreach (var device in status?.Devices ?? [])
        {
            if (device.Id is not (Mouse or Keyboard) || device.BatteryPercent is not { } percent) continue;
            lines.Add($"{device.Name} battery: {percent}%");
            if (percent < LowBattery) warnings.Add(device.Id == Mouse ? T.PlugMouse : T.ChargeKeyboard);
        }

        return view with { Lines = lines, Warnings = warnings };
    }

    /// <summary>One line per device; a version counts only when it was read after the user said "finished".</summary>
    private static List<string> Results(FirmwareUpdateRecord record, SlenderStatus? status, bool trayRunning)
    {
        if (!trayRunning) return [T.TrayNotRunning];
        var lines = new List<string>();
        foreach (var (id, name) in new[] { (Mouse, "MX Master 4"), (Keyboard, "ERGO K860") })
        {
            var device = status?.Devices.FirstOrDefault(d => d.Id == id);
            string? before = record.Before.GetValueOrDefault(id);
            if (before is null && device is null) continue;
            if (device is { Firmware: { } now, FirmwareReadAt: { } at } && at > record.StepAt)
            {
                lines.Add(before is null ? $"{name}: now {FirmwareText.Friendly(now)}"
                    : before == now ? $"{name}: No change: still {FirmwareText.Friendly(now)}"
                    : $"{name}: {FirmwareText.Friendly(before)} to {FirmwareText.Friendly(now)}");
            }
            else
            {
                lines.Add($"{name}: {(id == Mouse ? T.MoveMouse : T.PressKey)}");
            }
        }

        return lines;
    }
}
