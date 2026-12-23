using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Slender.Engine.Firmware;
using Slender.Settings.Logic;
using Slender.Settings.Services;
using Slender.Settings.Views;
using Slender.Sync;

namespace Slender.Settings;

/// <summary>
/// The General page's Options+ and Firmware sections, the unfinished-update bar, their questions and the timer. It draws what
/// <see cref="FirmwareFlow"/> and <see cref="FirmwareRows"/> say and decides nothing. Everything here runs on the UI thread;
/// only the reads of the PC leave it. The controls are made anew on each draw, so nothing keeps hold of one.
/// </summary>
public sealed partial class MainWindow
{
    private readonly OptionsPlusPc _firmwarePc = new();
    private readonly OptionsPlusActions _firmwareActions = new();
    private readonly FirmwareRecords _firmwareRecords = new(new FirmwareUpdateStore(SyncPaths.StateDirectory));
    private FirmwareFlow? _firmwareFlow;

    private OptionsPlusFacts? _firmwareFacts;     // the last read; null until the first one has come back
    private OptionsPlusStatus? _optionsStatus;
    private int _firmwareGeneration;              // a read begun before a click began or ended is out of date
    private bool _firmwareReading;
    private bool _firmwareClicking;               // one question or action at a time
    private bool _firmwareScroll;                 // Carry on was pressed: bring the section into view
    private bool _firmwareClosed;
    private FirmwareUpdateRecord? _firmwareRecord; // as last read, off this thread: a held file costs a wait. Clicks read it again
    private bool _firmwareRecordRead;
    private DispatcherQueueTimer? _firmwareTimer;

    private StackPanel? _optionsPanel;            // on the General page while it is shown
    private StackPanel? _firmwarePanel;
    private string? _firmwareDrawn;

    private InfoBar _infoFirmware = null!;
    private string? _firmwareBarDrawn;

    private FirmwareFlow Flow => _firmwareFlow ??= new FirmwareFlow(_firmwarePc, _firmwareActions, _firmwareRecords, () => _status.Status);

    private void BuildOptionsPlusSection()
    {
        _optionsPanel = new StackPanel();
        PagePanel.Children.Add(_optionsPanel);
    }

    private void BuildFirmwareSection()
    {
        var panel = new StackPanel();
        panel.Loaded += (_, _) => ScrollToFirmware(panel);
        _firmwarePanel = panel;
        PagePanel.Children.Add(panel);
    }

    private void DropFirmwarePanels()
    {
        _optionsPanel = null;
        _firmwarePanel = null;
        _firmwareDrawn = null;
        if (_page != Page.General)
        {
            _firmwareScroll = false;
        }
    }

    private void CloseFirmware()
    {
        _firmwareClosed = true;
        _firmwareTimer?.Stop();
        DropFirmwarePanels();
    }

    // ---- reading ----

    /// <summary>Reads the PC off the UI thread, then draws. Skipped while a read is still going; never throws.</summary>
    private async Task RefreshFirmwareAsync()
    {
        if (_firmwareClosed || _firmwareReading || _popoverActive || !_ready)
        {
            return;
        }

        _firmwareReading = true;
        try
        {
            await ReadFirmwareAsync(always: _page == Page.General);
        }
        finally
        {
            _firmwareReading = false;
        }

        DrawFirmware();
    }

    /// <summary>Reads the update record, and the PC too when <paramref name="always"/> or while an update is followed.</summary>
    private async Task ReadFirmwareAsync(bool always = true)
    {
        int generation = _firmwareGeneration;
        try
        {
            var (record, facts, options) = await Task.Run<(FirmwareUpdateRecord?, OptionsPlusFacts?, OptionsPlusStatus?)>(() =>
            {
                var r = _firmwareRecords.Load();
                return always || r is not null ? (r, _firmwarePc.Read(), ReadOptionsStatus()) : (r, null, null);
            });
            if (generation == _firmwareGeneration)
            {
                _firmwareRecord = record;
                _firmwareRecordRead = true;
                if (facts is not null)
                {
                    _firmwareFacts = facts;
                    _optionsStatus = options;
                }
            }
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
        }
    }

    private static OptionsPlusStatus? ReadOptionsStatus()
    {
        try
        {
            return OptionsPlusState.Read();
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            return null;
        }
    }

    // ---- the timer ----

    private bool FirmwareOnScreen() =>
        !_firmwareClosed && !_popoverActive && _ready && _page == Page.General && AppWindow.IsVisible && !NativeMethods.IsIconic(_hwnd);

