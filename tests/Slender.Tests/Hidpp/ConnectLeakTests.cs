using Slender.Hidpp;

namespace Slender.Tests.Hidpp;

/// <summary>A device Windows lists that takes writes and never answers: each connect pass must close what it opened.</summary>
public class ConnectLeakTests
{
    [Fact]
    public async Task A_pass_with_no_answer_closes_its_channel_and_a_later_answer_connects()
    {
        var factory = new FakeFactory();
        FakeTransport[] silent = [new(), new(), new()];
        foreach (var t in silent) factory.Enqueue(t);
        factory.Enqueue(new FakeDevice().NewTransport());
        using var mouse = new LogiMouse(factory, Wait.FastOptions());

        await mouse.StartAsync(CancellationToken.None);
        for (int i = 0; i < silent.Length; i++)
        {
            await Wait.UntilAsync(() => factory.OpenCalls >= i + 2); // the next pass has begun, so this one is over
            Assert.True(silent[i].Disposed, $"pass {i + 1} left its transport open");
        }

        await Wait.UntilAsync(() => mouse.IsConnected);
    }

    [Fact]
    public async Task Wake_still_cuts_the_wait_after_a_pass_with_no_answer()
    {
        var factory = new FakeFactory();
        var silent = new FakeTransport();
        factory.Enqueue(silent);
        var fast = Wait.FastOptions();
        using var mouse = new LogiMouse(factory, new LogiMouseOptions
        {
            RequestTimeout = fast.RequestTimeout,
            ProbeTimeout = fast.ProbeTimeout,
            ReadPollMs = fast.ReadPollMs,
            BackoffInitial = TimeSpan.FromSeconds(30),
            BackoffMax = TimeSpan.FromSeconds(30),
        });

        await mouse.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => silent.Writes.Count == 2); // both indices pinged
        await Wait.UntilAsync(() => { mouse.Wake(); return factory.OpenCalls >= 2; }, 5000);
    }
}
