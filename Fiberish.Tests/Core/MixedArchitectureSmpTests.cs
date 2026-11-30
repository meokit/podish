#if FIBER_AARCH64_SMP && FIBER_GUEST_I386
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.Tests.Loader;
using Fiberish.VFS;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Core;

public class MixedArchitectureSmpTests
{
    private const uint Code = 0x100000;
    private const uint Source = 0x200000;
    private const uint Destination = 0x300000;
    private const uint Clock = 0x400000;
    private const int PageSize = LinuxConstants.PageSize;

    [Fact]
    public async Task MixedOwnerSeesPromotedSharedArmFaultPagesBeforeHandlingInterrupt()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(3);
        using var faultsEntered = new Barrier(2);
        var x86 = CreateTask(memory, scheduler, 96, GuestArchitecture.I386, X86Exit(42));
        uint[] instructions =
        [
            0xb9000149, // str w9, [x10]
            0xd28002e0, // mov x0, #23
            0xd2800ba8, // mov x8, #93 (exit)
            0xd4000001  // svc #0
        ];
        var bytes = new byte[instructions.Length * sizeof(uint)];
        for (var index = 0; index < instructions.Length; ++index)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * sizeof(uint)), instructions[index]);
        var arm = CreateTask(memory, scheduler, 97, GuestArchitecture.AArch64, bytes);
        Map(arm, Destination, 2 * PageSize, Protection.Read | Protection.Write);
        var other = await arm.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD |
                                         LinuxConstants.CLONE_SIGHAND), 0, 0, 0, 0);
        arm.CPU.WriteArmRegister(9, 19);
        arm.CPU.WriteArmRegister(10, Destination);
        other.CPU.WriteArmRegister(9, 71);
        other.CPU.WriteArmRegister(10, Destination + PageSize);
        arm.Process.Mem.ParallelDemandZeroFault = (_, _, installed) =>
        {
            if (!installed) Assert.True(faultsEntered.SignalAndWait(TimeSpan.FromSeconds(5)));
        };
        var checkedPages = false;
        var interrupt = x86.CPU.InterruptHandler!;
        x86.CPU.InterruptHandler = (engine, vector) =>
        {
            Assert.Equal(2L, memory.BackingPagePool.GetSharedParallelDemandZeroFaults());
            Span<byte> value = stackalloc byte[sizeof(uint)];
            Assert.True(arm.CPU.CopyFromUser(Destination, value));
            Assert.Equal(19u, BinaryPrimitives.ReadUInt32LittleEndian(value));
            Assert.True(arm.CPU.CopyFromUser(Destination + PageSize, value));
            Assert.Equal(71u, BinaryPrimitives.ReadUInt32LittleEndian(value));
            checkedPages = true;
            return interrupt(engine, vector);
        };

        scheduler.Run(10_000);

        Assert.True(checkedPages);
        Assert.True(x86.Exited);
        Assert.Equal(0, x86.LastVirtualCpu);
        Assert.All(new[] { arm, other }, task =>
        {
            Assert.True(task.Exited);
            Assert.Equal(23, task.ExitStatus);
            Assert.InRange(task.LastVirtualCpu, 1, 2);
        });
    }

    [Fact]
    public void I386StaysOnOwnerWhileArmExecutesAndRepFaultResumes()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(3);
        var ownerThread = Environment.CurrentManagedThreadId;
        byte[] copyAndExit =
        [
            0xf3, 0xa4,                   // rep movsb
            0xb8, 20, 0, 0, 0,            // mov eax, 20 (getpid)
            0xcd, 0x80,
            0xbb, 42, 0, 0, 0,            // mov ebx, 42
            0xb8, 1, 0, 0, 0,             // mov eax, 1 (exit)
            0xcd, 0x80
        ];
        var x86 = CreateTask(memory, scheduler, 100, GuestArchitecture.I386, copyAndExit);
        var anotherX86 = CreateTask(memory, scheduler, 101, GuestArchitecture.I386, X86Exit(13));
        var arm = CreateArmTask(memory, scheduler, 102);

        Map(x86, Source, 2 * PageSize, Protection.Read | Protection.Write);
        Map(x86, Destination, PageSize, Protection.Read | Protection.Write);
        Assert.True(x86.CPU.CopyToUser(Source + PageSize - 2, new byte[] { 7, 19 }));
        Assert.True(x86.CPU.CopyToUser(Destination, new byte[4]));
        x86.CPU.RegWrite(Reg.ESI, Source + PageSize - 2);
        x86.CPU.RegWrite(Reg.EDI, Destination);
        x86.CPU.RegWrite(Reg.ECX, 4);

        var armWorkers = ObserveArmClock(arm);
        var faults = new List<uint>();
        var oldFault = x86.CPU.ExtendedFaultHandler!;
        x86.CPU.ExtendedFaultHandler = (engine, address, access) =>
        {
            Assert.Equal(ownerThread, Environment.CurrentManagedThreadId);
            if (address == Source + PageSize)
            {
                // The owner joined its selected ARM worker before resolving
                // a native x86 fault. The worker already entered its SVC.
                Assert.Single(armWorkers);
                Assert.True(arm.UserCpuTimeNs > 0);
                faults.Add(engine.RegRead(Reg.ECX));
            }
            return oldFault(engine, address, access);
        };

        byte[] result = new byte[4];
        var oldInterrupt = x86.CPU.InterruptHandler!;
        x86.CPU.InterruptHandler = (engine, vector) =>
        {
            Assert.Equal(ownerThread, Environment.CurrentManagedThreadId);
            if (engine.RegRead(Reg.EAX) == 20)
                Assert.True(engine.CopyFromUser(Destination, result));
            return oldInterrupt(engine, vector);
        };

        scheduler.Run(10_000);
        Assert.All(new[] { x86, anotherX86, arm }, task => Assert.True(task.Exited));
        Assert.Equal(new[] { 42, 13, 23 }, new[] { x86.ExitStatus, anotherX86.ExitStatus, arm.ExitStatus });
        Assert.Equal(new uint[] { 2 }, faults);
        Assert.Equal(new byte[] { 7, 19, 0, 0 }, result);
