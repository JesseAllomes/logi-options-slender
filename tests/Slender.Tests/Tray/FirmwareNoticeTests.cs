using Slender.Engine.Firmware;
using Slender.Tray;

namespace Slender.Tests.Tray;

public sealed class FirmwareNoticeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "slender-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static FirmwareUpdateRecord Record(FirmwareStep step, bool had) =>
        new(step, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, had, new Dictionary<string, string>());

    [Theory]
    [InlineData(FirmwareStep.Removing, true, false, false, true)]
    [InlineData(FirmwareStep.Removing, false, false, true, true)]
    [InlineData(FirmwareStep.Removing, false, true, false, false)]
    [InlineData(FirmwareStep.Undoing, true, true, false, true)]
    [InlineData(FirmwareStep.Undoing, true, true, true, false)]
    [InlineData(FirmwareStep.Undoing, true, true, null, false)]
    [InlineData(FirmwareStep.Undoing, false, false, null, true)]
    [InlineData(FirmwareStep.Undoing, false, true, false, false)]
    [InlineData(FirmwareStep.Installing, false, false, false, false)]
    [InlineData(FirmwareStep.Updating, true, false, false, false)]
    [InlineData(FirmwareStep.Checking, true, false, false, false)]
    [InlineData(FirmwareStep.Unknown, true, false, false, false)]
    public void Over_only_when_the_facts_show_it(FirmwareStep step, bool had, bool installed, bool? running, bool over) =>
        Assert.Equal(!over, FirmwareNotice.IsUnfinished(Record(step, had), () => installed, () => running));

    [Fact]
    public void No_record_means_no_notice_and_no_look_at_the_pc()
    {
        Assert.False(FirmwareNotice.IsUnfinished(null, () => throw new InvalidOperationException(), () => throw new InvalidOperationException()));
    }

    [Fact]
    public void Looking_at_a_record_leaves_the_file_alone()
    {
        var store = new FirmwareUpdateStore(_dir);
        Assert.True(store.Save(Record(FirmwareStep.Removing, true)));
        byte[] before = File.ReadAllBytes(store.Path);
        Assert.False(FirmwareNotice.IsUnfinished(store.Load(), () => false, () => false));
        Assert.Equal(before, File.ReadAllBytes(store.Path));
    }

    [Fact]
    public void A_record_alone_never_pauses_the_engines()
    {
        var store = new FirmwareUpdateStore(_dir);
        Assert.True(store.Save(Record(FirmwareStep.Updating, true)));
        byte[] before = File.ReadAllBytes(store.Path);
        int standDowns = 0;
        var guard = new OptionsPlusGuard(() => false, () => { }, () => standDowns++);
        var notices = new StartNotices();

        Assert.Equal(GuardChange.Started, guard.Evaluate());
        Assert.True(FirmwareNotice.IsUnfinished(store.Load(), () => true, () => false));
        notices.CheckEnded(unfinished: true);
        Assert.NotNull(notices.Take(true, () => true));

        Assert.Equal(GuardChange.None, guard.Evaluate());
        Assert.Equal((false, 0), (guard.Paused, standDowns));
        Assert.Equal(before, File.ReadAllBytes(store.Path));
    }

    [Fact]
    public void Installed_means_the_agent_is_under_program_files()
    {
        Assert.False(FirmwareNotice.OptionsPlusInstalled(_dir));
        Directory.CreateDirectory(Path.Combine(_dir, "LogiOptionsPlus"));
        File.WriteAllText(Path.Combine(_dir, "LogiOptionsPlus", "logioptionsplus_agent.exe"), "");
        Assert.True(FirmwareNotice.OptionsPlusInstalled(_dir));
    }

    private static (string, string) Unfinished => (TrayText.FirmwareUnfinishedTitle, TrayText.FirmwareUnfinishedBalloon);

    [Theory]
    [InlineData(false, TrayText.OptionsPlusBalloon)]
    [InlineData(true, TrayText.OptionsPlusFirmwareBalloon)]
    public void The_pause_balloon_follows_the_record_at_the_moment_it_shows(bool record, string expected)
    {
        var n = new StartNotices();
        bool exists = !record;
        n.PausedChanged(true, atStart: false);
        exists = record;
        Assert.Equal((TrayText.OptionsPlusBalloonTitle, expected), n.Take(true, () => exists));
        Assert.Null(n.Take(true, () => exists));
    }

    [Fact]
    public void The_unfinished_notice_waits_for_the_icon_and_shows_once()
    {
        var n = new StartNotices();
        n.CheckEnded(unfinished: true);
        Assert.Null(n.Take(false, () => true));
        Assert.Equal(Unfinished, n.Take(true, () => true));
        Assert.Null(n.Take(true, () => true));
    }

    [Fact]
    public void Ready_first_it_takes_the_place_of_the_start_pause_balloon()
    {
        var n = new StartNotices();
        n.CheckEnded(unfinished: true);
        Assert.Equal(Unfinished, n.Take(true, () => true));
        n.PausedChanged(true, atStart: true);
        Assert.Null(n.Take(true, () => true));

        n.PausedChanged(false, atStart: false); // a later pause is told as usual
        n.PausedChanged(true, atStart: false);
        Assert.Equal((TrayText.OptionsPlusBalloonTitle, TrayText.OptionsPlusFirmwareBalloon), n.Take(true, () => true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void At_start_the_unfinished_notice_takes_the_place_of_the_pause_balloon_in_either_order(bool pauseFirst)
    {
        var n = new StartNotices();
        n.CheckBegun();
        if (pauseFirst) { n.PausedChanged(true, atStart: true); Assert.Null(n.Take(true, () => true)); n.CheckEnded(unfinished: true); }
        else { n.CheckEnded(unfinished: true); n.PausedChanged(true, atStart: true); }

        Assert.Equal(Unfinished, n.Take(true, () => true));
        Assert.Null(n.Take(true, () => true));
    }

    [Fact]
    public void Nothing_unfinished_the_pause_balloon_shows_once_the_check_has_ended()
    {
        var n = new StartNotices();
        n.CheckBegun();
        n.PausedChanged(true, atStart: true);
        Assert.Null(n.Take(true, () => false));
        n.CheckEnded(unfinished: false);
        Assert.Equal((TrayText.OptionsPlusBalloonTitle, TrayText.OptionsPlusBalloon), n.Take(true, () => false));
        Assert.Null(n.Take(true, () => false));
    }

    [Fact]
    public void The_texts_are_the_agreed_ones_and_fit_a_balloon()
    {
        Assert.Equal("A firmware update was not finished. Open Slender Settings, General, to carry on or undo it.", TrayText.FirmwareUnfinishedBalloon);
        Assert.Equal("Options+ is open for your firmware update, so Slender has let go of your mouse and keyboard. "
            + "When the update has finished, go back to Slender Settings.", TrayText.OptionsPlusFirmwareBalloon);
        Assert.Equal("Firmware update not finished", TrayText.FirmwareUnfinishedTitle);
        Assert.InRange(TrayText.FirmwareUnfinishedBalloon.Length, 1, 255);
        Assert.InRange(TrayText.OptionsPlusFirmwareBalloon.Length, 1, 255);
        Assert.InRange(TrayText.FirmwareUnfinishedTitle.Length, 1, 63);
    }
}
