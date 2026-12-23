using System.Collections.Concurrent;
using Slender.Engine;
using Slender.Engine.Battery;
using Slender.Engine.Config;
using Slender.Engine.Firmware;
using Slender.Hidpp;
using Slender.Tray.Native;

namespace Slender.Tray;

/// <summary>
/// The tray without WinForms: a hidden window owns a Shell_NotifyIcon icon, timers are WM_TIMER, and the menu is a native
/// popup built on demand. The caller owns the mouse (starts and disposes it); this class only subscribes to it. Events from
/// worker threads are marshalled to the UI thread with a queue plus one posted window message.
/// Left click starts the settings app in popover mode; right click shows the menu.
/// </summary>
public sealed class TrayApplication : IDisposable
{
    private const uint WM_TRAY = Win32.WM_APP + 1, WM_POST = Win32.WM_APP + 2;
    private const nuint TimerBattery = 1, TimerKeyboard = 2, TimerGuard = 3, TimerWatchdog = 4, TimerLockKeys = 5, TimerBadge = 6, TimerConfigNotice = 7, TimerWaitingEdits = 8;
    private const uint CmdHaptics = 3, CmdLaunch = 4, CmdSettings = 5, CmdQuit = 6, CmdUpdateApply = 7, CmdUpdateCheck = 8, CmdHeadsetMute = 9,
        CmdBudsNoiseBase = 20, CmdBudsFind = 30, CmdBudsSettings = 31;
    private const string WindowClass = UpdateMessages.TrayWindowClass;

    private static readonly uint BatteryIntervalMs = (uint)TimeSpan.FromMinutes(5).TotalMilliseconds;
    private static readonly uint KeyboardBatteryIntervalMs = (uint)TimeSpan.FromMinutes(10).TotalMilliseconds;
    private const uint LockKeyPollMs = 250;
    private const int VkCapital = 0x14, VkNumLock = 0x90;
    private const uint ConfigNoticeDelayMs = 30_000;
    private static readonly uint GuardIntervalMs = (uint)OptionsPlusGuard.PollInterval.TotalMilliseconds;

    // The window procedure is a static unmanaged callback; there is exactly one tray window per process.
    private static TrayApplication? s_current;

    private readonly IConfigStore _store;
    private readonly ILogiMouse? _mouse;
    private readonly ILogiKeyboard? _keyboard;
    private readonly OptionsPlusGuard? _guard;
    private readonly IForegroundApp? _foreground;
    private readonly StatusPublisher _status;
    private readonly ConfigFileWatcher? _watcher;
    private readonly WaitingEdits _waitingEdits;
    private readonly StartupRegistration _startup;
    private readonly MemoryWatchdog? _watchdog;
    private readonly ILog _log;
    private readonly ConcurrentQueue<Action> _posted = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly uint _taskbarCreated;
    private readonly uint _updateCheckMessage, _updateApplyMessage, _forgetDeviceMessage, _headsetRefreshMessage, _headsetSetMessage, _headsetPreviewRingMessage, _ringSoundPreviewMessage,
        _budsRefreshMessage, _budsSetMessage, _budsFindMessage;

    private nint _hwnd;
    private nint _icon;
    private int _iconSize;
    private readonly TrayBadgeController _badge = new();
    private bool _badgeTimerOn;
    private bool _iconAdded;
    private SlenderConfig _config;
    private bool _connected;
    private BatteryStatus? _battery;
    private int? _dpi;
    private Slender.Hidpp.DpiCapabilities? _dpiCaps; // what the engine read from the sensor this connection
    private DateTimeOffset? _lastRing;                // the last 3CX ring-start (docs/3cx-ringer.md), kept in status.json for Settings
    private string? _lastRingSource;
    private (DateTimeOffset At, string Version, bool Headset)? _extension; // the 3CX extension's last "here", for Settings
    private MouseValues? _mouseValues;
    private readonly FirmwareTracker _mouseFirmware, _keyboardFirmware; // the version is kept across disconnects
    private readonly FirmwareUpdateStore? _firmwareUpdate; // read only: Settings writes it
    private bool _keyboardConnected;
    private BatteryStatus? _keyboardBattery;
    private readonly BatteryAlertState _batteryAlerts = new();
    private readonly BatteryHistory _batteryHistory;
    private BatteryEstimate? _mouseEstimate, _keyboardEstimate;
    private string _tip = "Slender";
    private bool _paused;
    private StartNotices _notices;
    private ConfigNotice? _configNotice; // config.json was moved aside: one balloon, waiting for the icon
    private (bool On, int? Channel, long At)? _fnLockWaiting; // read from the keyboard while newer settings waited to be taken up
    private bool _lookingForUpdate; // the firmware balloon may be next: a config balloon now would be replaced by it
    private bool _disposed;
    private string _statusText = string.Empty;
    private string _keyboardText = string.Empty;
    private string _headsetText = string.Empty;
    private Slender.Engine.Devices.DevicePresence? _budsPresence;
    private UpdateCoordinator? _updates;
    private bool _readyBalloonShown, _pageBalloonShown;
    private readonly FirmwarePageLook? _pageLook; // the weekly look at Logitech's firmware page; does nothing until switched on
    private readonly Action? _lookAtPage; // its tick, made once so that a timer tick allocates nothing
    private readonly LockKeyIndicatorState _lockKeys = new();

