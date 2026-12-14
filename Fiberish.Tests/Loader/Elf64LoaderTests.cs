#if FIBER_GUEST_AARCH64
using System.Buffers.Binary;
#if FIBER_AARCH64_SMP
using System.Collections.Concurrent;
#endif
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
#if FIBER_AARCH64_SMP
using Fiberish.X86.Native;
#endif
using Xunit;

namespace Fiberish.Tests.Loader;

public class Elf64LoaderTests
{
#if FIBER_AARCH64_SMP
    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task AbsentPagesInstallAndRetryFaultsOnTheExecutingCpus(bool sharedMm, bool samePage, bool remapped)
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        using var bothFaulting = new Barrier(2);
        using var bothRetried = new Barrier(2);
        var competing = sharedMm && samePage;
        WriteProgram(runtime,
        [
            0xb9000149, // str w9, [x10] into a missing private page
            0x5282000f, // mov w15, #4096 (run beyond the first cooperative checkpoint)
            0x710005ef, // subs w15, w15, #1
            0x54ffffe1, // b.ne back to subs
            0xd2801588, // mov x8, #172 (getpid)
            0xd4000001, // svc #0
            0x88dffd6c, // ldar w12, [x11] (peer's word when sharing memory)
            ..(competing ? new uint[]
            {
                0xb82901cd, // ldadd w9, w13, [x14] (one shared word)
                0xd4000001  // svc #0 (getpid remains selected)
            } : []),
            ..(!sharedMm ? new uint[]
            {
                0xb4000170, // cbz x16, exit (the forked child need not wait)
                0xaa1003e0, // mov x0, x16 (child PID)
                0xd2800001, // mov x1, #0 (status)
                0xd2800002, // mov x2, #0 (options)
                0xd2800003, // mov x3, #0 (rusage)
                0xd2802088, // mov x8, #260 (wait4)
                0xd4000001, // svc #0
                0xeb10001f, // cmp x0, x16
                0x54000060, // b.eq exit
                0xd2800020, // mov x0, #1 (wait4 failed)
                0x14000002  // b exit syscall
            } : []),
            0xd2800540, // mov x0, #42
            0xd2800ba8, // mov x8, #93
            0xd4000001  // svc #0 (exit)
        ]);
        var first = Start(runtime, scheduler);
        const uint fixedAddress = 0x2000000;
        const int length = 2 * LinuxConstants.PageSize;
        var initialMemory = first.Process.Mem;
        var address = initialMemory.Mmap(fixedAddress, length, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[live-demand-zero]", first.CPU);
        Assert.Equal((ulong)fixedAddress, address);
        var flags = sharedMm ? LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD | LinuxConstants.CLONE_SIGHAND :
            (uint)Signal.SIGCHLD;
        var second = await first.Clone((int)flags, 0, 0, 0, 0);
        Assert.Equal(sharedMm, first.Process.Mem.AddressSpaceIdentity == second.Process.Mem.AddressSpaceIdentity);
        if (remapped)
        {
            Assert.True(first.CPU.CopyToUser(address + 8, new byte[] { 0x5a, 0x5a, 0x5a, 0x5a }));
            Assert.Equal(0x5a5a5a5au, NativeLoad(first.CPU, fixedAddress + 8));
            Assert.Equal(0x5a5a5a5au, NativeLoad(second.CPU, fixedAddress + 8));
            Assert.Equal(0, ProcessAddressSpaceSync.Munmap(initialMemory, first.CPU, address, length, first.Process));
            Assert.Equal(address, initialMemory.Mmap(address, length, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[new-live-page]", first.CPU));
        }
        var secondAddress = !sharedMm ? address : address + (ulong)(samePage ? sizeof(uint) : LinuxConstants.PageSize);
        var started = new ConcurrentDictionary<Engine, int>();
        var installed = new ConcurrentDictionary<(VMAManager, ulong), IntPtr>();
        var stored = new ConcurrentDictionary<Engine, uint>();
        var priorValues = new ConcurrentBag<uint>();
        var finalValues = new ConcurrentBag<uint>();
        var loaded = new Dictionary<int, uint>();
        var replays = 0;
        var tasks = new[] { first, second };
        Configure(first, address, secondAddress, 0x1234, sharedMm ? 0 : second.PID);
        Configure(second, secondAddress, address, 0x1235, 0);
        foreach (var group in tasks.GroupBy(task => task.Process.Mem))
        {
            var mm = group.Key;
            mm.ParallelDemandZeroFault = (engine, page, completed) =>
            {
                if (completed)
                {
                    lock (mm.ParallelFaultGate)
                    {
                        Assert.True(mm.PageMapping.TryGet(page, out var pointer));
                        Assert.True(installed.TryAdd((mm, page), pointer));
                    }
                    return;
                }

                Assert.False(mm.PageMapping.TryGet(page, out _));
                Assert.True(started.TryAdd(engine, Environment.CurrentManagedThreadId));
                Assert.True(bothFaulting.SignalAndWait(TimeSpan.FromSeconds(5)));
            };
        }
        foreach (var group in tasks.GroupBy(task => task.Process.Syscalls))
        {
            group.Key.ParallelSyscallDispatching = (engine, operation) =>
            {
                if (operation != X86SyscallNumbers.getpid) return;
                Assert.Equal(started[engine], Environment.CurrentManagedThreadId);
                if (sharedMm) Assert.True(engine.CanReuseParallelFaultPage(engine.ReadArmRegister(10), write: true));
                Span<byte> bytes = stackalloc byte[sizeof(uint)];
                if (stored.ContainsKey(engine))
                {
                    Assert.True(competing);
                    priorValues.Add((uint)engine.ReadArmRegister(13));
                    Assert.True(bothRetried.SignalAndWait(TimeSpan.FromSeconds(5)));
                    Assert.True(engine.TryCopyFromParallelGuest(address + 8, bytes));
                    finalValues.Add(BinaryPrimitives.ReadUInt32LittleEndian(bytes));
                    return;
                }
                Assert.True(engine.TryCopyFromParallelGuest(engine.ReadArmRegister(10), bytes));
                Assert.True(stored.TryAdd(engine, BinaryPrimitives.ReadUInt32LittleEndian(bytes)));
                Assert.True(bothRetried.SignalAndWait(TimeSpan.FromSeconds(5)));
            };
        }

        scheduler.Run(10_000);

        foreach (var task in tasks)
        {
            Assert.True(task.Exited, $"Task {task.TID} did not exit.");
            Assert.True(task.ExitStatus == 42, $"Task {task.TID} exited with status {task.ExitStatus}.");
            Assert.True(loaded.ContainsKey(task.TID), $"Task {task.TID} did not reach its exit syscall.");
        }
        Assert.Equal(0, replays);
        Assert.Equal(2, started.Values.Distinct().Count());
        var pages = sharedMm && samePage ? 1 : 2;
        Assert.Equal(pages, installed.Values.Distinct().Count());
        Assert.Equal(new uint[] { 0x1234, 0x1235 }, stored.Values.Order().ToArray());
        Assert.Equal(sharedMm ? 0x1235u : 0x1234u, loaded[first.TID]);
        Assert.Equal(sharedMm ? 0x1234u : 0x1235u, loaded[second.TID]);
        if (competing)
        {
            Assert.Equal(2, priorValues.Count);
            Assert.Contains(0u, priorValues);
            Assert.Contains(priorValues, value => value is 0x1234 or 0x1235);
            Assert.Equal(new uint[] { 0x2469, 0x2469 }, finalValues.ToArray());
        }
        Assert.Equal((long)pages, runtime.MemoryContext.BackingPagePool.GetParallelDemandZeroFaults());
        Assert.Equal(sharedMm ? (long)pages : 0, runtime.MemoryContext.BackingPagePool.GetSharedParallelDemandZeroFaults());
        Assert.Equal(default, runtime.MemoryContext.BackingPagePool.GetDemandZeroPreparationStats());

        void Configure(FiberTask task, ulong ownAddress, ulong peerAddress, uint value, int waitFor)
        {
            var engine = task.CPU;
            var mm = task.Process.Mem;
            Assert.True(mm.PrefaultRange(engine.InstructionPointer & LinuxConstants.PageMask64,
                LinuxConstants.PageSize, engine, false));
            engine.WriteArmRegister(9, value);
            engine.WriteArmRegister(10, ownAddress);
            engine.WriteArmRegister(11, peerAddress);
            engine.WriteArmRegister(14, address + 8);
            if (!sharedMm) engine.WriteArmRegister(16, (ulong)waitFor);
            var normalFault = engine.ExtendedFaultHandler!;
            engine.InstallTaskFaultHandler((cpu, faultAddress, access) =>
            {
                if (faultAddress == ownAddress || faultAddress == peerAddress) Interlocked.Increment(ref replays);
                return normalFault(cpu, faultAddress, access);
            });
            var normalInterrupt = engine.InterruptHandler!;
            engine.InstallTaskInterruptHandler((cpu, vector) =>
            {
                if (cpu.ReadArmRegister(8) == 93)
                {
                    Span<byte> bytes = stackalloc byte[sizeof(uint)];
                    Assert.True(cpu.CopyFromUser(ownAddress, bytes)); // owner sees promoted bindings
                    Assert.Equal(value, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
                    loaded[task.TID] = (uint)cpu.ReadArmRegister(12);
                }
                return normalInterrupt(cpu, vector);
            });
        }

        static unsafe uint NativeLoad(Engine engine, uint address)
        {
            uint value = 0;
            X86Native.MemRead(engine.State, address, (byte*)&value, sizeof(uint));
            return value;
        }
    }

    [Fact]
    public async Task CustomFaultCallbacksRunOnTheOwnerForAbsentPages()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        WriteProgram(runtime,
        [
            0xb9000149, // str w9, [x10]
            0xd2800540, // mov x0, #42
            0xd2800ba8, // mov x8, #93
            0xd4000001  // svc #0 (exit)
        ]);
        var task = Start(runtime, scheduler);
        var mm = task.Process.Mem;
        var page = mm.Mmap(0, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous, null, 0, "[custom-fault-handler]", task.CPU);
        var worker = await task.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD |
                                            LinuxConstants.CLONE_SIGHAND), 0, 0, 0, 0);
        var owner = Environment.CurrentManagedThreadId;
        var callbacks = 0;
        foreach (var thread in new[] { task, worker })
        {
            var cpu = thread.CPU;
            Assert.True(mm.PrefaultRange(cpu.InstructionPointer & LinuxConstants.PageMask64,
                LinuxConstants.PageSize, cpu, false));
            cpu.WriteArmRegister(9, 23);
            cpu.WriteArmRegister(10, page);
            var normalFault = cpu.ExtendedFaultHandler!;
            cpu.ExtendedFaultHandler = (engine, address, access) =>
            {
                if (address == page)
                {
                    Assert.Equal(owner, Environment.CurrentManagedThreadId);
                    ++callbacks;
                }
                return normalFault(engine, address, access);
            };
        }

        scheduler.Run(10_000);

        Assert.True(task.Exited);
        Assert.True(worker.Exited);
        Assert.Equal(42, task.ExitStatus);
        Assert.Equal(42, worker.ExitStatus);
        Assert.Equal(1, callbacks);
        Assert.Equal(0L, runtime.MemoryContext.BackingPagePool.GetParallelDemandZeroFaults());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingZeroAndCowMappingsStillFaultOnTheOwner(bool cow)
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        WriteProgram(runtime,
        [
            0xb9000149, // str w9, [x10]
            0xd2800540, // mov x0, #42
            0xd2800ba8, // mov x8, #93
            0xd4000001  // svc #0 (exit)
        ]);
        var parent = Start(runtime, scheduler);
        var mm = parent.Process.Mem;
        var address = mm.Mmap(0, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous, null, 0, "[existing-page-fault]", parent.CPU);
        if (cow) Assert.True(parent.CPU.CopyToUser(address, new byte[] { 7 }));
        else Assert.True(mm.PrefaultRange(address, LinuxConstants.PageSize, parent.CPU, false));
        var child = await parent.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        Assert.True(mm.PageMapping.TryGet(address, out _));
        Assert.True(child.Process.Mem.PageMapping.TryGet(address, out _));
        var replays = 0;
        var ownerThread = Environment.CurrentManagedThreadId;
        Configure(parent, 23);
        Configure(child, 31);

        scheduler.Run(10_000);

        Assert.True(parent.Exited);
        Assert.True(child.Exited);
        Assert.Equal(42, parent.ExitStatus);
        Assert.Equal(42, child.ExitStatus);
        Assert.True(replays >= 1);
        Assert.Equal(0L, runtime.MemoryContext.BackingPagePool.GetParallelDemandZeroFaults());

        void Configure(FiberTask task, uint value)
        {
            var cpu = task.CPU;
            Assert.True(task.Process.Mem.PrefaultRange(cpu.InstructionPointer & LinuxConstants.PageMask64,
                LinuxConstants.PageSize, cpu, false));
            cpu.WriteArmRegister(9, value);
            cpu.WriteArmRegister(10, address);
            var fault = cpu.ExtendedFaultHandler!;
            cpu.InstallTaskFaultHandler((engine, faultAddress, access) =>
            {
                if (faultAddress == address)
                {
                    Assert.Equal(ownerThread, Environment.CurrentManagedThreadId);
                    ++replays;
                }
                return fault(engine, faultAddress, access);
            });
            var interrupt = cpu.InterruptHandler!;
            cpu.InterruptHandler = (engine, vector) =>
            {
                Span<byte> bytes = stackalloc byte[sizeof(uint)];
                Assert.True(engine.CopyFromUser(address, bytes));
                Assert.Equal(value, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
                return interrupt(engine, vector);
            };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkersReserveAndInstallOnlyOneDemandZeroPagePerAddress(bool sameAddress)
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        using var bothReserved = new Barrier(2);
        WriteProgram(runtime,
        [
            0xb9000149, // str w9, [x10]
            0xd2800540, // mov x0, #42
            0xd2800ba8, // mov x8, #93
            0xd4000001  // svc #0 (exit)
        ]);
        var parent = Start(runtime, scheduler);
        var child = await parent.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD |
                                            LinuxConstants.CLONE_SIGHAND), 0, 0, 0, 0);
        var mm = parent.Process.Mem;
        Assert.True(mm.PrefaultRange(
            parent.CPU.InstructionPointer & LinuxConstants.PageMask64, LinuxConstants.PageSize, parent.CPU, false));
        var first = mm.Mmap(0, 2 * LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous, null, 0, "[parallel-fault-test]", parent.CPU);
        Assert.True(mm.PrefaultRange(first, 2 * LinuxConstants.PageSize, parent.CPU, false));
        var second = sameAddress ? first : first + LinuxConstants.PageSize;
        var reservations = new ConcurrentDictionary<ulong, (IntPtr Pointer, int Thread)>();
        var installed = new Dictionary<ulong, IntPtr>();
        mm.DemandZeroPageReserved = (page, pointer) =>
        {
            Assert.True(reservations.TryAdd(page, (pointer, Environment.CurrentManagedThreadId)));
            Assert.Equal(HostPageKind.Zero, mm.PageMapping.TryGetBinding(page, out var binding)
                ? binding?.HostPage.Kind : null);
            if (!sameAddress) Assert.True(bothReserved.SignalAndWait(TimeSpan.FromSeconds(5)));
        };
        Configure(parent, first);
        Configure(child, second);

        scheduler.Run(10_000);

        Assert.Equal(42, parent.ExitStatus);
        Assert.Equal(42, child.ExitStatus);
        Assert.True(parent.Exited);
        Assert.True(child.Exited);
        Assert.Equal(sameAddress ? 1 : 2, reservations.Count);
        Assert.Equal(reservations.Count, installed.Count);
        foreach (var (page, entry) in reservations) Assert.Equal(entry.Pointer, installed[page]);
        if (!sameAddress) Assert.NotEqual(reservations[first].Thread, reservations[second].Thread);
        Assert.Equal(new DemandZeroPreparationStats(reservations.Count, reservations.Count, 0),
            runtime.MemoryContext.BackingPagePool.GetDemandZeroPreparationStats());

        void Configure(FiberTask task, ulong address)
        {
            task.CPU.WriteArmRegister(9, 0x1234);
            task.CPU.WriteArmRegister(10, address);
            var interrupt = task.CPU.InterruptHandler!;
            task.CPU.InterruptHandler = (engine, vector) =>
            {
                Assert.True(mm.PageMapping.TryGet(address, out var pointer));
                installed[address] = pointer;
                Span<byte> content = stackalloc byte[16];
                Assert.True(engine.CopyFromUser(address, content));
                Assert.Equal(0x1234u, BinaryPrimitives.ReadUInt32LittleEndian(content));
                Assert.All(content[4..].ToArray(), value => Assert.Equal(0, value));
                return interrupt(engine, vector);
            };
        }
    }

