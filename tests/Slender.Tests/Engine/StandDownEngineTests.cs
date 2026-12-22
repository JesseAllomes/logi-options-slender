using Slender.Engine;
using Slender.Hidpp;
using Slender.Tests.Hidpp;

namespace Slender.Tests.Engine;

public class StandDownEngineTests
{
    private static readonly ActionSpec Keys = new ActionSpec.Keys("Ctrl+M");
    private const ushort Back = (ushort)HookButton.Back;

    [Fact]
    public void Held_controls_are_released_once_and_hook_input_passes_through()
    {
        var cfg = SlenderConfig.Default with
        {
            Profiles = [new Profile(null, new Dictionary<ushort, ActionSpec> { [Back] = Keys, [ControlId.ModeShift] = Keys })],
        };
        var mouse = new FakeMouse();
        var hook = new FakeHook();
        var exec = new FakeExecutor();
        using var engine = new SlenderEngine(mouse, hook, new FakeForeground(), new FakeExcel(), exec, cfg, new ListLog(), new InlineQueue(), () => 0, new FakeHoldTimer());
        engine.Start();
        Assert.True(hook.Button(HookButton.Back, true).Handled);
        mouse.Press(ControlId.ModeShift, true);
        exec.Calls.Clear();

        engine.StandDown();
        engine.StandDown();
        Assert.Equal(1, mouse.StandDowns);
        Assert.Equal([(Keys, false), (Keys, false)], exec.Calls);

        Assert.False(hook.Button(HookButton.Back, false).Handled);
        mouse.Press(ControlId.ModeShift, false);
        Assert.False(hook.Button(HookButton.Back, true).Handled);
        Assert.False(hook.Wheel(120).Handled);
        Assert.False(hook.MainWheel(120).Handled);
        Assert.Equal(2, exec.Calls.Count);

        engine.TakeBack();
        engine.TakeBack();
        Assert.Equal(1, mouse.TakeBacks);
        Assert.True(hook.Button(HookButton.Back, true).Handled);
    }

    [Fact]
    public async Task Keyboard_router_releases_held_keys_and_sends_nothing_until_TakeBack()
    {
        var cfg = SlenderConfig.Default with
        {
            Profiles = [new Profile(null, new Dictionary<ushort, ActionSpec>()) { KeyBindings = new Dictionary<ushort, ActionSpec> { [KeyboardId.Mute] = Keys } }],
            Keyboard = new KeyboardSettings(false),
        };
        var kb = new FakeKeyboard();
        var exec = new FakeExecutor();
        using var router = new KeyboardRouter(kb, new FakeForeground(), exec, cfg, new ListLog(), new InlineQueue()) { ForegroundDebounceMs = 0 };
        router.StandDown();
        router.Start(); // stood down before the first apply
        Assert.Empty(kb.Diverts);
        router.TakeBack();
        await Wait.UntilAsync(() => kb.Disabled.Count == 1); // the last step of the apply chain
        Assert.Single(kb.Diverts);
        Assert.Equal(0, kb.FnCount); // start never writes Fn lock

        router.StandDown();
        router.StandDown();
        router.ApplyConfig(cfg with { Keyboard = new KeyboardSettings(true) });
        Assert.Single(kb.Diverts);
        Assert.Equal(0, kb.FnCount);
        Assert.Equal(2, kb.StandDowns);
        router.TakeBack();
        await Wait.UntilAsync(() => kb.FnCount == 1); // the change made while away is written once
    }

    [Fact]
    public void The_hook_is_out_while_stood_down()
    {
        var hook = new FakeHook();
        using var engine = new SlenderEngine(new FakeMouse(), hook, new FakeForeground(), new FakeExcel(), new FakeExecutor(), SlenderConfig.Default, new ListLog(), new InlineQueue(), () => 0, new FakeHoldTimer());
        engine.Start();
        engine.StandDown();
        Assert.True(hook.Passive);
        engine.TakeBack();
        Assert.False(hook.Passive);
    }

    /// <summary>Post runs a one-shot callback first, then lists the work; Drain runs the list in order.</summary>
    private sealed class HeldQueue : IWorkQueue
    {
        private readonly List<Action> _work = [];
        public Action? Once;

        public void Post(Action work)
        {
            Interlocked.Exchange(ref Once, null)?.Invoke();
            lock (_work) _work.Add(work);
        }

        public void Drain()
        {
            while (true)
            {
                Action next;
                lock (_work)
                {
                    if (_work.Count == 0) return;
                    next = _work[0];
                    _work.RemoveAt(0);
                }
                next();
            }
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task A_stand_down_during_a_hook_press_never_leaves_it_held()
    {
        var cfg = SlenderConfig.Default with
        {
            Profiles = [new Profile(null, new Dictionary<ushort, ActionSpec> { [Back] = Keys, [ControlId.ModeShift] = Keys })],
        };
        var hook = new FakeHook();
        var exec = new FakeExecutor();
        var queue = new HeldQueue();
        using var engine = new SlenderEngine(new FakeMouse(), hook, new FakeForeground(), new FakeExcel(), exec, cfg, new ListLog(), queue, () => 0, new FakeHoldTimer());
        engine.Start();
        queue.Drain();
        Task? standDown = null;
        queue.Once = () =>
        {
            standDown = Task.Run(engine.StandDown);
            ((IAsyncResult)standDown).AsyncWaitHandle.WaitOne(300); // it cannot finish while the press is being queued
        };

        hook.Button(HookButton.Back, true);
        await standDown!;
        queue.Drain();

        Assert.Equal([(Keys, true), (Keys, false)], exec.Calls);
    }

    [Fact]
    public void A_bound_thumb_wheel_passes_through_while_stood_down()
    {
        var cfg = SlenderConfig.Default with
        {
            Profiles = [new Profile(null, new Dictionary<ushort, ActionSpec> { [SlenderEngine.ThumbWheelBindingId] = new ActionSpec.Keys("VolumeUp|VolumeDown") })],
        };
        var hook = new FakeHook();
        var exec = new FakeExecutor();
        using var engine = new SlenderEngine(new FakeMouse(), hook, new FakeForeground(), new FakeExcel(), exec, cfg, new ListLog(), new InlineQueue(), () => 0, new FakeHoldTimer());
        engine.Start();
        Assert.True(hook.Wheel(120).Handled);
        Assert.NotEmpty(exec.Calls);

        engine.StandDown();
        exec.Calls.Clear();
        Assert.False(hook.Wheel(120).Handled);
        Assert.Empty(exec.Calls);

        engine.TakeBack();
        Assert.True(hook.Wheel(120).Handled);
    }
}
