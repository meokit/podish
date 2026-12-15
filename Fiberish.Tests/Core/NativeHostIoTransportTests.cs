#if FIBER_NATIVE_KERNEL
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Xunit;

namespace Fiberish.Tests.Core;

[Collection("BrowserSchedulerHost")]
public sealed class NativeHostIoTransportTests : IDisposable
{
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DrainEvents")]
    private static extern bool DrainEvents(KernelScheduler scheduler);

    private sealed class Lease : IDisposable
    {
        private int _releases;
        public int Releases => Volatile.Read(ref _releases);
        public void Dispose() => Interlocked.Increment(ref _releases);
    }

    private readonly MemoryRuntimeContext _memory = new();
    private readonly KernelScheduler _kernel = new();
    private readonly Fiberish.Core.Process _process;
    private readonly List<(Engine Cpu, FiberTask Task)> _tasks = [];

    public NativeHostIoTransportTests()
    {
        _process = TestRuntimeFactory.CreateProcess(100, _memory);
        _kernel.RegisterProcess(_process);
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
        foreach (var (cpu, task) in _tasks)
        {
            _kernel.DetachTask(task);
            cpu.Dispose();
        }
        _kernel.Dispose();
        _memory.Dispose();
    }

    private void PumpUntil(Func<bool> ready) =>
        Assert.True(SpinWait.SpinUntil(() =>
        {
            DrainEvents(_kernel);
            return ready();
        }, 5000));