    public unsafe TrayApplication(IConfigStore store, ILogiMouse? mouse, StartupRegistration? startup = null, IForegroundApp? foreground = null, ILog? log = null, ILogiKeyboard? keyboard = null, OptionsPlusGuard? guard = null, MemoryWatchdog? watchdog = null, string? statusPath = null, SlenderConfig? config = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _mouse = mouse;
        _keyboard = keyboard;
        _guard = guard;
        _foreground = foreground;
        _watchdog = watchdog;
        _log = log ?? NullLog.Instance;
        _batteryHistory = new BatteryHistory(statusPath is null ? null : Path.Combine(Path.GetDirectoryName(statusPath) ?? string.Empty, "battery-history.json"), log: _log);
        string? stateDirectory = statusPath is null ? null : Path.GetDirectoryName(statusPath);
        var firmwareHistory = stateDirectory is null ? null : new FirmwareHistoryStore(stateDirectory, _log);
        _firmwareUpdate = stateDirectory is null ? null : new FirmwareUpdateStore(stateDirectory, _log);
        _mouseFirmware = new FirmwareTracker("mx-master-4", ct => _mouse?.GetFirmwareVersionAsync(ct) ?? Task.FromResult<string?>(null),
            firmwareHistory, Post, () => _status!.Changed(), _log);
        _keyboardFirmware = new FirmwareTracker("ergo-k860", ct => _keyboard?.GetFirmwareVersionAsync(ct) ?? Task.FromResult<string?>(null),
            firmwareHistory, Post, () => _status!.Changed(), _log);
        if (stateDirectory is not null)
        {
            string version = typeof(TrayApplication).Assembly.GetName().Version?.ToString(3) ?? "0";
            _pageLook = new FirmwarePageLook(new FirmwarePageStore(stateDirectory, _log), () => new FirmwarePageClient(version),
                Post, () => _status!.Changed(), TellFirmwarePage, () => _config!.CheckFirmwarePage, MayLookForFirmware,
                () => _mouseFirmware.Info?.Version, () => _iconAdded, _log);
            _lookAtPage = () => _pageLook.Tick(_lifetime.Token);
        }

        _status = new StatusPublisher(
            () => new StatusSnapshot(
                _connected, _battery?.Percent, _battery?.Charging ?? false, _foreground?.ProcessName,
                _keyboardConnected, _keyboardBattery?.Percent, _keyboardBattery?.Charging ?? false, _paused, _dpi,
                _updates?.CurrentVersion, _updates?.AvailableVersion, _updates?.UpdateReady ?? false, _mouseValues, _keyboard?.CurrentChannel,
                _mouseFirmware.Info, _keyboardFirmware.Info, WheelModeText(_mouse?.WheelMode ?? WheelMode.Unknown),
                ToHostStates(_mouse?.Hosts), ToHostStates(_keyboard?.Hosts),
                _mouseEstimate?.Text, _keyboardEstimate?.Text, _dpiCaps, DeviceList?.Invoke(), _lastRing, _lastRingSource, HeadsetInfo?.Invoke(),
                StatusPublisher.ChargeText(_battery), StatusPublisher.ChargeText(_keyboardBattery), Buds: BudsInfo?.Invoke(),
                RingExtensionSeen: _extension?.At, RingExtensionVersion: _extension?.Version, RingExtensionHeadset: _extension?.Headset,
                FirmwarePage: _pageLook?.Status),
            path: statusPath,
            log: log);
        _startup = startup ?? StartupRegistration.ForCurrentProcess();
        _config = config ?? store.Load(); // one load for the whole tray: the engines and this must start on the same settings

        s_current = this;
        fixed (char* tb = "TaskbarCreated")
        {
            _taskbarCreated = Win32.RegisterWindowMessageW(tb);
        }

        fixed (char* check = UpdateMessages.CheckName)
        {
            _updateCheckMessage = Win32.RegisterWindowMessageW(check);
        }

        fixed (char* apply = UpdateMessages.ApplyName)
        {
            _updateApplyMessage = Win32.RegisterWindowMessageW(apply);
        }

        fixed (char* forget = DeviceMessages.ForgetName)
        {
            _forgetDeviceMessage = Win32.RegisterWindowMessageW(forget);
        }

        fixed (char* refresh = DeviceMessages.HeadsetRefreshName)
        {
            _headsetRefreshMessage = Win32.RegisterWindowMessageW(refresh);
        }

        fixed (char* set = DeviceMessages.HeadsetSetName)
        {
            _headsetSetMessage = Win32.RegisterWindowMessageW(set);
        }

        fixed (char* preview = DeviceMessages.HeadsetPreviewRingName)
        {
            _headsetPreviewRingMessage = Win32.RegisterWindowMessageW(preview);
        }

        fixed (char* budsRefresh = DeviceMessages.BudsRefreshName)
        {
            _budsRefreshMessage = Win32.RegisterWindowMessageW(budsRefresh);
        }

        fixed (char* budsSet = DeviceMessages.BudsSetName)
        {
            _budsSetMessage = Win32.RegisterWindowMessageW(budsSet);
        }

        fixed (char* budsFind = DeviceMessages.BudsFindName)
        {
            _budsFindMessage = Win32.RegisterWindowMessageW(budsFind);
        }

        fixed (char* ringSound = DeviceMessages.RingSoundPreviewName)
        {
            _ringSoundPreviewMessage = Win32.RegisterWindowMessageW(ringSound);
        }

        CreateWindow();
        _mouseFirmware.LoadHistory(); // after the window exists: the answer is posted to it
        _keyboardFirmware.LoadHistory();
        _icon = LoadTrayIcon(_log);
        _iconSize = Win32.GetSystemMetrics(Win32.SM_CXSMICON);
        UpdateStatus();

        if (_config.LaunchAtLogin && !_startup.IsEnabled)
        {
            try
            {
                _startup.Enable(); // refresh the Run value if the exe has moved
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Non-fatal: the menu still shows the saved preference.
            }
        }

        if (_mouse is not null)
        {
            _mouse.ConnectionChanged += OnMouseConnectionChanged;
            _mouse.WheelModeChanged += OnMouseWheelModeChanged;
            _mouse.HostsChanged += OnDeviceHostsChanged;
            _mouse.BatteryChanged += OnMouseBatteryChanged;
            SetConnected(_mouse.IsConnected);
        }

        if (_keyboard is not null)
        {
            _keyboard.ConnectionChanged += OnKeyboardConnectionChanged;
            _keyboard.HostsChanged += OnDeviceHostsChanged;
            _keyboard.BatteryChanged += OnKeyboardBatteryChanged;
            SetKeyboardConnected(_keyboard.IsConnected);
        }

        if (_foreground is not null)
        {
            _foreground.Changed += OnForegroundChanged;
        }

        _waitingEdits = new WaitingEdits(() => _watcher is null || _watcher.RunsOnFile(), () => _config, ApplyChange, () => Environment.TickCount64);
        if (store is JsonConfigStore json)
        {
            _watcher = new ConfigFileWatcher(json);
            _watcher.Changed += OnConfigFileChanged;
            _watcher.PutAside += (_, _) => Post(() => ApplyChange(_config));
            _watcher.Noticed += (_, _) => Post(() =>
            {
                _configNotice = json.TakeNotice() ?? _configNotice;
                ShowDueNotice();
            });
            _configNotice = json.TakeNotice(); // moved aside by the load at start
        }

        CheckForUnfinishedFirmwareUpdate(); // before the guard: its notice takes the place of the pause balloon
        EvaluateGuard();
        _status.PublishNow();
        AddIcon();
        ShowDueNotice();
        if (_guard is not null)
        {
            StartTimer(TimerGuard, GuardIntervalMs); // for the life of the tray: Options+ can start at any time
        }
        // Always: the mouse hook check, and on every second tick the memory watchdog and the firmware page look, share this one timer.
        Win32.SetTimer(_hwnd, TimerWatchdog, (uint)LowLevelMouseHook.CheckInterval.TotalMilliseconds, 0);
        ConfigChanged += (_, _) => _pageLook?.Tick(_lifetime.Token); // the switch takes effect at once
        _pageLook?.Tick(_lifetime.Token); // reads the record for Settings; the device list is not there yet, so nothing is asked
    }

    /// <summary>Raised on the UI thread after every successful save.</summary>
    public event EventHandler<SlenderConfig>? ConfigChanged;

    /// <summary>Caps Lock or Num Lock flipped ("Caps Lock on"); raised on the UI thread, only while the K860 is connected and the option is on.</summary>
    public event EventHandler<string>? LockKeyChanged;

    /// <summary>A device went under its battery alert threshold (raised on the UI thread, with the balloon).</summary>
    public event EventHandler? BatteryLow;

    public SlenderConfig Config => _config;

    /// <summary>True when the loop ended because the memory watchdog asked for a restart.</summary>
    public bool RestartRequested { get; private set; }

    /// <summary>
    /// Connects the update coordinator (built after the tray, because its callbacks need it). The tray then offers
    /// "Check for updates" and "Restart to update", answers the settings app's update messages and publishes the update state.
    /// </summary>
    public void AttachUpdates(UpdateCoordinator updates)
    {
        _updates = updates;
        _status.Changed();
    }

    /// <summary>
    /// A 3CX ring-start arrived (<paramref name="source"/> "headset" or "notification"): kept for status.json. Pass publish false to seed the
    /// value read from the previous run without a write. Safe from any thread.
    /// </summary>
    public void NoteRingSignal(DateTimeOffset at, string source, bool publish = true) => Post(() =>
    {
        _lastRing = at;
        _lastRingSource = source;
        if (publish) _status.Changed();
    });

    /// <summary>
    /// The 3CX extension said it is on a page: kept for status.json, and nothing else happens. Pass publish false to seed the value read
    /// from the previous run. Safe from any thread.
    /// </summary>
    public void NoteExtensionSeen(DateTimeOffset at, ExtensionHello hello, bool publish = true) => Post(() =>
    {
        _extension = (at, hello.Version, hello.Headset);
        if (publish) _status.Changed();
    });

