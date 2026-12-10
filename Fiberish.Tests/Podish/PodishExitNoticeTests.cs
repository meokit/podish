using Podish.Core;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class PodishExitNoticeTests
{
    private const byte ControlExited = 2;

    [Fact]
    public void Packet_CarriesExitCodeStorageStatusAndMessageSeparately()
    {
        var payload = PodishExitNotice.Build(ControlExited, 7, PodishExitNotice.Failed, "close timed out");
        var (code, status, message) = PodishExitNotice.Parse(payload);
        Assert.Equal(7, code);
        Assert.Equal(PodishExitNotice.Failed, status);
        Assert.Equal("close timed out", message);
    }

    [Fact]
    public void NoVolume_IsDistinctFromAClosedVolume()
    {
        Assert.Equal(PodishExitNotice.NoVolume, PodishExitNotice.CloseVolume(null).Status);

        var closed = PodishExitNotice.CloseVolume(new RecordingDisposable());
        Assert.Equal(PodishExitNotice.Closed, closed.Status);
        Assert.Equal("", closed.Message);
    }

    [Fact]
    public void FailedFlush_IsReportedAsFailedAndKeepsTheReason()
    {
        var closed = PodishExitNotice.CloseVolume(
            new RecordingDisposable(() => throw new InvalidOperationException("flush failed")));
        Assert.Equal(PodishExitNotice.Failed, closed.Status);
        Assert.Equal("flush failed", closed.Message);
    }

    [Fact]
    public void CloseTimeout_IsReportedAsFailedAndKeepsTheReason()
    {
        var logged = new List<string>();
        var closed = PodishExitNotice.CloseVolume(
            new RecordingDisposable(() => throw new TimeoutException("close timed out")), logged.Add);
        Assert.Equal(PodishExitNotice.Failed, closed.Status);
        Assert.Equal("close timed out", closed.Message);
        Assert.Contains(logged, line => line.Contains("close failed"));
    }

    private sealed class RecordingDisposable(Action? onDispose = null) : IDisposable
    {
        public void Dispose() => onDispose?.Invoke();
    }
}
