using MovieParadise.Sync.Engine;
using Xunit;

namespace MovieParadise.Sync.Engine.Tests;

public class LinkGateTests
{
    [Fact]
    public async Task OneHolderPerServerUserOthersRunFreely()
    {
        var gate = new LinkGate();
        var held = await gate.EnterAsync("u1", CancellationToken.None);
        var second = gate.EnterAsync("u1", CancellationToken.None);
        using (await gate.EnterAsync("u2", CancellationToken.None))
        {
            Assert.False(second.IsCompleted);
        }
        held.Require("u1");
        Assert.Throws<InvalidOperationException>(() => held.Require("u2"));
        held.Dispose();
        held.Dispose(); // a second release is a no-op, never a second slot
        Assert.Throws<InvalidOperationException>(() => held.Require("u1"));
        using (await second)
        {
            var third = gate.EnterAsync("u1", CancellationToken.None);
            Assert.False(third.IsCompleted);
            using var cts = new CancellationTokenSource();
            var cancelled = gate.EnterAsync("u1", cts.Token);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            _ = third.ContinueWith(t => t.Result.Dispose(), TaskScheduler.Default);
        }
    }
}