    [Fact]
    public async Task OwnerRemapDiscardsOldReservationBeforeRetryingWithTheNewVma()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        WriteProgram(runtime,
        [
            0xd4000001, // svc #0 (first task asks the owner to remap)
            0xb9000149, // str w9, [x10] (second task starts here)
            0xd2800540, // mov x0, #42
            0xd2800ba8, // mov x8, #93
            0xd4000001  // svc #0 (exit)
        ]);
        var parent = Start(runtime, scheduler);
        var child = await parent.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD |
                                            LinuxConstants.CLONE_SIGHAND), 0, 0, 0, 0);
        var mm = parent.Process.Mem;
        Assert.True(mm.PrefaultRange(parent.CPU.InstructionPointer & LinuxConstants.PageMask64,
            LinuxConstants.PageSize, parent.CPU, false));
        var address = mm.Mmap(0, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous, null, 0, "[old-zero-page]", parent.CPU);
        Assert.True(mm.PrefaultRange(address, LinuxConstants.PageSize, parent.CPU, false));
        var firstVma = mm.FindVmArea(address);
        var pool = runtime.MemoryContext.BackingPagePool;
        pool.MemoryQuotaBytes = runtime.MemoryContext.GetTotalTrackedBytes() + LinuxConstants.PageSize;
        child.CPU.InstructionPointer += 4;
        child.CPU.WriteArmRegister(9, 0x1234);
        child.CPU.WriteArmRegister(10, address);
        parent.CPU.WriteArmRegister(8, 172); // getpid
        var interrupt = parent.CPU.InterruptHandler!;
        var remapped = false;
        parent.CPU.InterruptHandler = (engine, vector) =>
        {
            if (engine.ReadArmRegister(8) == 172)
            {
                Assert.Equal(1, pool.GetDemandZeroPreparationStats().Prepared);
                Assert.Equal(0, ProcessAddressSpaceSync.Munmap(mm, engine, address, LinuxConstants.PageSize,
                    parent.Process));
                Assert.Equal(address, mm.Mmap(address, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                    MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[new-zero-page]", engine));
                Assert.NotSame(firstVma, mm.FindVmArea(address));
                engine.InstructionPointer += 4;
                remapped = true;
            }
            return interrupt(engine, vector);
        };

        scheduler.Run(10_000);

        Assert.True(remapped);
        Assert.True(parent.Exited);
        Assert.True(child.Exited);
        Assert.Equal(42, child.ExitStatus);
        Assert.Equal(new DemandZeroPreparationStats(1, 0, 1), pool.GetDemandZeroPreparationStats());
    }

    [Fact]
    public async Task WorkerDemandZeroReservationsRespectQuotaAndYieldToOwnerAllocation()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        using var start = new Barrier(2);
        WriteProgram(runtime, [0xd2800540, 0xd2800ba8, 0xd4000001]);
        var task = Start(runtime, scheduler);
        var mm = task.Process.Mem;
        var page = mm.Mmap(0, 2 * LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous, null, 0, "[parallel-quota-test]", task.CPU);
        var pool = runtime.MemoryContext.BackingPagePool;
        var before = runtime.MemoryContext.GetTotalTrackedBytes();
        pool.MemoryQuotaBytes = before + LinuxConstants.PageSize;

        var reservations = await Task.WhenAll(Reserve(page), Reserve(page + LinuxConstants.PageSize));
        var reservation = Assert.Single(reservations.OfType<VMAManager.PreparedDemandZeroPage>());
        try
        {
            Assert.Equal(before + LinuxConstants.PageSize, runtime.MemoryContext.GetTotalTrackedBytes());
            Assert.True(pool.TryAllocAnonPageMayFail(out var owned, AllocationClass.Anonymous));
            try
            {
                Assert.False(reservation.TryTake(out _));
                Assert.Equal(before + LinuxConstants.PageSize, runtime.MemoryContext.GetTotalTrackedBytes());
            }
            finally
            {
                BackingPageHandle.Release(ref owned);
            }
        }
        finally
        {
            reservation.Discard();
        }
        Assert.Equal(before, runtime.MemoryContext.GetTotalTrackedBytes());

        Task<VMAManager.PreparedDemandZeroPage?> Reserve(ulong address) => Task.Factory.StartNew(() =>
        {
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(5)));
            return mm.TryPrepareDemandZeroPage(address);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    [Fact]
    public async Task FullSameAddressSpaceContinuationLetsAPostedFifthTaskRun()
    {
        if (Environment.ProcessorCount < 4) return;
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(4);
        using var slowEntered = new ManualResetEventSlim();
        using var releaseSlow = new ManualResetEventSlim();
        using var fastPastOldCap = new ManualResetEventSlim();
        using var fifthRan = new ManualResetEventSlim();
        var limit = TimeSpan.FromSeconds(5);
        WriteProgram(runtime,
        [
            0xd2801588, 0xd4000001, 0x14000000, // getpid and remain runnable, slow owner
            0xf100054a, 0x54ffffe1,            // consume more than two original budgets
            0xd2801588, 0xd4000001, 0x14000000, // getpid landmark, then remain runnable
            0xd2801588, 0xd4000001,            // fifth task getpid, then exit_group(42)
            0xd2800540, 0xd2800bc8, 0xd4000001,
        ]);
        var slow = Start(runtime, scheduler);
        var start = slow.CPU.InstructionPointer;
        const int flags = (int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD | LinuxConstants.CLONE_SIGHAND);
        var initial = new List<FiberTask> { slow };
        for (var i = 0; i < 3; ++i)
        {
            var fast = await slow.Clone(flags, 0, 0, 0, 0);
            fast.CPU.WriteArmRegister(32, start + 3 * sizeof(uint));
            initial.Add(fast);
            fast.CPU.WriteArmRegister(10, 300_001);
        }
        var fifth = await slow.Clone(flags, 0, 0, 0, 0);
        fifth.CPU.WriteArmRegister(32, start + 8 * sizeof(uint));
        scheduler.RestoreCheckpointRunQueues([], initial);
        Assert.False(fifth.IsReadyQueued);
        fifth.Status = FiberTaskStatus.Waiting;
        var fastThreads = new ConcurrentDictionary<int, int>();
        slow.Process.Syscalls.ParallelSyscallDispatching = (engine, syscall) =>
        {
            if (syscall != X86SyscallNumbers.getpid || engine.Owner is not FiberTask task) return;
            if (ReferenceEquals(task, slow))
            {
                slowEntered.Set();
                Assert.True(releaseSlow.Wait(limit));
            }
            else if (ReferenceEquals(task, fifth))
            {
                fifthRan.Set();
            }
            else if (fastThreads.TryAdd(task.TID, Environment.CurrentManagedThreadId))
                fastPastOldCap.Set();
        };

        var externalWake = Task.Factory.StartNew(() =>
        {
            try
            {
                Assert.True(slowEntered.Wait(limit));
                Assert.True(fastPastOldCap.Wait(limit));
                Assert.True(fastThreads.Values.All(thread => thread != scheduler.OwnerThreadId));
                scheduler.ScheduleFromAnyThread(fifth);
                Assert.False(fifthRan.IsSet);
            }
            finally
            {
                releaseSlow.Set();
            }
            Assert.True(fifthRan.Wait(limit));
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        scheduler.Run(10_000);
        await externalWake;
        Assert.True(fifth.Exited, $"fifth TID {fifth.TID} did not exit");
        Assert.Equal(42, fifth.ExitStatus);
    }

    [Fact]
    public async Task ParallelClockAndTaskSyscallsOverlapAndPreserveAArch64Abi()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        using var bothEntered = new Barrier(2);
        WriteProgram(runtime,
        [
            0xd2800e28, // mov x8, #113 (clock_gettime)
            0xd4000001, // svc #0
            0xaa0003e9, // mov x9, x0
            0xf940028a, // ldr x10, [x20]
            0xd2800f08, // mov x8, #120 (sched_getscheduler)
            0xaa0e03e0, // mov x0, x14
            0xd4000001, // svc #0
            0xeb0f001f, // cmp x0, x15
            0x540000a1, // b.ne failure
            0xb50000c9, // cbnz x9, clock_error
            0xb40000ea, // cbz x10, empty_time
            0xd2800540, // mov x0, #42
            0x14000006, // b exit
            0xd2800020, // sched_getscheduler mismatch
            0x14000004, // b exit
            0xd2800040, // clock_gettime failed
            0x14000002, // b exit
            0xd2800060, // empty timestamp
            0xd2800ba8, // exit: mov x8, #93
            0xd4000001  // svc #0
        ]);
        var parent = Start(runtime, scheduler);
        var child = await parent.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD |
                                            LinuxConstants.CLONE_SIGHAND), 0, 0, 0, 0);
        const ulong highAddress = 1UL << 36;
        var page = parent.Process.Mem.Mmap(highAddress, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[clock-test]", parent.CPU);
        Assert.Equal(highAddress, page);
        Assert.True(parent.CPU.CopyToUser(page, new byte[32]));

        Assert.True(parent.Process.Mem.PrefaultRange(parent.CPU.InstructionPointer & LinuxConstants.PageMask64,
            LinuxConstants.PageSize, parent.CPU, false));
        Configure(parent, page, child.TID, LinuxConstants.SCHED_OTHER);
        Configure(child, page + 16, -1, -(int)Errno.EINVAL); // Negative TID, distinct from a missing task.

        var clockThreads = new ConcurrentDictionary<int, int>();
        var taskLookups = new ConcurrentDictionary<int, int>();
        var syscalls = parent.Process.Syscalls;
        syscalls.ParallelSyscallDispatching = (engine, operation) =>
        {
            var task = (FiberTask)engine.Owner!;
            Assert.Same(engine, syscalls.CurrentSyscallEngine);
            Assert.Same(task, scheduler.CurrentTask);
            Assert.Same(task.Process, scheduler.GetProcess(task.PID));
            if (operation == X86SyscallNumbers.clock_gettime64)
            {
                clockThreads[task.TID] = Environment.CurrentManagedThreadId;
                Assert.True(bothEntered.SignalAndWait(TimeSpan.FromSeconds(5)));
            }
            else if (operation == X86SyscallNumbers.sched_getscheduler)
            {
                // The faster peer's exit SVC can stop the other lane before
                // its lookup. Keep both tasks live until both lookups enter.
                taskLookups[task.TID] = Environment.CurrentManagedThreadId;
                Assert.True(bothEntered.SignalAndWait(TimeSpan.FromSeconds(5)));
            }
        };

        scheduler.Run(10_000);

        Assert.True(parent.Exited);
        Assert.True(child.Exited);
        Assert.Equal(42, parent.ExitStatus);
        Assert.Equal(42, child.ExitStatus);
        Assert.Equal(2, clockThreads.Count);
        Assert.NotEqual(clockThreads[parent.TID], clockThreads[child.TID]);
        Assert.Equal(clockThreads.OrderBy(pair => pair.Key), taskLookups.OrderBy(pair => pair.Key));

        static void Configure(FiberTask task, ulong address, int pid, int expected)
        {
            task.CPU.WriteArmRegister(0, LinuxConstants.CLOCK_REALTIME);
            task.CPU.WriteArmRegister(1, address);
            task.CPU.WriteArmRegister(14, unchecked((ulong)(long)pid));
            task.CPU.WriteArmRegister(15, unchecked((ulong)(long)expected));
            task.CPU.WriteArmRegister(20, address);
        }
    }

#if FIBER_NATIVE_KERNEL
    [Fact]
    public void BrowserRoundBorrowsOnlyEligibleTaskIdentity()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        WriteProgram(runtime, [0xd2800540, 0xd2800ba8, 0xd4000001]);
        var task = Start(runtime, scheduler);
        var cpu = task.CPU;
        var manager = task.Process.Syscalls;
        task.Status = FiberTaskStatus.Running;
        var snapshot = cpu.PrepareBrowserKernel(task);
        Assert.Equal(1u, snapshot.Enabled);
        Assert.Equal(task.TID, snapshot.Tid);
        Assert.Equal(task.Process.TGID, snapshot.Tgid);
        Assert.Equal(task.Process.PPID, snapshot.Ppid);
        Assert.Equal(task.Process.UID, snapshot.Uid);
        Assert.Equal(task.Process.EUID, snapshot.Euid);
        Assert.Equal(task.Process.GID, snapshot.Gid);
        Assert.Equal(task.Process.EGID, snapshot.Egid);
        snapshot.Identities = 2;
        snapshot.LastPc = 0x1_0000_0104;
        cpu.SetBrowserService(0, snapshot);
        Assert.Equal(0x1_0000_0100UL, task.SyscallEip);
        Assert.False(cpu.CompleteDeferredGuestService());

        manager.Strace = true;
        Assert.Equal(0u, cpu.PrepareBrowserKernel(task).Enabled);
        manager.Strace = false;
        manager.ParallelSyscallDispatching = (_, _) => { };
        Assert.Equal(0u, cpu.PrepareBrowserKernel(task).Enabled);
        manager.ParallelSyscallDispatching = null;
        var handler = cpu.InterruptHandler;
        cpu.InterruptHandler = (_, _) => true;
        Assert.Equal(0u, cpu.PrepareBrowserKernel(task).Enabled);
        cpu.InterruptHandler = handler;
        task.Status = FiberTaskStatus.Waiting;
        Assert.Equal(0u, cpu.PrepareBrowserKernel(task).Enabled);
        task.Status = FiberTaskStatus.Running;
        task.SeccompFilters = Fiberish.Auth.Permission.SeccompFilter.Verify(
            [6, 0, 0, 0, 0, 0, 0xff, 0x7f], null);
        Assert.NotNull(task.SeccompFilters);
        Assert.Equal(0u, cpu.PrepareBrowserKernel(task).Enabled);
    }

    [Fact]
    public void ReversibleProtectionEditInvalidatesPreparedDemandZeroPage()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        WriteProgram(runtime, [0xd2800540, 0xd2800ba8, 0xd4000001]);
        var task = Start(runtime, scheduler);
        var mm = task.Process.Mem;
        const Protection rw = Protection.Read | Protection.Write;
        var page = mm.Mmap(0, LinuxConstants.PageSize, rw, MapFlags.Private | MapFlags.Anonymous,
            null, 0, "[fault-generation]", task.CPU);
        var old = mm.FindVmArea(page);
        var pool = runtime.MemoryContext.BackingPagePool;
        var reservation = Assert.IsType<VMAManager.PreparedDemandZeroPage>(mm.TryPrepareDemandZeroPage(page));
        try
        {
            Assert.Equal(0, mm.Mprotect(page, LinuxConstants.PageSize, Protection.Read, task.CPU, out _));
            Assert.Equal(0, mm.Mprotect(page, LinuxConstants.PageSize, rw, task.CPU, out _));
            Assert.Same(old, mm.FindVmArea(page));
            Assert.True(mm.HandleFault(page, true, task.CPU));
            Assert.Equal(new DemandZeroPreparationStats(1, 0, 1), pool.GetDemandZeroPreparationStats());
        }
        finally { reservation.Discard(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ReadyLeaseRunsPinnedThreadOnceAndHonorsOwnerFallback(bool customHandler, bool park)
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        uint[] spin =
        [
            0xb9400289, // ldr w9, [x20]
            0x34ffffe9, // cbz w9, back to ldr
            0xd2800000, // mov x0, #0
            0xd2800ba8, // mov x8, #93
            0xd4000001  // exit(0)
        ];
        WriteProgram(runtime, [.. spin,
            0xd2801648, // mov x8, #178
            0xd4000001, // gettid
            0xeb0e001f, // cmp x0, x14
            0x1a9f07ef, // cset w15, ne
            .. (park ? new uint[] {
                0xaa1503e0, // mov x0, x21
                0xd2800c48, // mov x8, #98
                0xd4000001, // WAIT_PRIVATE
                0xaa0001ef  // orr x15, x15, x0
            } : []),
            0x52800029, // mov w9, #1
            0xb9000289, // str w9, [x20]
            0x1100a9e0, // add w0, w15, #42
            0xd2800ba8, // mov x8, #93
            0xd4000001  // exit(42 + errors)
        ]);

        var first = Start(runtime, scheduler);
        const int flags = (int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD | LinuxConstants.CLONE_SIGHAND);
        var second = await first.Clone(flags, 0, 0, 0, 0);
        var extra = await first.Clone(flags, 0, 0, 0, 0);
        first.Affinity = 1;
        second.Affinity = extra.Affinity = 2;
        const ulong address = 1UL << 36;
        var memory = first.Process.Mem;
        Assert.Equal(address, memory.Mmap(address, 4096, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[ready-lease]", first.CPU));
        Assert.True(first.CPU.CopyToUser(address, new byte[8]));
        Assert.True(memory.PrefaultRange(first.CPU.InstructionPointer & LinuxConstants.PageMask64, 4096, first.CPU, false));
        foreach (var task in new[] { first, second, extra }) task.CPU.WriteArmRegister(20, address);
        extra.CPU.InstructionPointer += (ulong)spin.Length * sizeof(uint);
        extra.CPU.WriteArmRegister(14, (ulong)extra.TID);
        extra.CPU.WriteArmRegister(21, address + 4);
        extra.CPU.WriteArmRegister(1, LinuxConstants.FUTEX_PRIVATE_FLAG | LinuxConstants.FUTEX_WAIT);
        extra.CPU.WriteArmRegister(2, 0);
        extra.CPU.WriteArmRegister(3, 0);
        if (customHandler)
        {
            var handler = extra.CPU.InterruptHandler!;
            extra.CPU.InterruptHandler = (cpu, vector) => handler(cpu, vector);
        }
        scheduler.RestoreCheckpointRunQueues([], [first, second, extra]);
        var futex = first.Process.Syscalls.Futex;
        if (park) scheduler.ScheduleTimer(50, ReleaseWait);
        var watchdog = scheduler.ScheduleTimer(5000, () => scheduler.Running = false);
        scheduler.Run(10_000);
        watchdog.Cancel();
        Assert.True(first.Exited && second.Exited && extra.Exited);
        Assert.Equal(42, extra.ExitStatus);
        Assert.Equal(1, extra.LastVirtualCpu);
        bool disabled = Environment.GetEnvironmentVariable("FIBERISH_DISABLE_READY_LEASES") == "1" ||
                        Environment.GetEnvironmentVariable("FIBERISH_DISABLE_RESIDENT_VCPU") == "1";
        Assert.Equal(customHandler || disabled ? 0UL : 1UL, extra.CPU.ReadyLeaseDispatches);
        Assert.False(extra.IsReadyQueued);
        Assert.Equal(-1, extra.ReadySlot);
        Assert.Null(extra.PendingSyscall);
        Assert.Equal(0, futex.CheckpointTotalWaiterCount);

        void ReleaseWait()
        {
            if (extra.Status != FiberTaskStatus.Waiting || extra.PendingSyscall == null)
            {
                scheduler.ScheduleTimer(1, ReleaseWait);
                return;
            }
            Assert.Equal(1, futex.Wake(FutexKey.Private(memory, address, 4), 1));
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task KernelSliceHandlesIdentityAndFutexWithOwnerHandoff(bool park, bool filtered)
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        var instructions = new List<uint>();
        for (uint nr = 172; nr <= 178; nr++)
        {
            instructions.Add(0xd2800008u | (nr << 5)); // mov x8, #nr
            instructions.Add(0xd4000001); // svc #0
        }
        instructions.AddRange([
            0xeb0e001f, // cmp x0, x14 (gettid or filtered result)
            0x1a9f07ef, // cset w15, ne
            0xaa1403e0, // mov x0, x20
            0xd2800c48, // mov x8, #98
            0xd4000001, // futex
            0x0b0f0000, // add w0, w0, w15
            0x52800029, // mov w9, #1
            0xb9000689, // str w9, [x20, #4] (release peer)
            0xd2800ba8, // mov x8, #93
            0xd4000001  // exit
        ]);
        var spinOffset = (ulong)instructions.Count * 4;
        instructions.AddRange([
            0xb9400689, // ldr w9, [x20, #4]
            0x34ffffe9, // cbz w9, back to ldr
            0xd2800000, // mov x0, #0
            0xd2800ba8, // mov x8, #93
            0xd4000001  // exit
        ]);
        WriteProgram(runtime, instructions.ToArray());
        var task = Start(runtime, scheduler);
        var peer = await task.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD |
                                            LinuxConstants.CLONE_SIGHAND), 0, 0, 0, 0);
        var cpu = task.CPU;
        peer.CPU.InstructionPointer = cpu.InstructionPointer + spinOffset;
        var memory = task.Process.Mem;
        const ulong address = 1UL << 36;
        Assert.Equal(address, memory.Mmap(address, 4096, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[kernel-svc]", cpu));
        Assert.True(cpu.CopyToUser(address, new byte[8]));
        Assert.True(memory.PrefaultRange(cpu.InstructionPointer & LinuxConstants.PageMask64, 4096, cpu, false));
        if (filtered)
        {
            // Return EPERM only for gettid. All calls must use the filtered path.
            task.SeccompFilters = Fiberish.Auth.Permission.SeccompFilter.Verify([
                0x20, 0, 0, 0, 0, 0, 0, 0, 0x15, 0, 0, 1, 178, 0, 0, 0,
                6, 0, 0, 0, 1, 0, 5, 0, 6, 0, 0, 0, 0, 0, 0xff, 0x7f
            ], null);
            Assert.NotNull(task.SeccompFilters);
        }
        cpu.WriteArmRegister(14, filtered ? ulong.MaxValue : (ulong)task.TID);
        cpu.WriteArmRegister(20, address);
        peer.CPU.WriteArmRegister(20, address);
        cpu.WriteArmRegister(1, (uint)(LinuxConstants.FUTEX_PRIVATE_FLAG |
            (park ? LinuxConstants.FUTEX_WAIT_BITSET : LinuxConstants.FUTEX_WAKE_BITSET)));
        cpu.WriteArmRegister(2, park ? 0UL : 1UL);
        cpu.WriteArmRegister(3, 0);
        cpu.WriteArmRegister(5, 2);
        var futex = task.Process.Syscalls.Futex;
        var key = FutexKey.Private(memory, address, 0);
        var queued = park ? null : futex.PrepareWait(key, 2);
        if (park) scheduler.ScheduleTimer(1, WakeParkedTask);
        var watchdog = scheduler.ScheduleTimer(5000, () => scheduler.Running = false);
        scheduler.Run(10_000);
        watchdog.Cancel();

        Assert.True(task.Exited && peer.Exited);
        Assert.Equal(park ? 0 : 1, task.ExitStatus);
        Assert.Equal(filtered ? 0UL : 7UL, cpu.DirectIdentityCalls);
        Assert.Equal(filtered ? 0UL : 1UL, cpu.DirectFutexCalls);
        Assert.Equal(park ? 1UL : 0UL, cpu.DirectFutexParks);
        Assert.Equal(park || filtered ? 0UL : 1UL, cpu.DirectFutexWakes);
        if (queued != null) Assert.True(queued.Result);
        Assert.Equal(0, futex.CheckpointTotalWaiterCount);

        void WakeParkedTask()
        {
            if (task.Status != FiberTaskStatus.Waiting)
            {
                scheduler.ScheduleTimer(1, WakeParkedTask);
                return;
            }
            Assert.Equal(0, futex.Wake(key, 1, 1));
            Assert.Equal(1, futex.Wake(key, 1, 2));
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    public async Task ParkedFutexWaiterResumesOnAnEligibleActiveCpu(bool pinnedElsewhere, bool waitAgain, bool timed)
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(pinnedElsewhere ? 3 : 2);
        uint[] wait =
        [
            0xd2800c48, // mov x8, #98
            0xd4000001, // futex WAIT_PRIVATE
            0xf100001f, // cmp x0, #0
            0x1a9f07ef, // cset w15, ne
            0xd2801648, // mov x8, #178
            0xd4000001, // gettid
            0xeb0e001f, // cmp x0, x14 (saved TID)
            0x1a9f07e0, // cset w0, ne
            0x0b0f0000, // add w0, w0, w15
            0x1100a800, // add w0, w0, #42
            0x52800029, // mov w9, #1
            0xb9000689, // str w9, [x20, #4] (release the peer)
            0xd2800ba8, // mov x8, #93
            0xd4000001  // exit(42 + errors)
        ];
        if (waitAgain)
        {
            wait = [.. wait[..4],
                0xaa1403e0, // mov x0, x20
                0xd4000001, // second WAIT on the same key
                0xf100001f, // cmp x0, #0
                0x1a9f07e9, // cset w9, ne
                0x0b0901ef, // add w15, w15, w9
                .. wait[4..]];
        }
        uint[] wake =
        [
            0xd2800c48, // mov x8, #98
            0xd4000001, // futex WAKE_PRIVATE
            0xd2800ba8, // mov x8, #93
            0xd4000001  // exit(number woken)
        ];
        WriteProgram(runtime, [.. wait, .. wake,
            0xb9400689, // ldr w9, [x20, #4]
            0x34ffffe9, // cbz w9, back to ldr
            0xd2800000, // mov x0, #0
            0xd2800ba8, // mov x8, #93
            0xd4000001  // exit(0)
        ]);

        var waiter = Start(runtime, scheduler);
        const int flags = (int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD | LinuxConstants.CLONE_SIGHAND);
        var waker = await waiter.Clone(flags, 0, 0, 0, 0);
        var peer = await waiter.Clone(flags, 0, 0, 0, 0);
        var cpu = waiter.CPU;
        var memory = waiter.Process.Mem;
        const ulong address = 1UL << 36;
        Assert.Equal(address, memory.Mmap(address, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[local-futex]", cpu));
        Assert.True(cpu.CopyToUser(address, new byte[8]));
        Assert.True(memory.PrefaultRange(cpu.InstructionPointer & LinuxConstants.PageMask64,
            LinuxConstants.PageSize, cpu, false));
        cpu.WriteArmRegister(0, address);
        cpu.WriteArmRegister(1, LinuxConstants.FUTEX_PRIVATE_FLAG | LinuxConstants.FUTEX_WAIT);
        cpu.WriteArmRegister(2, 0);
        if (timed) Assert.True(cpu.CopyToUser(address + 16, BitConverter.GetBytes(30L)));
        cpu.WriteArmRegister(3, timed ? address + 16 : 0);
        cpu.WriteArmRegister(14, (ulong)waiter.TID);
        cpu.WriteArmRegister(20, address);
        waker.CPU.InstructionPointer = cpu.InstructionPointer + (ulong)wait.Length * sizeof(uint);
        waker.CPU.WriteArmRegister(0, address);
        waker.CPU.WriteArmRegister(1, LinuxConstants.FUTEX_PRIVATE_FLAG | LinuxConstants.FUTEX_WAKE);
        waker.CPU.WriteArmRegister(2, 1);
        peer.CPU.InstructionPointer = waker.CPU.InstructionPointer + (ulong)wake.Length * sizeof(uint);
        peer.CPU.WriteArmRegister(20, address);
        if (pinnedElsewhere)
        {
            waiter.Affinity = 1UL << 2;
            waker.Affinity = 1UL << 0;
            peer.Affinity = 1UL << 1;
        }

        // Start only the waiter. A wake cannot race the initial comparison
        // or use the short same-slice handoff in this test.
        scheduler.RestoreCheckpointRunQueues([], [waiter]);
        waker.Status = peer.Status = FiberTaskStatus.Waiting;
        var futex = waiter.Process.Syscalls.Futex;
        var key = FutexKey.Private(memory, address, 0);
        scheduler.ScheduleTimer(1, ReleaseWaker);
        var watchdog = scheduler.ScheduleTimer(5000, () => scheduler.Running = false);
        scheduler.Run(10_000);
        watchdog.Cancel();

        Assert.True(waiter.Exited && waker.Exited && peer.Exited);
        Assert.Equal(42, waiter.ExitStatus);
        Assert.Equal(1, waker.ExitStatus);
        Assert.Equal(0, peer.ExitStatus);
        Assert.Equal(1UL, waker.CPU.DirectFutexWakes);
        Assert.Equal(pinnedElsewhere || timed ? 0UL : 1UL, cpu.LocalFutexDispatches);
        if (pinnedElsewhere) Assert.Equal(2, waiter.LastVirtualCpu);
        else if (waitAgain) Assert.Equal(1UL, cpu.DirectFutexParks);
        else if (!timed) Assert.Equal(1UL, cpu.DirectIdentityCalls);
        Assert.Null(waiter.PendingSyscall);
        Assert.Null(waiter.CheckpointWaitTimer);
        Assert.Equal(0, futex.GetWaiterCount(key));
        Assert.Equal(0, futex.CheckpointTotalWaiterCount);

        void ReleaseWaker()
        {
            if (waiter.Status != FiberTaskStatus.Waiting || waiter.PendingSyscall == null)
            {
                scheduler.ScheduleTimer(1, ReleaseWaker);
                return;
            }
            // Cross the kernel's short-wait window on its own timer wheel.
            scheduler.ScheduleTimer(2, AdmitPeers);
        }

        void AdmitPeers()
        {
            Assert.Equal(1, futex.GetWaiterCount(key));
            scheduler.ScheduleLocal(waker);
            scheduler.ScheduleLocal(peer);
            if (waitAgain) scheduler.ScheduleTimer(1, WakeSecond);
        }

        void WakeSecond()
        {
            if (cpu.LocalFutexDispatches == 0)
            {
                scheduler.ScheduleTimer(1, WakeSecond);
                return;
            }
            Assert.Equal(FiberTaskStatus.Waiting, waiter.Status);
            Assert.Equal(1, futex.CheckpointTotalWaiterCount);
            Assert.Equal(1, futex.Wake(key, 1));
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(11)]
    public async Task ResidentCpuDrainsPinnedWakeBatchAndReparksEachWaiter(int count)
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        uint[] wait =
        [
            0xd2800c48, // mov x8, #98
            0xd4000001, // WAIT_PRIVATE
            0xaa0003ef, // mov x15, x0
            0xaa1403e0, // mov x0, x20
            0xd4000001, // WAIT_PRIVATE on the second word
            0xaa0f0000, // orr x0, x0, x15
            0xd2800ba8, // mov x8, #93
            0xd4000001  // exit(combined wait results)
        ];
        uint[] wake =
        [
            0xd2800c48, // mov x8, #98
            0xd4000001, // WAKE_PRIVATE
            0xd2800ba8, // mov x8, #93
            0xd4000001  // exit(number woken)
        ];
        WriteProgram(runtime, [.. wait, .. wake,
            0xb9400289, // ldr w9, [x20]
            0x34ffffe9, // cbz w9, back to ldr
            0xd2800000, // mov x0, #0
            0xd2800ba8, // mov x8, #93
            0xd4000001  // exit(0)
        ]);
        const int flags = (int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD | LinuxConstants.CLONE_SIGHAND);
        var first = Start(runtime, scheduler);
        var waiters = new FiberTask[count];
        waiters[0] = first;
        for (var i = 1; i < count; i++) waiters[i] = await first.Clone(flags, 0, 0, 0, 0);
        var peer = await first.Clone(flags, 0, 0, 0, 0);
        var waker = await first.Clone(flags, 0, 0, 0, 0);
        var memory = first.Process.Mem;
        const ulong address = 1UL << 36;
        Assert.Equal(address, memory.Mmap(address, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[resident]", first.CPU));
        Assert.True(first.CPU.CopyToUser(address, new byte[12]));
        Assert.True(memory.PrefaultRange(first.CPU.InstructionPointer & LinuxConstants.PageMask64,
            LinuxConstants.PageSize, first.CPU, false));
        foreach (var waiter in waiters)
        {
            waiter.Affinity = 2;
            waiter.CPU.WriteArmRegister(0, address);
            waiter.CPU.WriteArmRegister(1, LinuxConstants.FUTEX_PRIVATE_FLAG | LinuxConstants.FUTEX_WAIT);
            waiter.CPU.WriteArmRegister(2, 0);
            waiter.CPU.WriteArmRegister(3, 0);
            waiter.CPU.WriteArmRegister(20, address + 4);
        }
        waker.Affinity = 2;
        waker.CPU.InstructionPointer = first.CPU.InstructionPointer + (ulong)wait.Length * sizeof(uint);
        waker.CPU.WriteArmRegister(0, address);
        waker.CPU.WriteArmRegister(1, LinuxConstants.FUTEX_PRIVATE_FLAG | LinuxConstants.FUTEX_WAKE);
        waker.CPU.WriteArmRegister(2, (ulong)count);
        peer.Affinity = 1;
        peer.CPU.InstructionPointer = waker.CPU.InstructionPointer + (ulong)wake.Length * sizeof(uint);
        peer.CPU.WriteArmRegister(20, address + 8);
        scheduler.RestoreCheckpointRunQueues([], waiters);
        waker.Status = peer.Status = FiberTaskStatus.Waiting;
        var futex = first.Process.Syscalls.Futex;
        var secondKey = FutexKey.Private(memory, address, 4);
        scheduler.ScheduleTimer(1, AwaitPark);
        var watchdog = scheduler.ScheduleTimer(5000, () => scheduler.Running = false);
        scheduler.Run(10_000);
        watchdog.Cancel();

        Assert.True(peer.Exited && waker.Exited);
        Assert.Equal(count, waker.ExitStatus);
        Assert.Equal((ulong)count, waker.CPU.DirectFutexWakes);
        int limit = Environment.GetEnvironmentVariable("FIBERISH_DISABLE_RESIDENT_VCPU") == "1" ? 1 : 8;
        Assert.Equal(Math.Min(count, limit), waiters.Count(t => t.CPU.LocalFutexDispatches == 1));
        Assert.All(waiters, waiter =>
        {
            Assert.True(waiter.Exited);
            Assert.Equal(0, waiter.ExitStatus);
            Assert.Equal(1, waiter.LastVirtualCpu);
            Assert.Null(waiter.PendingSyscall);
        });
        Assert.Equal(0, futex.CheckpointTotalWaiterCount);

        void AwaitPark()
        {
            if (waiters.Any(t => t.Status != FiberTaskStatus.Waiting || t.PendingSyscall == null))
            {
                scheduler.ScheduleTimer(1, AwaitPark);
                return;
            }
            scheduler.ScheduleTimer(2, () =>
            {
                Assert.Equal(count, futex.CheckpointTotalWaiterCount);
                scheduler.ScheduleLocal(peer);
                scheduler.ScheduleLocal(waker);
                scheduler.ScheduleTimer(1, ReleaseBatch);
            });
        }

        void ReleaseBatch()
        {
            if (futex.GetWaiterCount(secondKey) != count)
            {
                scheduler.ScheduleTimer(1, ReleaseBatch);
                return;
            }
            Assert.True(peer.CPU.CopyToUser(address + 8, BitConverter.GetBytes(1)));
            Assert.Equal(count, futex.Wake(secondKey, count));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParallelFutexWaitCanBeClaimedBeforeOrAfterTheJoin(bool sameRound)
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        using var entered = new Barrier(2);
        var timeout = scheduler.ScheduleTimer(8_000, () => scheduler.Running = false);
        WriteProgram(runtime,
        [
            0xd2800c48, // mov x8, #98
            0xd4000001, // svc #0
            0xd2800ba8, // mov x8, #93
            0xd4000001  // exit with futex result
        ]);
        var waiter = Start(runtime, scheduler);
        var waker = await waiter.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD |
                                            LinuxConstants.CLONE_SIGHAND), 0, 0, 0, 0);
        var mem = waiter.Process.Mem;
        const ulong address = 1UL << 36;
        Assert.Equal(address, mem.Mmap(address, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[parallel-futex]", waiter.CPU));
        Assert.True(waiter.CPU.CopyToUser(address, new byte[4]));
        Assert.True(mem.PrefaultRange(waiter.CPU.InstructionPointer & LinuxConstants.PageMask64,
            LinuxConstants.PageSize, waiter.CPU, false));
        var key = FutexKey.Private(mem, address, 0);
        var syscalls = waiter.Process.Syscalls;
        Configure(waiter, LinuxConstants.FUTEX_WAIT, 0);
        Configure(waker, LinuxConstants.FUTEX_WAKE, 1);
        var observed = false;
        syscalls.ParallelSyscallDispatching = (engine, operation) =>
        {
            if (operation != X86SyscallNumbers.futex_time64) return;
            Assert.True(entered.SignalAndWait(TimeSpan.FromSeconds(3)));
            if (engine != waker.CPU) return;
            observed = SpinWait.SpinUntil(() => syscalls.Futex.GetWaiterCount(key) == 1, TimeSpan.FromSeconds(3));
        };
        if (!sameRound)
        {
            // Force the ordinary owner wake after the worker's WAIT was armed.
            waker.CPU.WriteArmRegister(1, LinuxConstants.FUTEX_WAKE);
            syscalls.ParallelSyscallDispatching = (engine, op) =>
            {
                if (op == X86SyscallNumbers.futex_time64 && engine == waiter.CPU) observed = true;
            };
        }
        scheduler.Run(10_000);
        timeout.Cancel();
        Assert.True(observed);
        Assert.True(waiter.Exited);
        Assert.True(waker.Exited);
        Assert.Equal(0, waiter.ExitStatus);
        Assert.Equal(1, waker.ExitStatus);
        Assert.Equal(0, syscalls.Futex.CheckpointTotalWaiterCount);

        static void Configure(FiberTask task, int op, ulong value)
        {
            task.CPU.WriteArmRegister(0, address);
            task.CPU.WriteArmRegister(1, (uint)(op | LinuxConstants.FUTEX_PRIVATE_FLAG));
            task.CPU.WriteArmRegister(2, value);
            task.CPU.WriteArmRegister(3, 0);
        }
    }
#endif

    [Fact]
    public async Task ParallelPrivateFutexSkipsUnmatchedWakesAndClaimsOneGuestWaiter()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        using var bothWakesEntered = new Barrier(2);
        var timeout = scheduler.ScheduleTimer(8_000, () => scheduler.Running = false);
        WriteProgram(runtime,
        [
            0xd2800c48, // mov x8, #98 (futex)
            0xd4000001, // svc #0
            0xb50000a0, // cbnz x0, exit
            0xb400008f, // cbz x15, exit (the waiter only calls futex once)
            0xaa1403e0, // mov x0, x20 (address of the parked waiter)
            0xd2800025, // mov x5, #1 (matching bitset)
            0xd4000001, // svc #0
            0xd2800ba8, // mov x8, #93 (exit with futex result)
            0xd4000001  // svc #0
        ]);
        var waiter = Start(runtime, scheduler);
        const int thread = (int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD | LinuxConstants.CLONE_SIGHAND);
        var first = await waiter.Clone(thread, 0, 0, 0, 0);
        var second = await waiter.Clone(thread, 0, 0, 0, 0);
        var mem = waiter.Process.Mem;
        var address = mem.Mmap(0, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous, null, 0, "[futex-test]", waiter.CPU);
        Assert.True(mem.PrefaultRange(waiter.CPU.InstructionPointer & LinuxConstants.PageMask64,
            LinuxConstants.PageSize, waiter.CPU, false));
        Assert.True(waiter.CPU.CopyToUser(address, new byte[8]));
        var key = FutexKey.Private(mem, address, 0);
        var syscalls = waiter.Process.Syscalls;
        SetFutex(waiter, address, LinuxConstants.FUTEX_WAIT_BITSET, value: 0);
        SetFutex(first, address, LinuxConstants.FUTEX_WAKE_BITSET, value: 1);
        SetFutex(second, address + 4, LinuxConstants.FUTEX_WAKE_BITSET, value: 1);
        first.Status = FiberTaskStatus.Waiting;
        second.Status = FiberTaskStatus.Waiting;

        var interrupt = waiter.CPU.InterruptHandler!;
        waiter.CPU.InterruptHandler = (engine, vector) =>
        {
            var number = engine.ReadArmRegister(8);
            var result = interrupt(engine, vector);
            if (number == 98)
            {
                Assert.Equal(1, syscalls.Futex.GetWaiterCount(key));
                scheduler.ScheduleLocal(first);
                scheduler.ScheduleLocal(second);
            }
            return result;
        };
        var wakeThreads = new ConcurrentDictionary<int, int>();
        syscalls.ParallelSyscallDispatching = (engine, operation) =>
        {
            if (operation != X86SyscallNumbers.futex_time64 || engine.ReadArmRegister(5) != 2) return;
            var task = Assert.IsType<FiberTask>(engine.Owner);
            Assert.True(wakeThreads.TryAdd(task.TID, Environment.CurrentManagedThreadId));
            Assert.True(bothWakesEntered.SignalAndWait(TimeSpan.FromSeconds(5)));
        };

        scheduler.Run(10_000);
        timeout.Cancel();

        Assert.True(waiter.Exited);
        Assert.Equal(0, waiter.ExitStatus);
        Assert.True(first.Exited);
        Assert.True(second.Exited);
        Assert.Equal(new[] { 0, 1 }, new[] { first.ExitStatus, second.ExitStatus }.Order());
        Assert.Equal(2, wakeThreads.Count);
        Assert.NotEqual(wakeThreads[first.TID], wakeThreads[second.TID]);
        Assert.Equal(0, syscalls.Futex.GetWaiterCount(key));

        void SetFutex(FiberTask task, ulong word, int operation, ulong value)
        {
            task.CPU.WriteArmRegister(0, word);
            task.CPU.WriteArmRegister(1, (uint)(operation | LinuxConstants.FUTEX_PRIVATE_FLAG));
            task.CPU.WriteArmRegister(2, value);
            task.CPU.WriteArmRegister(3, 0);
            task.CPU.WriteArmRegister(4, 0);
            task.CPU.WriteArmRegister(5, value == 0 ? 1UL : 2UL);
            task.CPU.WriteArmRegister(15, value);
            task.CPU.WriteArmRegister(20, address);
        }
    }

    [Fact]
    public async Task ParallelRegistryReadersSeeTaskAndProcessRetirementAtTheNextRound()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        WriteProgram(runtime,
        [
            0xd2800f08, // mov x8, #120 (sched_getscheduler)
            0xaa0e03e0, // mov x0, x14
            0xd4000001, // svc #0
            0xaa0003e9, // mov x9, x0
            0xb400000d, // cbz x13, . (wait for the owner to retire the target)
            0xd2800f08, // mov x8, #120
            0xaa0e03e0, // mov x0, x14
            0xd4000001, // svc #0
            0xb400000c, // cbz x12, . (keep both readers runnable until both have looked up the target)
            0xeb0f001f, // cmp x0, x15
            0x54000081, // b.ne failure
            0xb5000069, // cbnz x9, failure
            0xd2800540, // mov x0, #42
            0x14000002, // b exit
            0xd2800020, // failure: mov x0, #1
            0xd2800ba8, // exit: mov x8, #93
            0xd4000001  // svc #0
        ]);
        var parent = Start(runtime, scheduler);
        var child = await parent.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD |
                                            LinuxConstants.CLONE_SIGHAND), 0, 0, 0, 0);
        var target = await parent.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        target.Status = FiberTaskStatus.Waiting;
        target.ExecutionMode = TaskExecutionMode.Stopped;
        Assert.Same(target.CPU, target.Process.Syscalls.CurrentSyscallEngine);
        Assert.True(parent.Process.Mem.PrefaultRange(parent.CPU.InstructionPointer & LinuxConstants.PageMask64,
            LinuxConstants.PageSize, parent.CPU, false));
        foreach (var task in new[] { parent, child })
        {
            task.CPU.WriteArmRegister(12, 0);
            task.CPU.WriteArmRegister(13, 0);
            task.CPU.WriteArmRegister(14, (ulong)target.TID);
            task.CPU.WriteArmRegister(15, unchecked((ulong)-(long)Errno.ESRCH));
        }

        var lookups = new ConcurrentDictionary<int, int>();
        var beforeRetirement = 0;
        var afterRetirement = 0;
        var retired = false;
        parent.Process.Syscalls.ParallelSyscallDispatching = (engine, operation) =>
        {
            if (operation != X86SyscallNumbers.sched_getscheduler) return;
            var task = (FiberTask)engine.Owner!;
            var visit = lookups.AddOrUpdate(task.TID, 1, static (_, count) => count + 1);
            if (visit == 1)
            {
                Assert.Same(target, scheduler.GetTask(target.TID));
                Assert.Same(target.Process, scheduler.GetProcess(target.PID));
                if (Interlocked.Increment(ref beforeRetirement) == 2)
                    scheduler.ScheduleFromAnyThread(() =>
                    {
                        Assert.True(scheduler.UnregisterProcess(target.PID));
                        scheduler.CleanupDeadProcess(target.Process);
                        retired = target.IsRetiring;
                        parent.CPU.WriteArmRegister(13, 1);
                        child.CPU.WriteArmRegister(13, 1);
                    }, null, urgent: true);
            }
            else
            {
                Assert.Equal(2, visit);
                Assert.Null(scheduler.GetTask(target.TID));
                Assert.Null(scheduler.GetProcess(target.PID));
                if (Interlocked.Increment(ref afterRetirement) == 2)
                    scheduler.ScheduleFromAnyThread(() =>
                    {
                        parent.CPU.WriteArmRegister(12, 1);
                        child.CPU.WriteArmRegister(12, 1);
                    }, null, urgent: true);
            }
        };

        scheduler.Run(10_000);

        Assert.True(retired);
        Assert.True(parent.Exited);
        Assert.True(child.Exited);
        Assert.Equal(42, parent.ExitStatus);
        Assert.Equal(42, child.ExitStatus);
        Assert.Equal(2, lookups[parent.TID]);
        Assert.Equal(2, lookups[child.TID]);
    }

    [Fact]
    public async Task AddressSpaceChangedDuringPreparationIsSynchronizedBeforeDispatch()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        WriteImage(runtime, "program", Elf64Image.Create());
        var parent = Start(runtime, scheduler);
        var child = await parent.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD |
                                            LinuxConstants.CLONE_SIGHAND), 0, 0, 0, 0);
        var memory = parent.Process.Mem;
        long changedSequence = 0;
        long observedSequence = 0;

        child.Continuation = () =>
        {
            // The parent's first preparation already synchronized this address space.
            changedSequence = memory.BumpCodeCacheSequence();
            memory.RecordCodeCacheResetRange(changedSequence, Elf64Image.VirtualAddress, LinuxConstants.PageSize);
            child.ExecutionMode = TaskExecutionMode.RunningGuest;
            scheduler.Schedule(child);
        };
        var interrupt = parent.CPU.InterruptHandler!;
        parent.CPU.InterruptHandler = (engine, vector) =>
        {
            observedSequence = engine.AddressSpaceCodeCacheSequenceSeen;
            return interrupt(engine, vector);
        };

        scheduler.Run(5_000);

        Assert.True(parent.Exited);
        Assert.True(child.Exited);
        Assert.NotEqual(0, changedSequence);
        Assert.Equal(changedSequence, observedSequence);
    }

    [Fact]
    public async Task SharedAddressSpaceUsesDistinctHostThreadsAndOwnerThreadServices()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        var image = Elf64Image.Create();
        uint[] instructions =
        [
            0xd2801508, // mov x8, #168
            0xd4000001, // svc #0 (getcpu)
            0x889ffd49, // stlr w9, [x10]
            0x88dffd6c, // ldar w12, [x11]
            0x34ffffec, // cbz w12, back to ldar
            0xd2800540, // mov x0, #42
            0xd2800ba8, // mov x8, #93
            0xd4000001  // svc #0 (exit)
        ];
        for (var index = 0; index < instructions.Length; ++index)
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((int)Elf64Image.EntryOffset + index * 4),
                instructions[index]);
        WriteImage(runtime, "program", image);
        var parent = Start(runtime, scheduler);
        var child = await parent.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD |
                                            LinuxConstants.CLONE_SIGHAND), 0, 0, 0, 0);
        Assert.Same(parent.Process.Mem, child.Process.Mem);

        var flags = parent.Process.Mem.Mmap(0, 2 * LinuxConstants.PageSize,
            Protection.Read | Protection.Write, MapFlags.Private | MapFlags.Anonymous,
            null, 0, "[smp-test]", parent.CPU);
        var results = flags + LinuxConstants.PageSize;
        var svcThreads = new List<int>();
        var faultThreads = new List<int>();
        var observations = new List<(uint Cpu, int HostThread)>();
        Configure(parent, flags, flags + 4, results);
        Configure(child, flags + 4, flags, results + 4);

        var serviceThread = Environment.CurrentManagedThreadId;
        scheduler.Run(5_000);

        Assert.True(parent.Exited);
        Assert.True(child.Exited);
        Assert.Equal(42, parent.ExitStatus);
        Assert.Equal(42, child.ExitStatus);
        Assert.Equal(4, svcThreads.Count);
        Assert.All(svcThreads, thread => Assert.Equal(serviceThread, thread));
        Assert.NotEmpty(faultThreads);
        Assert.All(faultThreads, thread => Assert.Equal(serviceThread, thread));
        Assert.Equal(new uint[] { 0, 1 }, observations.Select(observation => observation.Cpu));
        Assert.Equal(serviceThread, observations[0].HostThread);
        Assert.NotEqual(serviceThread, observations[1].HostThread);

        void Configure(FiberTask task, ulong ownFlag, ulong otherFlag, ulong resultAddress)
        {
            task.CPU.WriteArmRegister(0, resultAddress);
            task.CPU.WriteArmRegister(1, 0);
            task.CPU.WriteArmRegister(9, 1);
            task.CPU.WriteArmRegister(10, ownFlag);
            task.CPU.WriteArmRegister(11, otherFlag);
            var interrupt = task.CPU.InterruptHandler!;
            task.CPU.InterruptHandler = (engine, vector) =>
            {
                svcThreads.Add(Environment.CurrentManagedThreadId);
                var number = engine.ReadArmRegister(8);
                var handled = interrupt(engine, vector);
                if (number == 168)
                {
                    Span<byte> cpu = stackalloc byte[sizeof(uint)];
                    Assert.True(engine.CopyFromUser(resultAddress, cpu));
                    observations.Add((BinaryPrimitives.ReadUInt32LittleEndian(cpu), task.LastGuestHostThreadId));
                }
                return handled;
            };
            var fault = task.CPU.ExtendedFaultHandler!;
            task.CPU.ExtendedFaultHandler = (engine, address, access) =>
            {
                if (address < results)
                    faultThreads.Add(Environment.CurrentManagedThreadId);
                return fault(engine, address, access);
            };
        }
    }

    [Fact]
    public async Task ParallelWriteFaultCanPatchExecutableCodeInAnotherAddressSpace()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(2);
        var image = Elf64Image.Create();
        uint[] instructions =
        [
            0xb9000149, // str w9, [x10]
            0xd2800540, // mov x0, #42
            0xd2800ba8, // mov x8, #93
            0xd4000001, // svc #0 (exit)
            0xd63f0140, // blr x10
            0x34ffffe0, // cbz w0, back to blr
            0xd2800ba8, // mov x8, #93
            0xd4000001  // svc #0 (exit)
        ];
        for (var index = 0; index < instructions.Length; ++index)
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((int)Elf64Image.EntryOffset + index * 4),
                instructions[index]);
        WriteImage(runtime, "program", image);

        var writer = Start(runtime, scheduler);
        var shared = writer.Process.Mem.Mmap(0, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Shared | MapFlags.Anonymous, null, 0, "[shared-code]", writer.CPU);
        var function = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(function, 0x52800000); // mov w0, #0
        BinaryPrimitives.WriteUInt32LittleEndian(function.AsSpan(4), 0xd65f03c0); // ret
        Assert.True(writer.CPU.CopyToUser(shared, function));

        var reader = await writer.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        Assert.NotSame(writer.Process.Mem, reader.Process.Mem);
        Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(reader.Process.Mem, reader.CPU,
            shared, LinuxConstants.PageSize, Protection.Read | Protection.Exec, reader.Process));
        Assert.Contains(shared, writer.Process.Mem.SnapshotTbWpPages());

        writer.CPU.WriteArmRegister(9, 0x52800540); // mov w0, #42
        writer.CPU.WriteArmRegister(10, shared);
        reader.CPU.WriteArmRegister(10, shared);
        reader.CPU.InstructionPointer = writer.CPU.InstructionPointer + 16;

        scheduler.Run(2_000);

        Assert.True(writer.Exited);
        Assert.True(reader.Exited);
        Assert.Equal(42, writer.ExitStatus);
        Assert.Equal(42, reader.ExitStatus);
    }

