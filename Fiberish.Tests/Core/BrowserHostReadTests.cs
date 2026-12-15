using System.Runtime.CompilerServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Xunit;

namespace Fiberish.Tests.Core;

[Collection("BrowserSchedulerHost")]
public sealed class BrowserHostReadTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DrainEvents")]
    private static extern bool DrainEvents(KernelScheduler scheduler);

    private sealed class Transport : IHostIoTransport
    {
        public readonly List<int> Cancelled = [];
        public int Ready;
        public int Last;
        public int Begin(KernelScheduler scheduler, NativeIoQueue.Submission request, ReadOnlySpan<byte> source)
        {
            Assert.Equal(9L, request.Ino);
            Assert.Equal(1, request.Length);
            Assert.Equal(1L << 33, request.Offset);
            Last = request.Id;
            return 0;
        }

        public int Poll(int id, Span<byte> destination)
        {
            if (id != Ready) return -(int)Errno.EAGAIN;
            destination[0] = (byte)id;
            return 1;
        }

        public void Cancel(int id) => Cancelled.Add(id);
    }

    [Fact]
    public async Task CoalescedWakeChecksTicketBeforeCopyAndRetirementCancelsOnlyLiveRead()
    {
        using var memory = new MemoryRuntimeContext();
        using var kernel = new KernelScheduler();
        using var cpu1 = new Engine(memory);
        using var cpu2 = new Engine(memory);
        var process = TestRuntimeFactory.CreateProcess(100, memory);
        kernel.RegisterProcess(process);
        var first = new FiberTask(101, process, cpu1, kernel);
        var second = new FiberTask(102, process, cpu2, kernel);
        var transport = new Transport();
        using var reads = new HostIoQueue(transport);
        byte[] a = [0], b = [0];
        var slow = reads.ReadAsync(first, 9, 1L << 33, a);
        var fast = reads.ReadAsync(second, 9, 1L << 33, b);
        Assert.False(fast.IsCompleted);
        transport.Ready = transport.Last;
        BrowserSchedulerHostBridge.WakeHostIoWaiters();
        DrainEvents(kernel);
        Assert.True(fast.IsCompleted);
        Assert.Equal(1, await fast);
        Assert.Equal(2, b[0]);
        Assert.False(slow.IsCompleted);
        kernel.DetachTask(first);
        transport.Ready = 1;
        BrowserSchedulerHostBridge.WakeHostIoWaiters();
        DrainEvents(kernel);
        Assert.Equal([1], transport.Cancelled);
        Assert.Equal(0, a[0]);
    }

    [Fact]
    public async Task SaturationRelievesBackpressureWhenActiveReadIsCancelledWithoutAnIrq()
    {
        using var memory = new MemoryRuntimeContext();
        using var kernel = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(100, memory);
        kernel.RegisterProcess(process);
        var transport = new Transport();
        using var reads = new HostIoQueue(transport);
        var cpus = new List<Engine>();
        var tasks = new List<FiberTask>();
        var pending = new List<ValueTask<int>>();
        try
        {
            // Sixteen active, sixteen queued and one waiting for admission.
            for (var i = 0; i < 33; i++)
            {
                cpus.Add(new Engine(memory));
                tasks.Add(new FiberTask(101 + i, process, cpus[i], kernel));
                pending.Add(reads.ReadAsync(tasks[i], 9, 1L << 33, new byte[1]));
                Assert.False(pending[i].IsCompleted);
            }
            Assert.Equal(16, transport.Last);
            for (var i = 0; i < 17; i++)
            {
                Assert.True(tasks[i].TrySetActiveWaitReason(WakeReason.Signal));
                DrainEvents(kernel);
                Assert.True(pending[i].IsCompleted);
                Assert.Equal(-(int)Errno.ERESTARTSYS, await pending[i]);
                Assert.Equal(17 + i, transport.Last);
            }
            transport.Ready = 33;
            BrowserSchedulerHostBridge.WakeHostIoWaiters();
            DrainEvents(kernel);
            Assert.True(pending[32].IsCompleted);
            Assert.Equal(1, await pending[32]);
            Assert.Equal(Enumerable.Range(1, 17), transport.Cancelled);
        }
        finally
        {
            foreach (var task in tasks) kernel.DetachTask(task);
            foreach (var cpu in cpus) cpu.Dispose();
        }
    }

    [Theory]
    [InlineData(WakeReason.Signal, Errno.ERESTARTSYS)]
    [InlineData(WakeReason.Timer, Errno.EIO)]
    public async Task InterruptRetiresTicketBeforeNextRead(WakeReason reason, Errno expected)
    {
        using var memory = new MemoryRuntimeContext();
        using var kernel = new KernelScheduler();
        using var cpu = new Engine(memory);
        var task = new FiberTask(101, TestRuntimeFactory.CreateProcess(100, memory), cpu, kernel);
        var transport = new Transport();
        using var reads = new HostIoQueue(transport);
        byte[] data = [0];
        var read = reads.ReadAsync(task, 9, 1L << 33, data);
        Assert.False(read.IsCompleted);
        Assert.True(task.TrySetActiveWaitReason(reason));
        DrainEvents(kernel);
        Assert.True(read.IsCompleted);
        Assert.Equal(-(int)expected, await read);
        Assert.Equal([1], transport.Cancelled);
        Assert.Equal(0, data[0]);
        transport.Ready = 2;
        Assert.Equal(1, await reads.ReadAsync(task, 9, 1L << 33, data));
        Assert.Equal(2, data[0]);
        Assert.Equal([1], transport.Cancelled);
    }
}
