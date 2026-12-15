#if FIBER_I386_SMP
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Core;

public sealed class I386SmpTests
{
    private const uint Code = 0x0010_0000;
    private const uint Data = 0x0020_0000;
    private const uint PageSize = LinuxConstants.PageSize;

    [Fact]
    public void HostExecutableFaultKeepsOneCoherentInodePage()
    {
        var root = Directory.CreateTempSubdirectory("podish-i386-host-rx-").FullName;
        try
        {
            var path = Path.Combine(root, "text.bin");
            var bytes = new byte[3 * PageSize];
            byte[] code = [0xb8, 17, 0, 0, 0, 0xeb, 0xfe];
            code.CopyTo(bytes, (int)PageSize);
            File.WriteAllBytes(path, bytes);

            using var memory = new MemoryRuntimeContext();
            using var scheduler = new KernelScheduler(2);
            var task = CreateTask(memory, scheduler, 400, [0xf4]);
            var mm = task.Process.Mem;
            var sys = task.Process.Syscalls;
            sys.MountRootHostfs(root);
            var location = sys.PathWalkWithFlags("/text.bin", LookupFlags.FollowSymlink);
            Assert.True(location.IsValid);
            using var file = new LinuxFile(location.Dentry!, FileFlags.O_RDWR, location.Mount!);
            var inode = Assert.IsType<HostInode>(file.OpenedInode);
            var alreadyCached = inode.AcquireMappingPage(file, 0, 0, PageCacheAccessMode.Read, (int)PageSize);
            Assert.NotEqual(nint.Zero, alreadyCached);
            const uint exec = Code + PageSize;
            const uint warmExec = Code + 2 * PageSize;
            const uint alias = Data + PageSize;
            const uint readOnly = Data + 2 * PageSize;
            var rx = Protection.Read | Protection.Exec;
            var map = MapFlags.FixedNoReplace;
            Assert.Equal((ulong)exec, ProcessAddressSpaceSync.Mmap(mm, task.CPU, exec, PageSize,
                rx, map | MapFlags.Private, file, PageSize, "host-text", task.Process));
            Assert.Equal((ulong)alias, ProcessAddressSpaceSync.Mmap(mm, task.CPU, alias, PageSize,
                Protection.Read | Protection.Write, map | MapFlags.Shared, file, PageSize, "host-alias", task.Process));
            Assert.Equal((ulong)warmExec, ProcessAddressSpaceSync.Mmap(mm, task.CPU, warmExec, PageSize,
                rx, map | MapFlags.Private, file, 0, "warm-host-text", task.Process));
            Assert.Equal(FaultResult.Handled, mm.HandleFaultDetailed(warmExec, false, task.CPU));
            Assert.True(mm.PageMapping.TryGet(warmExec, out var warmBacking));
            Assert.Equal(alreadyCached, warmBacking);
            Assert.Equal((ulong)readOnly, ProcessAddressSpaceSync.Mmap(mm, task.CPU, readOnly, PageSize,
                Protection.Read, map | MapFlags.Private, file, 2 * PageSize, "host-rodata", task.Process));
            Assert.Equal(FaultResult.Handled, mm.HandleFaultDetailed(readOnly, false, task.CPU));
            Assert.True(inode.TryGetMappingPageRecord(2, out var readOnlyRecord));
            Assert.Equal(FilePageBackingKind.AllocatedPageCache, readOnlyRecord.BackingKind);

            Assert.Equal(FaultResult.Handled, mm.HandleFaultDetailed(exec, false, task.CPU));
            Assert.True(inode.TryGetMappingPageRecord(1, out var record));
            Assert.Equal(FilePageBackingKind.AllocatedPageCache, record.BackingKind);
            Assert.Equal(FaultResult.Handled, mm.HandleFaultDetailed(alias, false, task.CPU));
            Assert.True(mm.PageMapping.TryGet(alias, out var aliased));
            Assert.Equal(record.Ptr, aliased);
            task.CPU.InstructionPointer = exec;
            Assert.True(task.CPU.CanRunParallelI386);
            task.CPU.Run(maxInsts: 5);
            Assert.Equal(17u, task.CPU.RegRead(Reg.EAX));

            Assert.Equal(1, inode.WriteFromHost(task, file, new byte[] { 42 }, PageSize + 1));
            ProcessAddressSpaceSync.NotifyFileContentChanged(mm, task.CPU, inode, PageSize + 1, 1, task.Process);
            task.CPU.InstructionPointer = exec;
            task.CPU.Run(maxInsts: 5);
            Assert.Equal(42u, task.CPU.RegRead(Reg.EAX));

            Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(mm, task.CPU, exec, PageSize,
                Protection.Read, task.Process));
            Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(mm, task.CPU, exec, PageSize, rx, task.Process));
            Assert.True(mm.PageMapping.TryGet(exec, out var restored));
            Assert.Equal(aliased, restored);
            Assert.Equal(0, inode.Truncate(PageSize, new FileMutationContext(mm, task.CPU)));
            Assert.False(mm.PageMapping.TryGet(exec, out _));
            Assert.False(mm.PageMapping.TryGet(alias, out _));
            Assert.Equal(FaultResult.BusError, mm.HandleFaultDetailed(exec, false, task.CPU));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public unsafe void UnqualifiedExecutableBackingUsesAnOrdinaryOwnerSlice()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        byte[] code = [0xb9, 0, 0x10, 0, 0, 0x49, 0x75, 0xfd,
                       0xb8, 1, 0, 0, 0, 0xbb, 42, 0, 0, 0, 0xcd, 0x80];
        var task = CreateTask(memory, scheduler, 400, code);
        var peer = CreateTask(memory, scheduler, 401, code);
        var backing = NativeMemory.AlignedAlloc(PageSize, PageSize);
        try
        {
            code.CopyTo(new Span<byte>(backing, (int)PageSize));
            Assert.True(task.CPU.MemMapHostPage(Code, (nint)backing, 5));
            Assert.False(task.CPU.CanRunParallelI386);
            var handler = task.CPU.InterruptHandler!;
            var checkedSolo = false;
            task.CPU.InterruptHandler = (engine, vector) =>
            {
                Assert.Equal(0, peer.LastGuestHostThreadId);
                checkedSolo = true;
                return handler(engine, vector);
            };

            scheduler.Run(5_000);

            Assert.True(checkedSolo);
            Assert.Equal(42, task.ExitStatus);
            Assert.Equal(42, peer.ExitStatus);
        }
        finally
        {
            NativeMemory.AlignedFree(backing);
        }
    }

    [Fact]
    public unsafe void CrossAddressSpaceWritableExecutableAliasExcludesThePair()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        byte[] exit = [0xb8, 1, 0, 0, 0, 0xbb, 42, 0, 0, 0, 0xcd, 0x80];
        var writer = CreateTask(memory, scheduler, 400, exit);
        var executor = CreateTask(memory, scheduler, 401, exit);
        var owner = Environment.CurrentManagedThreadId;
        var backing = NativeMemory.AlignedAlloc(PageSize, PageSize);
        try
        {
            Assert.True(writer.CPU.MemMapHostPage(Data + PageSize, (nint)backing, 3));
            Assert.True(executor.CPU.MemMapHostPage(Data + 2 * PageSize, (nint)backing, 5));
            var handler = writer.CPU.InterruptHandler!;
            var checkedIsolation = false;
            writer.CPU.InterruptHandler = (engine, vector) =>
            {
                Assert.Equal(owner, writer.LastGuestHostThreadId);
                Assert.Equal(0, executor.LastGuestHostThreadId);
                checkedIsolation = true;
                return handler(engine, vector);
            };

            scheduler.Run(5_000);

            Assert.True(checkedIsolation);
            Assert.Equal(42, writer.ExitStatus);
            Assert.Equal(42, executor.ExitStatus);
        }
        finally
        {
            NativeMemory.AlignedFree(backing);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task I386GuestLanesCommitAtomicUpdatesAndReplaySyscallsOnOwner(bool sharedMemory)
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        var taskCode = new byte[]
        {
            0xb9, 0x20, 0x4e, 0, 0,             // mov ecx,20000
            0xf0, 0xff, 0x05, 0, 0, 0x20, 0,   // lock inc dword ptr [Data]
            0x49, 0x75, 0xf6,                   // dec ecx; jnz lock inc
            0x89, 0xfb, 0x31, 0xc9, 0x31, 0xd2, // mov ebx,edi; xor ecx,ecx; xor edx,edx
            0xb8, 0x3e, 1, 0, 0, 0xcd, 0x80,   // getcpu(edi,null,null)
            0xb8, 1, 0, 0, 0, 0xbb, 42, 0, 0, 0, 0xcd, 0x80,
        };
        var first = CreateTask(memory, scheduler, 400, taskCode);
        var second = sharedMemory
            ? await first.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD | LinuxConstants.CLONE_SIGHAND),
                0, 0, 0, 0)
            : CreateTask(memory, scheduler, 401, taskCode);
        var owner = Environment.CurrentManagedThreadId;
        var syscalls = new Dictionary<int, int>();
        var counters = new List<uint>();
        var ranOnDifferentThreads = false;
        foreach (var task in new[] { first, second })
        {
            var cpuAddress = Data + (task == first ? 4u : 8u);
            task.CPU.RegWrite(Reg.EDI, cpuAddress);
            var handler = task.CPU.InterruptHandler!;
            task.CPU.InterruptHandler = (engine, vector) =>
            {
                var number = engine.RegRead(Reg.EAX);
                Assert.Equal(owner, Environment.CurrentManagedThreadId);
                if (number == X86SyscallNumbers.getcpu)
                    ranOnDifferentThreads |= first.LastGuestHostThreadId != second.LastGuestHostThreadId &&
                                             first.LastGuestHostThreadId != 0 && second.LastGuestHostThreadId != 0 &&
                                             first.LastVirtualCpu != second.LastVirtualCpu;
                if (number == X86SyscallNumbers.exit)
                {
                    Span<byte> counter = stackalloc byte[4];
                    Assert.True(engine.CopyFromUser(Data, counter));
                    counters.Add(BinaryPrimitives.ReadUInt32LittleEndian(counter));
                }
                var result = handler(engine, vector);
                if (number == X86SyscallNumbers.getcpu)
                {
                    Span<byte> cpu = stackalloc byte[4];
                    Assert.True(engine.CopyFromUser(cpuAddress, cpu));
                    Assert.Equal(task.LastVirtualCpu, (int)BinaryPrimitives.ReadUInt32LittleEndian(cpu));
                    Assert.True(syscalls.TryAdd(task.TID, task.LastVirtualCpu));
                }
                return result;
            };
        }

        scheduler.Run(5_000);

        Assert.True(ranOnDifferentThreads);
        Assert.Equal(2, syscalls.Count);
        Assert.Equal(2, counters.Count);
        Assert.Equal(sharedMemory ? 40_000u : 20_000u, counters.Max());
        Assert.True(first.Exited && second.Exited);
        Assert.Equal(42, first.ExitStatus);
        Assert.Equal(42, second.ExitStatus);
    }

    [Fact]
    public void I386RepFaultResumesOnOwnerWithoutRepeatingCompletedIterations()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        var owner = Environment.CurrentManagedThreadId;
        var companion = CreateTask(memory, scheduler, 400,
            [0xb9, 0x00, 0x00, 0x04, 0x00, 0x49, 0x75, 0xfd,
             0xb8, 1, 0, 0, 0, 0xbb, 42, 0, 0, 0, 0xcd, 0x80]);
        var worker = CreateTask(memory, scheduler, 401,
            [0xf3, 0xa4, 0xb8, 1, 0, 0, 0, 0xbb, 42, 0, 0, 0, 0xcd, 0x80]);
        var boundary = Data + PageSize;
        var destination = boundary - 4;
        Assert.Equal((ulong)boundary, worker.Process.Mem.Mmap(boundary, PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[unresident-rep-page]",
            worker.CPU));
        byte[] values = [23, 17, 42, 8, 13, 77, 12, 41, 0, 19, 83, 61];
        const uint source = Data + 32;
        Assert.True(worker.CPU.CopyToUser(source, values));
        worker.CPU.RegWrite(Reg.ESI, source);
        worker.CPU.RegWrite(Reg.EDI, destination);
        worker.CPU.RegWrite(Reg.ECX, (uint)values.Length);
        var fault = worker.CPU.ExtendedFaultHandler!;
        var faults = 0;
        worker.CPU.ExtendedFaultHandler = (engine, address, access) =>
        {
            Assert.Equal((ulong)boundary, address);
            Assert.Equal(owner, Environment.CurrentManagedThreadId);
            Assert.NotEqual(owner, worker.LastGuestHostThreadId);
            Assert.Equal((ulong)Code, engine.InstructionPointer);
            Assert.Equal(source + 4, engine.RegRead(Reg.ESI));
            Assert.Equal(boundary, engine.RegRead(Reg.EDI));
            Assert.Equal(8u, engine.RegRead(Reg.ECX));
            ++faults;
            return fault(engine, address, access);
        };
        var interrupt = worker.CPU.InterruptHandler!;
        var actual = new byte[values.Length];
        worker.CPU.InterruptHandler = (engine, vector) =>
        {
            if (engine.RegRead(Reg.EAX) == X86SyscallNumbers.exit)
                Assert.True(engine.CopyFromUser(destination, actual));
            return interrupt(engine, vector);
        };

        scheduler.Run(5_000);

        Assert.Equal(1, faults);
        Assert.Equal(values, actual);
        Assert.Equal(42, worker.ExitStatus);
        Assert.Equal(42, companion.ExitStatus);
    }

    [Fact]
    public void SoloPinnedThreadReportsSameNonzeroCpuInGetcpuAndCpuid()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        var task = CreateTask(memory, scheduler, 400,
            [0x31, 0xdb, 0xb9, 4, 0, 0, 0, 0xba, 0, 0, 0x20, 0,
             0xb8, 241, 0, 0, 0, 0xcd, 0x80,                    // sched_setaffinity
             0xb8, 1, 0, 0, 0, 0x0f, 0xa2, 0x89, 0x1d, 4, 0, 0x20, 0,
             0xb8, 0x3e, 1, 0, 0, 0xbb, 0, 0, 0x20, 0, 0x31, 0xc9, 0x31, 0xd2, 0xcd, 0x80,
             0xb8, 1, 0, 0, 0, 0xbb, 42, 0, 0, 0, 0xcd, 0x80]);
        Assert.True(task.CPU.CopyToUser(Data, BitConverter.GetBytes(2)));
        var handler = task.CPU.InterruptHandler!;
        var observed = false;
        task.CPU.InterruptHandler = (engine, vector) =>
        {
            var number = engine.RegRead(Reg.EAX);
            var result = handler(engine, vector);
            if (number == X86SyscallNumbers.getcpu)
            {
                Span<byte> data = stackalloc byte[8];
                Assert.True(engine.CopyFromUser(Data, data));
                Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(data));
                Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) >> 24);
                observed = true;
            }
            return result;
        };
        scheduler.Run(5_000);
        Assert.True(observed);
        Assert.Equal(42, task.ExitStatus);
    }

    [Fact]
    public void I386AffinityReportsAllSixtyFourCpusUsingTwoGuestWords()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(64);
        var task = CreateTask(memory, scheduler, 400,
            [0xb8, 1, 0, 0, 0, 0x0f, 0xa2,            // cpuid leaf 1
             0x89, 0x1d, 8, 0, 0x20, 0, 0x89, 0x15, 12, 0, 0x20, 0,
             0x31, 0xdb, 0xb9, 4, 0, 0, 0,             // xor ebx,ebx; mov ecx,4
             0xba, 0, 0, 0x20, 0, 0xb8, 242, 0, 0, 0, 0xcd, 0x80,
             0xb9, 8, 0, 0, 0, 0xb8, 242, 0, 0, 0, 0xcd, 0x80,
             0xb8, 1, 0, 0, 0, 0xbb, 42, 0, 0, 0, 0xcd, 0x80]);
        var handler = task.CPU.InterruptHandler!;
        var results = new List<int>();
        task.CPU.InterruptHandler = (engine, vector) =>
        {
            var number = engine.RegRead(Reg.EAX);
            var result = handler(engine, vector);
            if (number == X86SyscallNumbers.sched_getaffinity)
            {
                var eax = unchecked((int)engine.RegRead(Reg.EAX));
                results.Add(eax);
                if (eax == 8)
                {
                    Span<byte> mask = stackalloc byte[8];
                    Assert.True(engine.CopyFromUser(Data, mask));
                    Assert.Equal(ulong.MaxValue, BinaryPrimitives.ReadUInt64LittleEndian(mask));
                }
            }
            if (number == X86SyscallNumbers.exit)
            {
                // This task uses the solo owner lane even though its guest sees 64 CPUs.
                Span<byte> topology = stackalloc byte[8];
                Assert.True(engine.CopyFromUser(Data + 8, topology));
                Assert.Equal(64u, (BinaryPrimitives.ReadUInt32LittleEndian(topology) >> 16) & 0xff);
                Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(topology) >> 24);
                Assert.NotEqual(0u, BinaryPrimitives.ReadUInt32LittleEndian(topology[4..]) & (1u << 28));
            }
            return result;
        };

        scheduler.Run(5_000);

        Assert.Equal([-(int)Errno.EINVAL, 8], results);
        Assert.Equal(42, task.ExitStatus);
    }

