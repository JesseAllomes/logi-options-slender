using Slender.Engine;
using Slender.Engine.Config;
using Slender.Tray;

namespace Slender.Tests.Tray;

public sealed class TrayStateTests
{
    [Fact]
    public void A_file_damaged_while_running_keeps_the_running_settings_through_a_restart()
    {
        string dir = Path.Combine(Path.GetTempPath(), "slender-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JsonConfigStore(dir);
            store.Save(SlenderConfig.Default with { LaunchAtLogin = true });
            SlenderConfig running = store.Load();
            File.Delete(store.LastGoodPath); // no copy: the running settings are all there is
            using var watcher = new ConfigFileWatcher(store);
            watcher.PutAside += (_, _) => store.Save(running); // as the tray does
            File.WriteAllText(store.FilePath, "{ half");

            watcher.CheckNow();

            Assert.Equal(new ConfigNotice(PutBack: true, Newer: false), store.TakeNotice());
            var next = new JsonConfigStore(dir);
            Assert.True(next.Load().LaunchAtLogin);
            Assert.Null(next.TakeNotice());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void The_settings_notice_gives_the_right_reason_and_fits_a_balloon(bool putBack, bool newer)
    {
        string text = new ConfigNotice(putBack, newer).Message;

        Assert.InRange(text.Length, 1, 255);
        Assert.Equal(newer, text.Contains("newer version"));
        Assert.Equal(!newer, text.Contains("damaged"));
        Assert.Equal(putBack, text.Contains("put back"));
        Assert.Equal(!putBack, text.Contains("default settings"));
        Assert.Contains("A copy was kept", text);
    }

    [Fact]
    public void The_notice_for_settings_that_cannot_be_opened_yet_fits_a_balloon()
    {
        string text = new ConfigNotice(PutBack: false, Newer: false, Waiting: true).Message;

        Assert.InRange(text.Length, 1, 255);
        Assert.Contains("can't save changes", text);
        Assert.Contains("nothing was changed", text);
    }

    [Fact]
    public void Status_includes_keyboard_connection_and_battery()
    {
        var written = new List<SlenderStatus>();
        using var publisher = new StatusPublisher(
            () => new StatusSnapshot(true, 80, false, null, KeyboardConnected: true, KeyboardBattery: 100),
            write: written.Add, optionsPlusRunning: () => false);

        publisher.PublishNow();

        DeviceState kb = written.Single().Devices.Single(d => d.Id == "ergo-k860");
        Assert.True(kb.Connected);
        Assert.Equal(100, kb.BatteryPercent);
    }

    [Fact]
    public void Disconnected_keyboard_hides_stale_battery()
    {
        var written = new List<SlenderStatus>();
        using var publisher = new StatusPublisher(
            () => new StatusSnapshot(true, 80, false, null, KeyboardConnected: false, KeyboardBattery: 50),
            write: written.Add, optionsPlusRunning: () => false);

        publisher.PublishNow();

        DeviceState kb = written.Single().Devices.Single(d => d.Id == "ergo-k860");
        Assert.False(kb.Connected);
        Assert.Null(kb.BatteryPercent);
    }

    [Fact]
    public void Paused_snapshot_reports_options_plus_running_even_if_cache_says_no()
    {
        var written = new List<SlenderStatus>();
        using var publisher = new StatusPublisher(
            () => new StatusSnapshot(false, null, false, null, PausedForOptionsPlus: true),
            write: written.Add, optionsPlusRunning: () => false);

        publisher.PublishNow();

        Assert.True(written.Single().OptionsPlusRunning);
    }

    [Theory]
    [InlineData(false, null, false, "ERGO K860 — not connected")]
    [InlineData(true, null, false, "ERGO K860 — connected")]
    [InlineData(true, 100, false, "ERGO K860 — connected, 100%")]
    [InlineData(true, 42, true, "ERGO K860 — connected, 42% charging")]
    [InlineData(false, 90, false, "ERGO K860 — not connected")]
    public void Device_line_formats(bool connected, int? percent, bool charging, string expected) =>
        Assert.Equal(expected, TrayText.Device("ERGO K860", connected, percent, charging));

    [Fact]
    public void Paused_line_text() =>
        Assert.Equal("Paused — Logi Options+ is running", TrayText.Paused);
}
