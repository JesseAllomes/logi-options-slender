using Slender.Engine;
using Slender.Engine.Config;
using Slender.Hidpp;

namespace Slender.Tests.Config;

public sealed class ConfigV2Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "slender-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private JsonConfigStore Store() => new(_dir);

    private string FilePath => Path.Combine(_dir, "config.json");

    [Fact]
    public void V2_round_trip_keeps_pointer_keyboard_keybindings_name_and_path()
    {
        SlenderConfig expected = new(
            SlenderConfig.CurrentVersion,
            [
                new Profile(null, new Dictionary<ushort, ActionSpec>()) { DisplayName = "All apps" },
                new Profile("excel", new Dictionary<ushort, ActionSpec> { [ControlId.Back] = new ActionSpec.Excel(ExcelCommand.PreviousSheet) })
                {
                    KeyBindings = new Dictionary<ushort, ActionSpec> { [191] = new ActionSpec.Keys("Win+Shift+S"), [10] = new ActionSpec.None() },
                    DisplayName = "Excel",
                    ExePath = @"C:\Program Files\Microsoft Office\root\Office16\EXCEL.EXE",
                },
            ],
            new ExcelSettings(true, 3),
            new HapticSettings(true, 1, true, false),
            LaunchAtLogin: true)
        {
            Pointer = new PointerSettings(Dpi: 2400, SmartShiftEnabled: false, SmartShiftThreshold: 30, InvertWheel: true, InvertThumbWheel: true),
            Keyboard = new KeyboardSettings(FnLock: true),
        };

        Store().Save(expected);
        SlenderConfig actual = Store().Load();

        Assert.Equal(2, actual.Version);
        Assert.Equal(expected.Pointer, actual.Pointer);
        Assert.Equal(expected.Keyboard, actual.Keyboard);
        Assert.Equal(expected.Profiles.Count, actual.Profiles.Count);
        Profile excel = actual.Profiles[1];
        Assert.Equal("Excel", excel.DisplayName);
        Assert.Equal(@"C:\Program Files\Microsoft Office\root\Office16\EXCEL.EXE", excel.ExePath);
        Assert.Equal(new ActionSpec.Keys("Win+Shift+S"), excel.KeyBindings[191]);
        Assert.IsType<ActionSpec.None>(excel.KeyBindings[10]);
        Assert.Equal(new ActionSpec.Excel(ExcelCommand.PreviousSheet), excel.Bindings[ControlId.Back]);
        Assert.Equal("All apps", actual.Profiles[0].DisplayName);
        Assert.Null(actual.Profiles[0].ExePath);
    }

    [Fact]
    public void Gesture_swipes_and_ring_slots_round_trip()
    {
        var ring = new List<RingSlot> { new(new ActionSpec.Keys("Ctrl+C")), new(new ActionSpec.Launch("calc.exe")) };
        SlenderConfig config = SlenderConfig.Default with
        {
            Profiles =
            [
                new Profile(null, new Dictionary<ushort, ActionSpec>())
                {
                    GestureSwipes = new Dictionary<GestureDirection, ActionSpec> { [GestureDirection.Down] = new ActionSpec.Keys("Win+D") },
                    RingSlots = ring,
                },
                new Profile("excel", new Dictionary<ushort, ActionSpec>()),
            ],
        };

        Store().Save(config);
        SlenderConfig loaded = Store().Load();

        Profile def = loaded.Profiles[0];
        Assert.Equal(new ActionSpec.Keys("Win+D"), def.GestureSwipes[GestureDirection.Down]);
        Assert.Equal(Profile.RingSlotCount, def.RingSlots!.Count); // padded to the fixed layout
        Assert.Equal(new ActionSpec.Launch("calc.exe"), def.RingSlots[1].Action);
        Assert.True(def.RingSlots[7].IsEmpty);
        Assert.Empty(loaded.Profiles[1].GestureSwipes);
        Assert.Null(loaded.Profiles[1].RingSlots); // follows the default profile
    }

    [Fact]
    public void Null_dpi_round_trips_as_null()
    {
        Store().Save(SlenderConfig.Default);

        Assert.Null(Store().Load().Pointer.Dpi);
    }

    [Fact]
    public void Version_1_file_loads_with_defaults_for_new_fields_and_saves_as_version_2()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, """
            {
              "version": 1,
              "launchAtLogin": true,
              "profiles": [
                { "appProcess": null, "bindings": { "0x00C3": { "type": "keys", "chord": "Win+Tab" } } },
                { "appProcess": "excel", "bindings": { "0x0056": { "type": "excel", "command": "NextSheet" } } }
              ],
              "excel": { "thumbWheelScrollsColumns": false, "columnsPerNotch": 2 },
              "haptics": { "enabled": false, "level": 1, "onButtonPress": true, "onActionsRing": false }
            }
            """);

        SlenderConfig loaded = Store().Load();

        Assert.Equal(SlenderConfig.CurrentVersion, loaded.Version);
        Assert.True(loaded.LaunchAtLogin);
        Assert.Equal(new PointerSettings(), loaded.Pointer);
        Assert.Equal(new KeyboardSettings(), loaded.Keyboard);
        Assert.Empty(loaded.Profiles[0].KeyBindings);
        Assert.Null(loaded.Profiles[1].DisplayName);
        Assert.Null(loaded.Profiles[1].ExePath);
        Assert.Equal(new ActionSpec.Keys("Win+Tab"), loaded.Profiles[0].Bindings[ControlId.Gesture]);
        Assert.False(loaded.Excel.ThumbWheelScrollsColumns);
        Assert.Equal(2, loaded.Excel.ColumnsPerNotch);

        Store().Save(loaded);

        string json = File.ReadAllText(FilePath);
        Assert.Contains("\"version\": 2", json);
        Assert.Equal(2, Store().Load().Version);
        Assert.Equal(new ActionSpec.Keys("Win+Tab"), Store().Load().Profiles[0].Bindings[ControlId.Gesture]);
    }

    [Fact]
    public void Future_version_is_quarantined_and_default_returned()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, """{ "version": 3, "profiles": [] }""");

        SlenderConfig loaded = Store().Load();

        Assert.Equal(SlenderConfig.Default.Profiles.Count, loaded.Profiles.Count);
        Assert.False(File.Exists(FilePath));
        Assert.Single(Directory.GetFiles(_dir, "config.json.bad-*"));
    }

    [Fact]
    public void Out_of_range_pointer_values_are_clamped()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, """
            { "version": 2, "profiles": [ { "appProcess": null, "bindings": {} } ],
              "pointer": { "dpi": 5, "smartShiftThreshold": 9999 } }
            """);

        PointerSettings pointer = Store().Load().Pointer;

        Assert.Equal(200, pointer.Dpi);
        Assert.Equal(255, pointer.SmartShiftThreshold);
    }

    [Fact]
    public void Unknown_gesture_direction_is_rejected_on_load()
    {
        Store().Save(SlenderConfig.Default);
        File.WriteAllText(FilePath, """
            { "version": 2, "profiles": [ { "appProcess": null, "bindings": {},
              "gestureSwipes": { "diagonal": { "type": "keys", "chord": "F5" } } } ] }
            """);

        SlenderConfig loaded = Store().Load();

        Assert.Equal(SlenderConfig.Default.Profiles.Count, loaded.Profiles.Count); // FormatException is quarantined
        Assert.DoesNotContain("diagonal", File.ReadAllText(FilePath)); // the last good copy is back
        Assert.Single(Directory.GetFiles(_dir, "config.json.bad-*"));
    }
}

