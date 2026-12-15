#if FIBER_NATIVE_KERNEL && !PODISH_BROWSER_SYNC && (FIBER_AARCH64_SMP || FIBER_I386_SMP)
using System.Buffers.Binary;
using System.Collections.Concurrent;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Core;

public sealed class NativeCpuLaneTests
{
    private const ulong Code = 0x100000;
    private const uint PageSize = LinuxConstants.PageSize;

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(4, false)]
    public void NativeCpuPoolUsesInlineLaneZeroOnlyForSingleVcpu(int lanes, bool inline)
    {
        for (var repeat = 0; repeat < 4; ++repeat)
        {
            using var pool = new NativeCpuPool(lanes, 0);
            Assert.Equal(lanes, pool.Lanes);
            Assert.Equal(inline, pool.InlineLaneZero);
        }
    }

#if FIBER_AARCH64_SMP
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void HostedVcpuLanesRunOnDistinctWorkerThreads(int vcpus)
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(vcpus);
        var ownerThread = Environment.CurrentManagedThreadId;
        var callbackThreads = new ConcurrentDictionary<int, int>();
        var tasks = new List<FiberTask>();
        for (var index = 0; index < vcpus; ++index)
        {
            var task = CreateTask(memory, scheduler, 200 + index, Words(
                0xd2801588, // mov x8, #172 (getpid)
                0xd4000001, // svc #0
                0xd2800540, // mov x0, #42
                0xd2800ba8, // mov x8, #93 (exit)
                0xd4000001  // svc #0
            ));
            task.Process.Syscalls.ParallelSyscallDispatching = (engine, operation) =>
            {
                if (operation != X86SyscallNumbers.getpid) return;
                var current = Assert.IsType<FiberTask>(engine.Owner);
                Assert.Same(task, current);
                Assert.Same(task.CPU, engine);
                var thread = Environment.CurrentManagedThreadId;
                Assert.NotEqual(ownerThread, thread);
                Assert.True(callbackThreads.TryAdd(current.TID, thread));
            };
            tasks.Add(task);
        }

        scheduler.Run(10_000);

        Assert.All(tasks, task =>
        {
            Assert.True(task.Exited);
            Assert.Equal(42, task.ExitStatus);
            Assert.True(callbackThreads.ContainsKey(task.TID));
        });
        var threads = tasks.Select(task => callbackThreads[task.TID]).ToArray();
        Assert.Equal(vcpus, threads.Distinct().Count());
        Assert.DoesNotContain(ownerThread, threads);
    }
#endif

    private static byte[] Words(params uint[] instructions)
    {
        var bytes = new byte[instructions.Length * sizeof(uint)];
        for (var index = 0; index < instructions.Length; ++index)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * sizeof(uint)), instructions[index]);
        return bytes;
    }

    private static FiberTask CreateTask(MemoryRuntimeContext memory, KernelScheduler scheduler, int tid, byte[] code)
    {
        var cpu = new Engine(memory);
        cpu.SelectArchitecture(GuestArchitecture.AArch64);
        var mm = new VMAManager(memory);
        var process = new Process(tid, mm, new SyscallManager(cpu, mm, 0));
        scheduler.RegisterProcess(process);
        var task = new FiberTask(tid, process, cpu, scheduler);
        Assert.Equal((ulong)Code, mm.Mmap(Code, PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[native-lane]", cpu));
        Assert.True(cpu.CopyToUser(Code, code));
        Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(mm, cpu, Code, PageSize,
            Protection.Read | Protection.Exec, process));
        cpu.InstructionPointer = Code;
        return task;
    }
}
#endif