    /// <summary>The update state changed (found, downloaded). Safe from any thread.</summary>
    public void UpdateStateChanged() => Post(() => _status.Changed());

    /// <summary>The device registry's list (m52), read for each status.json write; null when there is no registry.</summary>
    public Func<IReadOnlyList<Slender.Engine.Devices.DeviceEntry>>? DeviceList { get; set; }

    /// <summary>The registry's list changed: republish status.json. Safe from any thread.</summary>
    public void DevicesChanged() => Post(() =>
    {
        UpdateStatus(); // menu lines and tooltip follow the registry too
        _status.Changed();
    });

    /// <summary>Headset microphone mute for the tray menu (set from Program): reads the Windows mute (null = unknown) and toggles it.</summary>
    public Func<bool?>? HeadsetMicMuted { get; set; }

    public Func<bool?>? ToggleHeadsetMic { get; set; }

    /// <summary>What the headset base reported (battery, signal, settings); set from Program. Null without the headset module or before it answered.</summary>
    public Func<Slender.Engine.HeadsetState?>? HeadsetInfo { get; set; }

    /// <summary>Settings' Headset page opened: read the base again (the module limits how often). Set from Program.</summary>
    public Action? RefreshHeadset { get; set; }

    /// <summary>Settings asks to change a base setting: catalog index and value (DeviceMessages.HeadsetSetName); set from Program. Null without the headset module.</summary>
    public Action<int, long>? SetHeadsetSetting { get; set; }

    /// <summary>Settings asks to ring the base for a moment (DeviceMessages.HeadsetPreviewRingName); set from Program. Null without the headset module.</summary>
    public Action? PreviewHeadsetRing { get; set; }

    /// <summary>What the Galaxy Buds reported (battery, placement, settings); set from Program. Null without the buds module.</summary>
    public Func<Slender.Engine.BudsState?>? BudsInfo { get; set; }

    /// <summary>Settings Buds page opened: publish the buds state again (DeviceMessages.BudsRefreshName); set from Program.</summary>
    public Action? RefreshBuds { get; set; }

    /// <summary>Settings or the menu asks to change a buds setting: catalog index and logical raw value (DeviceMessages.BudsSetName); set from Program.</summary>
    public Action<int, int>? SetBudsSetting { get; set; }

    /// <summary>Settings or the menu starts (true) or stops (false) the find-my-earbuds beep (DeviceMessages.BudsFindName); set from Program.</summary>
    public Action<bool>? FindBuds { get; set; }

    /// <summary>Settings asks to play the ring sound once (DeviceMessages.RingSoundPreviewName): sound number and volume number as the message carries them; set from Program.</summary>
    public Action<int, int>? PreviewRingSound { get; set; }

    /// <summary>Forgets a device in the registry (set from Program); true when it was removed. Null without a registry.</summary>
    public Func<string, bool>? ForgetDevice { get; set; }

    /// <summary>Asks the mouse hook whether Windows dropped it. Returns at once; the hook thread does the work.</summary>
    public Action? CheckHook { get; set; }

    private void OnForgetDevice(nint index)
    {
        if (ForgetDevice is not { } forget) return;
        string? path = (_store as Slender.Engine.Config.JsonConfigStore)?.FilePath;
        new DeviceForgetter(forget, path, () => _config, ApplyChange, _log).Forget(index is >= 0 and <= int.MaxValue ? (int)index : -1);
    }

    /// <summary>Shows an update balloon. Safe from any thread.</summary>
    public void NotifyUpdate(UpdateNoticeKind kind, string text) => Post(() =>
    {
        ShowBalloon("Slender", text, warning: false);
        _readyBalloonShown = kind == UpdateNoticeKind.Ready; // after ShowBalloon, which clears it
    });

    /// <summary>An MX Master 4 is known, connected or not, and Slender has not let go of it for Options+ or a firmware update.</summary>
    private bool MayLookForFirmware() =>
        PresenceOf(DeviceList?.Invoke(), Slender.Engine.Devices.DeviceCatalog.MxMaster4) is not (null or Slender.Engine.Devices.DevicePresence.Hidden)
        && !_paused && !(_firmwareUpdate is { } update && File.Exists(update.Path));

    private void TellFirmwarePage(FirmwarePageNews news)
    {
        ShowBalloon(TrayText.FirmwarePageTitle, TrayText.FirmwarePageBalloon(news), warning: false);
        _pageBalloonShown = true; // after ShowBalloon, which clears it
    }

    /// <summary>Removes the tray icon right before an update restarts the process, so no ghost icon is left behind.</summary>
    public void PrepareForUpdateRestart() => RemoveIcon();

    /// <summary>Puts the tray icon back when Restart to update failed after PrepareForUpdateRestart removed it.</summary>
    public void RestoreAfterFailedRestart() => Post(AddIcon);

    /// <summary>Runs the message loop on the calling (creating) thread until Quit or a restart request.</summary>
    public unsafe void Run()
    {
        Win32.MSG msg;
        while (Win32.GetMessageW(&msg, 0, 0, 0) > 0)
        {
            Win32.TranslateMessage(&msg);
            Win32.DispatchMessageW(&msg);
        }
    }

    /// <summary>Ends the message loop. Safe from any thread.</summary>
    public void Exit() => Post(() => Win32.PostQuitMessage(0));

