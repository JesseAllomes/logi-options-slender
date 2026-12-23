using Slender.Engine;
using Slender.Engine.Config;
using Slender.Tests.Engine;
using Slender.Tray;

namespace Slender.Tests.Ringer;

/// <summary>The extension's "here" at the tray: it is noted and published, and never plays, starts or stops anything.</summary>
public class RingerHelloTests
{
    [Fact]
    public void A_here_line_is_passed_on_and_plays_nothing_even_while_a_call_rings()
    {
        var mouse = new FakeMouse();
        using var engine = new SlenderEngine(mouse, new FakeHook(), new FakeForeground(), new FakeExcel(), new FakeExecutor(),
            SlenderConfig.Default, new ListLog(), new InlineQueue(), () => 0, new FakeHoldTimer());
        using var server = new BuzzServer(engine);
        var seen = new List<ExtensionHello>();
        var rings = new List<RingSignal>();
        server.ExtensionSeen += seen.Add;
        engine.RingSignalReceived += (_, e) => rings.Add(new RingSignal(true, e.Source));

        server.Handle("!ring here 1.2.0 yes");
        Assert.Empty(mouse.Haptics);
        server.Handle("!ring start hid");
        int haptics = mouse.Haptics.Count;
        server.Handle("!ring here 1.2.0 no"); // a second tab, mid-ring
        server.Handle("!ring here nonsense");

        Assert.Equal([new ExtensionHello("1.2.0", true), new ExtensionHello("1.2.0", false)], seen);
        Assert.Single(rings);
        Assert.Equal(haptics, mouse.Haptics.Count);
    }

    [Fact]
    public void A_here_line_is_not_lost_to_the_alert_limit()
    {
        var mouse = new FakeMouse();
        using var engine = new SlenderEngine(mouse, new FakeHook(), new FakeForeground(), new FakeExcel(), new FakeExecutor(),
            SlenderConfig.Default, new ListLog(), new InlineQueue(), () => 0, new FakeHoldTimer());
        using var server = new BuzzServer(engine);
        var seen = new List<ExtensionHello>();
        server.ExtensionSeen += seen.Add;

        for (int i = 0; i < 20; i++) server.Handle("!test 12 1 100 -");
        server.Handle("!ring here 1.2.0 yes");

        Assert.Equal([new ExtensionHello("1.2.0", true)], seen);
    }

    [Fact]
    public void What_was_seen_is_published_and_read_back_and_older_status_files_still_read()
    {
        var at = new DateTimeOffset(2026, 12, 23, 3, 5, 0, TimeSpan.Zero);
        SlenderStatus? written = null;
        using var publisher = new StatusPublisher(
            () => new StatusSnapshot(false, null, false, null, RingExtensionSeen: at, RingExtensionVersion: "1.2.0", RingExtensionHeadset: false),
            write: s => written = s, optionsPlusRunning: () => false);
        publisher.PublishNow();

        var back = StatusJson.Parse(StatusJson.Serialize(written!))!;
        Assert.Equal((at, "1.2.0", false), (back.RingExtensionSeen!.Value, back.RingExtensionVersion, back.RingExtensionHeadset!.Value));

        var old = StatusJson.Parse("""{"devices":[],"optionsPlusRunning":false,"updatedAt":"2026-12-23T00:00:00+00:00"}""")!;
        Assert.Null(old.RingExtensionSeen);
        Assert.Null(old.RingExtensionVersion);
        Assert.Null(old.RingExtensionHeadset);
    }
}
