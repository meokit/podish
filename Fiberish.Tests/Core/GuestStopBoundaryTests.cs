#if FIBER_AARCH64_SMP && FIBER_NATIVE_KERNEL && !PODISH_BROWSER_SYNC
using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Core;

[Collection("BrowserSchedulerHost")]
public sealed class GuestStopBoundaryTests
{
    private const ulong Code = 0x100000;
    private const ulong Data = 0x200000;
    private const uint PageSize = LinuxConstants.PageSize;
    private const uint RequesterRequest = 0x1234;
    private const ulong RequesterArg = 0x1122334455667788UL;
    private const uint PeerRequest = 0x2222;
    private const ulong PeerArg = 0x8877665544332211UL;
    private const uint IoctlSvc = 29;
    private const long RunBudgetTicks = 5_000;
    private const long DrainBudgetTicks = 1_000;

    // B28 boundary under test: the managed host queue accepted the scalar ioctl
    // into the Rust FIFO and invoked IAsyncIoctl once. Holding its pending
    // ValueTask keeps only that task's PendingSyscall outstanding; the C# host
    // pump has returned after starting the driver. Both affine native AArch64
    // tasks must complete before the held reply is released, then the requester
    // consumes the exact scalar result once.
    [Fact(Timeout = 15000)]
    public void HeldHostDriverReplyAllowsAffineGuestProgressBeforeExactOnceRelease()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        var driver = new HeldDriver();
        var requester = CreateIoctlGuest(memory, scheduler, driver, 300, 0x401,
            "stop-boundary-requester", RequesterRequest, RequesterArg);

        MarkerGuest? same = null;
        MarkerGuest? peer = null;
        Exception? setupError = null;
        var releaseCheckScheduled = 0;

        var preReleaseChecks = 0;
        var preReleaseActive = -1;
        var preReleaseQueued = -1;
        var preReleaseCalls = -1;
        var requesterPendingBeforeRelease = false;
        var requesterExitedBeforeRelease = true;
        var requesterStatusBeforeRelease = FiberTaskStatus.Terminated;
        var requesterLastCpuBeforeRelease = -1;
        var requesterCounterBeforeRelease = -1;
        var requesterRetiredBeforeRelease = true;
        var sameProgressedBeforeRelease = false;
        var peerProgressedBeforeRelease = false;

        void CaptureAndRelease()
        {
            preReleaseChecks++;
            preReleaseCalls = driver.CallCount;
            requesterPendingBeforeRelease = requester.Task.PendingSyscall != null;
            requesterExitedBeforeRelease = requester.Task.Exited;
            requesterStatusBeforeRelease = requester.Task.Status;
            requesterLastCpuBeforeRelease = requester.Task.LastVirtualCpu;
            requesterCounterBeforeRelease = ReadWord(requester.Task, Data);
            requesterRetiredBeforeRelease = requester.RetireCount != 0;
            sameProgressedBeforeRelease = same!.RetireCount == 1 && same.Marker == 42 &&
                                          same.ExitStatus == 42 && same.LastCpu == 0;
            peerProgressedBeforeRelease = peer!.RetireCount == 1 && peer.Marker == 43 &&
                                          peer.ExitStatus == 43 && peer.LastCpu == 1;
            preReleaseActive = scheduler.HostDriverActiveOperations;
            preReleaseQueued = scheduler.HostDriverQueuedOperations;
            driver.TryRelease(77);
        }

        void ScheduleReleaseAfterBothRetire()
        {
            if (same is null || peer is null || same.RetireCount + peer.RetireCount != 2) return;
            if (Interlocked.Exchange(ref releaseCheckScheduled, 1) != 0) return;
            scheduler.ScheduleLocal(CaptureAndRelease);
        }

        driver.Started = () =>
        {
            try
            {
                same = CreateMarkerGuest(memory, scheduler, 301, 42, affinity: 1UL);
                same.Task.Retiring += _ => ScheduleReleaseAfterBothRetire();
                peer = CreateMarkerGuest(memory, scheduler, 302, 43, affinity: 2UL);
                peer.Task.Retiring += _ => ScheduleReleaseAfterBothRetire();
            }
            catch (Exception error)
            {
                setupError = error;
                driver.TryRelease(-(int)Errno.EIO);
            }
        };

        RunAndDrain(scheduler, driver);
        if (setupError != null) ExceptionDispatchInfo.Capture(setupError).Throw();