#if FIBER_AARCH64_SMP
    [Fact]
    public void MixedCohortCanRunI386OnTheSecondLane()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        var arm = CreateTask(memory, scheduler, 400,
            [0x29, 0x05, 0x00, 0xf1, 0xe1, 0xff, 0xff, 0x54, // subs x9,x9,#1; b.ne loop
             0x40, 0x05, 0x80, 0xd2, 0xa8, 0x0b, 0x80, 0xd2, 0x01, 0x00, 0x00, 0xd4],
            GuestArchitecture.AArch64);
        arm.CPU.WriteArmRegister(9, 0x40000);
        var x86 = CreateTask(memory, scheduler, 401,
            [0xb8, 1, 0, 0, 0, 0x0f, 0xa2, 0x89, 0x1d, 4, 0, 0x20, 0,
             0xb8, 0x3e, 1, 0, 0, 0xbb, 0, 0, 0x20, 0, 0x31, 0xc9, 0x31, 0xd2, 0xcd, 0x80,
             0xb8, 1, 0, 0, 0, 0xbb, 42, 0, 0, 0, 0xcd, 0x80]);
        var owner = Environment.CurrentManagedThreadId;
        var handler = x86.CPU.InterruptHandler!;
        var observed = false;
        x86.CPU.InterruptHandler = (engine, vector) =>
        {
            var number = engine.RegRead(Reg.EAX);
            var result = handler(engine, vector);
            if (number == X86SyscallNumbers.getcpu)
            {
                Assert.Equal(owner, Environment.CurrentManagedThreadId);
                Assert.NotEqual(0, arm.LastGuestHostThreadId);
                Assert.NotEqual(owner, arm.LastGuestHostThreadId);
                Assert.NotEqual(0, x86.LastGuestHostThreadId);
                Assert.NotEqual(owner, x86.LastGuestHostThreadId);
                Assert.NotEqual(arm.LastGuestHostThreadId, x86.LastGuestHostThreadId);
                Span<byte> cpu = stackalloc byte[8];
                Assert.True(engine.CopyFromUser(Data, cpu));
                Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(cpu));
                Assert.Equal(0x0102u, BinaryPrimitives.ReadUInt32LittleEndian(cpu[4..]) >> 16);
                observed = true;
            }
            return result;
        };

        scheduler.Run(5_000);

        Assert.True(observed);
        Assert.Equal(42, x86.ExitStatus);
        Assert.Equal(42, arm.ExitStatus);
    }
#endif

    private static FiberTask CreateTask(MemoryRuntimeContext memory, KernelScheduler scheduler, int pid, byte[] code,
        GuestArchitecture architecture = GuestArchitecture.I386)
    {
        var cpu = new Engine(memory);
        cpu.SelectArchitecture(architecture);
        var mm = new VMAManager(memory);
        var process = new Process(pid, mm, new SyscallManager(cpu, mm, 0));
        scheduler.RegisterProcess(process);
        var task = new FiberTask(pid, process, cpu, scheduler);
        Assert.Equal((ulong)Code, mm.Mmap(Code, PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[smp-code]", cpu));
        Assert.True(cpu.CopyToUser(Code, code));
        Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(mm, cpu, Code, PageSize,
            Protection.Read | Protection.Exec, process));
        Assert.Equal((ulong)Data, mm.Mmap(Data, PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[smp-data]", cpu));
        Assert.True(cpu.CopyToUser(Data, new byte[12]));
        cpu.InstructionPointer = Code;
        return task;
    }
}
#endif