#endif

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task CooperativeFutexWakeYieldsForActualWaiterOnly(bool bitset, bool matched)
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler();
        // Two real guest threads. The first sleeps on a mutex-like word held
        // by the second. The unlocker clears it, wakes one waiter, then
        // immediately attempts to retake it without voluntarily yielding.
        WriteProgram(runtime,
        [
            0xd2800c48, // mov x8, #98 (futex)
            0xd4000001, // svc #0
            0xb5000080, // cbnz x0, failure
            0xb9400280, // ldr w0, [x20] (was the word still released?)
            0xd2800ba8, // mov x8, #93 (exit)
            0xd4000001, // svc #0
            0xd2800060, // failure: mov x0, #3
            0xd2800ba8, // mov x8, #93
            0xd4000001, // svc #0
            0xb900029f, // unlocker: str wzr, [x20]
            0xd2800c48, // mov x8, #98
            0xd4000001, // svc #0
            matched ? 0xf100041fu : 0xf100001fu, // cmp x0, #1 or #0
            0x540000a1, // b.ne wake_failure
            0x52800029, // mov w9, #1
            0xb9000289, // str w9, [x20] (retake)
            0xd2800000, // mov x0, #0
            0x14000002, // b unlocker_exit
            0xd2800080, // wake_failure: mov x0, #4
            0xd2800ba8, // unlocker_exit: mov x8, #93
            0xd4000001  // svc #0
        ]);
        var first = Start(runtime, scheduler);
        var entry = first.CPU.InstructionPointer;
        var mem = first.Process.Mem;
        var address = mem.Mmap(0, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous, null, 0, "[futex-handoff]", first.CPU);
        Assert.True(first.CPU.CopyToUser(address, new byte[] { 1, 0, 0, 0 }));
        var second = await first.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD |
                                             LinuxConstants.CLONE_SIGHAND), 0, 0, 0, 0);
        // In the zero-wake case the unlocker runs first, with no parked
        // waiter. The peer reads the word afterwards; a gratuitous yield
        // would let it observe the released value instead of the retake.
        var waiter = matched ? first : second;
        var waker = matched ? second : first;
        waiter.CPU.InstructionPointer = matched ? entry : entry + 3 * sizeof(uint);
        waker.CPU.InstructionPointer = entry + 9 * sizeof(uint);
        Configure(waiter, bitset ? LinuxConstants.FUTEX_WAIT_BITSET : LinuxConstants.FUTEX_WAIT);
        Configure(waker, bitset ? LinuxConstants.FUTEX_WAKE_BITSET : LinuxConstants.FUTEX_WAKE);
        scheduler.Run(2_000);

        Assert.True(waiter.Exited);
        Assert.True(waker.Exited);
        Assert.Equal(0, waker.ExitStatus);
        Assert.Equal(matched ? 0 : 1, waiter.ExitStatus);

        void Configure(FiberTask task, int operation)
        {
            task.CPU.WriteArmRegister(0, address);
            task.CPU.WriteArmRegister(1, (uint)(operation | LinuxConstants.FUTEX_PRIVATE_FLAG));
            task.CPU.WriteArmRegister(2, 1);
            task.CPU.WriteArmRegister(3, 0);
            task.CPU.WriteArmRegister(4, 0);
            task.CPU.WriteArmRegister(5, uint.MaxValue);
            task.CPU.WriteArmRegister(20, address);
        }
    }

    private static void WriteProgram(KernelRuntime runtime, uint[] instructions)
    {
        var image = Elf64Image.Create();
        var codeEnd = Elf64Image.EntryOffset + (uint)instructions.Length * sizeof(uint);
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(Elf64Image.ProgramHeaderOffset + 32),
            Math.Max((ulong)Elf64Image.FileSize, codeEnd));
        for (var index = 0; index < instructions.Length; ++index)
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((int)Elf64Image.EntryOffset + index * 4),
                instructions[index]);
        WriteImage(runtime, "program", image);
    }
    [Fact]
    public void ProcessEntry_Uses64BitVectorsAndRunsTheInterpreter()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler();
        WriteImage(runtime, "program", Elf64Image.Create(interpreter: "/loader"));
        WriteImage(runtime, "loader", Elf64Image.Create(0, pie: true));

        var task = Start(runtime, scheduler);
        var cpu = task.CPU;
        Assert.Equal(GuestArchitecture.AArch64, cpu.Architecture);
        Assert.Equal(0ul, cpu.StackPointer & 15);
        Assert.Equal(0ul, cpu.ReadArmRegister(0));
        Assert.Equal(0ul, cpu.ReadArmRegister(30));

        var layout = task.Process.Mem.Layout!;
        var loadBase = layout.InterpreterBaseHint & ~0xffffu;
        Assert.Equal((ulong)loadBase + Elf64Image.EntryOffset, cpu.InstructionPointer);

        var stackPointer = checked((uint)cpu.StackPointer);
        var stat = ProcFsManager.GenerateStat(task.Process);
        var fieldsAfterComm = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal((ulong)stackPointer, ulong.Parse(fieldsAfterComm[28 - 3]));
        Assert.NotNull(task.Process.Mem.FindVmArea(stackPointer));

        var stack = new byte[layout.InitialStackTop - stackPointer];
        Assert.True(cpu.CopyFromUser(stackPointer, stack));
        ulong Word(int index) => BinaryPrimitives.ReadUInt64LittleEndian(stack.AsSpan(index * 8));
        uint StringOffset(ulong address) => checked((uint)address - stackPointer);
        string CString(ulong address)
        {
            var bytes = stack.AsSpan((int)StringOffset(address));
            return System.Text.Encoding.UTF8.GetString(bytes[..bytes.IndexOf((byte)0)]);
        }

        Assert.Equal(2ul, Word(0));
        Assert.Equal("/program", CString(Word(1)));
        Assert.Equal("arg", CString(Word(2)));
        Assert.Equal(0ul, Word(3));
        Assert.Equal("TEST=value", CString(Word(4)));
        Assert.Equal(0ul, Word(5));

        var auxiliary = new Dictionary<ulong, ulong>();
        for (var index = 6; Word(index) != 0; index += 2)
            auxiliary.Add(Word(index), Word(index + 1));
        Assert.Equal("aarch64", CString(auxiliary[LinuxConstants.AT_PLATFORM]));
        Assert.Equal("/program", CString(auxiliary[LinuxConstants.AT_EXECFN]));
        Assert.Equal(layout.AuxRandomBytes, stack.AsSpan((int)StringOffset(auxiliary[LinuxConstants.AT_RANDOM]), 16).ToArray());
        Assert.Equal((ulong)LinuxConstants.PageSize, auxiliary[LinuxConstants.AT_PAGESZ]);
        Assert.Equal((ulong)loadBase, auxiliary[LinuxConstants.AT_BASE]);
        Assert.Equal((ulong)Elf64Image.VirtualAddress + Elf64Image.EntryOffset, auxiliary[LinuxConstants.AT_ENTRY]);
        Assert.Equal((ulong)Elf64Image.VirtualAddress + Elf64Image.ProgramHeaderOffset, auxiliary[LinuxConstants.AT_PHDR]);
        Assert.Equal((ulong)Elf64Image.ProgramHeaderSize, auxiliary[LinuxConstants.AT_PHENT]);
        Assert.Equal(2ul, auxiliary[LinuxConstants.AT_PHNUM]);

        var bss = new byte[Elf64Image.MemorySize - Elf64Image.FileSize];
        Assert.True(cpu.CopyFromUser(Elf64Image.VirtualAddress + Elf64Image.FileSize, bss));
        Assert.All(bss, value => Assert.Equal((byte)0, value));

        scheduler.Run(100);
        Assert.True(task.Exited);
        Assert.Equal(42, task.ExitStatus);
    }

    [Fact]
    public void ProcessEntry_RejectsA32BitInterpreterForAnAArch64Image()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler();
        WriteImage(runtime, "program", Elf64Image.Create(interpreter: "/loader"));
        var elf32 = new byte[52];
        Elf64Image.Create().AsSpan(0, 24).CopyTo(elf32);
        elf32[4] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(elf32.AsSpan(18), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(elf32.AsSpan(40), 52);
        WriteImage(runtime, "loader", elf32);

        var error = Assert.Throws<ExecFileException>(() => Start(runtime, scheduler));
        Assert.Equal(Errno.ELIBBAD, error.Error);
    }

    [Fact]
    public void ProcessEntry_ExecutesLoadSegmentAboveFourGiB()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler();
        var image = Elf64Image.Create();
        const ulong address = (1UL << 38) + 0x400000;
        var entry = address + Elf64Image.EntryOffset;
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(24), entry);
        var load = image.AsSpan(Elf64Image.ProgramHeaderOffset, Elf64Image.ProgramHeaderSize);
        BinaryPrimitives.WriteUInt64LittleEndian(load[16..], address);
        WriteImage(runtime, "program", image);

        var task = Start(runtime, scheduler);
        Assert.Equal(entry, task.CPU.InstructionPointer);
        scheduler.Run(100);
        Assert.True(task.Exited);
        Assert.Equal(42, task.ExitStatus);
    }

    [Fact]
    public void ProcessEntry_RejectsAnAddressOutsideTheGuestMappingRange()
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler();
        var image = Elf64Image.Create();
        var load = image.AsSpan(Elf64Image.ProgramHeaderOffset, Elf64Image.ProgramHeaderSize);
        BinaryPrimitives.WriteUInt64LittleEndian(load[16..], LinuxConstants.TaskSizeAArch64);
        WriteImage(runtime, "program", image);

        Assert.Throws<FatalExecException>(() => Start(runtime, scheduler));
        Assert.Null(runtime.Memory.FindVmArea(Elf64Image.VirtualAddress));
    }

    private static KernelRuntime CreateRuntime()
    {
        var runtime = KernelRuntime.BootstrapBare(false);
        var tmpfsType = new FileSystemType
        {
            Name = "tmpfs",
            Factory = static _ => new Tmpfs(),
            FactoryWithContext = static (_, memory) => new Tmpfs(memoryContext: memory)
        };
        var root = tmpfsType.CreateAnonymousFileSystem(runtime.MemoryContext).ReadSuper(tmpfsType, 0, "elf64-test", null);
        runtime.Syscalls.MountRoot(root, new SyscallManager.RootMountOptions
        {
            Source = "tmpfs",
            FsType = "tmpfs",
            Options = "rw"
        });
        return runtime;
    }

    private static void WriteImage(KernelRuntime runtime, string name, byte[] image) =>
        runtime.Syscalls.WriteFileInDetachedMount(runtime.Syscalls.RootMount!, name, image, 0x1ed);

    private static FiberTask Start(KernelRuntime runtime, KernelScheduler scheduler)
    {
        var (location, path) = runtime.Syscalls.ResolvePath("/program", true);
        return ProcessFactory.CreateInitProcess(runtime, location.Dentry!, path, ["/program", "arg"], ["TEST=value"],
            scheduler, mount: location.Mount);
    }
}
#endif
