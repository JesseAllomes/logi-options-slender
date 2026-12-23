using Slender.Engine;
using Slender.Engine.Native;

namespace Slender.Tests.Engine;

public class HookPairingTests
{
    private static bool Run(HookButtonPairing p, HookButton b, bool pressed, Action<HookButtonEventArgs>? handler)
    {
        EventHandler<HookButtonEventArgs>? h = handler is null ? null : (_, e) => handler(e);
        return p.Process(b, pressed, h, new object());
    }

    [Fact]
    public void HandledPressSwallowsReleaseEvenIfReleaseNotHandled()
    {
        var p = new HookButtonPairing();
        Assert.True(Run(p, HookButton.Back, true, e => e.Handled = true));
        Assert.True(Run(p, HookButton.Back, false, _ => { }));
        Assert.False(Run(p, HookButton.Back, false, _ => { })); // pairing consumed
    }

    [Fact]
    public void PassedPressNeverSwallowsRelease()
    {
        var p = new HookButtonPairing();
        Assert.False(Run(p, HookButton.Forward, true, _ => { }));
        Assert.False(Run(p, HookButton.Forward, false, e => e.Handled = true));
    }

    [Fact]
    public void ButtonsAreTrackedIndependently()
    {
        var p = new HookButtonPairing();
        Assert.True(Run(p, HookButton.Middle, true, e => e.Handled = true));
        Assert.False(Run(p, HookButton.Back, true, _ => { }));
        Assert.False(Run(p, HookButton.Back, false, _ => { }));
        Assert.True(Run(p, HookButton.Middle, false, _ => { }));
    }

    [Fact]
    public void ReleaseHandlerStillRuns()
    {
        var p = new HookButtonPairing();
        var seen = new List<bool>();
        Run(p, HookButton.Back, true, e => { seen.Add(e.Pressed); e.Handled = true; });
        Run(p, HookButton.Back, false, e => seen.Add(e.Pressed));
        Assert.Equal([true, false], seen);
    }

    [Fact]
    public void ThrowingHandlerOnPressPassesThrough()
    {
        var p = new HookButtonPairing();
        Assert.False(Run(p, HookButton.Back, true, _ => throw new InvalidOperationException()));
        Assert.False(Run(p, HookButton.Back, false, _ => { }));
    }

    [Fact]
    public void A_reset_forgets_a_swallowed_press()
    {
        var p = new HookButtonPairing();
        Assert.True(Run(p, HookButton.Back, true, a => a.Handled = true));
        p.Reset(); // the hook went out; the release and a whole new press were never seen
        Assert.False(Run(p, HookButton.Back, false, null));

        var ring = new RingButtonPairing();
        Assert.True(ring.OnMessage(NativeMethods.WM_LBUTTONDOWN, 1000, capture: true).Swallow);
        ring.Reset();
        Assert.False(ring.OnMessage(NativeMethods.WM_LBUTTONUP, 1100, capture: false).Swallow);
    }

    [Fact]
    public void LetGo_reports_a_release_for_swallowed_presses_only()
    {
        var p = new HookButtonPairing();
        Assert.True(Run(p, HookButton.Back, true, e => e.Handled = true));
        Assert.False(Run(p, HookButton.Middle, true, _ => { }));

        var seen = new List<HookButtonEventArgs>();
        EventHandler<HookButtonEventArgs> handler = (_, e) => seen.Add(e);
        p.LetGo(handler, new object());
        var release = Assert.Single(seen);
        Assert.Equal(HookButton.Back, release.Button);
        Assert.False(release.Pressed);

        seen.Clear();
        p.LetGo(handler, new object());
        Assert.Empty(seen);
        Assert.False(Run(p, HookButton.Back, false, null));
    }

    [Theory]
    [InlineData(HookButton.Middle)]
    [InlineData(HookButton.Back)]
    [InlineData(HookButton.Forward)]
    public void LetGo_releases_each_button_it_held_back(HookButton button)
    {
        var p = new HookButtonPairing();
        Assert.True(Run(p, button, true, e => e.Handled = true));
        var seen = new List<(HookButton, bool)>();
        p.LetGo((_, e) => seen.Add((e.Button, e.Pressed)), new object());
        Assert.Equal([(button, false)], seen);
        Assert.False(Run(p, button, false, null)); // let go once: a late release passes
    }

    [Fact]
    public void LetGo_releases_all_three_when_all_were_held()
    {
        var p = new HookButtonPairing();
        foreach (var b in new[] { HookButton.Forward, HookButton.Middle, HookButton.Back }) Assert.True(Run(p, b, true, e => e.Handled = true));
        var seen = new List<(HookButton, bool)>();
        p.LetGo((_, e) => seen.Add((e.Button, e.Pressed)), new object());
        Assert.Equal([(HookButton.Middle, false), (HookButton.Back, false), (HookButton.Forward, false)], seen);
    }

    [Fact]
    public void NoHandlersPassesThrough()
    {
        var p = new HookButtonPairing();
        Assert.False(Run(p, HookButton.Middle, true, null));
        Assert.False(Run(p, HookButton.Middle, false, null));
    }

    [Theory]
    [InlineData(0x0207, 0u, HookButton.Middle)]
    [InlineData(0x0208, 0u, HookButton.Middle)]
    [InlineData(0x020B, 1u << 16, HookButton.Back)]
    [InlineData(0x020C, 2u << 16, HookButton.Forward)]
    public void MapsWindowsMessages(int msg, uint data, HookButton expected) =>
        Assert.Equal(expected, LowLevelMouseHook.ToButton(msg, data));

    [Fact]
    public void UnknownXButtonIsIgnored() => Assert.Null(LowLevelMouseHook.ToButton(0x020B, 3u << 16));

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void The_hook_is_wanted_unless_passive_without_a_click_watch(bool passive, bool clickWatch, bool wanted) =>
        Assert.Equal(wanted, LowLevelMouseHook.HookWanted(passive, clickWatch));

    [Fact]
    public void Putting_the_hook_back_retries_and_gives_up()
    {
        int installs = 0;
        var waits = new List<int>();
        Assert.Equal((nint)0, LowLevelMouseHook.PutBack(() => { installs++; return 0; }, waits.Add));
        Assert.Equal(5, installs);
        Assert.Equal([200, 200, 200, 200], waits);

        installs = 0;
        waits.Clear();
        Assert.Equal((nint)7, LowLevelMouseHook.PutBack(() => ++installs == 3 ? 7 : 0, waits.Add));
        Assert.Equal(3, installs);
        Assert.Equal([200, 200], waits);
    }
}
