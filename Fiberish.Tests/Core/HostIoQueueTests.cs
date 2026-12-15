using System.Runtime.CompilerServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Xunit;

namespace Fiberish.Tests.Core;

[Collection("BrowserSchedulerHost")]
public sealed class HostIoQueueTests : IDisposable
{
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DrainEvents")]
    private static extern bool DrainEvents(KernelScheduler scheduler);

    private sealed class Transport : IHostIoTransport
    {
        internal readonly List<NativeIoQueue.Submission> Started = [];
        internal readonly Dictionary<int, byte[]> Writes = [];
        internal readonly Dictionary<int, int> Replies = [];
        internal readonly List<int> Cancelled = [];
        internal HostIoOperation? Reject;
        internal bool Busy;
        internal long Completion;

        public long CompletedAt(int id) => Completion;

        public int Begin(KernelScheduler scheduler, NativeIoQueue.Submission request, ReadOnlySpan<byte> source)
        {
            if (Busy) return -(int)Errno.EAGAIN;
            Started.Add(request);
            if ((HostIoOperation)request.Op == Reject) return -(int)Errno.ENOSPC;
            if (!source.IsEmpty) Writes.Add(request.Id, source.ToArray());
            return 0;
        }

        public int Poll(int id, Span<byte> destination)
        {
            if (!Replies.Remove(id, out var count)) return -(int)Errno.EAGAIN;
            if (count > 0 && !destination.IsEmpty) destination[..count].Fill((byte)id);
            return count;
        }

        public void Cancel(int id) => Cancelled.Add(id);
    }

    private readonly MemoryRuntimeContext _memory = new();
    private readonly KernelScheduler _kernel = new();
    private readonly Fiberish.Core.Process _process;
    private readonly List<(Engine Cpu, FiberTask Task)> _tasks = [];
    private readonly Transport _transport = new();
    private readonly HostIoQueue _queue;

    public HostIoQueueTests()
    {
        _process = TestRuntimeFactory.CreateProcess(100, _memory);
        _kernel.RegisterProcess(_process);
        _queue = new HostIoQueue(_transport);
    }

    private FiberTask NewTask()
    {
        var cpu = new Engine(_memory);
        var task = new FiberTask(101 + _tasks.Count, _process, cpu, _kernel);
        _tasks.Add((cpu, task));
        return task;
    }

    public void Dispose()
    {
        _queue.Dispose();
        foreach (var (cpu, task) in _tasks)
        {
            _kernel.DetachTask(task);
            cpu.Dispose();
        }
        _kernel.Dispose();
        _memory.Dispose();
    }

    private void Reply(int index, int count)
    {
        _transport.Replies.Add(_transport.Started[index].Id, count);
        BrowserSchedulerHostBridge.WakeHostIoWaiters();
        DrainEvents(_kernel);
        Assert.Empty(_transport.Replies);
    }

    private void AssertOrder(params HostIoOperation[] expected) =>
        Assert.Equal(expected, _transport.Started.Select(request => (HostIoOperation)request.Op));

    [Fact]
    public async Task CheckpointWaitsForEveryReaderIncludingAnInterruptedLane()
    {
        var first = NewTask();
        var second = NewTask();
        first.AssertCheckpointRunnable();
        second.AssertCheckpointRunnable();
        var a = _queue.ReadAsync(first, 7, 0, new byte[4096]);
        var b = _queue.ReadAsync(second, 7, 4096, new byte[4096]);
        AssertOrder(HostIoOperation.Read, HostIoOperation.Read);
        Assert.Throws<CheckpointNotQuiescentException>(first.AssertCheckpointRunnable);
        Assert.Throws<CheckpointNotQuiescentException>(second.AssertCheckpointRunnable);

        Assert.True(first.TrySetActiveWaitReason(WakeReason.Signal));
        DrainEvents(_kernel);
        Assert.True(a.IsCompleted);
        Assert.Equal(-(int)Errno.ERESTARTSYS, await a);
        Assert.Equal(_transport.Started[0].Id, Assert.Single(_transport.Cancelled));
        first.AssertCheckpointRunnable();
        Assert.Throws<CheckpointNotQuiescentException>(second.AssertCheckpointRunnable);

        Reply(1, 4096);
        Assert.True(b.IsCompleted);
        Assert.Equal(4096, await b);
        second.AssertCheckpointRunnable();
    }