public sealed class StatusJsonTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "slender-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static SlenderStatus Sample() => new(
        [
            new DeviceState("mx-master-4", "MX Master 4", true, 65, false),
            new DeviceState("ergo-k860", "ERGO K860", false, null, false, "Unknown"),
        ],
        OptionsPlusRunning: true,
        ForegroundApp: "excel",
        UpdatedAt: new DateTimeOffset(2026, 10, 15, 9, 30, 0, TimeSpan.FromHours(11)));

    [Fact]
    public void Status_round_trips_through_json()
    {
        SlenderStatus original = Sample();

        SlenderStatus? parsed = StatusJson.Parse(StatusJson.Serialize(original));

        Assert.NotNull(parsed);
        Assert.Equal(2, parsed.Devices.Count);
        Assert.Equal(original.Devices[0], parsed.Devices[0]);
        Assert.Equal(original.Devices[1], parsed.Devices[1]);
        Assert.True(parsed.OptionsPlusRunning);
        Assert.Equal("excel", parsed.ForegroundApp);
        Assert.Equal(original.UpdatedAt, parsed.UpdatedAt);
    }

    [Fact]
    public void Json_uses_camel_case_names()
    {
        string json = StatusJson.Serialize(Sample());

        Assert.Contains("\"devices\"", json);
        Assert.Contains("\"optionsPlusRunning\": true", json);
        Assert.Contains("\"batteryPercent\": 65", json);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("{}")]
    [InlineData("null")]
    public void Malformed_status_parses_to_null(string text)
    {
        Assert.Null(StatusJson.Parse(text));
    }

    [Fact]
    public void WriteAtomic_creates_the_file_and_leaves_no_temp_file()
    {
        string path = Path.Combine(_dir, "status.json");

        StatusJson.WriteAtomic(path, Sample());
        StatusJson.WriteAtomic(path, Sample() with { ForegroundApp = "outlook" });

        Assert.Equal("outlook", StatusJson.TryRead(path)?.ForegroundApp);
        Assert.Equal([path], Directory.GetFiles(_dir));
    }

    [Fact]
    public void TryRead_returns_null_when_the_file_is_missing()
    {
        Assert.Null(StatusJson.TryRead(Path.Combine(_dir, "nope.json")));
    }
}