    [Fact]
    public async Task StalledFlushBlocksSameFileCloseButNotAnotherFilesRead()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var trace = new ConcurrentQueue<HostIoOperation>();
        using var transport = new NativeHostIoTransport((request, bytes) =>
        {
            var op = (HostIoOperation)request.Op;
            trace.Enqueue(op);
            if (op == HostIoOperation.Flush)
            {
                started.Set();
                return release.Wait(15000) ? 0 : -(int)Errno.EIO;
            }
            if (op == HostIoOperation.Read)
            {
                bytes[0] = (byte)request.Ino;
                return 1;
            }
            return 0;
        });
        using var queue = new HostIoQueue(transport);
        var flush = queue.ExecuteAsync(NewTask(), HostIoOperation.Flush, 7, 0, default, default);
        ValueTask<int> close;
        try
        {
            Assert.True(started.Wait(5000));
            close = queue.ExecuteAsync(NewTask(), HostIoOperation.Close, 7, 0, default, default);
            byte[] destination = [11, 22];
            var read = queue.ReadAsync(NewTask(), 8, 0, destination);
            PumpUntil(() => read.IsCompleted);
            Assert.Equal(1, await read);
            Assert.Equal(new byte[] { 8, 22 }, destination);
            Assert.False(flush.IsCompleted);
            Assert.False(close.IsCompleted);
            Assert.Equal(new[] { HostIoOperation.Flush, HostIoOperation.Read }, trace.ToArray());
        }
        finally { release.Set(); }
        PumpUntil(() => flush.IsCompleted && close.IsCompleted);
        Assert.Equal(0, await flush);
        Assert.Equal(0, await close);
        Assert.Equal(new[] { HostIoOperation.Flush, HostIoOperation.Read, HostIoOperation.Close }, trace.ToArray());
    }

    [Fact]
    public async Task BurstUsesOnlyTheBoundedDedicatedThreads()
    {
        using var release = new ManualResetEventSlim();
        var threads = new ConcurrentDictionary<int, bool>();
        using var transport = new NativeHostIoTransport((_, _) =>
        {
            threads.TryAdd(Environment.CurrentManagedThreadId, Thread.CurrentThread.IsThreadPoolThread);
            return release.Wait(15000) ? 0 : -(int)Errno.EIO;
        });
        using var queue = new HostIoQueue(transport);
        var pending = new List<ValueTask<int>>();
        try
        {
            for (var i = 0; i < NativeIoQueue.Depth + 1; i++)
                pending.Add(queue.ExecuteAsync(NewTask(), HostIoOperation.Flush, i, 0, default, default));
            PumpUntil(() => threads.Count >= NativeHostIoTransport.WorkerCount);
            Assert.All(pending, operation => Assert.False(operation.IsCompleted));
        }
        finally { release.Set(); }
        PumpUntil(() => pending.All(operation => operation.IsCompleted));
        foreach (var operation in pending) Assert.Equal(0, await operation);
        Assert.Equal(NativeHostIoTransport.WorkerCount, threads.Count);
        Assert.DoesNotContain(true, threads.Values);
    }

    [Fact]
    public async Task FullPoolWakesAnotherSchedulerWithoutPollingTheBusyVolumes()
    {
        using var other = new KernelScheduler();
        using var started = new CountdownEvent(NativeHostIoTransport.WorkerCount);
        using var release = new ManualResetEventSlim();
        using var busy = new NativeHostIoTransport((_, _) =>
        {
            started.Signal();
            return release.Wait(15000) ? 0 : -(int)Errno.EIO;
        });
        var request = new NativeIoQueue.Submission(1, 0, 7, 0, (int)HostIoOperation.Flush);
        var volumes = new List<NativeHostIoTransport>();
        var leases = new Lease();
        var attempts = 0;
        using var target = new NativeHostIoTransport();
        using var queue = new HostIoQueue(target);
        ValueTask<int> pending;
        try
        {
            for (var i = 1; i <= NativeHostIoTransport.WorkerCount; i++)
                Assert.Equal(0, busy.Begin(other, request with { Id = i }, default));
            Assert.True(started.Wait(5000));
            // Each additional volume contributes up to Depth requests.
            // No completions on the first scheduler are delivered by the test.
            for (var i = 0; i < NativeHostIoTransport.WorkerCount; i++)
            {
                var volume = new NativeHostIoTransport((_, _) => 0);
                volumes.Add(volume);
                for (var id = 1; id <= NativeIoQueue.Depth; id++)
                    Assert.Equal(0, volume.Begin(other, request with { Id = id }, default));
            }
            pending = queue.ExecuteAsync(NewTask(), HostIoOperation.Flush, 7, 0, default, default,
                nativeOperation: (_, _) => Interlocked.Increment(ref attempts) - 1, nativeLease: leases);
            Assert.False(pending.IsCompleted);
            Assert.Equal(0, leases.Releases);
        }
        finally
        {
            release.Set();
            busy.Drain();
            foreach (var volume in volumes)
            {
                volume.Dispose();
                volume.Drain();
            }
        }
        PumpUntil(() => pending.IsCompleted);
        Assert.Equal(0, await pending);
        Assert.Equal(1, leases.Releases);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task TimedOutWriteKeepsItsBytesLeaseAndBarrierUntilPhysicalCompletion()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var lease = new Lease();
        byte[]? observed = null;
        var writes = 0;
        var closes = 0;
        using var transport = new NativeHostIoTransport((request, _) =>
        {
            if ((HostIoOperation)request.Op != HostIoOperation.Close) return -(int)Errno.EIO;
            Interlocked.Increment(ref closes);
            return 0;
        });
        using var queue = new HostIoQueue(transport);
        byte[] source = [1, 2, 3];
        var writer = NewTask();
        var write = queue.ExecuteAsync(writer, HostIoOperation.Write, 7, 0, source, default,
            nativeOperation: (_, bytes) =>
            {
                Interlocked.Increment(ref writes);
                started.Set();
                if (!release.Wait(15000)) return -(int)Errno.EIO;
                observed = bytes.ToArray();
                return 2;
            }, nativeLease: lease);
        ValueTask<int> close;
        try
        {
            Assert.True(started.Wait(5000));
            Array.Clear(source);
            var expiry = _kernel.TimerSystem.CaptureLiveTimers().Min(timer => timer.ExpirationTick);
            _kernel.TimerSystem.Advance(expiry + 1);
            PumpUntil(() => write.IsCompleted);
            Assert.Equal(-(int)Errno.EIO, await write);
            close = queue.ExecuteAsync(NewTask(), HostIoOperation.Close, 7, 0, default, default);
            DrainEvents(_kernel);
            Assert.False(close.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref closes));
            Assert.Equal(0, lease.Releases);
        }
        finally { release.Set(); }
        PumpUntil(() => close.IsCompleted);
        Assert.Equal(0, await close);
        Assert.Equal(new byte[] { 1, 2, 3 }, observed);
        Assert.Equal(1, writes);
        Assert.Equal(1, closes);
        Assert.Equal(1, lease.Releases);
    }

    [Fact]
    public async Task SignalReleasesQueuedLeaseButActiveReadOwnsItsLeaseAndDiscardsLateBytes()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var transport = new NativeHostIoTransport((_, _) => -(int)Errno.EIO);
        using var queue = new HostIoQueue(transport);
        var active = new Lease();
        var queued = new Lease();
        var reader = NewTask();
        var writer = NewTask();
        byte[] destination = [55];
        var read = queue.ExecuteAsync(reader, HostIoOperation.Read, 7, 0, default, destination,
            nativeOperation: (_, bytes) =>
            {
                started.Set();
                if (!release.Wait(15000)) return -(int)Errno.EIO;
                bytes[0] = 1;
                return 1;
            }, nativeLease: active);
        try
        {
            Assert.True(started.Wait(5000));
            var write = queue.ExecuteAsync(writer, HostIoOperation.Write, 7, 0, new byte[1], default,
                nativeOperation: (_, _) => 1, nativeLease: queued);
            Assert.True(writer.TrySetActiveWaitReason(WakeReason.Signal));
            PumpUntil(() => write.IsCompleted);
            Assert.Equal(-(int)Errno.ERESTARTSYS, await write);
            Assert.Equal(1, queued.Releases);
            Assert.True(reader.TrySetActiveWaitReason(WakeReason.Signal));
            PumpUntil(() => read.IsCompleted);
            Assert.Equal(-(int)Errno.ERESTARTSYS, await read);
            Assert.Equal(0, active.Releases);
        }
        finally { release.Set(); }
        PumpUntil(() => active.Releases != 0);
        Assert.Equal(1, active.Releases);
        Assert.Equal(55, destination[0]);
    }
}
#endif
