using System.Diagnostics;
using Slender.Engine;
using Slender.Engine.Config;
using Slender.Engine.Devices;
using Slender.Engine.Ring;
using Slender.Tray.Ring;
using Slender.Hidpp;
using Slender.Hidpp.Transport;
using Slender.Sync;
using Velopack;

namespace Slender.Tray;

static class Program
{
    /// <summary>Measurement switch: no HID devices, inert hook. Never used in normal running.</summary>
    public const string NoDevicesArgument = "--no-devices";

    [STAThread]
    static int Main(string[] args)
    {
        // Velopack install/update/uninstall hooks. Must run first: during setup the exe is started with hook arguments and exits here.
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ =>
            {
                try
                {
                    StartupRegistration.ForCurrentProcess().Disable(); // the launch-at-login Run value would otherwise dangle
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                }
            })
            .Run();
        // Never keep the install folder as the working directory: every app the tray starts inherits it, and one still open
        // (OneNote from a ring slot) blocked updates, which replace that folder (user 2026-10-19).
        try { Directory.SetCurrentDirectory(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)); } catch (IOException) { }

        using var singleInstance = new SingleInstance();
        if (!singleInstance.IsFirstInstance)
        {
            return 0;
        }

        bool restart = RunTray(args.Contains(NoDevicesArgument, StringComparer.OrdinalIgnoreCase));
        if (restart)
        {
            // Everything is disposed. Free the single-instance lock first, or the new copy would exit as a second instance.
            singleInstance.Release();
            try
            {
                var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                foreach (string a in args)
                {
                    info.ArgumentList.Add(a);
                }

                Process.Start(info)?.Dispose();
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                new FileLog().Error("Restart after memory watchdog failed", e);
            }
        }

        return 0;
    }

    /// <summary>Builds and runs the whole tray; returns true when the memory watchdog asked for a restart.</summary>
    private static bool RunTray(bool noDevices)
    {
        var log = new FileLog();
        log.Info(noDevices ? "Slender starting (no devices)" : "Slender starting");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Error("Unhandled exception", e.ExceptionObject as Exception);

        string? configDir = SyncPaths.Override; // SLENDER_CONFIG_DIR: test hook shared with the settings app
        JsonConfigStore store = configDir is not null ? new JsonConfigStore(configDir) : new JsonConfigStore();
        StartupRegistration? startup = configDir is not null
            ? new StartupRegistration(new InMemoryRunKey(), Environment.ProcessPath ?? "Slender.Tray.exe") // a test instance must not touch the real Run key
            : null;

        store.Log = (message, e) =>
        {
            if (e is null) log.Info(message);
            else log.Error(message, e);
        };
        var config = store.Load();
        IHidppTransportFactory mouseFactory = noDevices ? new NoDevices() : new WindowsHidTransportFactory();
        IHidppTransportFactory keyboardFactory = noDevices ? new NoDevices() : new WindowsHidTransportFactory(WindowsHidTransportFactory.ErgoK860ProductIds);
        using var mouse = new LogiMouse(mouseFactory,
            new LogiMouseOptions
            {
                ThumbWheelInvert = config.Pointer.InvertThumbWheel,
                SmartShift = new SmartShiftSetting(config.Pointer.SmartShiftEnabled, (byte)config.Pointer.SmartShiftThreshold),
                SmoothScroll = config.Pointer.SmoothScroll,
                Dpi = config.Pointer.Dpi,
                WheelResistance = config.Pointer.WheelResistance,
                SensePanelForce = config.Pointer.SensePanelForce,
                SensePanelBaseline = config.Pointer.SensePanelBaseline,
                HapticStrength = config.Haptics.Strength, // null = leave the mouse's own strength alone, like the other feel settings
            });
        using IInputHook hook = noDevices ? new InertHook() : new LowLevelMouseHook(log);
        using var foreground = new ForegroundAppWatcher(log);
        // After a Slender update the add-in copy Excel opens may be older than the shipped one: refresh it when the add-in is on and
        // Excel is closed (a stat; hashes only when sizes match but times differ). Runs once on the pool and ends; retried next start.
        _ = Task.Run(() =>
        {
            try { log.Info("excel add-in copy: " + Slender.Engine.ExcelAddin.ExcelAddinInstaller.CreateDefault().RefreshInstalledCopy()); }
            catch (Exception ex) { log.Info("excel add-in copy refresh failed: " + ex.Message); }
        });
        using var excel = new ExcelBridge(log);
        // Slender Excel add-in (opt-in, m37): asked first, with a short time box; the bridge above stays the fallback.
        using var excelOrAddin = new Slender.Engine.ExcelAddin.AddinFirstExcelBridge(excel,
            new Slender.Engine.ExcelAddin.ExcelAddinClient(new Slender.Engine.ExcelAddin.NamedPipeExcelAddinTransport()), log);
        var executor = new ActionExecutor(excelOrAddin, foreground, log);
        using var engine = new SlenderEngine(mouse, hook, foreground, excelOrAddin, executor, config, log);
        // Ring sound (m63): the player holds nothing until a ring or a preview plays; the engine starts and stops it with the ring.
        var ringSound = new Slender.Yealink.Windows.WasapiRingSoundPlayer(log.Info);
        engine.RingSoundPlayer = ringSound;
        engine.RingSoundFolder = Slender.Engine.Ringer.RingSounds.Folder(AppContext.BaseDirectory);
        // Macros run on their own threads (pauses never hold up the engine); Esc, a second press or the time cap ends one.
        using var macros = new Slender.Engine.Macros.MacroRunner(new Slender.Engine.Macros.WindowsMacroInput(log: log), log: log)
        {
            Lookup = id => engine.Config.Macros.FirstOrDefault(m => m.Id == id),
        };
        executor.Macros = macros;
        Slender.Engine.Macros.MacroLabels.Resolver = id => engine.Config.Macros.FirstOrDefault(m => m.Id == id)?.Name;

        // ERGO K860: per-app key bindings and Fn lock (m9). Diverts nothing until a key is bound.
        using var keyboard = new LogiKeyboard(keyboardFactory);
        mouse.LogSink = log.Info; // unhandled-notification and config-change lines (decode aid, rate limited in the device layer)
        keyboard.LogSink = log.Info;
        using var keys = new KeyboardRouter(keyboard, foreground, executor, config, log);

        // Options+ and Slender must never both own HID++ diverts (docs/switch-over.md): the engines wait for it to go, and let go
        // when it comes back. One failing must not leave the other holding on, so each call is guarded on its own.
        void Each(Action mouseSide, Action keyboardSide) => OptionsPlusGuard.Both(mouseSide, keyboardSide, e => log.Error("Options+ guard: mouse", e));
        var guard = new OptionsPlusGuard(() => OptionsPlusProbe.IsRunning(),
            startEngines: () => Each(engine.Start, keys.Start),
            standDown: () => Each(engine.StandDown, keys.StandDown),
            takeBack: () => Each(engine.TakeBack, keys.TakeBack),
            onError: e => log.Error("Options+ guard failed", e));

        var watchdog = new MemoryWatchdog(MemoryWatchdog.ReadCurrentPrivateBytes, log.Info);
        // The last run's status.json, read before the tray writes its first one over it.
        var previous = StatusJson.TryRead(Path.Combine(SyncPaths.StateDirectory, "status.json"));
        using var app = new TrayApplication(store, mouse, startup, foreground: foreground, log: log, keyboard: keyboard, guard: guard,
            watchdog: watchdog, statusPath: Path.Combine(SyncPaths.StateDirectory, "status.json"), config: config);
        if (hook is LowLevelMouseHook mouseHook) app.CheckHook = mouseHook.CheckAlive;
        mouse.OtherProgramSeen += (_, _) => app.CheckOptionsPlusNow();
        keyboard.OtherProgramSeen += (_, _) => app.CheckOptionsPlusNow();
        // Device registry (m52): Windows pushes HID arrival/removal, each device module runs only while its device is around, and
        // status.json says which devices are active, sleeping or disconnected. The Logi modules wrap the existing HID++ loops
        // unchanged; an arrival only cuts their reconnect wait short. Disposed before the app, the presence source after it.
        // HID plus paired Bluetooth Classic devices (the Galaxy Buds are not HID), both pushed by Windows.
        using IDevicePresenceSource? presence = noDevices ? null
            : new CompositeDevicePresence(log, new WindowsHidPresence(), new Slender.GalaxyBuds.Windows.BluetoothClassicPresence());
        using var registry = presence is null ? null
            : new DeviceRegistry(DeviceCatalog.All, presence, new KnownDeviceStore(SyncPaths.StateDirectory, log), log);
        using var mouseModule = registry is null ? null : new LogiDeviceModule(DeviceCatalog.MxMaster4, mouse, registry.ReportLink);
        using var keyboardModule = registry is null ? null : new LogiDeviceModule(DeviceCatalog.ErgoK860, keyboard, registry.ReportLink);
        // Yealink WH64 headset (m54): in-process, opened only while the headset is present; with --no-devices there is no registry and none exists.
        var yealinkModule = registry is null ? null : new Slender.Yealink.YealinkModule(new Slender.Yealink.Windows.WindowsYealinkTransport(), log.Info)
        {
            LedWritesEnabled = config.Yealink.LedWrites,
            MuteSync = config.Yealink.MuteSync,
            VendorReadsEnabled = config.Yealink.VendorReads,
            BaseRingEnabled = ListensToBaseRing(config),
        };
        // Button presses run their bound action on the thread pool, never on the module's read thread.
        using var yealinkRouter = yealinkModule is null ? null
            : new Slender.Yealink.YealinkRouter(yealinkModule, executor, () => engine.Config.Yealink, a => ThreadPool.QueueUserWorkItem(_ => a()), log.Info);
        // Galaxy Buds4 Pro: in-process, connects (RFCOMM) only while Windows says the buds are connected; holds nothing while stopped.
        using var budsModule = registry is null ? null : new Slender.GalaxyBuds.BudsModule(new Slender.GalaxyBuds.Windows.WindowsBudsTransport(),
            Slender.GalaxyBuds.Windows.BudsConnectHint.PairedAddress, registry.ReportLink, registry.ReportFault, log.Info,
            connectHint: Slender.GalaxyBuds.Windows.BudsConnectHint.Create, isConnected: Slender.GalaxyBuds.Windows.BudsConnection.IsConnected);
        if (registry is not null)
        {
            registry.Register(mouseModule!);
            registry.Register(keyboardModule!);
            registry.Register(yealinkModule!);
            registry.Register(budsModule!);
            app.BudsInfo = budsModule!.GetState;
            // Changes and the find beep run one after another off the UI thread; each waits up to ~2 s for the buds' answer.
            Task budsWork = Task.CompletedTask;
            void RunBudsWork(Action work)
            {
                lock (budsModule) budsWork = budsWork.ContinueWith(_ => work(), TaskScheduler.Default);
            }
            // Opening the Buds page tries to connect at once when the link is down (instead of waiting out the backoff), or asks the
            // multipoint info again when it is up (a read, queued with the other buds work).
            app.RefreshBuds = () => { RunBudsWork(budsModule.Refresh); app.DevicesChanged(); };
            app.SetBudsSetting = (index, raw) => RunBudsWork(() => budsModule.Set(index, raw));
            app.FindBuds = start => { if (start) RunBudsWork(() => budsModule.Find(true)); else budsModule.Find(false); };
            budsModule.StateChanged += app.DevicesChanged;
            app.HeadsetMicMuted = yealinkModule!.GetMicMuted;
            app.ToggleHeadsetMic = yealinkModule.ToggleMicMute;
            // Battery, signal and the base's settings reach status.json and the tray menu; Settings' Headset page asks for a re-read.
            app.HeadsetInfo = yealinkModule.GetHeadset;
            app.RefreshHeadset = () => _ = Task.Run(yealinkModule.RefreshSettings);
            // One after another, so a volume change posted just before Preview is written before the base rings.
            Task headsetWork = Task.CompletedTask;
            void RunHeadsetWork(Action work)
            {
                lock (yealinkModule) headsetWork = headsetWork.ContinueWith(_ => work(), TaskScheduler.Default);
            }
            app.SetHeadsetSetting = (index, value) => RunHeadsetWork(() => yealinkModule.SetSetting(index, value));
            // Not while a 3CX ring is sounding: the base would ring over the real one.
            app.PreviewHeadsetRing = () => { if (!engine.Ringing) RunHeadsetWork(yealinkModule.PreviewRing); };
            yealinkModule.HeadsetChanged += app.DevicesChanged;
            registry.Changed += (_, _) =>
            {
                log.Info("devices: " + string.Join(", ", registry.Devices.Select(d => $"{d.Id}={d.Presence}" + (d.Faulted ? " (faulted)" : ""))));
                app.DevicesChanged();
            };
            app.DeviceList = () => registry.Devices;
            app.ForgetDevice = registry.Forget;
            registry.Start();
        }

        // Settings sync (OneDrive app folder). Inert until the user has set up sign-in and signed in; never blocks the tray.
        SyncSettings syncSettings = SyncSettings.LoadDefault();
        using var sync = new BackgroundSync(SyncServiceFactory.Create(JsonConfigStore.CanUse), log);
        _ = sync.StartAsync();
        string? updateSource = VelopackUpdateBackend.ResolveSource(syncSettings.UpdateSource);
        var updateBackend = new VelopackUpdateBackend(updateSource);
        using var updates = new UpdateCoordinator(
            updateBackend, new SettingsProcessCloser(), log,
            app.NotifyUpdate, app.UpdateStateChanged, applying: app.PrepareForUpdateRestart,
            applyFailed: app.RestoreAfterFailedRestart);
        app.AttachUpdates(updates);
        updates.Start();
        // Build-Setup.ps1 announces each release; the tray hears it within seconds and checks at once (the 15-minute check
        // stays as the fallback). Only an installed copy updating from GitHub listens; its ticket is an asset of the latest release.
        using ReleaseListener? releaseNotices = updateBackend.IsAvailable && VelopackUpdateBackend.NoticeTicket(updateSource) is { } ticket
            ? new ReleaseListener(ticket, "slender", updates.OnReleaseNotice, updates.CheckSoon, log.Info)
            : null;
        releaseNotices?.Start();

        // Actions Ring overlay: window and drawing resources exist only while it is open (docs/actions-ring-optionsplus.md).
        using var ring = new RingController(() => engine.Config, foreground, hook, engine.RunRingAction, engine.PlayRingHaptic, app.PostToUi, log);
        EventHandler<RingTriggerEventArgs> onTrigger = (_, e) => app.PostToUi(() => ring.OnTrigger(e.Pressed, e.HoldOnly));
        engine.RingTrigger += onTrigger;
        // The ring needs the thumb wheel diverted while open; diverted rotation reaches it through the engine, not the mouse hook.
        ring.OpenChanged += engine.SetRingOpen;
        engine.RingThumbWheel += (_, delta) => ring.OnDivertedThumbWheel(delta);
        // Settings' thumb wheel card previews the real wheel and top button over a pipe; nothing runs while it is open.
        using var preview = new ThumbPreviewServer(engine, log);
        preview.Start();
        // Other programs (a Claude Code hook, a build script) and Settings' Test button buzz the mouse over a current-user pipe.
        using var buzz = new BuzzServer(engine, log);
        // What the 3CX extension last said, kept over a restart; seeded before the pipe opens so a new "here" is never overwritten.
        if (previous is { RingExtensionSeen: { } seen, RingExtensionVersion: { } seenVersion, RingExtensionHeadset: { } seenHeadset })
            app.NoteExtensionSeen(seen, new ExtensionHello(seenVersion, seenHeadset), publish: false);
        buzz.ExtensionSeen += hello => app.NoteExtensionSeen(DateTimeOffset.UtcNow, hello);
        buzz.Start();
        // 3CX ringer (docs/3cx-ringer.md): the Edge extension's native host sends ring start/stop over the buzz pipe. Remember the last
        // start for Settings, and after an update refresh the host copy Edge runs and the extension files (a few small reads when set up;
        // nothing more than the set-up check when not).
        engine.RingSignalReceived += (_, e) => app.NoteRingSignal(e.At, e.Source switch { RingerSignalSource.Headset => "headset", RingerSignalSource.Base => "base", _ => "notification" });
        // The Yealink base ringing starts the same ringer (the engine drops it when RingSource is Extension).
        if (yealinkModule is not null) yealinkModule.BaseRingChanged += start => engine.SignalRing(new RingSignal(start, RingerSignalSource.Base));
        if (previous is { LastRingSignal: { } lastRing, LastRingSource: { } lastRingSource })
            app.NoteRingSignal(lastRing, lastRingSource, publish: false);
        _ = Task.Run(() =>
        {
            try
            {
                var installer = Slender.Engine.Ringer.RingerInstaller.CreateDefault();
                var refreshed = installer.RefreshHostCopy();
                if (refreshed == Slender.Engine.Ringer.RingerRefreshStatus.NotSetUp) return;
                log.Info("3cx ringer host copy: " + refreshed);
                var extension = installer.RefreshExtension();
                log.Info(extension == Slender.Engine.Ringer.RingerRefreshStatus.AddressUnreadable
                    ? "3cx ringer extension left as it is: its 3CX address can't be read. Press Set up again on the 3CX tab."
                    : "3cx ringer extension: " + extension);
            }
            catch (Exception ex) { log.Info("3cx ringer host copy refresh failed: " + ex.Message); }
        });
        // Notification haptics (m45): the WinEvent hook exists only while the setting is on (see NotifyListener).
        using var notify = new NotifyListener(engine, new SeenAppsStore(SyncPaths.StateDirectory, log), log);
        void ApplyNotify(SlenderConfig c) => app.PostToUi(() => notify.SetEnabled(c.Haptics.Enabled && c.Haptics.Notify.Enabled));
        ApplyNotify(engine.Config);
        // Settings' on-keyboard remaps (K860 0x1C00): read-back and apply only on its request, never on connect, start or config reload.
        using var onboard = new OnboardServer(new OnboardRemapService(keyboard, log), log);
        onboard.Start();
        app.BatteryLow += (_, _) => engine.PlayHaptic(HapticEvent.BatteryLow);
        // Touch calibration recordings start only when a trigger file appears (see TouchRecorder); idle otherwise.
        using var touchRecorder = new TouchRecorder(engine, mouse, SyncPaths.StateDirectory, log);
        touchRecorder.Start();
        keys.RingTrigger += onTrigger;
        // Lock keys: a short label near the cursor.
        using var toast = new ThumbWheelToast(() => engine.Config, () => ring.IsOpen, log);
        app.LockKeyChanged += (_, text) => toast.Show(text);
        // The wheel flipped between ratchet and free-spin (any cause): its haptic event, off unless the user turns it on.
        app.WheelModeFlipped += (_, mode) =>
        {
            engine.PlayHaptic(HapticEvent.WheelModeChange);
            log.Info($"scroll wheel is now {mode}");
        };
        // Settings' "Identify" panel: the tray writes which spare key was pressed where Settings can read it.
        keys.SpareKeyIdentified += (_, cid) => SpareKeyReport.Write(SyncPaths.StateDirectory, cid, log);
        // Fn lock belongs to the keyboard (Fn+Esc): what it reports is saved, so an update or restart never flips it back.
        keys.FnLockChangedOnKeyboard += (_, on) => { var channel = keys.KeyboardChannel; app.PostToUi(() => app.MirrorKeyboardFnLock(on, channel)); };
        engine.StatusChanged += (_, status) =>
        {
            if (!status.Connected) app.PostToUi(() => ring.Close(RingCloseReason.DeviceLost));
        };

        engine.DpiCapabilitiesChanged += (_, _) => app.SetDpiCapabilities(engine.DpiCapabilities);
        // Settings saves first, but the tray's reload can lag: the device comes from the newest file, the sound and volume from the message.
        app.PreviewRingSound = (sound, volume) => ThreadPool.QueueUserWorkItem(_ =>
        {
            try { engine.PreviewRingSound((store.Peek() ?? engine.Config).Haptics, sound, volume); }
            catch (Exception ex) { log.Error("ring sound preview failed", ex); }
        });
        app.ConfigChanged += (_, changed) =>
        {
            sync.NotifyConfigChanged();
            engine.ApplyConfig(changed);
            ApplyNotify(changed);
            keys.ApplyConfig(changed);
            // Reopens the headset link only if a flag changed while it is open; off the UI thread because opening touches HID.
            if (yealinkModule is not null)
                _ = Task.Run(() => { var y = engine.Config.Yealink; yealinkModule.ApplySettings(y.LedWrites, y.MuteSync, y.VendorReads, ListensToBaseRing(engine.Config)); });
            _ = mouse.SetThumbWheelInvertAsync(changed.Pointer.InvertThumbWheel, CancellationToken.None);
            _ = mouse.SetSmartShiftAsync(new SmartShiftSetting(changed.Pointer.SmartShiftEnabled, (byte)changed.Pointer.SmartShiftThreshold), CancellationToken.None);
            _ = mouse.SetSmoothScrollAsync(changed.Pointer.SmoothScroll, CancellationToken.None);
            _ = engine.DpiSettled.ContinueWith(_ => app.RefreshDpi(), TaskScheduler.Default); // the engine writes the per-app DPI in ApplyConfig
            _ = ApplyMouseFeel(mouse, changed).ContinueWith(_ => app.RefreshMouseValues(), TaskScheduler.Default);
        };
        app.Run();
        ringSound.Stop();
        log.Info("Slender stopping");
        if (!app.RestartRequested)
        {
            updates.ApplyOnExitIfReady(); // an update nobody restarted for installs silently now
        }

        return app.RestartRequested;
    }

    /// <summary>The base's consumer keys are read only while its ringing can start a buzz or a ring sound that would play.</summary>
    internal static bool ListensToBaseRing(SlenderConfig c) =>
        c.Haptics.RingSource != CallRingSource.Extension && (c.Haptics is { Enabled: true, Ringer.Enabled: true } || c.Haptics.RingSound is not null);

    /// <summary>Wheel resistance, Sense Panel force and haptic strength (m26): applied now and re-applied on every connect; null leaves the device alone.</summary>
    private static async Task ApplyMouseFeel(LogiMouse mouse, SlenderConfig config)
    {
        await mouse.SetWheelResistanceAsync(config.Pointer.WheelResistance, CancellationToken.None).ConfigureAwait(false);
        await mouse.SetSensePanelForceAsync(config.Pointer.SensePanelForce, CancellationToken.None).ConfigureAwait(false);
        await mouse.SetHapticStrengthAsync(config.Haptics.Strength, CancellationToken.None).ConfigureAwait(false);
    }
}