        Assert.Equal(1, preReleaseChecks);
        Assert.Equal(1, preReleaseActive);
        Assert.Equal(0, preReleaseQueued);
        Assert.Equal(1, preReleaseCalls);
        Assert.True(requesterPendingBeforeRelease);
        Assert.False(requesterExitedBeforeRelease);
        Assert.Equal(FiberTaskStatus.Waiting, requesterStatusBeforeRelease);
        Assert.Equal(0, requesterLastCpuBeforeRelease);
        Assert.Equal(0, requesterCounterBeforeRelease);
        Assert.False(requesterRetiredBeforeRelease);
        Assert.True(sameProgressedBeforeRelease);
        Assert.True(peerProgressedBeforeRelease);

        AssertSingleDelivery(requester, driver, RequesterRequest, RequesterArg, 77);
        Assert.Equal(0, scheduler.HostDriverQueuedOperations);
        Assert.Equal(0, scheduler.HostDriverActiveOperations);
        AssertClosed(requester.File);
    }

    // B28 queued cancellation boundary: a second real guest request is admitted
    // to the Rust FIFO behind the active held driver, then its task retires
    // before that ticket starts. Admission is proven by queue counts (1 active,
    // 1 queued); retirement must cancel queued work while leaving active work
    // held, then the first reply may resume only the first requester.
    [Fact(Timeout = 15000)]
    public void QueuedHostDriverRequestIsCanceledBeforeHeldReplyReleases()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        var driver = new HeldDriver();
        var requester = CreateIoctlGuest(memory, scheduler, driver, 320, 0x411,
            "stop-boundary-active", RequesterRequest, RequesterArg);

        IoctlGuest? peer = null;
        Exception? setupError = null;
        var queuedBeforeCancel = -1;
        var activeBeforeCancel = -1;
        var callCountBeforeCancel = -1;
        var peerPendingBeforeCancel = false;
        var requesterPendingWhenPeerCanceled = false;
        var queuedAfterCancel = -1;
        var activeAfterCancel = -1;
        var peerPendingClearedAfterCancel = false;
        var peerRetiredAtCancel = false;

        void CancelQueuedPeerAndRelease()
        {
            callCountBeforeCancel = driver.CallCount;
            peerPendingBeforeCancel = peer!.Task.PendingSyscall != null &&
                                      peer.Task.Status == FiberTaskStatus.Waiting;
            requesterPendingWhenPeerCanceled = requester.Task.PendingSyscall != null &&
                                               !requester.Task.Exited;
            queuedBeforeCancel = scheduler.HostDriverQueuedOperations;
            activeBeforeCancel = scheduler.HostDriverActiveOperations;
            if (!peer.Task.Exited && !peer.Task.IsRetiring) scheduler.DetachTask(peer.Task);
            queuedAfterCancel = scheduler.HostDriverQueuedOperations;
            activeAfterCancel = scheduler.HostDriverActiveOperations;
            peerPendingClearedAfterCancel = peer.Task.PendingSyscall == null;
            peerRetiredAtCancel = peer.RetireCount == 1;
            driver.TryRelease(77);
        }

        driver.Started = () =>
        {
            try
            {
                var created = CreateIoctlGuest(memory, scheduler, driver, 321, 0x412,
                    "stop-boundary-queued", PeerRequest, PeerArg);
                peer = created;
                var original = created.Task.CPU.InterruptHandler!;
                created.Task.CPU.InterruptHandler = (engine, vector) =>
                {
                    var isIoctl = vector == 0x80 && engine.IsAArch64 &&
                                  engine.ReadArmRegister(8) == IoctlSvc;
                    var handled = original(engine, vector);
                    if (isIoctl) scheduler.ScheduleLocal(CancelQueuedPeerAndRelease);
                    return handled;
                };
            }
            catch (Exception error)
            {
                setupError = error;
                driver.TryRelease(-(int)Errno.EIO);
            }
        };

        RunAndDrain(scheduler, driver);
        if (setupError != null) ExceptionDispatchInfo.Capture(setupError).Throw();

        Assert.Equal(1, queuedBeforeCancel);
        Assert.Equal(1, activeBeforeCancel);
        Assert.Equal(1, callCountBeforeCancel);
        Assert.True(peerPendingBeforeCancel);
        Assert.True(requesterPendingWhenPeerCanceled);
        Assert.Equal(0, queuedAfterCancel);
        Assert.Equal(1, activeAfterCancel);
        Assert.True(peerPendingClearedAfterCancel);
        Assert.True(peerRetiredAtCancel);
        Assert.NotNull(peer);
        Assert.Equal(1, peer!.RetireCount);

        AssertSingleDelivery(requester, driver, RequesterRequest, RequesterArg, 77);
        Assert.Equal(0, scheduler.HostDriverQueuedOperations);
        Assert.Equal(0, scheduler.HostDriverActiveOperations);
        AssertClosed(requester.File);
        AssertClosed(peer.File);
    }

    private static void RunAndDrain(KernelScheduler scheduler, HeldDriver driver)
    {
        Exception? original = null;
        var deadline = scheduler.CurrentTick + RunBudgetTicks;
        try
        {
            scheduler.Run(deadline);
        }
        catch (Exception error)
        {
            original = error;
        }
        finally
        {
            driver.TryRelease(-(int)Errno.EIO);
        }

        var timedOut = original is null && scheduler.CurrentTick >= deadline;
        Exception? cleanupError = null;
        try
        {
            scheduler.Running = true;
            scheduler.Run(scheduler.CurrentTick + DrainBudgetTicks);
        }
        catch (Exception error)
        {
            cleanupError = error;
        }

        if (original != null) ExceptionDispatchInfo.Capture(original).Throw();
        if (timedOut)
            throw new TimeoutException(
                $"Guest stop-boundary scenario did not complete within {RunBudgetTicks} ms.", cleanupError);
        if (cleanupError != null) ExceptionDispatchInfo.Capture(cleanupError).Throw();
    }

    private static void AssertSingleDelivery(IoctlGuest guest, HeldDriver driver, uint request,
        ulong arg, int expected)
    {
        Assert.Equal(1, guest.RetireCount);
        Assert.Equal(expected, guest.ExitStatus);
        Assert.Equal((ulong)expected, guest.Result);
        Assert.Equal(1, guest.CounterAtRetirement);
        Assert.Equal(1, driver.CallCount);
        Assert.Equal(0, driver.ExtraCalls);
        Assert.Same(guest.Task, driver.CallTask);
        Assert.Same(guest.File, driver.CallFile);
        Assert.Equal(request, driver.CallRequest);
        Assert.Equal(arg, driver.CallArg);
    }

    private static void AssertClosed(LinuxFile file)
    {
        Assert.Equal(0, file.ReferenceCount);
        Assert.True(file.IsClosed);
    }

    private static IoctlGuest CreateIoctlGuest(MemoryRuntimeContext memory, KernelScheduler scheduler,
        HeldDriver driver, int tid, ulong ino, string name, uint request, ulong arg, ulong affinity = 1UL)
    {
        var task = CreateGuest(memory, scheduler, tid, RequesterCode());
        task.Affinity = affinity;
        var file = OpenDriverFile(task, driver, ino, name);
        var fd = task.Process.Syscalls.AllocFD(file);
        task.CPU.WriteArmRegister(0, (ulong)fd);
        task.CPU.WriteArmRegister(1, request);
        task.CPU.WriteArmRegister(2, arg);
        task.CPU.WriteArmRegister(8, IoctlSvc);
        return new IoctlGuest(task, file);
    }

    private static MarkerGuest CreateMarkerGuest(MemoryRuntimeContext memory, KernelScheduler scheduler,
        int tid, int code, ulong affinity)
    {
        var task = CreateGuest(memory, scheduler, tid, ExitCode(code));
        task.Affinity = affinity;
        return new MarkerGuest(task);
    }

    private static LinuxFile OpenDriverFile(FiberTask task, HeldDriver driver, ulong ino, string name)
    {
        var syscalls = task.Process.Syscalls;
        var inode = new ControlledInode(driver)
        {
            SuperBlock = syscalls.MemfdSuperBlock,
            Type = InodeType.CharDev,
            Ino = ino,
            Mode = 0x1b6
        };
        return new LinuxFile(
            new Dentry(FsName.FromString(name), inode, null, syscalls.MemfdSuperBlock),
            FileFlags.O_RDWR, syscalls.AnonMount);
    }

    private static int ReadWord(FiberTask task, ulong address)
    {
        Span<byte> word = stackalloc byte[sizeof(uint)];
        return task.CPU.CopyFromUser(address, word)
            ? BinaryPrimitives.ReadInt32LittleEndian(word)
            : -1;
    }

    private static FiberTask CreateGuest(MemoryRuntimeContext memory, KernelScheduler scheduler, int tid, byte[] code)
    {
        var cpu = new Engine(memory);
        cpu.SelectArchitecture(GuestArchitecture.AArch64);
        var mm = new VMAManager(memory);
        var syscalls = new SyscallManager(cpu, mm, 0);
        var process = new Process(tid, mm, syscalls);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(tid, process, cpu, scheduler);
        Assert.Equal(Code, mm.Mmap(Code, PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0,
            "[guest-stop-boundary-code]", cpu));
        Assert.True(cpu.CopyToUser(Code, code));
        Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(mm, cpu, Code, PageSize,
            Protection.Read | Protection.Exec, process));
        Assert.Equal(Data, mm.Mmap(Data, PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0,
            "[guest-stop-boundary-data]", cpu));
        Assert.True(cpu.CopyToUser(Data, new byte[8]));
        cpu.InstructionPointer = Code;
        return task;
    }

    private static byte[] RequesterCode() => Words(
        0xd4000001, // svc #0: ioctl, result stays in x0
        0xd2a0040a, // movz x10, #0x20, lsl #16 (Data)
        0xb940014b, // ldr w11, [x10]
        0x1100056b, // add w11, w11, #1
        0xb900014b, // str w11, [x10]
        0xd2800ba8, // mov x8, #93 (exit)
        0xd4000001  // svc #0 -> exit(result)
    );

    private static byte[] ExitCode(int code) => Words(
        0xd2a0040a, // movz x10, #0x20, lsl #16 (Data)
        0x52800000u | ((uint)code << 5) | 11u, // movz w11, #code
        0xb900014b, // str w11, [x10]
        0xd2800000u | ((uint)code << 5), // mov x0, #code
        0xd2800ba8, // mov x8, #93 (exit)
        0xd4000001  // svc #0
    );

    private static byte[] Words(params uint[] instructions)
    {
        var bytes = new byte[instructions.Length * sizeof(uint)];
        for (var index = 0; index < instructions.Length; ++index)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * sizeof(uint)), instructions[index]);
        return bytes;
    }

    private sealed class IoctlGuest
    {
        private readonly FiberTask _task;

        internal IoctlGuest(FiberTask task, LinuxFile file)
        {
            _task = task;
            File = file;
            task.Retiring += _ =>
            {
                RetireCount++;
                ExitStatus = task.ExitStatus;
                Result = task.CPU.ReadArmRegister(0);
                CounterAtRetirement = ReadWord(task, Data);
            };
        }

        internal FiberTask Task => _task;
        internal LinuxFile File { get; }
        internal int RetireCount { get; private set; }
        internal int ExitStatus { get; private set; }
        internal ulong Result { get; private set; }
        internal int CounterAtRetirement { get; private set; } = -1;
    }

    private sealed class MarkerGuest
    {
        private readonly FiberTask _task;

        internal MarkerGuest(FiberTask task)
        {
            _task = task;
            task.Retiring += _ =>
            {
                RetireCount++;
                ExitStatus = task.ExitStatus;
                LastCpu = task.LastVirtualCpu;
                Marker = ReadWord(task, Data);
            };
        }

        internal FiberTask Task => _task;
        internal int RetireCount { get; private set; }
        internal int ExitStatus { get; private set; }
        internal int LastCpu { get; private set; } = -1;
        internal int Marker { get; private set; } = -1;
    }

    private sealed class ControlledInode(HeldDriver driver) : Inode, IAsyncIoctl
    {
        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong arg) => -(int)Errno.ENOTTY;
        public ValueTask<int> IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong arg) =>
            driver.IoctlAsync(file, task, request, arg);
    }

    private sealed class HeldDriver : IAsyncIoctl
    {
        private readonly TaskCompletionSource<int> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        private int _released;

        internal Action? Started { get; set; }
        internal int CallCount => Volatile.Read(ref _calls);
        internal int ExtraCalls => Math.Max(0, CallCount - 1);
        internal LinuxFile? CallFile { get; private set; }
        internal FiberTask? CallTask { get; private set; }
        internal uint CallRequest { get; private set; }
        internal ulong CallArg { get; private set; }

        public ValueTask<int> IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong arg)
        {
            if (Interlocked.Increment(ref _calls) != 1)
                return ValueTask.FromResult(-(int)Errno.EIO);
            CallFile = file;
            CallTask = task;
            CallRequest = request;
            CallArg = arg;
            Started?.Invoke();
            return new ValueTask<int>(_completion.Task);
        }

        internal bool TryRelease(int result)
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return false;
            _completion.TrySetResult(result);
            return true;
        }
    }
}
#endif