    /// <summary>Starts or stops the 2 s re-read, from what is on screen and what is going on.</summary>
    private void SyncFirmwareTimer()
    {
        if (_firmwareClosed)
        {
            return;
        }

        try
        {
            bool poll = FirmwareRows.Poll(FirmwareOnScreen(), _firmwareRecord is not null, _firmwareClicking,
                _firmwareFacts?.InstallerRunning == true);
            if (!poll)
            {
                _firmwareTimer?.Stop();
                return;
            }

            if (_firmwareTimer is null)
            {
                _firmwareTimer = DispatcherQueue.CreateTimer();
                _firmwareTimer.Interval = TimeSpan.FromSeconds(2);
                _firmwareTimer.Tick += (_, _) => OnFirmwareTick();
            }

            if (!_firmwareTimer.IsRunning)
            {
                _firmwareTimer.Start();
                _ = RefreshFirmwareAsync();
            }
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
        }
    }

    private void OnFirmwareTick()
    {
        try
        {
            SyncFirmwareTimer();
            if (_firmwareTimer?.IsRunning == true)
            {
                _status.Reread(); // the tray's state and status.json, without waiting for its Changed
                _ = RefreshFirmwareAsync();
            }
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
        }
    }

    // ---- drawing ----

    private FirmwareView? CurrentFirmwareView() =>
        _firmwareFacts is { } facts ? Flow.View(_firmwareRecord, _status.Status, _status.TrayRunning, facts) : null;

    /// <summary>Redraws the bar and, when what they show has changed, the two sections. Never throws.</summary>
    private void DrawFirmware()
    {
        if (_firmwareClosed || _popoverActive || !_ready)
        {
            return;
        }

        try
        {
            UpdateInfoBars();
            if (_page == Page.General && _firmwarePanel is { } panel && _optionsPanel is { } options)
            {
                DrawFirmwareSections(options, panel);
            }
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
        }

        SyncFirmwareTimer();
    }

    private void DrawFirmwareSections(StackPanel options, StackPanel panel)
    {
        bool record = _firmwareRecord is not null;
        var devices = FirmwareRows.Devices(_status.Status, TimeZoneInfo.Local);
        var view = CurrentFirmwareView();
        var squash = _optionsStatus is { } status
            ? FirmwareRows.Squash(status, record, _firmwareFacts?.InstallerRunning == true)
            : null;

        bool look = _config.Config.CheckFirmwarePage;
        string? line = look
            ? FirmwareRows.PageLine(_status.Status?.FirmwarePage, _status.Status?.Devices.FirstOrDefault(d => d.Id == DeviceIds.Mouse)?.Firmware,
                DateTimeOffset.UtcNow, TimeZoneInfo.Local)
            : null;

        string drawn = string.Join('\n', [view is null ? "" : FirmwareRows.Signature(view), squash?.ToString(), $"{look} {line}", .. devices.Select(d => d.ToString())]);
        if (drawn != _firmwareDrawn)
        {
            options.Children.Clear();
            if (squash is not null)
            {
                AddSquashRow(options, squash);
            }

            panel.Children.Clear();
            AddSection(FirmwareRows.Section, panel);
            foreach (FirmwareDeviceRow device in devices)
            {
                var row = new StackPanel();
                ToolTipService.SetToolTip(row, device.Raw);
                AddRow(device.Title, device.Text, new TextBlock(), row);
                panel.Children.Add(row);
            }

            var notes = QuietButton(FirmwareRows.ReleaseNotesButton);
            notes.Click += (_, _) => OpenWebPage(FirmwarePage.Url);
            AddRow(FirmwareRows.ReleaseNotesTitle, FirmwareRows.ReleaseNotesText, notes, panel);
            AddRow(FirmwareRows.PageSwitchTitle, FirmwareRows.PageSwitchText, PageToggle(FirmwareRows.PageSwitchTitle, look, on =>
            {
                _config.Update(x => x with { CheckFirmwarePage = on });
                DispatcherQueue.TryEnqueue(DrawFirmware); // after this handler: drawing replaces the switch
            }), panel);
            if (line is not null)
            {
                var found = Ui.Text(line, 12, Ui.Muted);
                found.TextWrapping = TextWrapping.Wrap;
                found.Margin = new Thickness(0, 6, 0, 6);
                panel.Children.Add(found);
            }

            if (view is null)
            {
                panel.Children.Add(Working(FirmwareRows.Reading));
            }
            else
            {
                AddUpdateRow(panel, view);
            }

            _firmwareDrawn = drawn;
        }

        ScrollToFirmware(panel);
    }

