using System.Runtime.InteropServices;
using Slender.Engine;
using Slender.Engine.Native;

namespace Slender.Tests.Engine;

/// <summary>The once-a-minute check that puts a dropped mouse hook back. Fake install and unhook: no real hook.</summary>
public class HookHealthTests
{
    private sealed class Log : ILog
    {
        public readonly List<string> Lines = [];

        public void Info(string message) => Lines.Add(message);

        public void Error(string message, Exception? exception = null) => Lines.Add(message);
    }

    private sealed class Rig
    {
        public readonly List<string> Steps = [];
        public readonly List<int> Waits = [];
        public readonly Log Log = new();
        public readonly LowLevelMouseHook Hook;
        public (int X, int Y)? Cursor = (10, 10);
        public bool Refuse;
        private readonly List<nint> _live = [];
        private nint _next;

        public Rig()
        {
            Hook = new LowLevelMouseHook(Log, Install, Unhook, () => Cursor, Waits.Add);
            Hook.SyncHook(); // installed, as after Start
            Steps.Clear();
        }

        public int Live => _live.Count;

        private nint Install()
        {
            Assert.Empty(_live); // never two hooks in at once
            Steps.Add("install");
            if (Refuse) return 0;
            _live.Add(++_next);
            return _next;
        }

        private void Unhook(nint hook)
        {
            Assert.NotEqual((nint)0, hook);
            Steps.Add("unhook");
            _live.Remove(hook);
        }

        /// <summary>One minute: the cursor goes to x (or stays), the hook may be called, then the check.</summary>
        public void Minute(int? x = null, bool called = false)
        {
            if (x is { } to) Cursor = (to, 10);
            if (called) Hook.HookProc(-1, 0, 0); // nCode below 0: only passed on
            Hook.CheckHook();
        }
    }

    [Theory]
    [InlineData(true, true, 0, true)]
    [InlineData(true, true, 1, false)]
    [InlineData(true, false, 0, false)]
    [InlineData(false, false, 0, true)]
    public void Looks_dropped(bool installed, bool moved, int calls, bool dropped) =>
        Assert.Equal(dropped, LowLevelMouseHook.LooksDropped(installed, moved, calls));

    [Fact]
    public void A_moving_cursor_and_no_call_puts_the_hook_in_again()
    {
        var rig = new Rig();
        rig.Minute(); // the first look only notes where the cursor is
        rig.Minute(x: 20);
        Assert.Equal(["unhook", "install"], rig.Steps);
        Assert.Equal(1, rig.Live);

        rig.Minute(x: 30); // the new hook heard nothing either
        Assert.Equal(["unhook", "install", "unhook", "install"], rig.Steps);
        Assert.Single(rig.Log.Lines); // said once per run
    }

    [Fact]
    public void A_reinstall_forgets_a_held_button()
    {
        var rig = new Rig();
        rig.Hook.ButtonChanged += (_, e) => e.Handled = true;
        var data = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.MSLLHOOKSTRUCT>());
        try
        {
            Marshal.StructureToPtr(new NativeMethods.MSLLHOOKSTRUCT { MouseData = 1u << 16 }, data, false);
            Assert.Equal((nint)1, rig.Hook.HookProc(0, NativeMethods.WM_XBUTTONDOWN, data)); // swallowed
            rig.Minute();
            rig.Minute(x: 20);
            Assert.NotEqual((nint)1, rig.Hook.HookProc(0, NativeMethods.WM_XBUTTONUP, data)); // its release passes
        }
        finally
        {
            Marshal.FreeHGlobal(data);
        }
    }

    [Fact]
    public void A_button_held_when_the_hook_was_dropped_is_let_go()
    {
        var rig = new Rig();
        var seen = new List<(HookButton Button, bool Pressed)>();
        rig.Hook.ButtonChanged += (_, e) =>
        {
            if (e.Pressed) e.Handled = true;
            seen.Add((e.Button, e.Pressed));
        };
        var data = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.MSLLHOOKSTRUCT>());
        try
        {
            Marshal.StructureToPtr(new NativeMethods.MSLLHOOKSTRUCT { MouseData = 1u << 16 }, data, false);
            Assert.Equal((nint)1, rig.Hook.HookProc(0, NativeMethods.WM_XBUTTONDOWN, data)); // swallowed
            rig.Minute(x: 20);
            Assert.Equal([(HookButton.Back, true)], seen);
            rig.Minute(x: 30);
            Assert.Equal([(HookButton.Back, true), (HookButton.Back, false)], seen);
            Assert.Equal(1, rig.Live);
        }
        finally
        {
            Marshal.FreeHGlobal(data);
        }
    }

    [Fact]
    public void An_idle_mouse_or_a_called_hook_is_left_alone()
    {
        var rig = new Rig();
        rig.Minute();
        rig.Minute();
        rig.Minute(x: 20, called: true);
        rig.Minute(); // the call of the minute before does not count twice, but nothing moved
        rig.Minute(x: 30, called: true);
        Assert.Empty(rig.Steps);
        Assert.Empty(rig.Log.Lines);

        rig.Minute(x: 40); // earlier calls say nothing about this minute
        Assert.Equal(["unhook", "install"], rig.Steps);
    }

    [Fact]
    public void A_passive_hook_is_not_looked_after()
    {
        var rig = new Rig();
        rig.Minute();
        rig.Hook.SetPassive(true);
        rig.Hook.SyncHook();
        rig.Minute(x: 20);
        rig.Minute(x: 30);
        Assert.Equal(["unhook"], rig.Steps);
        Assert.Equal(0, rig.Live);

        rig.Hook.SetPassive(false);
        rig.Hook.SyncHook();
        rig.Minute(x: 40); // the place from before passive is forgotten
        Assert.Equal(["unhook", "install"], rig.Steps);
    }

    [Fact]
    public void An_unreadable_cursor_does_nothing()
    {
        var rig = new Rig();
        rig.Minute();
        rig.Cursor = null; // locked screen
        rig.Minute();
        rig.Minute(x: 20); // moved behind the lock: the first readable look only notes it
        Assert.Empty(rig.Steps);
    }

    [Fact]
    public void A_refused_install_is_tried_again_without_the_cursor_moving()
    {
        var rig = new Rig();
        rig.Minute();
        rig.Refuse = true;
        rig.Minute(x: 20);
        Assert.Equal(["unhook", "install", "install", "install", "install", "install"], rig.Steps);
        Assert.Equal([200, 200, 200, 200], rig.Waits);
        Assert.Equal(0, rig.Live);

        rig.Steps.Clear();
        rig.Minute();
        Assert.Equal(5, rig.Steps.Count);
        Assert.DoesNotContain("unhook", rig.Steps);
        Assert.Equal(2, rig.Log.Lines.Count); // dropped, and refused: once each

        rig.Refuse = false;
        rig.Steps.Clear();
        rig.Minute();
        rig.Minute();
        Assert.Equal(["install"], rig.Steps);
        Assert.Equal(1, rig.Live);
    }
}