    [Fact]
    public async Task DelayedFlushHoldsCloseWhileAnotherFileFinishes()
    {
        var flush = _queue.ExecuteAsync(NewTask(), HostIoOperation.Flush, 7, 0, default, default);
        var delay = Task.Delay(500);
        var close = _queue.ExecuteAsync(NewTask(), HostIoOperation.Close, 7, 0, default, default);
        byte[] bytes = [0, 0];
        var read = _queue.ReadAsync(NewTask(), 8, 0, bytes);
        AssertOrder(HostIoOperation.Flush, HostIoOperation.Read);
        Assert.Equal(8, _transport.Started[1].Ino);
        Reply(1, 1);
        Assert.True(read.IsCompleted);
        Assert.Equal(1, await read);
        Assert.Equal((byte)_transport.Started[1].Id, bytes[0]);
        Assert.Equal(0, bytes[1]);
        Assert.False(flush.IsCompleted);
        Assert.False(close.IsCompleted);

        await delay;
        Reply(0, 0);
        Assert.True(flush.IsCompleted);
        Assert.Equal(0, await flush);
        AssertOrder(HostIoOperation.Flush, HostIoOperation.Read, HostIoOperation.Close);
        Reply(2, 0);
        Assert.True(close.IsCompleted);
        Assert.Equal(0, await close);
        Assert.Empty(_transport.Cancelled);
    }

    [Fact]
    public async Task QueuedWriteOwnsItsBytesAndReturnsShortCountBeforeFollowingRead()
    {
        var first = _queue.ReadAsync(NewTask(), 7, 0, new byte[1]);
        byte[] source = [1, 2, 3];
        var write = _queue.ExecuteAsync(NewTask(), HostIoOperation.Write, 7, 0, source, default);
        source.AsSpan().Clear();
        var last = _queue.ReadAsync(NewTask(), 7, 0, new byte[1]);
        AssertOrder(HostIoOperation.Read);
        Reply(0, 1);
        Assert.True(first.IsCompleted);
        Assert.Equal(1, await first);
        AssertOrder(HostIoOperation.Read, HostIoOperation.Write);
        Assert.Equal(new byte[] { 1, 2, 3 }, _transport.Writes[_transport.Started[1].Id]);
        Reply(1, 2);
        Assert.True(write.IsCompleted);
        Assert.Equal(2, await write);
        AssertOrder(HostIoOperation.Read, HostIoOperation.Write, HostIoOperation.Read);
        Reply(2, 1);
        Assert.True(last.IsCompleted);
        Assert.Equal(1, await last);
    }

    [Fact]
    public async Task SignalCancelsQueuedWriteWithoutReplayingActiveWrite()
    {
        var writer = NewTask();
        var queued = NewTask();
        byte[] source = [1];
        var first = _queue.ExecuteAsync(writer, HostIoOperation.Write, 7, 0, source, default);
        var second = _queue.ExecuteAsync(queued, HostIoOperation.Write, 7, 0, source, default);
        var flush = _queue.ExecuteAsync(NewTask(), HostIoOperation.Flush, 7, 0, default, default);
        Assert.True(queued.TrySetActiveWaitReason(WakeReason.Signal));
        DrainEvents(_kernel);
        Assert.True(second.IsCompleted);
        Assert.Equal(-(int)Errno.ERESTARTSYS, await second);
        Assert.True(writer.TrySetActiveWaitReason(WakeReason.Signal));
        DrainEvents(_kernel);
        AssertOrder(HostIoOperation.Write);
        Assert.Empty(_transport.Cancelled);
        Reply(0, 1);
        Assert.True(first.IsCompleted);
        Assert.Equal(1, await first);
        AssertOrder(HostIoOperation.Write, HostIoOperation.Flush);
        Reply(1, 0);
        Assert.True(flush.IsCompleted);
        Assert.Equal(0, await flush);
        Assert.Empty(_transport.Cancelled);
    }

    [Fact]
    public async Task RejectedSubmissionReleasesNextBarrierWithoutWorkerNotification()
    {
        var read = _queue.ReadAsync(NewTask(), 7, 0, new byte[1]);
        _transport.Reject = HostIoOperation.Write;
        var write = _queue.ExecuteAsync(NewTask(), HostIoOperation.Write, 7, 0, new byte[1], default);
        var close = _queue.ExecuteAsync(NewTask(), HostIoOperation.Close, 7, 0, default, default);
        AssertOrder(HostIoOperation.Read);
        Reply(0, 1);
        Assert.True(read.IsCompleted);
        Assert.Equal(1, await read);
        Assert.True(write.IsCompleted);
        Assert.Equal(-(int)Errno.ENOSPC, await write);
        AssertOrder(HostIoOperation.Read, HostIoOperation.Write, HostIoOperation.Close);
        Reply(2, 0);
        Assert.True(close.IsCompleted);
        Assert.Equal(0, await close);
        Assert.Empty(_transport.Cancelled);
    }