#if !FIBER_I386_SMP
        Assert.Equal(0, x86.LastVirtualCpu);
        Assert.Equal(0, anotherX86.LastVirtualCpu);
        Assert.Equal(ownerThread, x86.LastGuestHostThreadId);
        Assert.Equal(ownerThread, anotherX86.LastGuestHostThreadId);
#endif
        Assert.NotEqual(ownerThread, Assert.Single(armWorkers));
        Assert.InRange(arm.LastVirtualCpu, 1, 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public unsafe void WritableResidentAliasExcludesOnlyTheMixedPair(bool armWrites)
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(3);
        var x86 = CreateTask(memory, scheduler, 110, GuestArchitecture.I386, X86Exit(42));
        var arm = CreateArmTask(memory, scheduler, 111);
        var independent = CreateArmTask(memory, scheduler, 112);
        var armWorkers = ObserveArmClock(arm);
        var independentWorkers = ObserveArmClock(independent);
        var exit = x86.CPU.InterruptHandler!;
        x86.CPU.InterruptHandler = (engine, vector) =>
        {
            Assert.Empty(armWorkers);
            Assert.Equal(0, arm.LastGuestHostThreadId);
            return exit(engine, vector);
        };
        var backing = NativeMemory.AlignedAlloc(PageSize, PageSize);
        try
        {
            Assert.True(x86.CPU.MemMapHostPage(Source, (nint)backing, armWrites ? (byte)5 : (byte)3));
            Assert.True(arm.CPU.MemMapHostPage(Destination, (nint)backing, armWrites ? (byte)3 : (byte)5));
            scheduler.Run(10_000);
            Assert.True(x86.Exited);
            Assert.True(arm.Exited);
            Assert.True(independent.Exited);
            Assert.Equal(42, x86.ExitStatus);
            Assert.Equal(23, arm.ExitStatus);
            Assert.Equal(23, independent.ExitStatus);
            Assert.NotEqual(Environment.CurrentManagedThreadId, Assert.Single(independentWorkers));
        }
        finally
        {
            NativeMemory.AlignedFree(backing);
        }
    }

    [Fact]
    public void X86ExecToArmQuiescesWorkerAndReplacesAddressSpace()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        var x86 = CreateTask(memory, scheduler, 120, GuestArchitecture.I386,
            [0xb8, 11, 0, 0, 0, 0xcd, 0x80, .. X86Exit(99)]);
        var arm = CreateArmTask(memory, scheduler, 121);
        var armWorkers = ObserveArmClock(arm);
        var oldMemory = x86.Process.Mem;
        MountTestRoot(memory, x86.Process.Syscalls);
        x86.Process.Syscalls.WriteFileInDetachedMount(x86.Process.Syscalls.RootMount!, "next",
            Elf64Image.Create(), 0x1ed);
        Map(x86, Source, PageSize, Protection.Read | Protection.Write);
        Assert.True(x86.CPU.CopyToUser(Source, "/next\0"u8));
        x86.CPU.RegWrite(Reg.EBX, Source);
        x86.CPU.RegWrite(Reg.ECX, 0);
        x86.CPU.RegWrite(Reg.EDX, 0);

        var ownerThread = Environment.CurrentManagedThreadId;
        var execCallbacks = 0;
        var oldInterrupt = x86.CPU.InterruptHandler!;
        x86.CPU.InterruptHandler = (engine, vector) =>
        {
            if (!engine.IsAArch64 && engine.RegRead(Reg.EAX) == 11)
            {
                Assert.Equal(ownerThread, Environment.CurrentManagedThreadId);
                Assert.NotEqual(ownerThread, Assert.Single(armWorkers));
                ++execCallbacks;
            }
            return oldInterrupt(engine, vector);
        };

        scheduler.Run(10_000);
        Assert.Equal(1, execCallbacks);
        Assert.True(x86.Exited);
        Assert.True(arm.Exited);
        Assert.Equal(42, x86.ExitStatus);
        Assert.Equal(23, arm.ExitStatus);
        Assert.NotSame(oldMemory, x86.Process.Mem);
        Assert.True(x86.CPU.IsAArch64);
    }

    [Fact]
    public void X86ForkAndWaitOperateAfterJoiningArmWorker()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        var x86 = CreateTask(memory, scheduler, 125, GuestArchitecture.I386,
        [
            0xb8, 2, 0, 0, 0,             // mov eax, 2 (fork)
            0xcd, 0x80,
            0x85, 0xc0,                   // test eax, eax
            0x74, 0x20,                   // jz child
            0x89, 0xc3,                   // mov ebx, eax (child pid)
            0xb9, 0, 0, 0x20, 0,          // mov ecx, Source (status)
            0x31, 0xd2,                   // xor edx, edx
            0xb8, 7, 0, 0, 0,             // mov eax, 7 (waitpid)
            0xcd, 0x80,
            0x8b, 0x1d, 0, 0, 0x20, 0,    // mov ebx, [Source]
            0xc1, 0xeb, 8,                // shr ebx, 8 (child exit status)
            0xb8, 1, 0, 0, 0,             // mov eax, 1 (exit)
            0xcd, 0x80,
            .. X86Exit(37)                // child
        ]);
        var arm = CreateArmTask(memory, scheduler, 126);
        var armWorkers = ObserveArmClock(arm);
        Map(x86, Source, PageSize, Protection.Read | Protection.Write);
        Assert.True(x86.CPU.CopyToUser(Source, new byte[4]));
        var ownerThread = Environment.CurrentManagedThreadId;
        var forkCallbacks = 0;
        var oldInterrupt = x86.CPU.InterruptHandler!;
        x86.CPU.InterruptHandler = (engine, vector) =>
        {
            if (engine.RegRead(Reg.EAX) == 2)
            {
                Assert.Equal(ownerThread, Environment.CurrentManagedThreadId);
                Assert.NotEqual(ownerThread, Assert.Single(armWorkers));
                ++forkCallbacks;
            }
            return oldInterrupt(engine, vector);
        };

        scheduler.Run(10_000);
        Assert.Equal(1, forkCallbacks);
        Assert.True(x86.Exited);
        Assert.True(arm.Exited);
        Assert.Equal(37, x86.ExitStatus);
        Assert.Equal(23, arm.ExitStatus);
        Assert.Equal(0, x86.LastVirtualCpu);
    }

    [Fact]
    public void UnprovenWritableFileViewExcludesMixedSchedulingBeforePagesAreResident()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        var x86 = CreateTask(memory, scheduler, 130, GuestArchitecture.I386, X86Exit(42));
        var arm = CreateArmTask(memory, scheduler, 131);
        var armWorkers = ObserveArmClock(arm);
        var syscalls = x86.Process.Syscalls;
        MountTestRoot(memory, syscalls);
        syscalls.WriteFileInDetachedMount(syscalls.RootMount!, "mapped", new byte[PageSize], 0x1ed);
        var (location, _) = syscalls.ResolvePath("/mapped", true);
        using var file = new LinuxFile(location.Dentry!, FileFlags.O_RDWR, location.Mount!);
        Assert.Equal((ulong)Source, x86.Process.Mem.Mmap(Source, PageSize, Protection.Read | Protection.Write,
            MapFlags.Shared | MapFlags.FixedNoReplace, file, 0, "[write-view]", x86.CPU));
        Assert.Equal((ulong)Destination, arm.Process.Mem.Mmap(Destination, PageSize, Protection.Read | Protection.Exec,
            MapFlags.Private | MapFlags.FixedNoReplace, file, 0, "[exec-view]", arm.CPU));
        Assert.False(x86.Process.Mem.PageMapping.TryGet(Source, out _));
        Assert.False(arm.Process.Mem.PageMapping.TryGet(Destination, out _));

        scheduler.Run(10_000);
        Assert.Equal(42, x86.ExitStatus);
        Assert.Equal(23, arm.ExitStatus);
        Assert.Empty(armWorkers);
        Assert.Equal(0, arm.LastVirtualCpu);
    }

    private static void MountTestRoot(MemoryRuntimeContext memory, SyscallManager syscalls)
    {
        var type = new FileSystemType
        {
            Name = "tmpfs",
            Factory = static _ => new Tmpfs(),
            FactoryWithContext = static (_, context) => new Tmpfs(memoryContext: context)
        };
        var root = type.CreateAnonymousFileSystem(memory).ReadSuper(type, 0, "mixed-test", null);
        syscalls.MountRoot(root, new SyscallManager.RootMountOptions
        {
            Source = "tmpfs", FsType = "tmpfs", Options = "rw"
        });
    }

    private static ConcurrentQueue<int> ObserveArmClock(FiberTask arm)
    {
        var observations = new ConcurrentQueue<int>();
        arm.Process.Syscalls.ParallelSyscallDispatching = (_, operation) =>
        {
            if (operation == X86SyscallNumbers.clock_gettime64)
                observations.Enqueue(Environment.CurrentManagedThreadId);
        };
        return observations;
    }

    private static FiberTask CreateArmTask(MemoryRuntimeContext memory, KernelScheduler scheduler, int tid)
    {
        uint[] instructions =
        [
            0x52804009, // mov w9, #512
            0x9100058c, // loop: add x12, x12, #1
            0x910009ad, // add x13, x13, #2
            0x91000dce, // add x14, x14, #3
            0x71000529, // subs w9, w9, #1
            0x54ffff81, // b.ne loop
            0xd2800e28, // mov x8, #113 (clock_gettime)
            0xd4000001, // svc #0
            0xd28002e0, // mov x0, #23
            0xd2800ba8, // mov x8, #93 (exit)
            0xd4000001  // svc #0
        ];
        var bytes = new byte[instructions.Length * sizeof(uint)];
        for (var index = 0; index < instructions.Length; ++index)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * sizeof(uint)), instructions[index]);
        var task = CreateTask(memory, scheduler, tid, GuestArchitecture.AArch64, bytes);
        Map(task, Clock, PageSize, Protection.Read | Protection.Write);
        Assert.True(task.CPU.CopyToUser(Clock, new byte[16]));
        task.CPU.WriteArmRegister(0, 1); // CLOCK_MONOTONIC
        task.CPU.WriteArmRegister(1, Clock);
        return task;
    }

    private static byte[] X86Exit(byte status) => [0xbb, status, 0, 0, 0, 0xb8, 1, 0, 0, 0, 0xcd, 0x80];

    private static FiberTask CreateTask(MemoryRuntimeContext memory, KernelScheduler scheduler, int tid,
        GuestArchitecture architecture, byte[] code)
    {
        var cpu = new Engine(memory);
        cpu.SelectArchitecture(architecture);
        var mm = new VMAManager(memory);
        var process = new Process(tid, mm, new SyscallManager(cpu, mm, 0));
        scheduler.RegisterProcess(process);
        var task = new FiberTask(tid, process, cpu, scheduler);
        Map(task, Code, PageSize, Protection.Read | Protection.Write);
        Assert.True(cpu.CopyToUser(Code, code));
        Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(mm, cpu, Code, PageSize,
            Protection.Read | Protection.Exec, process));
        cpu.InstructionPointer = Code;
        return task;
    }

    private static void Map(FiberTask task, uint address, uint size, Protection protection) =>
        Assert.Equal((ulong)address, task.Process.Mem.Mmap(address, size, protection,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[mixed-test]", task.CPU));
}
#endif
