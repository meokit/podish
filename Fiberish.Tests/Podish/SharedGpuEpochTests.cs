using Fiberish.Core;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class SharedGpuEpochTests
{
    [Fact]
    public void RepeatedReadBatchAdmissionCannotExtendAcrossWriterReservation()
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
        Assert.True(reader!.TryAdmitAgain(ticket));
        Assert.False(reader.TryAdmitAgain(ticket + 1));
        using (var writer = backing.ReserveWrite(scheduler)!)
        {
            Assert.False(reader.TryAdmitAgain(ticket));
            Assert.False(writer.Ready.Signaled);
            writer.Dispose();
        }
        Assert.True(reader.TryAdmitAgain(ticket));
        reader.Release();
        Assert.False(reader.TryAdmitAgain(ticket));
        using var next = backing.ReserveWrite(scheduler)!;
        Assert.True(next.Ready.Signaled);
        Assert.True(next.TryBegin());
        next.Publish();
    }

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

    [Fact]
    public void PendingPublicationRequiresMatchingFenceAndCannotBeReadUntilNativeRetirement()
    {
        using var scheduler = new KernelScheduler();
        var backing = new SharedGpuEpochs();
        using var write = backing.ReserveWrite(scheduler)!;
        var completion = new VirtualGpuFence(scheduler);
        var unrelated = new VirtualGpuFence(scheduler, signaled: true);
        Assert.Null(backing.SnapshotForAcquire(completion));
        Assert.True(write.TryBegin());
        write.Advertise(completion);
        var dependency = new VirtualGpuFence(scheduler);
        var merged = completion.Merge(dependency);
        ulong ticket = backing.SnapshotForAcquire(merged)!.Value;
        Assert.Equal(ticket, backing.SnapshotForAcquire(completion));
        Assert.Null(backing.SnapshotForAcquire(unrelated));
        Assert.Null(backing.SnapshotPublished());
        Assert.False(backing.TryRead(ticket, out _));
        write.Publish();
        completion.Signal();
        Assert.True(backing.TryRead(ticket, out var reader));
        reader!.Release();
        dependency.Signal();
        Assert.True(merged.Signaled && !merged.Failed);
    }

    [Fact]
    public void FailedOrCanceledPendingTicketCannotBeReused()
    {
        using var scheduler = new KernelScheduler();
        var backing = new SharedGpuEpochs();
        var completion = new VirtualGpuFence(scheduler);
        using var write = backing.ReserveWrite(scheduler)!;
        Assert.True(write.TryBegin());
        write.Advertise(completion);
        ulong rejected = backing.SnapshotForAcquire(completion)!.Value;
        write.Dispose();
        completion.Fail();
        Assert.True(completion.Signaled && completion.Failed);
        Assert.Null(backing.SnapshotForAcquire(completion));
        using var next = backing.ReserveWrite(scheduler)!;
        Assert.True(next.TryBegin());
        next.Publish();
        Assert.False(backing.TryRead(rejected, out _));
    }

    [Fact]
    public void MergedCompletionPropagatesFailureWithoutThreadPool()
    {
        using var scheduler = new KernelScheduler();
        var first = new VirtualGpuFence(scheduler);
        var second = new VirtualGpuFence(scheduler);
        var merged = first.Merge(second);
        first.Fail();
        Assert.False(merged.Signaled);
        second.Signal();
        Assert.True(merged.Signaled && merged.Failed);
    }

    [Fact]
    public void SubmissionCompletionPublishesBeforeSignalAndQuarantinesUnretiredFailure()
    {
        using var scheduler = new KernelScheduler();
        var backing = new SharedGpuEpochs();
        using (var write = backing.ReserveWrite(scheduler)!)
        {
            Assert.True(write.TryBegin());
            var completion = new GpuSubmissionCompletion(scheduler, write);
            completion.Advertise();
            ulong ticket = backing.SnapshotForAcquire(completion.Fence)!.Value;
            Assert.False(completion.Fence.Signaled);
            completion.Complete(true, true);
            Assert.True(completion.Fence.Signaled);
            Assert.True(backing.TryRead(ticket, out var reader));
            reader!.Release();
            completion.Complete(false, true); // duplicate late notification
            Assert.False(completion.Fence.Failed);
        }
        using (var write = backing.ReserveWrite(scheduler)!)
        {
            Assert.True(write.TryBegin());
            var completion = new GpuSubmissionCompletion(scheduler, write);
            completion.Advertise();
            completion.Complete(false, false);
            Assert.True(completion.Fence.Failed);
            Assert.Null(backing.ReserveWrite(scheduler)); // native import still owns it
            Assert.Null(backing.SnapshotPublished());
            // Only the native owner may dispose after proven retirement.
        }
        using var next = backing.ReserveWrite(scheduler);
        Assert.NotNull(next);
    }
}
