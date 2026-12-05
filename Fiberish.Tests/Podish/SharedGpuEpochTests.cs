using Fiberish.Core;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class SharedGpuEpochTests
{
    [Fact]
    public void PublicationRejectsUninitializedActiveAndStaleReads()
    {
        using var scheduler = new KernelScheduler();
        var backing = new SharedGpuEpochs();
        Assert.Null(backing.SnapshotPublished());
        using var first = backing.ReserveWrite(scheduler)!;
        Assert.True(first.Ready.Signaled);
        Assert.True(first.TryBegin());
        Assert.False(first.TryBegin());
        Assert.Null(backing.ReserveWrite(scheduler));
        Assert.False(backing.TryRead(0, out _));
        first.Publish();
        ulong ticket = backing.SnapshotPublished()!.Value;
        using var second = backing.ReserveWrite(scheduler)!;
        Assert.True(second.TryBegin());
        Assert.False(backing.TryRead(ticket, out _));
        second.Dispose(); // uncertain contents are not a publication
        Assert.Null(backing.SnapshotPublished());
        using var third = backing.ReserveWrite(scheduler)!;
        Assert.True(third.TryBegin());
        third.Publish();
        Assert.False(backing.TryRead(ticket, out _));
        Assert.True(backing.TryRead(backing.SnapshotPublished()!.Value, out var reader));
        reader!.Release();
    }

    [Fact]
    public async Task MultipleSurfacesAndQueueImportRefsRetireBeforeWriter()
    {
        using var scheduler = new KernelScheduler();
        var backing = new SharedGpuEpochs();
        using (var first = backing.ReserveWrite(scheduler)!)
        {
            Assert.True(first.TryBegin());
            first.Publish();
        }
        ulong ticket = backing.SnapshotPublished()!.Value;
        Assert.True(backing.TryRead(ticket, out var a));
        Assert.True(backing.TryRead(ticket, out var b));
        using var write = backing.ReserveWrite(scheduler)!;
        // A command already admitted before the reservation may still
        // transfer ownership to the actual native texture.
        var gpu = a!.Fork();
        Assert.False(write.Ready.Signaled);
        Assert.False(write.TryBegin());
        Assert.False(backing.TryRead(ticket, out _)); // late commit
        await Task.Run(a.Release); // command retired, actual GPU still reading
        await Task.Run(b!.Release); // other surface detached
        Assert.False(write.Ready.Signaled);
        a.Release(); // duplicate queue disposal cannot retire the GPU reference
        Assert.False(write.Ready.Signaled);
        await Task.Run(gpu.Release); // actual last GPU retirement
        Assert.True(write.Ready.Signaled);
        Assert.True(write.TryBegin());
        write.Publish();
        Assert.False(backing.TryRead(ticket, out _));
    }

    [Fact]
    public async Task CancelAndLateRetirementDoNotWakeAnUnrelatedWriter()
    {
        using var scheduler = new KernelScheduler();
        var backing = new SharedGpuEpochs();
        using (var first = backing.ReserveWrite(scheduler)!)
        {
            Assert.True(first.TryBegin());
            first.Publish();
        }
        ulong ticket = backing.SnapshotPublished()!.Value;
        Assert.True(backing.TryRead(ticket, out var reader));
        using var canceled = backing.ReserveWrite(scheduler)!;
        Assert.False(canceled.Ready.Signaled);
        canceled.Dispose();
        Assert.True(canceled.Ready.Signaled);
        Assert.False(canceled.TryBegin());
        Assert.Equal(ticket, backing.SnapshotPublished());
        using var next = backing.ReserveWrite(scheduler)!;
        Assert.False(next.Ready.Signaled);
        canceled.Dispose();
        Assert.False(next.Ready.Signaled);
        await Task.Run(reader!.Release);
        Assert.True(next.Ready.Signaled);
        Assert.True(next.TryBegin());
        next.Publish();
    }

    [Fact]
    public void HeadlessProducerMayPublishAndReacquireWithoutAnyConsumer()
    {
        using var scheduler = new KernelScheduler();
        var backing = new SharedGpuEpochs();
        for (int i = 0; i < 3; ++i)
        {
            using var write = backing.ReserveWrite(scheduler)!;
            Assert.True(write.Ready.Signaled);
            Assert.True(write.TryBegin());
            write.Publish();
        }
        Assert.Equal(3UL, backing.SnapshotPublished());
    }
    [Fact]
    public void PriorPublicationIsCapturedByReservationAndClearedAfterAbandonedActiveWrite()
    {
        using var scheduler = new KernelScheduler();
        var backing = new SharedGpuEpochs();
        using (var first = backing.ReserveWrite(scheduler)!)
        {
            Assert.Equal(0UL, first.PriorPublished);
            Assert.True(first.TryBegin());
            first.Publish();
        }
        ulong published = backing.SnapshotPublished()!.Value;
        using (var canceled = backing.ReserveWrite(scheduler)!)
        {
            Assert.Equal(published, canceled.PriorPublished);
            // Canceled before active GPU access must preserve publication.
        }
        using (var abandoned = backing.ReserveWrite(scheduler)!)
        {
            Assert.Equal(published, abandoned.PriorPublished);
            Assert.True(abandoned.TryBegin());
        }
        using var next = backing.ReserveWrite(scheduler)!;
        Assert.Equal(0UL, next.PriorPublished);
    }
}