    public unsafe void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_mouse is not null)
        {
            _mouse.ConnectionChanged -= OnMouseConnectionChanged;
            _mouse.WheelModeChanged -= OnMouseWheelModeChanged;
            _mouse.HostsChanged -= OnDeviceHostsChanged;
            _mouse.BatteryChanged -= OnMouseBatteryChanged;
        }

        if (_foreground is not null)
        {
            _foreground.Changed -= OnForegroundChanged;
        }

        if (_keyboard is not null)
        {
            _keyboard.ConnectionChanged -= OnKeyboardConnectionChanged;
            _keyboard.HostsChanged -= OnDeviceHostsChanged;
            _keyboard.BatteryChanged -= OnKeyboardBatteryChanged;
        }

        _guard?.Dispose();
        _watcher?.Dispose();

        // Leave an honest last status behind: the tray is gone, so nothing is connected through it.
        _connected = false;
        _battery = null;
        _keyboardConnected = false;
        _keyboardBattery = null;
        _status.PublishNow();
        _status.Dispose();
        _lifetime.Cancel();
        _lifetime.Dispose();

        RemoveIcon();
        if (_hwnd != 0)
        {
            nint h = _hwnd;
            Win32.KillTimer(h, TimerBattery);
            Win32.KillTimer(h, TimerKeyboard);
            Win32.KillTimer(h, TimerGuard);
            Win32.KillTimer(h, TimerWatchdog);
            Win32.KillTimer(h, TimerLockKeys);
            Win32.KillTimer(h, TimerBadge);
            Win32.KillTimer(h, TimerConfigNotice);
            Win32.KillTimer(h, TimerWaitingEdits); // a click that still waits is lost with the tray
            _hwnd = 0;
            Win32.DestroyWindow(h);
            fixed (char* cls = WindowClass)
            {
                Win32.UnregisterClassW(cls, Win32.GetModuleHandleW(null));
            }
        }

        _badge.Dispose();
        if (_icon != 0)
        {
            Win32.DestroyIcon(_icon);
            _icon = 0;
        }

        if (ReferenceEquals(s_current, this))
        {
            s_current = null;
        }
    }

    // ---- window plumbing ----

    private unsafe void CreateWindow()
    {
        nint instance = Win32.GetModuleHandleW(null);
        fixed (char* cls = WindowClass)
        {
            var wc = new Win32.WNDCLASSW { lpfnWndProc = &WndProc, hInstance = instance, lpszClassName = cls };
            Win32.RegisterClassW(&wc);
            _hwnd = Win32.CreateWindowExW(0, cls, cls, 0, 0, 0, 0, 0, 0, 0, instance, null);
        }

        if (_hwnd == 0)
        {
            throw new InvalidOperationException("Could not create the tray window.");
        }
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            TrayApplication? app = s_current;
            if (app is not null && app.Handle(msg, wParam, lParam))
            {
                return 0;
            }
        }
        catch (Exception e)
        {
            // An exception must never cross an unmanaged boundary.
            s_current?._log.Error("Tray window procedure failed", e);
        }

        return Win32.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private bool Handle(uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_TRAY)
        {
            switch ((uint)lParam)
            {
                case Win32.WM_RBUTTONUP:
                case Win32.WM_CONTEXTMENU:
                    _updates?.CheckSoon(); // quiet, at most once per 2 minutes
                    ShowMenu();
                    break;
                case Win32.WM_LBUTTONUP:
                    _updates?.CheckSoon();
                    OpenSettings(popover: true);
                    break;
                case Win32.NIN_BALLOONUSERCLICK:
                    if (_readyBalloonShown)
                    {
                        _readyBalloonShown = false;
                        _ = _updates?.ApplyAsync();
                    }
                    else if (_pageBalloonShown)
                    {
                        _pageBalloonShown = false;
                        OpenSettings(popover: false, FirmwarePage.SettingsTarget);
                    }

                    break;
            }

            return true;
        }

        if (msg == WM_POST)
        {
            while (_posted.TryDequeue(out Action? action))
            {
                if (!_disposed)
                {
                    action();
                }
            }

            return true;
        }

        if (msg != 0 && msg == _updateCheckMessage)
        {
            _ = _updates?.CheckNowAsync();
            return true;
        }

        if (msg != 0 && msg == _updateApplyMessage)
        {
            _ = _updates?.ApplyAsync();
            return true;
        }

        if (msg != 0 && msg == _headsetRefreshMessage)
        {
            RefreshHeadset?.Invoke();
            return true;
        }

        if (msg != 0 && msg == _headsetSetMessage)
        {
            SetHeadsetSetting?.Invoke((int)wParam, (long)lParam);
            return true;
        }

        if (msg != 0 && msg == _headsetPreviewRingMessage)
        {
            PreviewHeadsetRing?.Invoke();
            return true;
        }

        if (msg != 0 && msg == _budsRefreshMessage)
        {
            RefreshBuds?.Invoke();
            return true;
        }

        if (msg != 0 && msg == _budsSetMessage)
        {
            // Both come from another process: only a catalog index and an int-sized value are acted on.
            long index = wParam, raw = lParam;
            if (index >= 0 && index < Slender.Engine.Devices.GalaxyBudsSettingsCatalog.All.Count && raw >= int.MinValue && raw <= int.MaxValue)
            {
                SetBudsSetting?.Invoke((int)index, (int)raw);
            }

            return true;
        }

        if (msg != 0 && msg == _budsFindMessage)
        {
            if ((long)wParam is 0 or 1)
            {
                FindBuds?.Invoke((long)wParam == 1);
            }

            return true;
        }

        if (msg != 0 && msg == _ringSoundPreviewMessage)
        {
            PreviewRingSound?.Invoke((int)wParam, (int)lParam);
            return true;
        }

        if (msg != 0 && msg == _forgetDeviceMessage)
        {
            OnForgetDevice(wParam);
            return true;
        }

        if (msg == Win32.WM_TIMER)
        {
            OnTimer((nuint)wParam);
            return true;
        }

        if (msg == _taskbarCreated && _taskbarCreated != 0)
        {
            _iconAdded = false; // Explorer restarted: the icon is gone
            RefreshBadge();
            AddIcon();
            ShowDueNotice();
            return true;
        }

        if (msg == Win32.WM_SETTINGCHANGE || msg == Win32.WM_DISPLAYCHANGE)
        {
            RefreshBadge(); // icon size or the Windows animations switch may have changed
            return false;
        }

        if (msg == Win32.WM_DESTROY)
        {
            Win32.PostQuitMessage(0);
            return true;
        }

        return false;
    }

    private int _watchdogTicks;

    /// <summary>The hook check's timer runs faster than <see cref="MemoryWatchdog.Interval"/>: whether that has passed at this tick (1, 2, ...).</summary>
    internal static bool IsMinuteTick(int tick) => tick % (int)(MemoryWatchdog.Interval / LowLevelMouseHook.CheckInterval) == 0;

    /// <summary>One tick of the hook check's timer: the hook every time; once a minute the memory check, then the look at the
    /// firmware page unless the memory check asks for a restart. True: restart the tray.</summary>
    internal static bool WatchdogTick(ref int ticks, Action? checkHook, MemoryWatchdog? watchdog, Action? lookAtPage)
    {
        checkHook?.Invoke();
        if (!IsMinuteTick(++ticks))
        {
            return false;
        }

        if (watchdog?.Check() == WatchdogVerdict.Restart)
        {
            return true;
        }

        lookAtPage?.Invoke();
        return false;
    }

    private void OnTimer(nuint id)
    {
        switch (id)
        {
            case TimerBattery:
                _ = RefreshBatteryAsync();
                _mouseFirmware.Retry(_lifetime.Token);
                break;
            case TimerKeyboard:
                _ = RefreshKeyboardBatteryAsync();
                _ = RefreshKeyboardHostsAsync();
                _keyboardFirmware.Retry(_lifetime.Token);
                break;
            case TimerGuard:
                EvaluateGuard();
                break;
            case TimerConfigNotice:
                StopTimer(TimerConfigNotice);
                ShowDueNotice();
                break;
            case TimerWaitingEdits:
                Follow(_waitingEdits.Look());
                break;
            case TimerLockKeys:
                PollLockKeys();
                break;
            case TimerBadge:
                if (_badge.Tick(Environment.TickCount64))
                {
                    RefreshTip();
                }

                break;
            case TimerWatchdog:
                if (WatchdogTick(ref _watchdogTicks, CheckHook, _watchdog, _lookAtPage))
                {
                    RestartRequested = true;
                    Win32.PostQuitMessage(0);
                }

                break;
        }
    }

    private void StartTimer(nuint id, uint ms)
    {
        if (_hwnd != 0)
        {
            Win32.SetTimer(_hwnd, id, ms, 0);
        }
    }

    private void StopTimer(nuint id)
    {
        if (_hwnd != 0)
        {
            Win32.KillTimer(_hwnd, id);
        }
    }

    /// <summary>Runs an action on the UI thread. Safe from any thread; dropped after dispose.</summary>
    public void PostToUi(Action action) => Post(action);

    private void Post(Action action)
    {
        nint h = _hwnd;
        if (_disposed || h == 0)
        {
            return;
        }

        _posted.Enqueue(action);
        Win32.PostMessageW(h, WM_POST, 0, 0);
    }

    // ---- icon and menu ----

    private static unsafe nint LoadTrayIcon(ILog log)
    {
        nint instance = Win32.GetModuleHandleW(null);
        int cx = Win32.GetSystemMetrics(Win32.SM_CXSMICON);
        int cy = Win32.GetSystemMetrics(Win32.SM_CYSMICON);
        // The ApplicationIcon becomes the exe's first icon resource; try the ids the SDK/ILC may assign it.
        foreach (nint id in (ReadOnlySpan<nint>)[32512, 1])
        {
            nint icon = Win32.LoadImageW(instance, id, Win32.IMAGE_ICON, cx, cy, Win32.LR_DEFAULTCOLOR);
            if (icon != 0)
            {
                log.Info($"Tray icon: embedded resource {id}");
                return icon;
            }
        }

        log.Info("Tray icon: embedded resource not found; using the system application icon");
        return Win32.LoadIconW(0, Win32.IDI_APPLICATION); // shared system icon; DestroyIcon on it is a harmless no-op
    }

    private unsafe Win32.NOTIFYICONDATAW IconData()
    {
        var nid = new Win32.NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(Win32.NOTIFYICONDATAW),
            hWnd = _hwnd,
            uID = 1,
            uFlags = Win32.NIF_MESSAGE | Win32.NIF_ICON | Win32.NIF_TIP,
            uCallbackMessage = WM_TRAY,
            hIcon = ActiveIcon,
        };
        _tip.AsSpan(0, Math.Min(_tip.Length, BatteryTip.MaxLength)).CopyTo(new Span<char>(nid.szTip, 128));
        return nid;
    }

    private unsafe void AddIcon()
    {
        if (_iconAdded || _hwnd == 0)
        {
            return;
        }

        Win32.NOTIFYICONDATAW nid = IconData();
        _iconAdded = Win32.Shell_NotifyIconW(Win32.NIM_ADD, &nid) != 0;
    }

    private unsafe void ShowBalloon(string title, string text, bool warning = true)
    {
        _readyBalloonShown = _pageBalloonShown = false; // a click now belongs to this balloon, not an earlier one
        if (!_iconAdded || _hwnd == 0)
        {
            return;
        }

        Win32.NOTIFYICONDATAW nid = IconData();
        nid.uFlags |= Win32.NIF_INFO;
        nid.dwInfoFlags = warning ? Win32.NIIF_WARNING : Win32.NIIF_INFO;
        title.AsSpan(0, Math.Min(title.Length, 63)).CopyTo(new Span<char>(nid.szInfoTitle, 64));
        text.AsSpan(0, Math.Min(text.Length, 255)).CopyTo(new Span<char>(nid.szInfo, 256));
        Win32.Shell_NotifyIconW(Win32.NIM_MODIFY, &nid);
    }

    private void CheckBatteryAlert(string deviceId, string name, BatteryStatus? battery, int threshold)
    {
        bool fire = _batteryAlerts.ShouldNotify(
            deviceId, battery?.Percent, battery?.Charging ?? false, true, threshold, _config.BatteryAlerts.Enabled);
        if (fire)
        {
            ShowBalloon("Slender", $"{name} battery low ({battery!.Value.Percent}%) - plug in to charge");
            BatteryLow?.Invoke(this, EventArgs.Empty);
        }
    }

    private unsafe void RemoveIcon()
    {
        if (!_iconAdded || _hwnd == 0)
        {
            return;
        }

        Win32.NOTIFYICONDATAW nid = IconData();
        Win32.Shell_NotifyIconW(Win32.NIM_DELETE, &nid);
        _iconAdded = false;
    }

    private static unsafe void Append(nint menu, uint flags, nuint id, string text)
    {
        fixed (char* p = text)
        {
            Win32.AppendMenuW(menu, Win32.MF_STRING | flags, id, p);
        }
    }

    /// <summary>The headset's submenu (status line and "Mute microphone"); nothing while the headset was never installed here.</summary>
    private unsafe void AppendHeadset(nint menu)
    {
        if (_headsetText.Length == 0) return;
        nint sub = Win32.CreatePopupMenu();
        if (sub == 0) return;
        Append(sub, Win32.MF_GRAYED, 1, _headsetText);
        if (TrayText.Headset(HeadsetInfo?.Invoke()) is { } detail) Append(sub, Win32.MF_GRAYED, 1, detail);
        bool present = PresenceOf(DeviceList?.Invoke(), Slender.Engine.Devices.DeviceCatalog.YealinkWh64) is Slender.Engine.Devices.DevicePresence.Active or Slender.Engine.Devices.DevicePresence.Sleeping;
        bool muted = HeadsetMicMuted?.Invoke() == true;
        Append(sub, (muted ? Win32.MF_CHECKED : 0) | (present && ToggleHeadsetMic is not null ? 0 : Win32.MF_GRAYED), CmdHeadsetMute, "Mute microphone");
        fixed (char* p = "Yealink WH64")
        {
            Win32.AppendMenuW(menu, Win32.MF_STRING | Win32.MF_POPUP, (nuint)sub, p);
        }
    }

    /// <summary>The buds submenu: battery line, noise controls, find my earbuds, open settings. Only while the buds are present.</summary>
    private unsafe void AppendBuds(nint menu)
    {
        if (_budsPresence is not (Slender.Engine.Devices.DevicePresence.Active or Slender.Engine.Devices.DevicePresence.Sleeping)) return;
        nint sub = Win32.CreatePopupMenu();
        if (sub == 0) return;
        var buds = BudsInfo?.Invoke();
        bool live = buds?.Connected == true;
        Append(sub, Win32.MF_GRAYED, 1, live ? TrayText.BudsBattery(buds) ?? "Connected" : "Not connected");
        if (live)
        {
            int noiseIndex = Slender.Engine.Devices.GalaxyBudsSettingsCatalog.IndexOf(Slender.Engine.Devices.GalaxyBudsSettingsCatalog.NoiseMode);
            var def = Slender.Engine.Devices.GalaxyBudsSettingsCatalog.All[noiseIndex];
            int? current = buds!.Settings?.FirstOrDefault(x => x.Key == def.Key)?.Raw;
            Win32.AppendMenuW(sub, Win32.MF_SEPARATOR, 0, null);
            for (int i = 0; i < def.ChoiceCount; i++)
            {
                int raw = def.ChoiceRaw(i)!.Value;
                Append(sub, current == raw ? Win32.MF_CHECKED : 0, (nuint)(CmdBudsNoiseBase + raw), def.Values![i * 2 + 1]);
            }

            // Starting the loud find beep needs the confirm in Settings (the wear reading is not proven yet); the menu only stops it.
            if (buds.FindActive)
            {
                Win32.AppendMenuW(sub, Win32.MF_SEPARATOR, 0, null);
                Append(sub, 0, CmdBudsFind, "Stop finding earbuds");
            }
        }

        Append(sub, 0, CmdBudsSettings, "Open settings…");
        fixed (char* p = "Galaxy Buds4 Pro")
        {
            Win32.AppendMenuW(menu, Win32.MF_STRING | Win32.MF_POPUP, (nuint)sub, p);
        }
    }

    private unsafe void ShowMenu()
    {
        nint menu = Win32.CreatePopupMenu();
        if (menu == 0)
        {
            return;
        }

        // Read once: a waiting click can be saved while the menu is open, and a click must mean the opposite of the tick it showed.
        bool haptics = _config.Haptics.Enabled, launch = _config.LaunchAtLogin;
        try
        {
            if (_updates is { UpdateReady: true } ready)
            {
                Append(menu, 0, CmdUpdateApply, $"Restart to update ({ready.AvailableVersion})");
                Win32.AppendMenuW(menu, Win32.MF_SEPARATOR, 0, null);
            }

            if (_statusText.Length > 0) Append(menu, Win32.MF_GRAYED, 1, _statusText);
            if (_keyboardText.Length > 0) Append(menu, Win32.MF_GRAYED, 1, _keyboardText);
            AppendHeadset(menu);
            AppendBuds(menu);
            Append(menu, haptics ? Win32.MF_CHECKED : 0, CmdHaptics, "Haptics");
            Append(menu, launch ? Win32.MF_CHECKED : 0, CmdLaunch, "Launch at login");
            Append(menu, 0, CmdSettings, "Settings…");
            Append(menu, 0, CmdUpdateCheck, _updates?.CurrentVersion is { } version ? $"Check for updates (v{version})" : "Check for updates");
            Win32.AppendMenuW(menu, Win32.MF_SEPARATOR, 0, null);
            Append(menu, 0, CmdQuit, "Quit");

            Win32.POINT pt;
            Win32.GetCursorPos(&pt);
            Win32.SetForegroundWindow(_hwnd); // required so the menu closes when the user clicks elsewhere
            int cmd = Win32.TrackPopupMenu(menu, Win32.TPM_RIGHTBUTTON | Win32.TPM_BOTTOMALIGN | Win32.TPM_RETURNCMD, pt.X, pt.Y, 0, _hwnd, 0);
            Win32.PostMessageW(_hwnd, Win32.WM_NULL, 0, 0);
            switch ((uint)cmd)
            {
                case CmdHaptics:
                    bool wanted = !haptics;
                    Follow(_waitingEdits.Click(ClickKind.Haptics, c => c with { Haptics = c.Haptics with { Enabled = wanted } }));
                    break;
                case CmdLaunch:
                    OnLaunchClicked(!launch);
                    break;
                case CmdHeadsetMute:
                    ToggleHeadsetMic?.Invoke();
                    break;
                case CmdSettings:
                    OpenSettings(popover: false);
                    break;
                case CmdBudsFind:
                    FindBuds?.Invoke(false);
                    break;
                case CmdBudsSettings:
                    OpenSettings(popover: false, Slender.Engine.Devices.DeviceCatalog.GalaxyBuds4Pro);
                    break;
                case >= CmdBudsNoiseBase and < CmdBudsNoiseBase + 4:
                    SetBudsSetting?.Invoke(Slender.Engine.Devices.GalaxyBudsSettingsCatalog.IndexOf(Slender.Engine.Devices.GalaxyBudsSettingsCatalog.NoiseMode), (int)((uint)cmd - CmdBudsNoiseBase));
                    break;
                case CmdUpdateApply:
                    _ = _updates?.ApplyAsync();
                    break;
                case CmdUpdateCheck:
                    _ = _updates?.CheckNowAsync();
                    break;
                case CmdQuit:
                    Win32.DestroyWindow(_hwnd);
                    break;
            }
        }
        finally
        {
            Win32.DestroyMenu(menu);
        }
    }

    // ---- state ----

    private void OnForegroundChanged(object? sender, string? process) => _status.Changed();

    /// <summary>config.json was changed by another process (the settings app): reload and apply it.</summary>
    private void OnConfigFileChanged(object? sender, SlenderConfig config) => Post(() =>
    {
        _watcher?.Taken();
        var before = _config.Keyboard;
        _config = config;
        if (_fnLockWaiting is { } fn)
        {
            _fnLockWaiting = null;
            // Saved here, before the new settings reach the keyboard.
            if (FnLockWaiting.Decide(fn.On, fn.Channel, Environment.TickCount64 - fn.At, before, config.Keyboard,
                    _keyboardConnected, _keyboard?.FnLockNow, _keyboard?.CurrentChannel) is { } save)
            {
                MirrorKeyboardFnLock(save.On, save.Channel);
            }
        }

        RefreshBadge();
        SyncLockKeyPolling();
        SyncStartup();
        ConfigChanged?.Invoke(this, _config);
    });

    private void SyncStartup()
    {
        try
        {
            if (_config.LaunchAtLogin && !_startup.IsEnabled)
            {
                _startup.Enable();
            }
            else if (!_config.LaunchAtLogin && _startup.IsEnabled)
            {
                _startup.Disable();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Non-fatal: the saved preference stays; the next change retries.
            ShowError("Could not change the launch-at-login setting.");
        }
    }

    /// <summary>
    /// Raised (UI thread) when the scroll wheel flips between ratchet and free-spin, whoever caused it (the wheel's own button,
    /// Slender's toggle, another app). Not raised for the first read after a connect or for a change to or from Unknown.
    /// Connected to a haptic by Program.cs (m42, see the TODO(merge) there).
    /// </summary>
    public event EventHandler<WheelMode>? WheelModeFlipped;

    private WheelMode _lastWheelMode;

    private void OnMouseWheelModeChanged(object? sender, WheelMode mode) => Post(() =>
    {
        WheelMode before = _lastWheelMode;
        _lastWheelMode = mode;
        if (before != WheelMode.Unknown && mode != WheelMode.Unknown)
        {
            WheelModeFlipped?.Invoke(this, mode);
        }

        _status.Changed();
    });

    private void OnDeviceHostsChanged(object? sender, EventArgs e) => Post(() => _status.Changed());

    private static string? WheelModeText(WheelMode mode) => mode switch
    {
        WheelMode.Ratchet => "ratchet",
        WheelMode.FreeSpin => "free-spin",
        _ => null,
    };

    private static IReadOnlyList<HostState>? ToHostStates(HostsInfo? info) =>
        info is null ? null : [.. info.Hosts.Select(h => new HostState(h.Index, h.Name, h.Paired, h.Index == info.Current))];

    private void OnMouseConnectionChanged(object? sender, bool connected) =>
        Post(() => SetConnected(connected));

    private void SetConnected(bool connected)
    {
        if (_disposed)
        {
            return;
        }

        _connected = connected;
        if (connected)
        {
            StartTimer(TimerBattery, BatteryIntervalMs);
            _ = RefreshBatteryAsync();
            _ = RefreshDpiAsync();
            _ = RefreshMouseValuesAsync();
            _mouseFirmware.Connected(_lifetime.Token);
        }
        else
        {
            StopTimer(TimerBattery);
            _mouseFirmware.Disconnected();
            _battery = null;
            _dpi = null;
            _dpiCaps = null;
            _mouseValues = null;
        }

        UpdateStatus();
        _status.Changed();
        RefreshBadge();
    }

    /// <summary>
    /// The poll timer runs only while the K860 is connected and "Show Caps Lock and Num Lock changes" is on. Windows' own toggle state
    /// is read with GetKeyState (no keyboard hook, no raw input); 0x4220 LockKeyState has no publicly documented function layout.
    /// </summary>
    private void SyncLockKeyPolling()
    {
        if (_disposed)
        {
            return;
        }

        if (_keyboardConnected && _config.Keyboard.ShowLockKeyChanges)
        {
            StartTimer(TimerLockKeys, LockKeyPollMs);
        }
        else
        {
            StopTimer(TimerLockKeys);
            _lockKeys.Reset();
        }
    }

    private void PollLockKeys()
    {
        bool enabled = _keyboardConnected && _config.Keyboard.ShowLockKeyChanges;
        string? text = _lockKeys.Update(enabled, (Win32.GetKeyState(VkCapital) & 1) != 0, (Win32.GetKeyState(VkNumLock) & 1) != 0);
        if (text is not null)
        {
            LockKeyChanged?.Invoke(this, text);
        }
    }

    private void OnKeyboardConnectionChanged(object? sender, bool connected) =>
        Post(() => SetKeyboardConnected(connected));

    private void SetKeyboardConnected(bool connected)
    {
        if (_disposed)
        {
            return;
        }

        _keyboardConnected = connected;
        SyncLockKeyPolling();
        if (connected)
        {
            StartTimer(TimerKeyboard, KeyboardBatteryIntervalMs);
            _ = RefreshKeyboardBatteryAsync();
            _keyboardFirmware.Connected(_lifetime.Token);
        }
        else
        {
            StopTimer(TimerKeyboard);
            _keyboardFirmware.Disconnected();
            _keyboardBattery = null;
        }

        UpdateStatus();
        _status.Changed();
        RefreshBadge();
    }

    /// <summary>Re-reads the keyboard's Easy-Switch channels (read only); HostsChanged republishes status when they differ.</summary>
    private async Task RefreshKeyboardHostsAsync()
    {
        if (_disposed || !_keyboardConnected || _keyboard is null)
        {
            return;
        }

        try
        {
            await _keyboard.RefreshHostsAsync(_lifetime.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or Slender.Hidpp.HidppException)
        {
            // Best effort: the last read stays published.
        }
    }

    private async Task RefreshKeyboardBatteryAsync()
    {
        if (_disposed || !_keyboardConnected || _keyboard is null)
        {
            return;
        }

        try
        {
            BatteryStatus? status = await _keyboard.GetBatteryAsync(_lifetime.Token);
            Post(() => ApplyKeyboardBattery(status));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Keep the last known value.
        }
    }

    /// <summary>Another program talks to the mouse or keyboard: look for Options+ now, not at the next 30 s check. Any thread.</summary>
    public void CheckOptionsPlusNow() => Post(() => EvaluateGuard(now: true));

    /// <summary>Probes Options+ and follows it: the guard starts, stops or restarts the engines; the tray shows it.</summary>
    private void EvaluateGuard(bool now = false)
    {
        if (_guard is null || _disposed)
        {
            return;
        }

        GuardChange change = now ? _guard.EvaluateNow() : _guard.Evaluate();
        if (change != GuardChange.None)
        {
            _log.Info(TrayText.GuardLog(change));
        }

        if (_guard.Paused != _paused)
        {
            _paused = _guard.Paused;
            _mouseFirmware.LetGo(_paused);
            _keyboardFirmware.LetGo(_paused);
            _notices.PausedChanged(_paused, atStart: change == GuardChange.HeldAtStart);
            UpdateStatus();
            _status.Changed();
            ShowDueNotice();
        }
    }

    private void ShowDueNotice()
    {
        if (_notices.Take(_iconAdded, () => _firmwareUpdate is { } update && File.Exists(update.Path)) is { } notice)
        {
            ShowBalloon(notice.Title, notice.Text); // a click on it does nothing
            if (_configNotice is not null)
            {
                StartTimer(TimerConfigNotice, ConfigNoticeDelayMs); // a second balloon now would replace this one
            }
        }
        else if (_iconAdded && !_lookingForUpdate && _configNotice is { } moved)
        {
            _configNotice = null;
            ShowBalloon(TrayText.ConfigNoticeTitle, moved.Message);
        }
    }

    /// <summary>Looks once, off the UI thread, for a firmware update left half done.</summary>
    private void CheckForUnfinishedFirmwareUpdate()
    {
        if (_firmwareUpdate is not { } store) return;
        _notices.CheckBegun();
        _lookingForUpdate = true;
        _ = Task.Run(() =>
        {
            bool unfinished = false;
            try
            {
                unfinished = FirmwareNotice.IsUnfinished(store.Load(), () => FirmwareNotice.OptionsPlusInstalled());
            }
            catch (Exception e)
            {
                _log.Error("firmware update check failed", e);
            }

            Post(() =>
            {
                _lookingForUpdate = false;
                _notices.CheckEnded(unfinished); // always, or no pause balloon would ever show
                ShowDueNotice();
            });
        });
    }

    /// <summary>Re-reads the device DPI after Slender changed it, so status.json stays current.</summary>
    /// <summary>The engine read (or lost) the sensor's DPI list: publish it so Settings' sliders use the real range.</summary>
    public void SetDpiCapabilities(Slender.Hidpp.DpiCapabilities? caps) => Post(() => { _dpiCaps = caps; _status.Changed(); });

    public void RefreshDpi() => Post(() => _ = RefreshDpiAsync());

    /// <summary>Re-reads wheel resistance, Sense Panel force and haptic strength after a change or connect, so status.json stays current.</summary>
    public void RefreshMouseValues() => Post(() => _ = RefreshMouseValuesAsync());

    private async Task RefreshMouseValuesAsync()
    {
        if (_disposed || !_connected || _mouse is null)
        {
            return;
        }

        try
        {
            int? resistance = await _mouse.GetWheelResistanceAsync(_lifetime.Token);
            int? force = await _mouse.GetSensePanelForceAsync(_lifetime.Token);
            int? haptic = await _mouse.GetHapticStrengthAsync(_lifetime.Token);
            int? baseline = _mouse.SensePanelBaseline;
            Post(() =>
            {
                if (!_connected)
                {
                    return;
                }

                _mouseValues = new MouseValues(resistance, force, baseline, haptic);
                // Remember the first force reading: the safe band for the Sense Panel slider is built on it.
                if (baseline is { } b && _config.Pointer.SensePanelBaseline is null)
                {
                    ApplyOwn(_config with { Pointer = _config.Pointer with { SensePanelBaseline = b } });
                }

                _status.Changed();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // A failed read is not fatal; Settings just shows no device value.
        }
    }

    private async Task RefreshDpiAsync()
    {
        if (_disposed || !_connected || _mouse is null)
        {
            return;
        }

        try
        {
            int? dpi = await _mouse.GetDpiAsync(_lifetime.Token);
            Post(() =>
            {
                if (!_connected || dpi is null)
                {
                    return;
                }

                _dpi = dpi;
                _status.Changed();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // A failed DPI read is not fatal; the settings app just shows no current speed.
        }
    }

    private void OnMouseBatteryChanged(object? sender, BatteryStatus status) => Post(() => ApplyMouseBattery(status));

    private void OnKeyboardBatteryChanged(object? sender, BatteryStatus status) => Post(() => ApplyKeyboardBattery(status));

    /// <summary>UI thread. One path for a polled reading and a device-announced one: state, alert, history, tooltip, status and badge.</summary>
    private void ApplyMouseBattery(BatteryStatus? status)
    {
        if (_disposed || !_connected)
        {
            return;
        }

        _battery = status ?? _battery;
        CheckBatteryAlert("mouse", "MX Master 4", _battery, _config.BatteryAlerts.MouseThresholdPercent);
        RecordBattery("mx-master-4", _battery, ref _mouseEstimate);
        UpdateStatus();
        _status.Changed();
        RefreshBadge();
    }

    private void ApplyKeyboardBattery(BatteryStatus? status)
    {
        if (_disposed || !_keyboardConnected)
        {
            return;
        }

        _keyboardBattery = status ?? _keyboardBattery;
        CheckBatteryAlert("keyboard", "ERGO K860", _keyboardBattery, _config.BatteryAlerts.KeyboardThresholdPercent);
        RecordBattery("ergo-k860", _keyboardBattery, ref _keyboardEstimate);
        UpdateStatus();
        _status.Changed();
        RefreshBadge();
    }

    private nint ActiveIcon => _badge.CurrentIcon != 0 ? _badge.CurrentIcon : _icon;

    /// <summary>
    /// Pulses the Slender icon red (low battery) or green (charging), or leaves it plain, and runs the animation timer only
    /// while it pulses. Also follows an icon-size change by reloading the base icon.
    /// </summary>
    private void RefreshBadge()
    {
        if (_disposed || _hwnd == 0 || _icon == 0)
        {
            return;
        }

        try
        {
            int size = Win32.GetSystemMetrics(Win32.SM_CXSMICON);
            nint stale = 0;
            if (size != _iconSize)
            {
                nint fresh = LoadTrayIcon(_log);
                stale = _icon;
                _icon = fresh;
                _iconSize = size;
            }

            var kind = BadgeModel.Decide(
                new BadgeInput(_connected, _battery, _config.BatteryAlerts.MouseThresholdPercent),
                new BadgeInput(_keyboardConnected, _keyboardBattery, _config.BatteryAlerts.KeyboardThresholdPercent),
                _config.BatteryAlerts.Enabled);
            bool changed = _badge.Set(kind, Ring.RingNative.ClientAreaAnimationEnabled(), size, _icon, Environment.TickCount64);
            bool timer = _badge.NeedsTimer;
            if (timer && !_badgeTimerOn)
            {
                StartTimer(TimerBadge, BadgeTiming.TimerIntervalMs);
            }
            else if (!timer && _badgeTimerOn)
            {
                StopTimer(TimerBadge);
            }

            _badgeTimerOn = timer;
            if (changed || stale != 0)
            {
                RefreshTip(); // NIM_MODIFY only when the icon to show changed
            }

            if (stale != 0)
            {
                Win32.DestroyIcon(stale);
            }
        }
        catch (Exception e)
        {
            _log.Error("Tray badge failed", e);
        }
    }

    private async Task RefreshBatteryAsync()
    {
        if (_disposed || !_connected || _mouse is null)
        {
            return;
        }

        try
        {
            BatteryStatus? status = await _mouse.GetBatteryAsync(_lifetime.Token);
            Post(() => ApplyMouseBattery(status));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // A failed battery read is not fatal; keep the last known value.
        }
    }

    /// <summary>UI thread. Adds the reading to the battery history and refreshes the days-left estimate. A failing history never reaches the tray.</summary>
    private void RecordBattery(string deviceId, BatteryStatus? battery, ref BatteryEstimate? estimate)
    {
        try
        {
            if (battery is { } b) _batteryHistory.Record(deviceId, b.Percent, b.Charging);
            estimate = _batteryHistory.Estimate(deviceId);
        }
        catch (Exception ex)
        {
            _log.Error("battery history failed", ex);
        }
    }

    private static string? ShortEstimate(BatteryEstimate? e) => e is { Kind: BatteryEstimateKind.Estimate } ? e.Short : null;

    private void UpdateStatus()
    {
        string? mouseShort = ShortEstimate(_mouseEstimate), keyboardShort = ShortEstimate(_keyboardEstimate);
        var list = DeviceList?.Invoke();
        var mousePresence = PresenceOf(list, Slender.Engine.Devices.DeviceCatalog.MxMaster4);
        var keyboardPresence = PresenceOf(list, Slender.Engine.Devices.DeviceCatalog.ErgoK860);
        // A Hidden device has no line (empty text is skipped by ShowMenu).
        _statusText = _paused
            ? TrayText.Paused
            : TrayText.Line("MX Master 4", mousePresence, _connected, _battery?.Percent, _battery?.Charging ?? false, mouseShort) ?? string.Empty;
        _keyboardText = TrayText.Line("ERGO K860", keyboardPresence, _keyboardConnected, _keyboardBattery?.Percent, _keyboardBattery?.Charging ?? false, keyboardShort) ?? string.Empty;
        var headsetPresence = PresenceOf(list, Slender.Engine.Devices.DeviceCatalog.YealinkWh64);
        _headsetText = TrayText.Line("Yealink WH64", headsetPresence, headsetPresence == Slender.Engine.Devices.DevicePresence.Active, null, false) ?? string.Empty;
        _budsPresence = PresenceOf(list, Slender.Engine.Devices.DeviceCatalog.GalaxyBuds4Pro);
        string tip = BatteryTip.Build(
        [
            new TipDevice("MX Master 4", _connected, _battery?.Percent, _battery?.Charging ?? false, mouseShort, mousePresence),
            new TipDevice("ERGO K860", _keyboardConnected, _keyboardBattery?.Percent, _keyboardBattery?.Charging ?? false, keyboardShort, keyboardPresence),
        ]);
        if (tip != _tip)
        {
            _tip = tip;
            RefreshTip();
        }
    }

    /// <summary>The registry's presence for a device; null without a registry list, Hidden when the list lacks it.</summary>
    private static Slender.Engine.Devices.DevicePresence? PresenceOf(IReadOnlyList<Slender.Engine.Devices.DeviceEntry>? list, string id) =>
        list is null ? null : list.FirstOrDefault(d => d.Id == id)?.Presence ?? Slender.Engine.Devices.DevicePresence.Hidden;

    private unsafe void RefreshTip()
    {
        if (!_iconAdded || _hwnd == 0)
        {
            return;
        }

        Win32.NOTIFYICONDATAW nid = IconData();
        Win32.Shell_NotifyIconW(Win32.NIM_MODIFY, &nid);
    }

    private void OnLaunchClicked(bool wanted)
    {
        // The start entry is set once the click is saved (SyncStartup), so a click that is lost or not saved leaves it alone.
        Follow(_waitingEdits.Click(ClickKind.Launch, c => c with { LaunchAtLogin = wanted }));
    }

    private void Follow(EditResult result)
    {
        if (result.Waiting) StartTimer(TimerWaitingEdits, WaitingEdits.LookMs);
        else StopTimer(TimerWaitingEdits);

        if (result.NotSaved != ClickKind.None)
        {
            string text = TrayText.NotSaved(result.NotSaved);
            ShowError(text);
            ShowBalloon("Slender", text);
        }

        if (result.SyncStartup) SyncStartup();
    }

    private void OpenSettings(bool popover, string? deviceId = null)
    {
        if (!SettingsLauncher.Launch(popover, deviceId))
        {
            ShowError("Could not start Slender Settings. Reinstall Slender or run it from its own folder.");
        }

        // The window reads status.json when it opens; make sure it is current.
        _status.Changed();
    }

    /// <summary>
    /// UI thread. The keyboard reports a Fn lock that differs from the saved one (Fn+Esc on the keyboard): save the keyboard's,
    /// so Settings shows it and nothing writes the old value back.
    /// </summary>
    public void MirrorKeyboardFnLock(bool on, int? channel)
    {
        if (_watcher is { } watcher && !watcher.RunsOnFile())
        {
            _fnLockWaiting = (on, channel, Environment.TickCount64);
            return;
        }

        _fnLockWaiting = null;
        var kb = _config.Keyboard;
        var next = kb with { FnLock = on };
        // The channel the keyboard is on keeps the same value, so a later start or channel edit never writes the old one back.
        if (channel is int c && c < kb.FnLockChannels.Count && kb.FnLockChannels[c] is not null) next = next.WithChannel(c, on);
        if (next == kb) return;
        _log.Info($"keyboard Fn lock is {(on ? "on" : "off")}{(channel is int n ? $" on channel {n + 1}" : "")}; saved");
        ApplyOwn(_config with { Keyboard = next });
    }

    /// <summary>Saves through the store, then raises ConfigChanged. Returns false on a failed save.</summary>
    private bool ApplyChange(SlenderConfig next) => Apply(next, own: false);

    /// <summary>As ApplyChange, for a value read from a device: not an edit by the user, so sync does not take it for one.</summary>
    private bool ApplyOwn(SlenderConfig next) => Apply(next, own: true);

    private bool Apply(SlenderConfig next, bool own)
    {
        if (own && _watcher is { } watcher && !watcher.RunsOnFile())
        {
            _log.Info("a value read from a device was not saved: newer settings are waiting");
            return false;
        }

        bool saved = false;
        try
        {
            if (own && _store is JsonConfigStore json) json.SaveOwn(next);
            else _store.Save(next);
            _watcher?.NoteOwnWrite();
            saved = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowError("Could not save settings: " + e.Message);
        }

        if (saved)
        {
            _config = next;
            RefreshBadge();
            SyncLockKeyPolling();
            ConfigChanged?.Invoke(this, _config);
        }

        return saved;
    }

    /// <summary>No balloon in the Win32 tray: errors go to the log.</summary>
    private void ShowError(string message) => _log.Error(message);
}