    [Fact]
    public async Task BusyTransportRetriesOriginalTicketAndAccountsForWakeDelay()
    {
        _transport.Busy = true;
        var read = _queue.ReadAsync(NewTask(), 3, 0, new byte[1]);
        Assert.False(read.IsCompleted);
        Assert.Empty(_transport.Started);
        _transport.Busy = false;
        BrowserSchedulerHostBridge.WakeHostIoWaiters(_kernel);
        DrainEvents(_kernel);
        Assert.Equal(1, Assert.Single(_transport.Started).Id);
        _transport.Completion = System.Diagnostics.Stopwatch.GetTimestamp();
        Reply(0, 1);
        Assert.True(read.IsCompleted);
        Assert.Equal(1, await read);
        Assert.True(_queue.QueueTicks > 0);
        Assert.True(_queue.ServiceTicks > 0);
        Assert.True(_queue.WakeTicks > 0);
    }

    [Fact]
    public async Task AbandonedWriterRetainsByteBudgetAndBarrierUntilBackendAcknowledgesIt()
    {
        var writer = NewTask();
        var first = _queue.ExecuteAsync(writer, HostIoOperation.Write, 7, 0, new byte[65536], default, timeoutMs: 1000);
        var read = _queue.ReadAsync(NewTask(), 8, 0, new byte[1]);
        var close = _queue.ExecuteAsync(NewTask(), HostIoOperation.Close, 7, 0, default, default);
        AssertOrder(HostIoOperation.Write);
        var expiry = _kernel.TimerSystem.CaptureLiveTimers().Min(timer => timer.ExpirationTick);
        _kernel.TimerSystem.Advance(expiry + 1);
        DrainEvents(_kernel);
        Assert.True(first.IsCompleted);
        Assert.Equal(-(int)Errno.EIO, await first);
        AssertOrder(HostIoOperation.Write);
        Assert.Empty(_transport.Cancelled);
        Reply(0, 65536);
        AssertOrder(HostIoOperation.Write, HostIoOperation.Close, HostIoOperation.Read);
        Reply(1, 0);
        Reply(2, 1);
        Assert.True(close.IsCompleted && read.IsCompleted);
        Assert.Equal(0, await close);
        Assert.Equal(1, await read);
    }

    [Fact]
    public async Task QueuedMutationCannotStartAfterItsWaitTimesOut()
    {
        _transport.Busy = true;
        var writer = NewTask();
        var write = _queue.ExecuteAsync(writer, HostIoOperation.Write, 3, 0, new byte[1], default);
        var expiry = _kernel.TimerSystem.CaptureLiveTimers().Min(timer => timer.ExpirationTick);
        _kernel.TimerSystem.Advance(expiry + 1);
        _transport.Busy = false;
        DrainEvents(_kernel);
        Assert.True(write.IsCompleted);
        Assert.Equal(-(int)Errno.EIO, await write);
        Assert.Empty(_transport.Started);
    }

    [Fact]
    public async Task DisposingVolumeCancelsActiveReadOnceAndNeverDispatchesQueuedWrite()
    {
        byte[] bytes = [55];
        var read = _queue.ReadAsync(NewTask(), 7, 0, bytes);
        var write = _queue.ExecuteAsync(NewTask(), HostIoOperation.Write, 7, 0, bytes, default);
        var ticket = Assert.Single(_transport.Started).Id;
        _queue.Dispose();
        _queue.Dispose();
        _transport.Replies.Add(ticket, 1);
        DrainEvents(_kernel);
        Assert.True(read.IsCompleted);
        Assert.True(write.IsCompleted);
        Assert.Equal(-(int)Errno.EIO, await read);
        Assert.Equal(-(int)Errno.EIO, await write);
        Assert.Equal([ticket], _transport.Cancelled);
        AssertOrder(HostIoOperation.Read);
        Assert.Equal(55, bytes[0]);
    }
}
