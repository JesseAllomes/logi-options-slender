using Slender.Engine;
using Slender.Engine.Firmware;
using Slender.Settings.Logic;

namespace Slender.Tests.Settings;

public class FirmwareRowsTests
{
    private const string Folder = @"C:\Program Files\LogiOptionsPlus";
    private static readonly DateTimeOffset At = new(2026, 12, 23, 20, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Ten = TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(10), "t", "t");

    private static SlenderStatus Status(params DeviceState[] devices) => new(devices, false, "", At);

    private static DeviceState Device(string id, string name, string? firmware, DateTimeOffset? since = null, string? previous = null) =>
        new(id, name, true, 80, false) { Firmware = firmware, FirmwareSince = since, FirmwarePrevious = previous };

    [Fact]
    public void A_device_row_says_the_version_and_when_it_changed_in_local_time()
    {
        var rows = FirmwareRows.Devices(Status(
            Device("ergo-k860", "ERGO K860", "MPK 10.00.0010", At),
            Device("mx-master-4", "MX Master 4", "RBM 27.03.0019", At, "RBM 27.01.0016"),
            Device("yealink-wh64", "Yealink WH64", "1.2.3", At)), Ten);

        Assert.Equal(
        [
            new FirmwareDeviceRow("Firmware · MX Master 4", "Version 27.3.19. Changed 24 Dec 2026, was 27.1.16", "RBM 27.03.0019"),
            new FirmwareDeviceRow("Firmware · ERGO K860", "Version 10.0.10. No change seen since 24 Dec 2026", "MPK 10.00.0010"),
        ], rows);
    }

    [Fact]
    public void A_version_with_no_date_stands_alone_and_no_version_means_no_row()
    {
        var rows = FirmwareRows.Devices(Status(
            Device("mx-master-4", "MX Master 4", "odd", previous: "older"),
            Device("ergo-k860", "ERGO K860", null, At)), Ten);

        Assert.Equal("Version odd", Assert.Single(rows).Text);
        Assert.Empty(FirmwareRows.Devices(null, Ten));
    }

    [Fact]
    public void Each_step_state_has_its_own_mark_and_word()
    {
        var states = Enum.GetValues<FirmwareStepState>();
        Assert.Equal(states.Length, states.Select(FirmwareRows.StepMark).Distinct().Count());
        Assert.Equal("Update, now", FirmwareRows.StepSpoken(new FirmwareStepRow("Update", FirmwareStepState.Now)));
    }

    [Fact]
    public void The_questions_are_answered_yes_or_not_yet()
    {
        Assert.Equal(("Yes", "Not yet"), FirmwareRows.Answers(FirmwareAction.Finished));
        Assert.Equal(("Yes", "No"), FirmwareRows.Answers(FirmwareAction.StopFollowing));
    }

    [Fact]
    public void With_no_record_only_the_running_bar_shows()
    {
        Assert.Null(FirmwareRows.Bar(false, null));
        Assert.True(FirmwareRows.ShowRunningBar(false, true));
        Assert.False(FirmwareRows.ShowRunningBar(false, false));
    }

    [Fact]
    public void A_record_takes_the_running_bar_away_before_the_PC_is_read()
    {
        Assert.False(FirmwareRows.ShowRunningBar(true, true));
        var bar = FirmwareRows.Bar(true, null)!;
        Assert.Equal(FirmwareRows.BarTitle, bar.Title);
        Assert.Equal(FirmwareRows.Reading, bar.Message);
        Assert.Null(bar.Undo);
    }

