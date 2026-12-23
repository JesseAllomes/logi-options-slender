using Slender.Engine.Devices;

namespace Slender.Tests.Engine;

public sealed class KnownDeviceStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "slender-kds-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void MissingFileReadsEmpty()
    {
        Assert.Empty(KnownDeviceStore.Read(_dir));
        Assert.Empty(new KnownDeviceStore(_dir).Load());
    }

    [Fact]
    public void RoundTripsAndKeepsFirstSeen()
    {
        var t0 = new DateTimeOffset(2026, 10, 22, 1, 2, 3, TimeSpan.Zero);
        var store = new KnownDeviceStore(_dir);
        store.Upsert("mx-master-4", t0, t0);
        store.Upsert("mx-master-4", t0.AddDays(5), t0.AddHours(1));

        var read = KnownDeviceStore.Read(_dir);
        Assert.Equal((t0, t0.AddHours(1)), read["mx-master-4"]);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void DamagedLinesAreSkipped()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllLines(Path.Combine(_dir, KnownDeviceStore.FileName),
        [
            "good\t100\t200",
            "BadCase\t1\t2",
            "two\tfields",
            "neg\t-1\t2",
            "text\tabc\t2",
            "good\t5\t6",
            new string('a', 65) + "\t1\t2",
            "ok-2\t300\t400",
        ]);

        var read = KnownDeviceStore.Read(_dir);
        Assert.Equal(["good", "ok-2"], read.Keys.Order());
        Assert.Equal(100, read["good"].First.UtcTicks);
    }

    [Fact]
    public void RemoveDeletesAndReportsWhetherItExisted()
    {
        var t = DateTimeOffset.UtcNow;
        var store = new KnownDeviceStore(_dir);
        store.Upsert("a", t, t);
        Assert.True(store.Remove("a"));
        Assert.False(store.Remove("a"));
        Assert.Empty(KnownDeviceStore.Read(_dir));
    }

    [Fact]
    public void InvalidIdIsIgnored()
    {
        var store = new KnownDeviceStore(_dir);
        store.Upsert("Bad Id", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        Assert.Empty(KnownDeviceStore.Read(_dir));
    }

    [Fact]
    public void IoErrorIsSwallowed()
    {
        Directory.CreateDirectory(_dir);
        // A directory squatting on the file name makes the final move fail.
        Directory.CreateDirectory(Path.Combine(_dir, KnownDeviceStore.FileName));
        var store = new KnownDeviceStore(_dir);
        store.Upsert("a", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }

    private FileStream Hold() => new(Path.Combine(_dir, KnownDeviceStore.FileName), FileMode.Open, FileAccess.Read, FileShare.None);

    [Fact]
    public void A_held_file_keeps_its_devices_and_the_new_one_is_added_when_it_lets_go()
    {
        var t = new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);
        new KnownDeviceStore(_dir).Upsert("old", t, t);
        var store = new KnownDeviceStore(_dir);
        using (Hold())
        {
            Assert.Empty(store.Load());
            store.Upsert("new", t.AddDays(1), t.AddDays(1));
        }

        store.Upsert("new", t.AddDays(1), t.AddDays(2));
        var read = KnownDeviceStore.Read(_dir);
        Assert.Equal(["new", "old"], read.Keys.Order());
        Assert.Equal((t, t), read["old"]);
        Assert.Equal((t.AddDays(1), t.AddDays(2)), read["new"]);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void A_device_seen_while_the_file_is_held_keeps_its_first_date_and_the_later_last_one()
    {
        var t = new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);
        var first = new KnownDeviceStore(_dir);
        first.Upsert("both", t, t.AddDays(3));
        first.Upsert("late", t, t);
        var store = new KnownDeviceStore(_dir) { Wait = _ => { } };
        using (Hold())
        {
            store.Load();
            store.Upsert("both", t.AddDays(1), t.AddDays(1));
            store.Upsert("late", t.AddDays(2), t.AddDays(2));
        }

        store.Upsert("new", t, t);
        var read = KnownDeviceStore.Read(_dir);
        Assert.Equal((t, t.AddDays(3)), read["both"]);
        Assert.Equal((t, t.AddDays(2)), read["late"]);
    }

    [Fact]
    public void A_device_forgotten_while_the_file_is_held_stays_forgotten()
    {
        var t = new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);
        var first = new KnownDeviceStore(_dir);
        first.Upsert("gone", t, t);
        first.Upsert("kept", t, t);
        var store = new KnownDeviceStore(_dir) { Wait = _ => { } };
        using (Hold())
        {
            store.Load();
            store.Remove("gone");
        }

        store.Upsert("kept", t.AddDays(1), t.AddDays(1));
        var read = KnownDeviceStore.Read(_dir);
        Assert.Equal(["kept"], read.Keys);
        Assert.Equal((t, t.AddDays(1)), read["kept"]);
    }

    [Fact]
    public void The_late_devices_are_handed_out_once_and_without_one_forgotten_since()
    {
        var t = new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);
        var first = new KnownDeviceStore(_dir);
        first.Upsert("gone", t, t);
        first.Upsert("kept", t, t);
        var store = new KnownDeviceStore(_dir) { Wait = _ => { } };
        using (Hold())
        {
            store.Load();
            Assert.Null(store.TakeLate());
        }

        store.Upsert("new", t, t); // reads the file before anyone asked for the late devices
        store.Remove("gone");
        Assert.Equal(["kept"], store.TakeLate()!.Keys);
        Assert.Null(store.TakeLate());
    }

    [Fact]
    public void A_start_that_read_the_file_owes_no_late_devices()
    {
        new KnownDeviceStore(_dir).Upsert("a", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var store = new KnownDeviceStore(_dir);
        store.Load();
        Assert.Null(store.TakeLate());
    }

    [Fact]
    public void A_save_refused_by_a_held_file_is_made_good_by_the_next()
    {
        var t = DateTimeOffset.UtcNow;
        var store = new KnownDeviceStore(_dir) { Wait = _ => { } };
        store.Upsert("a", t, t);
        using (Hold()) store.Upsert("b", t, t);
        store.Upsert("c", t, t);
        Assert.Equal(["a", "b", "c"], KnownDeviceStore.Read(_dir).Keys.Order());
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void A_damaged_file_starts_empty_and_is_replaced()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, KnownDeviceStore.FileName), "not a device list");
        var store = new KnownDeviceStore(_dir);
        Assert.Empty(store.Load());
        store.Upsert("a", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        Assert.Equal(["a"], KnownDeviceStore.Read(_dir).Keys);
    }
}