    private void AddUpdateRow(StackPanel panel, FirmwareView view)
    {
        var block = new StackPanel { Spacing = 6, Padding = new Thickness(0, 12, 0, 12) };
        if (view.UnderWay)
        {
            var steps = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18, Margin = new Thickness(0, 0, 0, 6) };
            foreach (FirmwareStepRow step in view.Steps)
            {
                var label = Ui.Text($"{FirmwareRows.StepMark(step.State)} {step.Name}", 12,
                    step.State == FirmwareStepState.Waiting ? Ui.Muted : Ui.Ink);
                AutomationProperties.SetName(label, FirmwareRows.StepSpoken(step));
                steps.Children.Add(label);
            }

            block.Children.Add(steps);
        }

        block.Children.Add(Wrapped(view.Title, 14, Ui.Ink));
        block.Children.Add(Wrapped(view.Text, 12, Ui.Muted));
        foreach (string line in view.Lines)
        {
            block.Children.Add(Wrapped(line, 12, Ui.Ink));
        }

        foreach (string warning in view.Warnings)
        {
            block.Children.Add(Wrapped(warning, 12, Ui.Warn));
        }

        if (view.Message is { } message)
        {
            block.Children.Add(Wrapped(message, 12, Ui.Warn));
        }

        if (view.Running is { } running)
        {
            block.Children.Add(Working(running));
        }
        else
        {
            foreach (FirmwareButton button in view.Buttons)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                var control = QuietButton(button.Label);
                control.Click += async (_, _) => await OnFirmwareClickAsync(button);
                line.Children.Add(control);
                if (button.BringsAdminPrompt)
                {
                    var note = Ui.Text(FirmwareRows.AdminNote, 12, Ui.Muted);
                    note.VerticalAlignment = VerticalAlignment.Center;
                    line.Children.Add(note);
                }

                block.Children.Add(line);
            }
        }

        panel.Children.Add(block);
        panel.Children.Add(new Border { Height = 1, Background = Ui.Rule, Opacity = 0.6 });
    }

    private void AddSquashRow(StackPanel options, SquashRow row)
    {
        AddSection(FirmwareRows.OptionsSection, options);
        var squash = QuietButton(row.Label);
        squash.IsEnabled = row.Enabled;
        AutomationProperties.SetName(squash, "Squash Logi Options+: turn it fully off");
        squash.Click += async (_, _) =>
        {
            squash.IsEnabled = false; // the redraw after the click brings it back
            await SquashOptionsPlusAsync();
        };
        AddRow(row.Title, row.Help, squash, options);
    }

    private static Button QuietButton(string label) => new() { Content = label, Style = Ui.Res<Style>("QuietButtonStyle") };

    private static TextBlock Wrapped(string text, double size, Microsoft.UI.Xaml.Media.Brush brush)
    {
        var block = Ui.Text(text, size, brush);
        block.TextWrapping = TextWrapping.Wrap;
        return block;
    }

    private static FrameworkElement Working(string what)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 8, 0, 8) };
        line.Children.Add(new ProgressRing { IsActive = true, Width = 20, Height = 20 });
        var text = Ui.Text(what, 12, Ui.Muted);
        text.VerticalAlignment = VerticalAlignment.Center;
        line.Children.Add(text);
        return line;
    }

    /// <summary>After Carry on, once the section is in the window and the PC has been read.</summary>
    private void ScrollToFirmware(StackPanel panel)
    {
        if (!_firmwareScroll || _firmwareFacts is null || !panel.IsLoaded || !ReferenceEquals(panel, _firmwarePanel))
        {
            return;
        }

        _firmwareScroll = false;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            try
            {
                if (panel.IsLoaded)
                {
                    panel.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0 });
                }
            }
            catch (Exception e)
            {
                CrashLog.Write(e);
            }
        });
    }

    // ---- the bar ----

    private void BuildFirmwareBar()
    {
        _infoFirmware = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = false };
        _firmwareBarDrawn = null;
    }

    /// <summary>The unfinished-update bar, or in its place the "Logi Options+ is running" one.</summary>
    private void UpdateFirmwareBar()
    {
        try
        {
            bool record = _firmwareRecord is not null;
            // Not before the record was read: its Quit button could stop an update.
            _infoOptions.IsOpen = _firmwareRecordRead && FirmwareRows.ShowRunningBar(record, _status.OptionsPlusRunning);
            FirmwareBar? bar = FirmwareRows.Bar(record, record ? CurrentFirmwareView() : null);
            _infoFirmware.IsOpen = bar is not null;
            if (bar is null || bar.ToString() == _firmwareBarDrawn)
            {
                return;
            }

            _infoFirmware.Title = bar.Title;
            _infoFirmware.Message = bar.Message;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 12) };
            var carryOn = QuietButton(bar.CarryOn);
            carryOn.Click += (_, _) => ShowFirmwareSection();
            buttons.Children.Add(carryOn);
            if (bar.Undo is { } undo)
            {
                var control = QuietButton(undo.Label);
                control.Click += async (_, _) => await OnFirmwareClickAsync(undo);
                buttons.Children.Add(control);
            }

            _infoFirmware.Content = buttons;
            _firmwareBarDrawn = bar.ToString();
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
        }
    }

    /// <summary>The bar's Carry on: goes to the section and runs nothing.</summary>
    private void ShowFirmwareSection()
    {
        _firmwareScroll = true;
        if (_page == Page.General && _firmwarePanel is { } panel)
        {
            ScrollToFirmware(panel);
            return;
        }

        OpenPage(Page.General);
    }

    // ---- clicks ----

    /// <summary>Every button of the section and the bar.</summary>
    private async Task OnFirmwareClickAsync(FirmwareButton button)
    {
        if (button.Action == FirmwareAction.DownloadFromLogitech)
        {
            OpenWebPage(FirmwareCommands.DownloadUrl);
            return;
        }

        if (_firmwareClicking)
        {
            return;
        }

        _firmwareClicking = true;
        try
        {
            bool confirmed = false;
            if (button.ConfirmQuestion is { } question)
            {
                confirmed = await AskAsync(question, FirmwareRows.Answers(button.Action));
                if (!confirmed)
                {
                    return;
                }
            }

            _firmwareGeneration++;
            Task run = Flow.RunAsync(button.Action, confirmed);
            DrawFirmware();
            await run;
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
        }
        finally
        {
            await EndFirmwareClickAsync();
        }
    }

    /// <summary>Reads the PC again and draws, whatever happened: no screen is left without its buttons.</summary>
    private async Task EndFirmwareClickAsync()
    {
        _firmwareGeneration++;
        if (!_firmwareClosed)
        {
            await ReadFirmwareAsync();
        }

        _firmwareClicking = false;
        _firmwareDrawn = null;
        DrawFirmware();
    }

    /// <summary>Squash: Options+ switched fully off. Asks first when it runs, then looks again before doing anything.</summary>
    private async Task SquashOptionsPlusAsync()
    {
        if (_firmwareClicking)
        {
            return;
        }

        _firmwareClicking = true;
        try
        {
            bool confirmed = false;
            if (await Task.Run(ReadOptionsStatus) == OptionsPlusStatus.Running)
            {
                confirmed = await AskAsync(FirmwareFlowText.ConfirmFinished, FirmwareRows.Answers(FirmwareAction.Finished));
                if (!confirmed)
                {
                    return;
                }
            }

            var (facts, status) = await Task.Run(() => (_firmwarePc.Read(), ReadOptionsStatus()));
            if (status is { } now && !_firmwareClosed
                && FirmwareRows.MaySquash(confirmed, now, _firmwareRecords.Load() is not null, facts.InstallerRunning))
            {
                await _firmwareActions.SwitchOffAsync();
            }
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
        }
        finally
        {
            await EndFirmwareClickAsync();
        }
    }

    /// <summary>The "Logi Options+ is running" bar's button.</summary>
    private async Task QuitOptionsPlusAsync(Button quit)
    {
        if (_firmwareClicking)
        {
            return;
        }

        _firmwareClicking = true;
        try
        {
            quit.IsEnabled = false;
            bool confirmed = await AskAsync(FirmwareFlowText.ConfirmFinished, FirmwareRows.Answers(FirmwareAction.Finished));
            if (FirmwareRows.MayQuit(confirmed, _firmwareRecords.Load() is not null))
            {
                await Task.Run(StatusMonitor.QuitOptionsPlus);
                _status.Reread();
            }
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
        }
        finally
        {
            quit.IsEnabled = true;
            await EndFirmwareClickAsync();
        }
    }

    /// <summary>One yes-or-no question. False too when it cannot be asked, for example with another dialog open.</summary>
    private async Task<bool> AskAsync(string question, (string Yes, string No) answers)
    {
        try
        {
            if (_firmwareClosed || Root.XamlRoot is null)
            {
                return false;
            }

            var dialog = new ContentDialog
            {
                Title = new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = answers.Yes,
                CloseButtonText = answers.No,
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Root.XamlRoot,
                RequestedTheme = ElementTheme.Dark,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            return false;
        }
    }

    private static void OpenWebPage(string url)
    {
        try
        {
            using Process? p = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            CrashLog.Write(e);
        }
    }
}
