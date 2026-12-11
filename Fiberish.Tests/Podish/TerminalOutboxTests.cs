using Podish.Core;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class TerminalOutboxTests
{
    [Fact]
    public void PendingTerminal_IsHandedOverExactlyOnce()
    {
        var outbox = new TerminalOutbox();
        var payload = PodishExitNotice.Build(2, 9, PodishExitNotice.Failed, "close timed out");
        outbox.Stash(payload);
        Assert.True(outbox.HasPending);

        var first = outbox.TakePending();
        Assert.NotNull(first);
        var (code, status, message) = PodishExitNotice.Parse(first!);
        Assert.Equal(9, code);
        Assert.Equal(PodishExitNotice.Failed, status);
        Assert.Equal("close timed out", message);

        Assert.Null(outbox.TakePending());
        Assert.False(outbox.HasPending);
    }

    [Fact]
    public void RingDelivery_DiscardsAnyStashSoThePageSeesOnePacket()
    {
        var outbox = new TerminalOutbox();
        outbox.Stash(PodishExitNotice.Build(2, 1, PodishExitNotice.Closed, ""));
        outbox.MarkDelivered();
        Assert.Null(outbox.TakePending());
    }
}
