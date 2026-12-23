using Slender.Engine;
using Slender.Hidpp;
using Slender.Engine.Config;

namespace Slender.Tests.Config;

public sealed class JsonConfigStoreTests : IDisposable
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
    public void Round_trip_preserves_every_action_variant()
    {
        var bindings = new Dictionary<ushort, ActionSpec>
        {
            [ControlId.Gesture] = new ActionSpec.Keys("Ctrl+Shift+P"),
            [ControlId.Middle] = new ActionSpec.MouseButton("Middle"),
            [ControlId.Back] = new ActionSpec.None(),
            [ControlId.ModeShift] = new ActionSpec.ActionsRing(),
        };
        ushort key = 0x0100;
        foreach (ExcelCommand command in Enum.GetValues<ExcelCommand>())
        {
            bindings[key++] = new ActionSpec.Excel(command);
        }

        SlenderConfig expected = new(
            SlenderConfig.CurrentVersion,
            [new Profile(null, bindings), new Profile("excel", new Dictionary<ushort, ActionSpec>())],
            new ExcelSettings(ThumbWheelScrollsColumns: false, ColumnsPerNotch: 4),
            new HapticSettings(Enabled: false, Level: 0, OnButtonPress: true, OnActionsRing: false),
            LaunchAtLogin: true);

        Store().Save(expected);
        SlenderConfig actual = Store().Load();

        AssertSameConfig(expected, actual);
    }

    [Fact]
    public void Default_config_round_trips()
    {
        Store().Save(SlenderConfig.Default);

        AssertSameConfig(SlenderConfig.Default, Store().Load());
    }

    [Fact]
    public void Hex_control_ids_are_written_and_read_back()
    {
        var bindings = new Dictionary<ushort, ActionSpec> { [ControlId.Gesture] = new ActionSpec.None() };
        var config = SlenderConfig.Default with { Profiles = [new Profile(null, bindings)] };

        Store().Save(config);

        string text = File.ReadAllText(FilePath);
        Assert.Contains("\"0x00C3\"", text);
        SlenderConfig loaded = Store().Load();
        Assert.Equal(new ActionSpec.None(), Assert.Single(loaded.Profiles).Bindings[ControlId.Gesture]);
    }

    [Fact]
    public void Missing_file_returns_default()
    {
        Assert.False(File.Exists(FilePath));

        Assert.Same(SlenderConfig.Default, Store().Load());
    }

    [Fact]
    public void Corrupt_file_is_renamed_to_backup_and_default_returned()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ this is not json");

        SlenderConfig loaded = Store().Load();

        Assert.Same(SlenderConfig.Default, loaded);
        Assert.False(File.Exists(FilePath));
        Assert.Single(Directory.GetFiles(_dir, "config.json.bad-*"));
    }

    [Theory]
    [InlineData("""{"version":99,"profiles":[],"excel":{},"haptics":{}}""")]
    [InlineData("""{"profiles":[],"excel":{},"haptics":{}}""")]
    [InlineData("""{"version":1,"profiles":[{"appProcess":null,"bindings":{"0xZZZZ":{"type":"none"}}}],"excel":{},"haptics":{}}""")]
    [InlineData("""{"version":1,"profiles":[{"appProcess":null,"bindings":{"0x0052":{"type":"warpDrive"}}}],"excel":{},"haptics":{}}""")]
    [InlineData("""{"version":1,"profiles":[{"appProcess":null,"bindings":{"0x0052":{"type":"excel","command":"Nope"}}}],"excel":{},"haptics":{}}""")]
    public void Unusable_file_is_quarantined_and_default_returned(string json)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, json);

        SlenderConfig loaded = Store().Load();

        Assert.Same(SlenderConfig.Default, loaded);
        Assert.False(File.Exists(FilePath));
        Assert.Single(Directory.GetFiles(_dir, "config.json.bad-*"));
    }

    [Fact]
    public void Atomic_save_leaves_no_tmp_file_and_overwrites()
    {
        var store = Store();
        store.Save(SlenderConfig.Default);
        SlenderConfig second = SlenderConfig.Default with { LaunchAtLogin = true };

        store.Save(second);

        Assert.False(File.Exists(FilePath + ".tmp"));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.True(Store().Load().LaunchAtLogin);
    }

    [Fact]
    public void Haptic_cues_and_named_alerts_round_trip()
    {
        var haptics = new HapticSettings(Strength: 70)
        {
            Cues = new Dictionary<HapticEvent, HapticCue>
            {
                [HapticEvent.TouchTap] = new HapticCue(true, 8, 3, 90, 40),
                [HapticEvent.ButtonPress] = new HapticCue(false, 2),
            },
            Alerts = new Dictionary<string, HapticCue>(StringComparer.OrdinalIgnoreCase)
            {
                ["claude"] = new HapticCue(true, 7, 2, 200),
                ["ringer"] = new HapticCue(true, 5, 6, 80, Repeats: 4, RepeatGapMs: 1000),
                ["bad name!"] = new HapticCue(),
            },
        };
        Store().Save(SlenderConfig.Default with { Haptics = haptics });
        HapticSettings loaded = Store().Load().Haptics;

        Assert.Equal(new HapticCue(true, 8, 3, 90, 40), loaded.Cues[HapticEvent.TouchTap]);
        Assert.False(loaded.Cues[HapticEvent.ButtonPress].Enabled);
        Assert.Equal(new HapticCue(true, 7, 2, 200), loaded.Alerts["CLAUDE"]);
        Assert.Equal(new HapticCue(true, 5, 6, 80, Repeats: 4, RepeatGapMs: 1000), loaded.Alerts["ringer"]);
        Assert.Equal(2, loaded.Alerts.Count); // a name the pipe could never carry is dropped on load
    }

    [Fact]
    public void Patterns_and_cue_references_round_trip()
    {
        var haptics = new HapticSettings
        {
            Patterns = new Dictionary<string, HapticPattern>(StringComparer.OrdinalIgnoreCase)
            {
                ["Phone ringer"] = new HapticPattern(12, 6, 80, 3, 1500),
            },
            Cues = new Dictionary<HapticEvent, HapticCue> { [HapticEvent.TouchTap] = new HapticCue(true, 8, 1, 150, 100, Custom: "Phone ringer") },
            Alerts = new Dictionary<string, HapticCue>(StringComparer.OrdinalIgnoreCase) { ["call"] = new HapticCue(true, 5, Custom: "phone ringer") },
        };
        Store().Save(SlenderConfig.Default with { Haptics = haptics });
        HapticSettings loaded = Store().Load().Haptics;

        Assert.Equal(new HapticPattern(12, 6, 80, 3, 1500), loaded.Patterns["PHONE RINGER"]);
        Assert.Equal("Phone ringer", loaded.Cues[HapticEvent.TouchTap].Custom);
        Assert.Equal(100, loaded.Cues[HapticEvent.TouchTap].Strength);
        Assert.Equal("phone ringer", loaded.Alerts["call"].Custom);
        Assert.Equal(haptics, loaded);
    }

    [Fact]
    public void Bad_pattern_data_is_dropped_or_clamped_on_load()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, """
            {"version":1,"profiles":[],"excel":{},"haptics":{"patterns":{
              "Good":{"pattern":99,"pulses":50,"spacingMs":1,"repeats":0,"repeatGapMs":999999},
              "good":{"pattern":2},
              "Knock":{"pattern":2},
              "bad name!":{"pattern":2},
              "":{"pattern":2}},
             "cues":{"touchTap":{"pattern":3,"custom":"no good!"}}}}
            """);

        HapticSettings loaded = Store().Load().Haptics;

        Assert.Equal(new HapticPattern(14, 6, 40, 1, 5000), Assert.Single(loaded.Patterns).Value); // built-in names, bad characters and case duplicates are dropped
        Assert.Null(loaded.Cues[HapticEvent.TouchTap].Custom);
    }

    [Fact]
    public void An_old_config_without_patterns_loads_as_before()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, """{"version":1,"profiles":[],"excel":{},"haptics":{"cues":{"touchTap":{"pattern":8,"pulses":2,"spacingMs":90,"strength":40}}}}""");

        HapticSettings loaded = Store().Load().Haptics;

        Assert.Empty(loaded.Patterns);
        Assert.Equal(new HapticCue(true, 8, 2, 90, 40), loaded.Cues[HapticEvent.TouchTap]);
        Store().Save(SlenderConfig.Default with { Haptics = loaded });
        Assert.DoesNotContain("patterns\": {", File.ReadAllText(FilePath));
    }

    [Fact]
    public void The_firmware_page_switch_is_off_and_left_out_until_turned_on()
    {
        Store().Save(SlenderConfig.Default);
        Assert.False(Store().Load().CheckFirmwarePage);
        Assert.DoesNotContain("checkFirmwarePage", File.ReadAllText(FilePath), StringComparison.OrdinalIgnoreCase);
        Store().Save(SlenderConfig.Default with { CheckFirmwarePage = true });
        Assert.True(Store().Load().CheckFirmwarePage);
        Assert.Contains("\"checkFirmwarePage\": true", File.ReadAllText(FilePath));
    }

    private static void AssertSameConfig(SlenderConfig expected, SlenderConfig actual)
    {
        Assert.Equal(expected.Version, actual.Version);
        Assert.Equal(expected.Excel, actual.Excel);
        Assert.Equal(expected.Haptics, actual.Haptics);
        Assert.Equal(expected.LaunchAtLogin, actual.LaunchAtLogin);
        Assert.Equal(expected.Profiles.Count, actual.Profiles.Count);

        for (int i = 0; i < expected.Profiles.Count; i++)
        {
            Profile e = expected.Profiles[i];
            Profile a = actual.Profiles[i];
            Assert.Equal(e.AppProcess, a.AppProcess);
            Assert.Equal(e.Bindings.Count, a.Bindings.Count);
            foreach (KeyValuePair<ushort, ActionSpec> pair in e.Bindings)
            {
                Assert.True(a.Bindings.TryGetValue(pair.Key, out ActionSpec? value), $"missing key {pair.Key:X4}");
                Assert.Equal(pair.Value, value);
            }
        }
    }

    [Fact]
    public void Battery_alerts_round_trip()
    {
        JsonConfigStore store = Store();
        SlenderConfig config = store.Load() with { BatteryAlerts = new BatteryAlertSettings(false, 20, 5) };
        store.Save(config);
        Assert.Equal(new BatteryAlertSettings(false, 20, 5), Store().Load().BatteryAlerts);
    }

    [Fact]
    public void Config_without_battery_alerts_loads_defaults()
    {
        Store().Save(SlenderConfig.Default with { LaunchAtLogin = true });
        var obj = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();
        Assert.True(obj.Remove("batteryAlerts"));
        File.WriteAllText(FilePath, obj.ToJsonString());

        SlenderConfig loaded = Store().Load();

        Assert.Equal(new BatteryAlertSettings(), loaded.BatteryAlerts);
        Assert.True(loaded.LaunchAtLogin);
        Assert.Empty(Directory.GetFiles(_dir, "config.json.bad-*"));
    }

    [Fact]
    public void A_briefly_held_file_loses_neither_the_save_nor_the_load()
    {
        FileStream? held = null;
        int waits = 0;
        var store = new JsonConfigStore(_dir) { Wait = _ => { waits++; held?.Dispose(); } }; // let go during the first pause
        store.Save(SlenderConfig.Default);
        var changed = SlenderConfig.Default with { LaunchAtLogin = !SlenderConfig.Default.LaunchAtLogin };
        using (held = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read)) store.Save(changed);
        using (held = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(changed.LaunchAtLogin, store.Load().LaunchAtLogin);
        Assert.True(waits >= 2);
    }

    [Fact]
    public void Another_programs_temp_file_is_left_alone()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath + ".tmp", "theirs");
        Store().Save(SlenderConfig.Default);
        Assert.Equal("theirs", File.ReadAllText(FilePath + ".tmp"));
        Assert.Single(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void A_broken_file_that_cannot_be_moved_aside_is_not_written_over()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ broken");
        var store = new JsonConfigStore(_dir) { Wait = _ => { } };
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) store.Load(); // readable, not movable
        Assert.Throws<IOException>(() => store.Save(SlenderConfig.Default));
        Assert.Equal("{ broken", File.ReadAllText(FilePath));

        store.Load(); // now it can be moved
        store.Save(SlenderConfig.Default);
        Assert.Equal("{ broken", File.ReadAllText(Assert.Single(Directory.GetFiles(_dir, "config.json.bad-*"))));
    }

    private static SlenderConfig Users => SlenderConfig.Default with { LaunchAtLogin = !SlenderConfig.Default.LaunchAtLogin };

    private JsonConfigStore Quick() => new(_dir) { Wait = _ => { } };

    private string Copy => Path.Combine(_dir, "config.last-good.json");

    private string Mark => Path.Combine(_dir, "config.restored");

    private static string Hash(string path) => Slender.Sync.SyncManifest.Hash(File.ReadAllBytes(path));

    private string[] Bad => Directory.GetFiles(_dir, "config.json.bad-*");

    [Fact]
    public void A_damaged_file_at_start_goes_back_to_the_last_good_copy()
    {
        Quick().Save(Users);
        string good = File.ReadAllText(FilePath);
        File.WriteAllText(FilePath, "{ half");

        var store = Quick();
        SlenderConfig loaded = store.Load();

        Assert.Equal(Users.LaunchAtLogin, loaded.LaunchAtLogin);
        Assert.Equal(good, File.ReadAllText(FilePath));
        Assert.Equal("{ half", File.ReadAllText(Assert.Single(Bad)));
        Assert.Equal(Hash(FilePath), File.ReadAllText(Mark));
        Assert.Equal(new ConfigNotice(PutBack: true, Newer: false), store.TakeNotice());
        Assert.Null(store.TakeNotice()); // once
        Assert.False(store.Unread);
        store.Save(loaded);
    }

    [Fact]
    public void The_next_program_reads_what_was_put_back_and_says_nothing()
    {
        Quick().Save(Users);
        File.WriteAllText(FilePath, "{ half");
        Quick().Load();

        var second = Quick();

        Assert.Equal(Users.LaunchAtLogin, second.Load().LaunchAtLogin);
        Assert.Null(second.TakeNotice());
        Assert.Single(Bad);
    }

    [Fact]
    public void A_copy_is_kept_from_a_good_read_too()
    {
        Quick().Save(Users);
        File.Delete(Copy);
        var store = Quick();

        store.Peek();
        Assert.False(File.Exists(Copy)); // a look changes nothing
        store.Load();

        Assert.Equal(File.ReadAllText(FilePath), File.ReadAllText(Copy));
    }

    [Fact]
    public void Both_copies_damaged_gives_defaults_and_says_so()
    {
        Quick().Save(Users);
        File.WriteAllText(FilePath, "{ half");
        File.WriteAllText(Copy, "{ half too");

        var store = Quick();

        Assert.Same(SlenderConfig.Default, store.Load());
        Assert.False(File.Exists(FilePath));
        Assert.Single(Bad);
        Assert.Equal(new ConfigNotice(PutBack: false, Newer: false), store.TakeNotice());
    }

    [Fact]
    public void No_copy_gives_defaults_and_marks_them_for_sync()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ half");
        var store = Quick();

        Assert.Same(SlenderConfig.Default, store.Load());
        Assert.Equal(new ConfigNotice(PutBack: false, Newer: false), store.TakeNotice());
        string marked = File.ReadAllText(Mark);
        store.Save(SlenderConfig.Default);
        Assert.Equal(Hash(FilePath), marked); // untouched defaults are not a change made by the user
    }

    [Fact]
    public void A_held_file_is_never_replaced_by_the_copy()
    {
        Quick().Save(Users);
        File.WriteAllText(FilePath, "{ half");
        var store = Quick();

        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None)) store.Load();
        Assert.True(store.Unread);
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) // readable, not movable
        {
            Assert.Equal(Users.LaunchAtLogin, store.Load().LaunchAtLogin); // runs on the good copy
            Assert.Throws<IOException>(() => store.Save(Users));
        }

        Assert.Equal("{ half", File.ReadAllText(FilePath));
        Assert.Null(store.TakeNotice());
    }

    [Fact]
    public void A_held_copy_leaves_the_broken_file_where_it_is()
    {
        Quick().Save(Users);
        File.WriteAllText(FilePath, "{ half");
        var store = Quick();

        using (new FileStream(Copy, FileMode.Open, FileAccess.Read, FileShare.None)) store.Load();

        Assert.True(store.Unread);
        Assert.Equal("{ half", File.ReadAllText(FilePath));
        Assert.Empty(Bad);
    }

    [Fact]
    public void While_another_program_is_putting_the_file_back_it_is_left_alone()
    {
        Quick().Save(Users);
        File.WriteAllText(FilePath, "{ half");
        var store = Quick();

        using (new FileStream(Path.Combine(_dir, "config.restore.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(Users.LaunchAtLogin, store.Load().LaunchAtLogin);
        }

        Assert.True(store.Unread);
        Assert.Equal("{ half", File.ReadAllText(FilePath));
        Assert.Empty(Bad);
    }

    [Fact]
    public void A_file_repaired_before_the_lock_is_read_and_not_moved_aside()
    {
        Quick().Save(Users);
        string good = File.ReadAllText(FilePath);
        File.WriteAllText(FilePath, "{ half");
        using var held = new FileStream(Path.Combine(_dir, "config.restore.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var store = new JsonConfigStore(_dir)
        {
            Wait = _ =>
            {
                held.Dispose();
                File.WriteAllText(FilePath, good);
            },
        };

        Assert.Equal(Users.LaunchAtLogin, store.Load().LaunchAtLogin);
        Assert.False(store.Unread);
        Assert.Empty(Bad);
        Assert.False(File.Exists(Mark));
        Assert.Null(store.TakeNotice());
    }

    [Fact]
    public void A_mark_that_cannot_be_written_leaves_the_broken_file_and_runs_on_the_copy()
    {
        Quick().Save(Users);
        File.WriteAllText(FilePath, "{ half");
        Directory.CreateDirectory(Mark);
        var store = Quick();

        Assert.Equal(Users.LaunchAtLogin, store.Load().LaunchAtLogin);
        Assert.True(store.Unread);
        Assert.Throws<IOException>(() => store.Save(Users));
        Assert.Equal("{ half", File.ReadAllText(FilePath));
        Assert.Empty(Bad);
        Assert.Null(store.TakeNotice());
    }

    [Fact]
    public void A_second_damage_after_a_change_marks_the_file_as_changed()
    {
        Quick().Save(SlenderConfig.Default);
        File.WriteAllText(FilePath, "{ half");
        var store = Quick();
        store.Load();
        store.Save(Users); // changed after it was put back, and sync has not looked
        File.WriteAllText(FilePath, "{ half again");

        Quick().Load();

        Assert.Equal("changed", File.ReadAllText(Mark));
    }

    [Fact]
    public void A_mark_that_cannot_be_read_counts_as_changed()
    {
        Quick().Save(Users);
        File.WriteAllText(FilePath, "{ half");
        Quick().Load(); // the mark is written
        File.WriteAllText(FilePath, "{ half again");

        using var held = new FileStream(Mark, FileMode.Open, FileAccess.Read, FileShare.None);
        int waits = 0;
        // Five waits belong to reading the mark, the sixth to replacing it.
        var store = new JsonConfigStore(_dir) { Wait = _ => { if (++waits == 6) held.Dispose(); } };
        store.Load();

        Assert.Equal("changed", File.ReadAllText(Mark));
        Assert.False(store.Unread);
    }

    [Fact]
    public void A_second_damage_after_Slenders_own_save_is_not_a_change()
    {
        Quick().Save(SlenderConfig.Default);
        File.WriteAllText(FilePath, "{ half");
        var store = Quick();
        store.Load();
        store.SaveOwn(Users);
        File.WriteAllText(FilePath, "{ half again");

        Quick().Load();

        Assert.Contains(Hash(FilePath), File.ReadAllText(Mark));
    }

    [Fact]
    public void An_own_save_while_the_file_is_being_put_back_joins_the_mark()
    {
        var store = Quick();
        store.Save(Users);
        File.WriteAllText(Mark, Hash(FilePath));
        File.Delete(FilePath);

        store.SaveOwn(Users with { Keyboard = Users.Keyboard with { FnLock = !Users.Keyboard.FnLock } });

        Assert.Contains(Hash(FilePath), File.ReadAllText(Mark));
    }

    [Fact]
    public void An_own_save_after_an_edit_and_a_deleted_file_does_not_join_the_mark()
    {
        var store = Quick();
        store.Save(Users);
        File.WriteAllText(Mark, "changed");
        File.Delete(FilePath);

        store.SaveOwn(Users with { Keyboard = Users.Keyboard with { FnLock = !Users.Keyboard.FnLock } });

        Assert.Equal("changed", File.ReadAllText(Mark));
    }

    [Fact]
    public void Without_a_mark_an_own_save_writes_none()
    {
        Quick().SaveOwn(Users);

        Assert.True(File.Exists(FilePath));
        Assert.False(File.Exists(Mark));
    }

    [Fact]
    public void A_missing_file_stays_defaults_even_with_a_copy()
    {
        Quick().Save(Users);
        File.Delete(FilePath);
        var store = Quick();

        Assert.Same(SlenderConfig.Default, store.Load());
        Assert.False(File.Exists(FilePath));
        Assert.False(File.Exists(Mark));
        Assert.Null(store.TakeNotice());
    }

    [Theory]
    [InlineData("{ half", false)]
    [InlineData("{\"version\":99}", true)]
    public void A_restore_cut_off_after_the_move_is_finished_at_the_next_start(string broken, bool newer)
    {
        Quick().Save(Users);
        string good = File.ReadAllText(FilePath);
        // As a crash or a power cut leaves it: moved aside, the copy not yet in its place.
        File.WriteAllText(FilePath + ".bad-1", broken);
        File.Move(FilePath, FilePath + ".4242.restore.tmp");

        var store = Quick();

        Assert.Equal(Users.LaunchAtLogin, store.Load().LaunchAtLogin);
        Assert.Equal(good, File.ReadAllText(FilePath));
        Assert.Equal(good, File.ReadAllText(Copy));
        Assert.Equal(new ConfigNotice(PutBack: true, Newer: newer), store.TakeNotice());
        Assert.Empty(Directory.GetFiles(_dir, "*.restore.tmp"));
    }

    [Fact]
    public void A_half_written_leftover_of_a_restore_is_never_put_back()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath + ".4242.restore.tmp", "{\"version\":");
        var store = Quick();

        Assert.Same(SlenderConfig.Default, store.Load());
        Assert.False(File.Exists(FilePath));
        Assert.Null(store.TakeNotice());
    }

    [Fact]
    public void A_restore_clears_what_an_older_one_left_behind()
    {
        Quick().Save(Users);
        string old = FilePath + ".4242.restore.tmp";
        File.WriteAllText(old, File.ReadAllText(FilePath));
        File.WriteAllText(FilePath, "{ half");

        Quick().Load();

        Assert.False(File.Exists(old)); // or deleting config.json on purpose later would bring it back
    }

    [Fact]
    public void A_copy_that_cannot_be_written_never_blocks_a_save()
    {
        Directory.CreateDirectory(Copy);
        var logged = new List<string>();
        var store = new JsonConfigStore(_dir) { Wait = _ => Assert.Fail("the copy waits for nothing"), Log = (m, _) => logged.Add(m) };

        store.Save(Users);

        Assert.Equal(Users.LaunchAtLogin, Store().Load().LaunchAtLogin);
        Assert.Single(logged);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    public static TheoryData<string> Newer => new()
    {
        $"{{\"version\":{SlenderConfig.CurrentVersion + 1},\"profiles\":[]}}",
        $"{{\"version\":{SlenderConfig.CurrentVersion + 1},\"profiles\":[{{\"bindings\":{{\"0x00C3\":{{\"type\":\"fromANewerSlender\"}}}}}}]}}",
    };

    [Theory]
    [MemberData(nameof(Newer))]
    public void A_file_from_a_newer_version_says_so_and_goes_back_to_the_copy(string newer)
    {
        Quick().Save(Users);
        File.WriteAllText(FilePath, newer);
        var store = Quick();

        Assert.Equal(Users.LaunchAtLogin, store.Load().LaunchAtLogin);
        Assert.Equal(new ConfigNotice(PutBack: true, Newer: true), store.TakeNotice());
        Assert.Equal(newer, File.ReadAllText(Assert.Single(Bad)));

        File.Delete(Copy);
        File.WriteAllText(FilePath, newer);
        store.Load();
        Assert.Equal(new ConfigNotice(PutBack: false, Newer: true), store.TakeNotice());
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_never_written_over_with_defaults()
    {
        var users = SlenderConfig.Default with { LaunchAtLogin = !SlenderConfig.Default.LaunchAtLogin };
        Store().Save(users);
        string old = File.ReadAllText(FilePath);
        var store = new JsonConfigStore(_dir) { Wait = _ => { } };
        SlenderConfig fallback;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None)) fallback = store.Load();
        Assert.True(store.Unread);

        Assert.Throws<IOException>(() => store.Save(fallback)); // no longer held, but still not known
        Assert.Equal(old, File.ReadAllText(FilePath));

        Assert.Equal(users.LaunchAtLogin, store.Load().LaunchAtLogin);
        Assert.False(store.Unread);
        store.Save(users);
    }

    [Fact]
    public void An_unread_file_that_has_gone_may_be_saved_anew()
    {
        Store().Save(SlenderConfig.Default);
        var store = new JsonConfigStore(_dir) { Wait = _ => { } };
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None)) store.Load();
        File.Delete(FilePath);
        store.Save(SlenderConfig.Default);
        Assert.False(store.Unread);
        Assert.True(File.Exists(FilePath));
    }

    [Fact]
    public void A_file_made_while_the_copy_is_being_moved_in_is_kept_and_read()
    {
        Quick().Save(Users);
        File.WriteAllText(FilePath, "{ half");
        string theirs = Theirs();
        // The store's own temp file, held so it can be written but not moved: the move is tried again, and Wait gives the moment.
        string temp = $"{FilePath}.{Environment.ProcessId}.restore.tmp";
        File.WriteAllText(temp, "");
        using var held = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var store = new JsonConfigStore(_dir)
        {
            Wait = _ =>
            {
                if (File.Exists(FilePath) || Bad.Length == 0) return;
                held.Dispose();
                File.WriteAllText(FilePath, theirs);
            },
        };

        SlenderConfig loaded = store.Load();

        Assert.Equal(theirs, File.ReadAllText(FilePath));
        Assert.Equal(SlenderConfig.Default.LaunchAtLogin, loaded.LaunchAtLogin);
        Assert.False(store.Unread);
        Assert.Equal(new ConfigNotice(PutBack: true, Newer: false), store.TakeNotice());
        Assert.False(File.Exists(temp));
    }

    [Theory]
    [InlineData("config.restore.lock")]
    [InlineData("config.json.4242.restore.tmp")]
    public void A_restore_that_cannot_be_finished_is_logged_and_finished_at_a_later_start(string heldName)
    {
        Quick().Save(Users);
        string good = File.ReadAllText(FilePath);
        File.WriteAllText(FilePath + ".bad-1", "{ half");
        File.Move(FilePath, FilePath + ".4242.restore.tmp");
        var logged = new List<string>();
        var store = new JsonConfigStore(_dir) { Wait = _ => { }, Log = (m, _) => logged.Add(m) };

        using (new FileStream(Path.Combine(_dir, heldName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) store.Load();

        Assert.Equal("config.json: the last good copy could not be put back", Assert.Single(logged));
        Assert.Equal(WaitingNotice, store.TakeNotice());
        Assert.True(store.Unread);
        Assert.False(File.Exists(FilePath));
        Assert.Equal(good, File.ReadAllText(FilePath + ".4242.restore.tmp"));

        Assert.Equal(Users.LaunchAtLogin, Quick().Load().LaunchAtLogin);
        Assert.Equal(good, File.ReadAllText(FilePath));
    }

    private static ConfigNotice WaitingNotice => new(PutBack: false, Newer: false, Waiting: true);

    private string Waiting => FilePath + ".4242.restore.tmp";

    /// <summary>A restore cut off after the broken file was moved aside: no config.json, the good copy still waiting.</summary>
    private string CutOffRestore()
    {
        Quick().Save(Users);
        string good = File.ReadAllText(FilePath);
        File.WriteAllText(FilePath + ".bad-1", "{ half");
        File.Move(FilePath, Waiting);
        return good;
    }

    private FileStream HoldFile(string name) => new(Path.Combine(_dir, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    [Theory]
    [InlineData("config.restore.lock")]
    [InlineData("config.json.4242.restore.tmp")]
    public void While_a_restore_waits_nothing_is_saved_the_user_is_told_and_saving_comes_back(string heldName)
    {
        string good = CutOffRestore();
        var logged = new List<string>();
        var store = new JsonConfigStore(_dir) { Wait = _ => { }, Log = (m, _) => logged.Add(m) };
        var raised = new List<SlenderConfig>();
        var told = new List<ConfigNotice>();
        using (HoldFile(heldName))
        {
            SlenderConfig fallback = store.Load();

            Assert.Equal(SlenderConfig.Default.LaunchAtLogin, fallback.LaunchAtLogin);
            Assert.True(store.Unread);
            Assert.Single(logged);
            ConfigNotice notice = Assert.IsType<ConfigNotice>(store.TakeNotice()); // what the tray and Settings ask after Load
            Assert.Equal(WaitingNotice, notice);
            Assert.Equal("Slender can't open your settings yet, probably because another program is holding the file. It runs on default settings and can't save changes for now. Your settings are safe; nothing was changed. Slender keeps trying. If this stays, restart the PC.", notice.Message);
            Assert.Throws<IOException>(() => store.Save(fallback));
            Assert.False(File.Exists(FilePath));
        }

        Assert.Equal(good, File.ReadAllText(Waiting));
        Assert.Equal(good, File.ReadAllText(Copy));
        Assert.Throws<IOException>(() => store.Save(SlenderConfig.Default)); // let go, but nothing has put it back yet

        using (var watcher = new ConfigFileWatcher(store))
        {
            watcher.Changed += (_, c) => raised.Add(c);
            watcher.Noticed += (_, _) =>
            {
                if (store.TakeNotice() is { } n) told.Add(n);
            };

            watcher.CheckNow();

            Assert.Equal(Users.LaunchAtLogin, raised[^1].LaunchAtLogin);
            Assert.Equal(good, File.ReadAllText(FilePath));
            Assert.Equal(new ConfigNotice(PutBack: true, Newer: false), Assert.Single(told));
            Assert.Throws<IOException>(() => store.Save(SlenderConfig.Default)); // the program still runs on the defaults

            watcher.Taken();
            SlenderConfig changed = raised[^1] with { Keyboard = raised[^1].Keyboard with { FnLock = !raised[^1].Keyboard.FnLock } };
            store.Save(changed);
            watcher.NoteOwnWrite();

            SlenderConfig next = Quick().Load();
            Assert.Equal(Users.LaunchAtLogin, next.LaunchAtLogin);
            Assert.Equal(changed.Keyboard.FnLock, next.Keyboard.FnLock);
        }
    }

    [Fact]
    public void Each_look_while_the_restore_waits_keeps_saving_refused_and_says_nothing_new()
    {
        CutOffRestore();
        var logged = new List<string>();
        var store = new JsonConfigStore(_dir) { Wait = _ => { }, Log = (m, _) => logged.Add(m) };
        using FileStream held = HoldFile("config.restore.lock");
        SlenderConfig fallback = store.Load();
        Assert.Equal(WaitingNotice, store.TakeNotice());
        SlenderConfig? taken = null;
        using var watcher = new ConfigFileWatcher(store);
        watcher.Changed += (_, c) => taken = c;

        for (int look = 0; look < 2; look++)
        {
            watcher.CheckNow();

            Assert.True(store.Unread);
            Assert.Throws<IOException>(() => store.Save(fallback));
            Assert.False(watcher.RunsOnFile());
        }

        Assert.Single(logged);
        Assert.Null(store.TakeNotice());
        held.Dispose();

        Assert.False(watcher.RunsOnFile()); // let go, not put back yet
        watcher.CheckNow();
        Assert.NotNull(taken);
        watcher.Taken();
        Assert.True(watcher.RunsOnFile());
    }

    [Fact]
    public async Task The_watcher_looks_again_by_itself_until_the_restore_is_finished()
    {
        CutOffRestore();
        FileStream held = HoldFile("config.restore.lock");
        using var release = held;
        int waits = 0;
        // Five waits each for the load and for every look: the eleventh is in the second look, so the first one found it held.
        var store = new JsonConfigStore(_dir)
        {
            Wait = _ =>
            {
                if (Interlocked.Increment(ref waits) == 11) held.Dispose();
            },
        };
        store.Load();
        var taken = new TaskCompletionSource<SlenderConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new ConfigFileWatcher(store);
        watcher.Changed += (_, c) => taken.TrySetResult(c);

        SlenderConfig users = await taken.Task.WaitAsync(TimeSpan.FromSeconds(30));
        watcher.Taken();
        store.Save(users);

        Assert.True(waits >= 11);
        Assert.Equal(Users.LaunchAtLogin, Quick().Load().LaunchAtLogin);
    }

    [Fact]
    public void A_restore_first_found_waiting_by_the_watcher_is_told_too()
    {
        CutOffRestore();
        File.WriteAllText(FilePath, "{}");
        var store = Quick();
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None)) store.Load(); // held: no restore yet
        Assert.Null(store.TakeNotice());
        File.Delete(FilePath);
        var told = new List<ConfigNotice>();

        using (HoldFile("config.restore.lock"))
        {
            using var watcher = new ConfigFileWatcher(store);
            watcher.Noticed += (_, _) =>
            {
                if (store.TakeNotice() is { } n) told.Add(n);
            };
            watcher.CheckNow();

            Assert.Equal(WaitingNotice, Assert.Single(told));
            Assert.Throws<IOException>(() => store.Save(SlenderConfig.Default));
        }
    }

    [Fact]
    public void A_waiting_copy_that_cannot_be_used_locks_nobody_out_of_saving()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Waiting, "{ half");
        var store = Quick();

        SlenderConfig loaded;
        using (HoldFile("config.restore.lock")) loaded = store.Load();

        Assert.Equal(SlenderConfig.Default.LaunchAtLogin, loaded.LaunchAtLogin);
        Assert.False(store.Unread);
        Assert.Null(store.TakeNotice());
        store.Save(Users);
        Assert.True(File.Exists(FilePath));
    }

    [Fact]
    public void A_first_start_has_nothing_to_wait_for()
    {
        var store = Quick();

        store.Load();

        Assert.False(store.Unread);
        Assert.Null(store.TakeNotice());
    }

    [Fact]
    public void A_program_on_good_settings_may_save_them_while_a_copy_waits()
    {
        Quick().Save(Users);
        var store = Quick();
        SlenderConfig running = store.Load();
        File.Move(FilePath, Waiting);
        store.Hold(); // as the watcher does for a file it could not read

        using (HoldFile("config.restore.lock")) store.Save(running);

        Assert.True(File.Exists(FilePath));
    }

    [Fact]
    public void A_file_that_is_different_at_every_look_is_left_unread()
    {
        string theirs = Theirs();
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath + ".4242.restore.tmp", "{ half");
        string lockPath = Path.Combine(_dir, "config.restore.lock");
        FileStream Hold(string path) => new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        FileStream? restoring = Hold(lockPath), writing = null;
        int looks = 0;
        // Another program in turns: finishing its restore (the file appears, held), then taking the file away again.
        var store = new JsonConfigStore(_dir)
        {
            Wait = _ =>
            {
                if (restoring is not null)
                {
                    restoring.Dispose();
                    restoring = null;
                    writing = Hold(FilePath); // written through the stream that holds it, so no other program gets in between
                    writing.Write(System.Text.Encoding.UTF8.GetBytes(theirs));
                    writing.Flush();
                    looks++;
                }
                else if (writing is not null)
                {
                    writing.Dispose();
                    writing = null;
                    File.Delete(FilePath);
                    restoring = Hold(lockPath);
                }
            },
        };

        try
        {
            store.Load();
        }
        finally
        {
            restoring?.Dispose();
            writing?.Dispose();
        }

        Assert.Equal(3, looks);
        Assert.True(store.Unread);
        Assert.Equal(theirs, File.ReadAllText(FilePath));
        Assert.Empty(Bad);
        Assert.False(File.Exists(Mark));
        Assert.False(File.Exists(Copy));
    }

    /// <summary>Settings another program writes: not the ones the last good copy holds.</summary>
    private string Theirs()
    {
        var other = new JsonConfigStore(Path.Combine(_dir, "theirs"));
        other.Save(SlenderConfig.Default);
        return File.ReadAllText(other.FilePath);
    }
}