public sealed class ConfigFileWatcherTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "slender-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void External_change_raises_Changed_with_the_new_config()
    {
        var store = new JsonConfigStore(_dir);
        store.Save(SlenderConfig.Default);
        using var watcher = new ConfigFileWatcher(store);
        var raised = new List<SlenderConfig>();
        watcher.Changed += (_, c) => raised.Add(c);

        // Another process saves a different config.
        new JsonConfigStore(_dir).Save(SlenderConfig.Default with { LaunchAtLogin = true });
        watcher.CheckNow();

        Assert.Single(raised);
        Assert.True(raised[0].LaunchAtLogin);
    }

    [Fact]
    public void Own_writes_and_unchanged_content_do_not_raise()
    {
        var store = new JsonConfigStore(_dir);
        store.Save(SlenderConfig.Default);
        using var watcher = new ConfigFileWatcher(store);
        int raised = 0;
        watcher.Changed += (_, _) => raised++;

        store.Save(SlenderConfig.Default with { LaunchAtLogin = true });
        watcher.NoteOwnWrite();
        watcher.CheckNow();
        watcher.CheckNow();

        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task Real_file_event_is_debounced_into_one_reload()
    {
        var store = new JsonConfigStore(_dir);
        store.Save(SlenderConfig.Default);
        using var watcher = new ConfigFileWatcher(store);
        var signal = new TaskCompletionSource<SlenderConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        int raised = 0;
        watcher.Changed += (_, c) =>
        {
            raised++;
            signal.TrySetResult(c);
        };

        new JsonConfigStore(_dir).Save(SlenderConfig.Default with { LaunchAtLogin = true });

        SlenderConfig result = await signal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(500);

        Assert.True(result.LaunchAtLogin);
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task A_change_that_was_held_is_loaded_later_without_a_new_event()
    {
        var store = new JsonConfigStore(_dir) { Wait = _ => { } };
        store.Save(SlenderConfig.Default);
        using var watcher = new ConfigFileWatcher(store);
        var signal = new TaskCompletionSource<SlenderConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        new JsonConfigStore(_dir).Save(SlenderConfig.Default with { LaunchAtLogin = true });
        using (new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            watcher.CheckNow();
            await Task.Delay(500); // the event of the save itself has come and gone
        }

        watcher.Changed += (_, c) => signal.TrySetResult(c);
        Assert.True((await signal.Task.WaitAsync(TimeSpan.FromSeconds(20))).LaunchAtLogin);
    }

    [Fact]
    public async Task Settings_that_could_not_be_read_at_start_are_taken_as_soon_as_they_can()
    {
        new JsonConfigStore(_dir).Save(SlenderConfig.Default with { LaunchAtLogin = true });
        var store = new JsonConfigStore(_dir) { Wait = _ => { } };
        var hold = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.False(store.Load().LaunchAtLogin);
        using var watcher = new ConfigFileWatcher(store);
        var signal = new TaskCompletionSource<SlenderConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Changed += (_, c) => signal.TrySetResult(c);
        hold.Dispose();
        Assert.True((await signal.Task.WaitAsync(TimeSpan.FromSeconds(20))).LaunchAtLogin);
        watcher.Taken();
        Assert.False(store.Unread);
    }

    [Fact]
    public void A_broken_live_edit_is_put_aside_and_never_handed_on_as_defaults()
    {
        var store = new JsonConfigStore(_dir);
        store.Save(SlenderConfig.Default with { LaunchAtLogin = true });
        using var watcher = new ConfigFileWatcher(store);
        int raised = 0;
        watcher.Changed += (_, _) => raised++;
        File.WriteAllText(store.FilePath, "{ half");
        watcher.CheckNow();
        Assert.Equal(0, raised);
        Assert.Single(Directory.GetFiles(_dir, "config.json.bad-*"));
        store.Save(SlenderConfig.Default with { LaunchAtLogin = true }); // the running settings can be written again
    }

    private static SlenderConfig Users => SlenderConfig.Default with { LaunchAtLogin = true };

    /// <summary>A store that started while the user's file was held, so what it loaded are defaults.</summary>
    private JsonConfigStore StartedOnDefaults()
    {
        new JsonConfigStore(_dir).Save(Users);
        var store = new JsonConfigStore(_dir) { Wait = _ => { } };
        using (new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None)) store.Load();
        Assert.True(store.Unread);
        return store;
    }

    [Fact]
    public void Defaults_are_not_saved_between_reading_the_users_settings_and_running_on_them()
    {
        var store = StartedOnDefaults();
        using var watcher = new ConfigFileWatcher(store);
        SlenderConfig? handed = null;
        watcher.Changed += (_, c) => handed = c;
        watcher.CheckNow();
        Assert.True(handed!.LaunchAtLogin);

        Assert.Throws<IOException>(() => store.Save(SlenderConfig.Default)); // the program still runs on defaults
        watcher.CheckNow(); // the same text once more changes nothing
        Assert.Throws<IOException>(() => store.Save(SlenderConfig.Default));

        watcher.Taken();
        store.Save(handed with { LaunchAtLogin = false });
    }

    [Fact]
    public void A_look_at_the_file_neither_allows_nor_stops_saving()
    {
        var store = StartedOnDefaults();
        Assert.True(store.Peek()!.LaunchAtLogin);
        Assert.Throws<IOException>(() => store.Save(SlenderConfig.Default));

        store.Load();
        using (new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.Null(store.Peek());
        store.Save(Users);
    }

    [Fact]
    public void A_broken_file_that_is_put_right_again_can_be_saved_over()
    {
        var store = new JsonConfigStore(_dir) { Wait = _ => { } };
        store.Save(Users);
        string good = File.ReadAllText(store.FilePath);
        using var watcher = new ConfigFileWatcher(store);
        File.WriteAllText(store.FilePath, "{ half");
        using (new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) // readable, not movable
        {
            watcher.CheckNow();
            Assert.Throws<IOException>(() => store.Save(Users));
            File.WriteAllText(store.FilePath, good);
        }

        watcher.CheckNow();
        store.Save(Users);
    }

    [Fact]
    public void After_a_broken_live_edit_the_running_settings_are_written_back()
    {
        var store = new JsonConfigStore(_dir) { Wait = _ => { } };
        store.Save(Users);
        SlenderConfig running = store.Load();
        using var watcher = new ConfigFileWatcher(store);
        watcher.PutAside += (_, _) => store.Save(running);
        File.WriteAllText(store.FilePath, "{ half");
        watcher.CheckNow();
        Assert.True(new JsonConfigStore(_dir).Load().LaunchAtLogin); // the next start finds the user's settings
    }

    [Fact]
    public void Defaults_are_not_written_back_after_a_broken_file_was_moved_aside()
    {
        var store = StartedOnDefaults();
        using var watcher = new ConfigFileWatcher(store);
        int raised = 0;
        watcher.PutAside += (_, _) => raised++;
        File.WriteAllText(store.FilePath, "{ half");
        watcher.CheckNow();
        Assert.Equal(0, raised);
        Assert.Single(Directory.GetFiles(_dir, "config.json.bad-*"));
    }

    [Fact]
    public void What_was_put_back_is_not_handed_on_as_a_change_made_elsewhere()
    {
        var store = new JsonConfigStore(_dir) { Wait = _ => { } };
        store.Save(Users);
        store.Load();
        using var watcher = new ConfigFileWatcher(store);
        int changed = 0, putAside = 0, noticed = 0;
        watcher.Changed += (_, _) => changed++;
        watcher.PutAside += (_, _) => putAside++;
        watcher.Noticed += (_, _) => noticed++;
        File.WriteAllText(store.FilePath, "{ half");

        watcher.CheckNow();
        watcher.CheckNow();

        Assert.Equal((0, 1, 1), (changed, putAside, noticed));
        Assert.Equal(new ConfigNotice(PutBack: true, Newer: false), store.TakeNotice());
        Assert.True(File.Exists(store.FilePath));
        store.Save(Users);
    }

    [Fact]
    public void Running_on_defaults_the_copy_put_back_later_is_handed_on()
    {
        new JsonConfigStore(_dir).Save(Users);
        var store = new JsonConfigStore(_dir) { Wait = _ => { } };
        File.WriteAllText(store.FilePath, "{ half");
        using (new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None)) store.Load();
        using var watcher = new ConfigFileWatcher(store);
        SlenderConfig? handed = null;
        int putAside = 0;
        watcher.Changed += (_, c) => handed = c;
        watcher.PutAside += (_, _) => putAside++;

        watcher.CheckNow();

        Assert.True(handed!.LaunchAtLogin);
        Assert.Equal(0, putAside);
        Assert.Throws<IOException>(() => store.Save(SlenderConfig.Default)); // not yet run on
        watcher.Taken();
        store.Save(handed);
    }

    [Fact]
    public void A_change_between_the_load_and_the_watcher_is_not_missed()
    {
        new JsonConfigStore(_dir).Save(SlenderConfig.Default);
        var store = new JsonConfigStore(_dir);
        store.Load();
        new JsonConfigStore(_dir).Save(Users);
        using var watcher = new ConfigFileWatcher(store);
        bool? launch = null;
        watcher.Changed += (_, c) => launch = c.LaunchAtLogin;
        watcher.CheckNow();
        Assert.True(launch);
    }

    [Fact]
    public void A_change_that_is_held_is_not_saved_over_before_it_was_read()
    {
        var store = new JsonConfigStore(_dir) { Wait = _ => { } };
        store.Save(SlenderConfig.Default);
        using var watcher = new ConfigFileWatcher(store);
        new JsonConfigStore(_dir).Save(Users);
        using (new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None)) watcher.CheckNow();
        Assert.Throws<IOException>(() => store.Save(SlenderConfig.Default));

        watcher.CheckNow();
        watcher.Taken();
        store.Save(Users);
    }

    [Fact]
    public void RunsOnFile_is_false_while_another_programs_change_waits()
    {
        var store = new JsonConfigStore(_dir);
        store.Save(SlenderConfig.Default);
        using var watcher = new ConfigFileWatcher(store);
        Assert.True(watcher.RunsOnFile());

        new JsonConfigStore(_dir).Save(Users);
        Assert.False(watcher.RunsOnFile());
        watcher.CheckNow();
        Assert.False(watcher.RunsOnFile());
        watcher.Taken();
        Assert.True(watcher.RunsOnFile());

        store.Save(SlenderConfig.Default);
        watcher.NoteOwnWrite();
        Assert.True(watcher.RunsOnFile());
    }

    [Fact]
    public void RunsOnFile_is_false_while_the_file_is_held()
    {
        var store = new JsonConfigStore(_dir) { Wait = _ => { } };
        store.Save(SlenderConfig.Default);
        using var watcher = new ConfigFileWatcher(store);
        using (new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.False(watcher.RunsOnFile());
        Assert.True(watcher.RunsOnFile());
    }

    [Fact]
    public void RunsOnFile_is_true_with_no_file()
    {
        var store = new JsonConfigStore(_dir);
        store.Load();
        using var watcher = new ConfigFileWatcher(store);
        Assert.True(watcher.RunsOnFile());
    }

    [Fact]
    public void RunsOnFile_is_true_when_the_file_was_deleted()
    {
        var store = new JsonConfigStore(_dir);
        store.Save(Users);
        using var watcher = new ConfigFileWatcher(store);
        File.Delete(store.FilePath);
        Assert.True(watcher.RunsOnFile());

        new JsonConfigStore(_dir).Save(SlenderConfig.Default);
        Assert.False(watcher.RunsOnFile());
    }

    [Fact]
    public void A_look_never_moves_a_broken_file()
    {
        var store = new JsonConfigStore(_dir);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(store.FilePath, "{ half");
        Assert.Null(store.Peek());
        Assert.True(File.Exists(store.FilePath));
    }
}
