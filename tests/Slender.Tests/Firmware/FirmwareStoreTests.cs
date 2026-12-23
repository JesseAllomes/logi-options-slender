using Slender.Engine;
using Slender.Engine.Config;
using Slender.Engine.Firmware;
using Slender.Tests.Engine;

namespace Slender.Tests.Firmware;

public sealed class FirmwareStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "slender-tests", Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset T = new(2026, 12, 20, 1, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private string HistoryPath => Path.Combine(_dir, FirmwareHistoryStore.FileName);
    private string UpdatePath => Path.Combine(_dir, FirmwareUpdateStore.FileName);

    private void Write(string path, string text)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(path, text);
    }

    /// <summary>A state folder that cannot be written: a file stands where the folder should be.</summary>
    private string Unwritable()
    {
        Directory.CreateDirectory(_dir);
        string file = Path.Combine(_dir, "not-a-folder");
        File.WriteAllText(file, "x");
        return file;
    }

    private static FirmwareUpdateRecord Sample(FirmwareStep step = FirmwareStep.Updating) =>
        new(step, T, T.AddMinutes(2), false, new Dictionary<string, string> { ["mx-master-4"] = "RBM 27.01.0016" });

    // ---- version text ----

    [Theory]
    [InlineData("RBM 27.03.0019", "27.3.19")]
    [InlineData("MPK 10.00.0010", "10.0.10")]
    [InlineData("RBM 00.00.0000", "0.0.0")]
    public void Friendly_writes_the_version_as_Logitech_does(string raw, string expected) =>
        Assert.Equal(expected, FirmwareText.Friendly(raw));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("junk")]
    [InlineData("27.03.0019")]
    [InlineData("RBM 27.03")]
    [InlineData("RBM 2A.03.0019")]
    [InlineData("RBM 27.03.0019 extra")]
    [InlineData("RBM 27.03.0019\n")]
    [InlineData("RBM \u0662\u0667.03.0019")]
    [InlineData("ABCD 27.03.0019")]
    [InlineData("R-M 27.03.0019")]
    public void Friendly_leaves_anything_unexpected_alone(string? raw) =>
        Assert.Equal(raw, FirmwareText.Friendly(raw));

    // ---- history ----

    [Fact]
    public void First_reading_has_no_previous_and_a_change_sets_previous_and_since()
    {
        var store = new FirmwareHistoryStore(_dir);
        Assert.Null(store.Find("mx-master-4"));
        Assert.Equal(new FirmwareSeen("mx-master-4", "RBM 27.01.0016", T, null), store.Record("mx-master-4", "RBM 27.01.0016", T));
        store.Record("ergo-k860", "MPK 10.00.0010", T);
        var changed = new FirmwareSeen("mx-master-4", "RBM 27.03.0019", T.AddDays(1), "RBM 27.01.0016");
        Assert.Equal(changed, store.Record("mx-master-4", "RBM 27.03.0019", T.AddDays(1)));

        var again = new FirmwareHistoryStore(_dir);
        Assert.Equal(changed, again.Find("mx-master-4"));
        Assert.Equal(new FirmwareSeen("ergo-k860", "MPK 10.00.0010", T, null), again.Find("ergo-k860"));
    }

    [Fact]
    public void The_same_version_writes_nothing()
    {
        var store = new FirmwareHistoryStore(_dir);
        var first = store.Record("mx-master-4", "RBM 27.01.0016", T);
        var stamp = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(HistoryPath, stamp);

        Assert.Equal(first, store.Record("mx-master-4", "RBM 27.01.0016", T.AddDays(1)));
        Assert.Equal(first, new FirmwareHistoryStore(_dir).Record("mx-master-4", "RBM 27.01.0016", T.AddDays(2)));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(HistoryPath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("mx-master-4\tRBM 27.01")]
    [InlineData("\0\0\0\ngarbage\nmx-master-4\tv\tnotanumber\t\nmx-master-4\tv\t999999999999999999999\t")]
    public void History_survives_an_empty_cut_off_or_garbage_file(string content)
    {
        Write(HistoryPath, content);
        var store = new FirmwareHistoryStore(_dir);
        Assert.Null(store.Find("mx-master-4"));
        store.Record("mx-master-4", "RBM 27.01.0016", T);
        Assert.NotNull(new FirmwareHistoryStore(_dir).Find("mx-master-4"));
    }

    [Fact]
    public void A_history_line_with_an_impossible_time_or_an_empty_field_is_skipped()
    {
        Write(HistoryPath, $"mx-master-4\tRBM 27.01.0016\t{long.MaxValue}\t\n\tRBM 27.01.0016\t5\t\nergo-k860\t\t5\t\n");
        var store = new FirmwareHistoryStore(_dir);
        Assert.Null(store.Find("mx-master-4"));
        Assert.Null(store.Find(""));
        Assert.Null(store.Find("ergo-k860"));
    }

    [Fact]
    public void History_that_cannot_be_written_is_kept_and_written_next_time()
    {
        var log = new ListLog();
        var store = new FirmwareHistoryStore(Unwritable(), log);
        Assert.Equal("v1", store.Record("mx-master-4", "v1", T).Version);
        Assert.Equal("v1", store.Find("mx-master-4")!.Version);
        Assert.NotEmpty(log.Errors);

        File.Delete(Path.Combine(_dir, "not-a-folder"));
        store.Record("mx-master-4", "v1", T.AddDays(1)); // same version, but the file never got it
        Assert.Equal(T, new FirmwareHistoryStore(Path.Combine(_dir, "not-a-folder")).Find("mx-master-4")!.Since);
    }

    [Fact]
    public void History_that_cannot_be_opened_is_not_written_over()
    {
        new FirmwareHistoryStore(_dir).Record("ergo-k860", "MPK 10.00.0010", T);
        var store = new FirmwareHistoryStore(_dir);
        using (new FileStream(HistoryPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Null(store.Find("ergo-k860"));
            Assert.Null(store.Record("mx-master-4", "v1", T).Previous);
        }

        Assert.NotNull(store.Find("ergo-k860"));
        Assert.Null(store.Find("mx-master-4"));
    }

    [Fact]
    public void Tabs_and_line_breaks_cannot_break_the_history_file()
    {
        new FirmwareHistoryStore(_dir).Record("a\tb", "v\r\n1", T);
        var store = new FirmwareHistoryStore(_dir);
        Assert.Equal("v  1", store.Find("a\tb")!.Version);
        Assert.Single(File.ReadAllLines(HistoryPath));
    }

    // ---- update record ----

    private static void AssertCareful(FirmwareUpdateRecord? r, DateTimeOffset notBefore)
    {
        Assert.NotNull(r);
        Assert.Equal(FirmwareStep.Unknown, r.Step);
        Assert.True(r.HadOptionsPlus);
        Assert.Empty(r.Before);
        Assert.True(r.StepAt >= notBefore); // no earlier version read can pass for a result
    }

    [Fact]
    public void Update_record_round_trips_and_clears()
    {
        var store = new FirmwareUpdateStore(_dir);
        Assert.Null(store.Load()); // no folder
        Assert.True(store.Clear());
        Directory.CreateDirectory(_dir);
        Assert.Null(store.Load()); // no file
        Assert.True(store.Clear());

        Assert.True(store.Save(Sample()));
        Assert.True(store.Save(Sample(FirmwareStep.Checking)));
        var r = new FirmwareUpdateStore(_dir).Load()!;
        Assert.Equal(FirmwareStep.Checking, r.Step);
        Assert.Equal(T, r.StartedAt);
        Assert.Equal(T.AddMinutes(2), r.StepAt);
        Assert.False(r.HadOptionsPlus);
        Assert.Equal("RBM 27.01.0016", r.Before["mx-master-4"]);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));

        Assert.True(store.Clear());
        Assert.Null(store.Load());
    }

    private const string Times = "\"startedAt\":\"2026-12-20T01:00:00+00:00\",\"stepAt\":\"2026-12-20T01:00:00+00:00\"";

    [Theory]
    [InlineData("")]
    [InlineData("{\"step\":2,\"startedAt\":\"2026-1")]
    [InlineData("garbage")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"step\":0," + Times + ",\"hadOptionsPlus\":false,\"before\":{}}")]
    [InlineData("{\"step\":99," + Times + ",\"hadOptionsPlus\":false,\"before\":{}}")]
    [InlineData("{\"step\":-1," + Times + ",\"hadOptionsPlus\":false,\"before\":{}}")]
    [InlineData("{\"step\":\"Updating\"," + Times + ",\"hadOptionsPlus\":false,\"before\":{}}")]
    [InlineData("{\"step\":2," + Times + ",\"hadOptionsPlus\":\"no\",\"before\":{}}")]
    [InlineData("{\"step\":2," + Times + ",\"hadOptionsPlus\":false}")]
    [InlineData("{\"step\":2," + Times + ",\"hadOptionsPlus\":false,\"before\":null}")]
    [InlineData("{\"step\":2," + Times + ",\"hadOptionsPlus\":false,\"before\":{\"a\":null}}")]
    [InlineData("{\"step\":2," + Times + ",\"before\":{}}")]
    [InlineData("{" + Times + ",\"hadOptionsPlus\":false,\"before\":{}}")]
    [InlineData("{\"step\":2,\"hadOptionsPlus\":false,\"before\":{}}")]
    public void A_record_that_cannot_be_understood_is_read_the_careful_way(string content)
    {
        Write(UpdatePath, content);
        var before = DateTimeOffset.UtcNow;
        AssertCareful(new FirmwareUpdateStore(_dir).Load(), before);
    }

    [Fact]
    public void A_record_that_cannot_be_opened_is_read_the_careful_way()
    {
        var store = new FirmwareUpdateStore(_dir);
        store.Save(Sample());
        var before = DateTimeOffset.UtcNow;
        using (new FileStream(UpdatePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            AssertCareful(store.Load(), before);
        }
    }

    [Fact]
    public void The_stand_in_for_a_held_record_is_never_saved_over_it()
    {
        var store = new FirmwareUpdateStore(_dir);
        store.Save(Sample());
        FirmwareUpdateRecord standIn;
        using (new FileStream(UpdatePath, FileMode.Open, FileAccess.Read, FileShare.None)) standIn = store.Load()!;
        Assert.False(store.Save(standIn with { Step = FirmwareStep.Checking }));
        Assert.Equal(Sample().Before["mx-master-4"], store.Load()!.Before["mx-master-4"]);
        Assert.True(store.Save(Sample(FirmwareStep.Checking)));
    }

    [Fact]
    public void Update_record_save_reports_failure_and_leaves_the_old_file()
    {
        Assert.False(new FirmwareUpdateStore(Unwritable()).Save(Sample()));

        var store = new FirmwareUpdateStore(_dir);
        Assert.True(store.Save(Sample()));
        string old = File.ReadAllText(UpdatePath);
        using (new FileStream(UpdatePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.False(store.Save(Sample(FirmwareStep.Removing)));
            Assert.False(store.Clear());
        }

        Assert.Equal(old, File.ReadAllText(UpdatePath));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    // ---- status.json ----

    [Fact]
    public void An_old_status_file_without_the_new_fields_parses()
    {
        var status = StatusJson.Parse("""
            {"devices":[{"id":"mx-master-4","name":"MX Master 4","connected":true,"batteryPercent":80,"charging":false,"firmware":"RBM 27.03.0019"}],
             "optionsPlusRunning":true,"foregroundApp":null,"updatedAt":"2026-12-20T01:00:00+00:00"}
            """);
        Assert.NotNull(status);
        Assert.False(status.PausedForOptionsPlus);
        var d = Assert.Single(status.Devices);
        Assert.Null(d.FirmwareReadAt);
        Assert.Null(d.FirmwareSince);
        Assert.Null(d.FirmwarePrevious);
    }

    [Fact]
    public void The_new_status_fields_round_trip()
    {
        var device = new DeviceState("mx-master-4", "MX Master 4", true, 80, false)
        {
            FirmwareReadAt = T.AddHours(1), FirmwareSince = T, FirmwarePrevious = "RBM 27.01.0016",
        };
        var status = StatusJson.Parse(StatusJson.Serialize(new SlenderStatus([device], true, null, T, PausedForOptionsPlus: true)))!;
        Assert.True(status.PausedForOptionsPlus);
        Assert.Equal(device, Assert.Single(status.Devices));
    }
}