    [Theory]
    [InlineData(OptionsPlusStatus.NotInstalled, false, false, false, false, false)]
    [InlineData(OptionsPlusStatus.Off, false, false, true, false, false)]
    [InlineData(OptionsPlusStatus.WillStart, false, false, true, true, false)]
    [InlineData(OptionsPlusStatus.Running, false, false, true, true, true)]
    [InlineData(OptionsPlusStatus.Running, true, false, false, false, false)]
    [InlineData(OptionsPlusStatus.WillStart, true, false, false, false, false)]
    [InlineData(OptionsPlusStatus.Running, false, true, true, false, true)]
    public void Squash_is_hidden_while_an_update_is_followed_and_off_while_the_installer_runs(
        OptionsPlusStatus status, bool record, bool installer, bool shown, bool enabled, bool asks)
    {
        var row = FirmwareRows.Squash(status, record, installer);
        Assert.Equal(shown, row is not null);
        Assert.Equal(enabled, row?.Enabled ?? false);
        if (shown) Assert.Equal(asks, row!.NeedsConfirm);
        Assert.Equal(enabled && !asks, FirmwareRows.MaySquash(false, status, record, installer));
        Assert.Equal(enabled, FirmwareRows.MaySquash(true, status, record, installer));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public void Quit_runs_only_after_the_yes_and_with_no_record(bool confirmed, bool record, bool may) =>
        Assert.Equal(may, FirmwareRows.MayQuit(confirmed, record));

    [Theory]
    [InlineData("logioptionsplus", Folder + @"\logioptionsplus.exe", true)]
    [InlineData("logioptionsplus_agent", Folder + @"\logioptionsplus_agent.exe", true)]
    [InlineData("logioptionsplus_updater", Folder + @"\logioptionsplus_updater.exe", true)]
    [InlineData("logioptionsplus_updater", null, true)]
    [InlineData("logioptionsplus_updater", @"D:\Temp\copy\logioptionsplus_updater.exe", false)]
    [InlineData("logioptionsplus_installer", @"D:\Temp\logioptionsplus_installer.exe", false)]
    [InlineData("LogiOptionsPlus_Installer_x64", null, false)]
    [InlineData("LogiPluginService", null, false)]
    [InlineData("explorer", null, false)]
    public void Quit_never_ends_Logitechs_installer_or_uninstaller(string name, string? path, bool may) =>
        Assert.Equal(may, FirmwareRows.QuitMayEnd(name, path, Folder));

    [Theory]
    [InlineData(false, true, true, true, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(true, true, false, false, true)]
    [InlineData(true, false, true, false, true)]
    [InlineData(true, false, false, true, true)]
    public void The_PC_is_read_again_only_on_screen_with_something_going_on(bool onScreen, bool underWay, bool acting, bool installer, bool poll) =>
        Assert.Equal(poll, FirmwareRows.Poll(onScreen, underWay, acting, installer));

    [Fact]
    public void Views_are_compared_by_what_they_show()
    {
        static FirmwareView View(string line = "a", string warning = "w", FirmwareStepState step = FirmwareStepState.Now) =>
            new("t", "x", [new FirmwareStepRow("s", step)])
            {
                Main = new("m", FirmwareAction.Start),
                Lines = new List<string> { line },
                Warnings = new List<string> { warning },
            };

        string same = FirmwareRows.Signature(View());
        Assert.Equal(same, FirmwareRows.Signature(View()));
        FirmwareView[] others =
        [
            View(line: "b"), View(warning: "v"), View(step: FirmwareStepState.Done),
            View() with { Title = "u" }, View() with { Text = "y" }, View() with { Message = "m" }, View() with { Running = "r" },
            View() with { UnderWay = true }, View() with { Main = null }, View() with { Main = new("m", FirmwareAction.Start, BringsAdminPrompt: true) },
            View() with { Second = new("m", FirmwareAction.Done) }, View() with { Undo = new("m", FirmwareAction.Undo) },
            View() with { Leave = new("m", FirmwareAction.StopFollowing) },
            View() with { Lines = [], Warnings = ["a", "w"] },
        ];
        Assert.All(others, v => Assert.NotEqual(same, FirmwareRows.Signature(v)));
    }

    private static readonly DateOnly Released = new(2026, 11, 3);
    private static readonly DateTimeOffset Looked = new(2026, 12, 12, 1, 0, 0, TimeSpan.Zero);

    private static string Line(FirmwarePageStatus? page, string? installed = "RBM 27.03.0019", DateTimeOffset? now = null) =>
        FirmwareRows.PageLine(page, installed, now ?? At, Ten);

    [Fact]
    public void The_page_line_says_what_was_found_and_never_up_to_date()
    {
        Assert.Equal("First look within the hour.", Line(null));
        Assert.Equal("First look within the hour.", Line(new(null, null, null, null)));
        Assert.Equal("Logitech's page lists 27.3.19 (released 3 Nov 2026), looked at 12 Dec.", Line(new(Looked, "27.3.19", Released, null)));
        Assert.Equal("Version 27.4.1 is out. You have 27.3.19.", Line(new(Looked, "27.4.1", Released, null)));
        Assert.Equal("Logitech's page lists 27.4.1 (released 3 Nov 2026), looked at 12 Dec.", Line(new(Looked, "27.4.1", Released, null), null));
    }

    [Fact]
    public void A_failed_look_or_an_old_release_says_it_could_not_check()
    {
        const string since = "Couldn't check since 12 Dec. Use Release notes.";
        Assert.Equal(since, Line(new(null, null, null, Looked)));
        Assert.Equal(since, Line(new(At, "27.4.1", Released, Looked)));
        Assert.Equal(since, Line(new(Looked, "27.4.1", Released, null), now: new DateTimeOffset(2027, 11, 4, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void The_switch_says_what_it_asks_and_nothing_about_a_keyboard()
    {
        Assert.Equal("Check Logitech's page for new firmware", FirmwareRows.PageSwitchTitle);
        Assert.Equal("Once a week, MX Master 4 only. Asks support.logi.com and sends nothing about you or your devices.", FirmwareRows.PageSwitchText);
    }
}
