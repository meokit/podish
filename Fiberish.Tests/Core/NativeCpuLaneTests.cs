#if FIBER_NATIVE_KERNEL && !PODISH_BROWSER_SYNC && (FIBER_AARCH64_SMP || FIBER_I386_SMP)
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Fiberish.Core;
using Fiberish.Cpu.Native;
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
    private const uint AdvanceTry = 0;
    private const uint AdvanceWait = 1;
    private const uint AdvanceDrain = 2;
    private const ulong AdvanceSentinel = 0x5a5a5a5a5a5a5a5aUL;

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

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void NativeCpuPoolZeroActiveRoundAdvancesToTerminal(int lanes)
    {
        var pool = new NativeCpuPool(lanes, 0);
        ulong generation = 0;
        NativeRoundBuffers? buffers = null;
        try
        {
            foreach (var mode in new[] { AdvanceTry, AdvanceWait, AdvanceDrain })
            {
                var round = pool.AcquireRound(null);
                buffers ??= round;
                Assert.Same(buffers, round);
                generation = pool.Begin(round);
                Assert.NotEqual(0UL, generation);
                Assert.Equal(generation, pool.CurrentGeneration);
                var result = pool.Advance(generation, mode);
                Assert.True(result == 1, $"mode {mode} returned {result}");
                Assert.Equal(0UL, pool.CurrentGeneration);
                pool.ReleaseRound();
                generation = 0;
            }
        }
        finally
        {
            CleanupNativeCpuPool(pool, generation);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void NativeCpuPoolZeroActiveRoundWaitRenewOneRetires(int lanes)
    {
        Assert.Equal(3u, NativeCpuPool.AdvanceWaitRenewOne);
        var pool = new NativeCpuPool(lanes, 0);
        ulong generation = 0;
        try
        {
            var buffers = pool.AcquireRound(null);
            generation = pool.Begin(buffers);
            Assert.NotEqual(0UL, generation);
            Assert.Equal(generation, pool.CurrentGeneration);
            var result = pool.Advance(generation, NativeCpuPool.AdvanceWaitRenewOne);
            Assert.True(result == 1, $"mode 3 returned {result}");
            Assert.Equal(0UL, pool.CurrentGeneration);
            pool.ReleaseRound();
            generation = 0;
        }
        finally
        {
            CleanupNativeCpuPool(pool, generation);
        }
    }

    [Fact]
    public void NativeCpuPoolAdvanceRejectionsPreserveActiveRoundAndAllowReuse()
    {
        var pool = new NativeCpuPool(2, 0);
        ulong generation = 0;
        NativeRoundBuffers? buffers = null;
        try
        {
            buffers = pool.AcquireRound(null);
            generation = pool.Begin(buffers);
            Assert.NotEqual(0UL, generation);
            Assert.Equal(generation, pool.CurrentGeneration);
            Assert.Same(buffers, pool.CurrentBuffers);
            buffers.Results[0].Pc = AdvanceSentinel;

            var original = generation;
            Assert.Throws<InvalidOperationException>(() =>
                pool.AcquireFollowupPlan(NativeCpuAbi.FollowupReadyLease, 2, 1, 1, 0));
            Assert.Equal(original, pool.CurrentGeneration);
            Assert.Same(buffers, pool.CurrentBuffers);
            Assert.Equal(AdvanceSentinel, buffers.Results[0].Pc);
            Assert.Equal(-1, pool.Advance(0UL, AdvanceWait));
            Assert.Equal(-1, pool.Advance(original + 1, AdvanceWait));
            Assert.Equal(-1, pool.Advance(original, 4));
            Assert.Equal(-1, pool.Advance(original, uint.MaxValue));
            Assert.Equal(original, pool.CurrentGeneration);
            Assert.Same(buffers, pool.CurrentBuffers);
            Assert.Equal(AdvanceSentinel, buffers.Results[0].Pc);

            Assert.Throws<InvalidOperationException>(() => pool.AcquireRound(null));
            Assert.Equal(0UL, pool.Begin(buffers));
            Assert.Equal(original, pool.CurrentGeneration);
            Assert.Same(buffers, pool.CurrentBuffers);
            Assert.Equal(AdvanceSentinel, buffers.Results[0].Pc);

            Assert.Equal(1, pool.Advance(original, AdvanceWait));
            Assert.Equal(0UL, pool.CurrentGeneration);
            Assert.Equal(-1, pool.Advance(original, AdvanceWait));
            Assert.Equal(0UL, pool.CurrentGeneration);
            Assert.Same(buffers, pool.CurrentBuffers);

            pool.ReleaseRound();
            pool.ReleaseRound();
            generation = 0;
            var reused = pool.AcquireRound(null);
            Assert.Same(buffers, reused);
            generation = pool.Begin(reused);
            Assert.NotEqual(0UL, generation);
            Assert.NotEqual(original, generation);
            Assert.Equal(generation, pool.CurrentGeneration);
            reused.Results[0].Pc = AdvanceSentinel;
            Assert.Equal(-1, pool.Advance(original, AdvanceWait));
            Assert.Equal(generation, pool.CurrentGeneration);
            Assert.Same(reused, pool.CurrentBuffers);
            Assert.Equal(AdvanceSentinel, reused.Results[0].Pc);
            Assert.Equal(1, pool.Advance(generation, AdvanceDrain));
            pool.ReleaseRound();
            generation = 0;
        }
        finally
        {
            CleanupNativeCpuPool(pool, generation);
        }
    }

    [Fact]
    public void NativeCpuPoolFollowupPlanRejectsAcquisitionWhileRoundBorrowed()
    {
        var pool = new NativeCpuPool(2, 0);
        try
        {
            var plan = pool.AcquireFollowupPlan(NativeCpuAbi.FollowupReadyLease, 2, 1, 1, 0);
            var sentinel = new object();
            plan.Roots[0] = sentinel;
            var requests = plan.Requests;
            var results = plan.Results;
            var tickets = plan.Tickets;
            var runCounts = plan.RunCounts;
            var runs = plan.Runs;
            var roots = plan.Roots;

            var buffers = pool.AcquireRound(plan);
            Assert.Same(plan, buffers.Followup);
            Assert.Same(sentinel, plan.Roots[0]);
            Assert.Throws<InvalidOperationException>(() =>
                pool.AcquireFollowupPlan(NativeCpuAbi.FollowupReadyLease, 2, 1, 1, 0));
            Assert.Same(plan, buffers.Followup);
            Assert.Same(sentinel, plan.Roots[0]);
            Assert.Same(requests, plan.Requests);
            Assert.Same(results, plan.Results);
            Assert.Same(tickets, plan.Tickets);
            Assert.Same(runCounts, plan.RunCounts);
            Assert.Same(runs, plan.Runs);
            Assert.Same(roots, plan.Roots);
            Assert.Equal(NativeCpuAbi.FollowupReadyLease, plan.Mode);
            Assert.Equal(2, plan.LaneCount);
            Assert.Equal(1, plan.CandidateCount);
            Assert.Equal(1, plan.MaxRuns);
            Assert.Equal(0UL, plan.Stop);

            pool.ReleaseRound();
            Assert.Null(plan.Roots[0]);
            var reused = pool.AcquireFollowupPlan(NativeCpuAbi.FollowupReadyLease, 2, 1, 1, 0);
            Assert.Same(plan, reused);
            Assert.Equal(1, plan.CandidateCount);
            var secondSentinel = new object();
            plan.Roots[0] = secondSentinel;
            var secondRound = pool.AcquireRound(plan);
            Assert.Same(plan, secondRound.Followup);
            Assert.Same(secondSentinel, plan.Roots[0]);
            pool.ReleaseRound();

            pool.Dispose();
            Assert.Throws<InvalidOperationException>(() =>
                pool.AcquireFollowupPlan(NativeCpuAbi.FollowupReadyLease, 2, 1, 1, 0));
        }
        finally
        {
            CleanupNativeCpuPool(pool, 0);
        }
    }

#if FIBER_AARCH64_SMP
    [Fact]
    public void NativeCpuPoolPendingDisposeKeepsInlineJobUntilTerminalAndRejectsReuse()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(1);
        using var lifetime = memory.Lifetime.EnterGuestExecution();
        var task = CreateTask(memory, scheduler, 242, Words(0xd2800540, 0x14000000));
        var pool = new NativeCpuPool(1, 0);
        ulong generation = 0;
        var inlineAttempted = false;
        try
        {
            var buffers = pool.AcquireRound(null);
            var submission = pool.NextSubmission();
            buffers.Requests[0] = new NativeSliceRequest
            {
                Size = NativeCpuAbi.RequestSize,
                Version = NativeCpuAbi.Version,
                Kind = NativeCpuAbi.KindAArch64Plain,
                Flags = NativeCpuAbi.FlagNativeServices,
                Cpu = (ulong)task.CPU.State,
                Task = (ulong)task.NativeState.DangerousGetHandle(),
                DispatchGeneration = submission,
                AddressSpaceGeneration = task.Process.Mem.AddressSpaceIdentity,
                Budget = 64,
                Lane = 0,
                LaneCount = 1,
                CacheLane = 0,
                PinnedCpu = 0
            };
            generation = pool.Begin(buffers);
            Assert.NotEqual(0UL, generation);
            pool.Dispose();
            Assert.Equal(generation, pool.CurrentGeneration);

            inlineAttempted = true;
            Assert.Equal(1, pool.Inline(generation));
            Assert.Equal(generation, pool.CurrentGeneration);
            Assert.Equal(1, pool.Advance(generation, AdvanceWait));
            Assert.Equal(0UL, pool.CurrentGeneration);
            var result = buffers.Results[0];
            Assert.Equal(NativeCpuAbi.ResultSize, result.Size);
            Assert.Equal(NativeCpuAbi.Version, result.Version);
            Assert.Equal(NativeCpuAbi.ExitBudget, result.Exit);
            Assert.Equal(0u, result.Lane);
            Assert.Equal((ulong)task.NativeState.DangerousGetHandle(), result.Task);
            Assert.Equal(submission, result.DispatchGeneration);
            Assert.Equal(task.Process.Mem.AddressSpaceIdentity, result.AddressSpaceGeneration);

            pool.ReleaseRound();
            generation = 0;
            Assert.Throws<InvalidOperationException>(() => pool.AcquireRound(null));
        }
        finally
        {
            CleanupNativeCpuPool(pool, generation, inlineAttempted);
        }
    }

    [Fact]
    public void NativeCpuPoolAdvanceRetiresOneCooperativeTicketPerCall()
    {
        using var memory0 = new MemoryRuntimeContext();
        using var memory1 = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        using var lifetime0 = memory0.Lifetime.EnterGuestExecution();
        using var lifetime1 = memory1.Lifetime.EnterGuestExecution();
        var code = Words(0xd2800540, 0x14000000);
        var task0 = CreateTask(memory0, scheduler, 240, code);
        var task1 = CreateTask(memory1, scheduler, 241, code);
        var previous0 = task0.Status;
        var previous1 = task1.Status;
        var pool = new NativeCpuPool(2, 0);
        nint stop = 0;
        ulong generation = 0;
        var prepared = new bool[2];
        try
        {
            task0.Status = FiberTaskStatus.Running;
            task1.Status = FiberTaskStatus.Running;
            stop = GuestSmpNative.CreateRoundStop();
            Assert.NotEqual(0, stop);
            GuestSmpNative.BeginRound(stop, 0, 0);
            var buffers = pool.AcquireRound(null);
            var submission = pool.NextSubmission();
            prepared[0] = true;
            var kernel0 = PrepareCooperativeRequest(buffers, 0, 2, submission, stop, task0);
            prepared[1] = true;
            var kernel1 = PrepareCooperativeRequest(buffers, 1, 2, submission, stop, task1);
            Assert.True(kernel0);
            Assert.True(kernel1);

            generation = pool.Begin(buffers);
            Assert.NotEqual(0UL, generation);
            Assert.Equal(3, pool.Advance(generation, AdvanceWait));
            Assert.Equal(generation, pool.CurrentGeneration);
            Assert.Equal(1, pool.Advance(generation, AdvanceWait));
            Assert.Equal(0UL, pool.CurrentGeneration);

            for (var lane = 0; lane < 2; ++lane)
            {
                var task = lane == 0 ? task0 : task1;
                var result = buffers.Results[lane];
                Assert.Equal(NativeCpuAbi.ResultSize, result.Size);
                Assert.Equal(NativeCpuAbi.Version, result.Version);
                Assert.Equal(NativeCpuAbi.ExitBudget, result.Exit);
                Assert.Equal((uint)lane, result.Lane);
                Assert.Equal((uint)lane, result.PinnedCpu);
                Assert.Equal((ulong)task.NativeState.DangerousGetHandle(), result.Task);
                Assert.Equal(submission, result.DispatchGeneration);
                Assert.Equal(task.Process.Mem.AddressSpaceIdentity, result.AddressSpaceGeneration);
                Assert.Equal(0u, result.StopRequested);
                Assert.True(result.Pc > Code);
                Assert.Equal(42UL, task.CPU.ReadArmRegister(0));
            }

            pool.ReleaseRound();
            generation = 0;
            GuestSmpNative.DestroyRoundStop(stop);
            stop = 0;
        }
        finally
        {
            try
            {
                if (generation != 0 && pool.CurrentGeneration != 0)
                {
                    if (stop != 0) GuestSmpNative.RequestUrgentStop(stop);
                    _ = pool.Advance(generation, AdvanceDrain);
                }
            }
            finally
            {
                try
                {
                    pool.ReleaseRound();
                }
                finally
                {
                    try
                    {
                        pool.Dispose();
                    }
                    finally
                    {
                        if (prepared[0]) task0.CPU.EndStructuredAArch64Slice();
                        if (prepared[1]) task1.CPU.EndStructuredAArch64Slice();
                        task0.Status = previous0;
                        task1.Status = previous1;
                        if (stop != 0) GuestSmpNative.DestroyRoundStop(stop);
                    }
                }
            }
        }
    }

    [Fact]
    public void NativeCpuPoolWaitRenewOneSurvivesOrdinaryCapsOnSharedAArch64Loops()
    {
        using var memory = new MemoryRuntimeContext();
        using var firstCpu = new Engine(memory);
        using var secondCpu = new Engine(memory);
        using var scheduler = new KernelScheduler(2);
        using var lifetime = memory.Lifetime.EnterGuestExecution();
        var code = Words(0xd2800540, 0x14000000); // mov x0, #42; b .
        var (_, task0, task1) = NativeCpuRenewalTests.CreateSharedLoops(
            memory, scheduler, firstCpu, secondCpu, code, counter: 0, firstTid: 244);
        var previous0 = task0.Status;
        var previous1 = task1.Status;
        var pool = new NativeCpuPool(2, 0);
        nint stop = 0;
        ulong generation = 0;
        var prepared = new bool[2];
        const ulong ContinuationLimit = 1_000_000UL;
        try
        {
            task0.Status = FiberTaskStatus.Running;
            task1.Status = FiberTaskStatus.Running;
            stop = GuestSmpNative.CreateRoundStop();
            Assert.NotEqual(0, stop);
            GuestSmpNative.BeginRound(stop, 0, 0);
            var buffers = pool.AcquireRound(null);
            var submission = pool.NextSubmission();
            AArch64Native.PrepareStagedFaultPages(task0.CPU.State);
            prepared[0] = true;
            Assert.True(PrepareCooperativeRequest(buffers, 0, 2, submission, stop, task0,
                budget: 250_000, shared: true));
            prepared[1] = true;
            Assert.True(PrepareCooperativeRequest(buffers, 1, 2, submission, stop, task1,
                budget: 250_000, shared: true));

            generation = pool.Begin(buffers, ContinuationLimit);
            Assert.NotEqual(0UL, generation);
            Assert.Equal(generation, pool.CurrentGeneration);
            for (var index = 0; index < 32; ++index)
            {
                var result = pool.Advance(generation, NativeCpuPool.AdvanceWaitRenewOne);
                Assert.True(result == 3, $"renewal advance {index} returned {result}");
                Assert.Equal(generation, pool.CurrentGeneration);
            }

            var drained = pool.Advance(generation, AdvanceDrain);
            Assert.True(drained == 1, $"mode 2 drain returned {drained}");
            Assert.Equal(0UL, pool.CurrentGeneration);
            var work = (ulong)buffers.Results[0].ConsumedWork + buffers.Results[1].ConsumedWork;
            Assert.True(work > ContinuationLimit * 2,
                $"cumulative work {work} did not exceed ordinary continuation caps");
            for (var lane = 0; lane < 2; ++lane)
            {
                var task = lane == 0 ? task0 : task1;
                var result = buffers.Results[lane];
                Assert.Equal(NativeCpuAbi.ResultSize, result.Size);
                Assert.Equal(NativeCpuAbi.Version, result.Version);
                Assert.True(result.Exit <= NativeCpuAbi.ExitStop);
                Assert.Equal((uint)lane, result.Lane);
                Assert.Equal((uint)lane, result.PinnedCpu);
                Assert.Equal((ulong)task.NativeState.DangerousGetHandle(), result.Task);
                Assert.Equal(submission, result.DispatchGeneration);
                Assert.Equal(task.Process.Mem.AddressSpaceIdentity, result.AddressSpaceGeneration);
                Assert.True(result.ConsumedWork > 0);
                Assert.True(result.Pc > Code);
                Assert.Equal(42UL, task.CPU.ReadArmRegister(0));
            }

            pool.ReleaseRound();
            generation = 0;
            GuestSmpNative.DestroyRoundStop(stop);
            stop = 0;
        }
        finally
        {
            try
            {
                if (generation != 0 && pool.CurrentGeneration != 0)
                {
                    if (stop != 0) GuestSmpNative.RequestUrgentStop(stop);
                    _ = pool.Advance(generation, AdvanceDrain);
                }
            }
            finally
            {
                try
                {
                    pool.ReleaseRound();
                }
                finally
                {
                    try
                    {
                        pool.Dispose();
                    }
                    finally
                    {
                        if (prepared[0]) task0.CPU.EndStructuredAArch64Slice();
                        if (prepared[1]) task1.CPU.EndStructuredAArch64Slice();
                        task0.Status = previous0;
                        task1.Status = previous1;
                        if (stop != 0) GuestSmpNative.DestroyRoundStop(stop);
                    }
                }
            }
        }
    }

    [Fact]
    public void NativeReadyLeaseCandidateExecutesGuestFutexWakeBeforeAdvance()
    {
        const int Lanes = 2;
        const int PrimaryLane = 1;
        const int PrimaryTid = 250;
        const int CandidateTid = 251;
        const ulong ActiveMask = 1UL << PrimaryLane;
        const ulong SliceBudget = 250_000;
        const ulong CandidateCode = Code + 0x10000;
        const ulong FutexWord = 0x120000;
        using var memory = new MemoryRuntimeContext();
        using var primaryCpu = new Engine(memory);
        using var candidateCpu = new Engine(memory);
        using var scheduler = new KernelScheduler(Lanes);
        using var lifetime = memory.Lifetime.EnterGuestExecution();
        using var pool = new NativeCpuPool(Lanes, 0);
        var (process, primary, candidate) = CreateSharedTasks(memory, scheduler, primaryCpu, candidateCpu,
            PrimaryTid, CandidateTid);
        var previousPrimaryStatus = primary.Status;
        var previousCandidateStatus = candidate.Status;
        NativeFollowupPlan? plan = null;
        NativeRoundBuffers? buffers = null;
        nint stop = 0;
        nint leaseHandle = 0;
        ulong leaseGeneration = 0;
        ulong generation = 0;
        var preparedPrimary = false;
        var preparedCandidate = false;
        try
        {
            Assert.Equal(process.Mem.AddressSpaceIdentity, primaryCpu.CurrentMmuIdentityInternal);
            Assert.Equal(primaryCpu.CurrentMmuIdentityInternal, candidateCpu.CurrentMmuIdentityInternal);
            MapExecutable(process.Mem, primaryCpu, process, Code,
                Words(0xd2800540, 0x14000000), "[native-lease-primary]"); // mov x0,#42; b .
            MapExecutable(process.Mem, primaryCpu, process, CandidateCode, Words(
                0xd2800c48, // mov x8, #98 (futex)
                0xd2801021, // mov x1, #129 (FUTEX_WAKE_PRIVATE)
                0xd2800022, // mov x2, #1 (wake count)
                0xd2a00240, // movz x0, #0x12, lsl #16 (FutexWord)
                0xd4000001, // svc #0
                0x91000463, // add x3, x3, #1
                0x14000000  // b .
            ), "[native-lease-candidate]");
            Assert.Equal((ulong)FutexWord, process.Mem.Mmap(FutexWord, PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0,
                "[native-lease-futex]", primaryCpu));
            Assert.True(primaryCpu.CopyToUser(FutexWord, new byte[sizeof(uint)]));
            Assert.True(process.Mem.PrefaultRange(Code, PageSize, primaryCpu, false));
            Assert.True(process.Mem.PrefaultRange(CandidateCode, PageSize, candidateCpu, false));
            Assert.True(process.Mem.PrefaultRange(FutexWord, PageSize, candidateCpu, false));
            ProcessAddressSpaceSync.SyncEngineBeforeRun(process.Mem, primaryCpu, process);
            ProcessAddressSpaceSync.SyncEngineBeforeRun(process.Mem, candidateCpu, process);
            primaryCpu.InstructionPointer = Code;
            candidateCpu.InstructionPointer = CandidateCode;
            candidateCpu.WriteArmRegister(3, 0);

            var rank = candidate.EffectiveRank;
            primary.Affinity = candidate.Affinity = ActiveMask;
            primary.LastVirtualCpu = candidate.LastVirtualCpu = PrimaryLane;
            primary.DispatchRank = candidate.DispatchRank = rank;
            scheduler.RestoreCheckpointRunQueues([], [candidate]);
            Assert.True(primary.TryClaimReady());
            Assert.Equal(FiberTaskStatus.Running, primary.Status);
            Assert.True(primary.ReadySlot < 0);
            var candidateReadySlot = candidate.ReadySlot;
            Assert.True(candidateReadySlot >= 0);
            Assert.True(candidate.IsReadyQueued);
            Assert.Equal(FiberTaskStatus.Ready, candidate.Status);

            stop = GuestSmpNative.CreateRoundStop();
            GuestSmpNative.BeginRound(stop, 0, 0);
            leaseHandle = fk_leases_new();
            var route = new KernelScheduler.OwnedRoute(candidate, candidate.AllowedCpus & ActiveMask, 0, rank);
            leaseGeneration = BeginOwnedReadyLease(leaseHandle, GetExitCoordinator(scheduler), route, ActiveMask);
            Assert.NotEqual(0UL, leaseGeneration);

            var submission = pool.NextSubmission();
            plan = pool.AcquireFollowupPlan(NativeCpuAbi.FollowupReadyLease, Lanes, 1, 1, (ulong)stop);
            buffers = pool.AcquireRound(plan);
            plan.LeasesGeneration = leaseGeneration;
            plan.Source = (ulong)leaseHandle;
            plan.Roots[0] = candidate;
            plan.Prepared[0] = true;

            AArch64Native.PrepareStagedFaultPages(primaryCpu.State);
            preparedPrimary = true;
            Assert.True(PrepareCooperativeRequest(buffers, PrimaryLane, Lanes, submission, stop, primary,
                budget: SliceBudget, shared: true));

            plan.Requests[0] = new NativeSliceRequest
            {
                Size = NativeCpuAbi.RequestSize,
                Version = NativeCpuAbi.Version,
                Kind = NativeCpuAbi.KindAArch64Cooperative,
                Flags = 0,
                Cpu = (ulong)candidateCpu.State,
                Stop = (ulong)stop,
                Task = (ulong)candidate.NativeState.DangerousGetHandle(),
                DispatchGeneration = submission,
                AddressSpaceGeneration = process.Mem.AddressSpaceIdentity,
                Budget = SliceBudget,
                Lane = PrimaryLane,
                LaneCount = Lanes,
                CacheLane = PrimaryLane,
                PinnedCpu = (uint)candidate.LastVirtualCpu
            };
            preparedCandidate = true;
            plan.KernelUsed[0] = candidateCpu.BeginStructuredAArch64Slice(candidate, stepping: false,
                mixedOwner: false, Engine.ParallelFaultMode.None, localResume: false,
                ref plan.Requests[0], ref plan.KernelRound(0), plan.KernelRoundPointer(0),
                preparingCandidate: true);
            Assert.True(plan.KernelUsed[0]);

            var futex = candidate.Process.Syscalls.Futex;
            var futexKey = FutexKey.Private(candidate.Process.Mem, FutexWord, 0);
            var epochBefore = futex.ReadEpoch(futexKey);
            generation = pool.Begin(buffers);
            Assert.NotEqual(0UL, generation);
            Assert.True(SpinWait.SpinUntil(() => futex.ReadEpoch(futexKey) != epochBefore,
                    TimeSpan.FromSeconds(5)),
                "The owned ready-lease candidate did not execute its guest FUTEX_WAKE_PRIVATE before owner Advance.");
            Assert.Equal(epochBefore + 1, futex.ReadEpoch(futexKey));

            Assert.Equal(NativeCpuPool.AdvanceDrainedSuccess, pool.Advance(generation, AdvanceWait));
            Assert.Equal(0UL, pool.CurrentGeneration);
            Assert.Equal(epochBefore + 1, futex.ReadEpoch(futexKey));

            AssertSliceResult(buffers.Results[PrimaryLane], PrimaryLane,
                (ulong)primary.NativeState.DangerousGetHandle(), submission, process.Mem.AddressSpaceIdentity, Code);
            Assert.Equal(PrimaryTid, primary.TID);
            Assert.Equal(42UL, primaryCpu.ReadArmRegister(0));

            Assert.Same(candidate, plan.Roots[0]);
            AssertSliceResult(plan.Results[0], PrimaryLane,
                (ulong)candidate.NativeState.DangerousGetHandle(), submission, process.Mem.AddressSpaceIdentity,
                CandidateCode);
            Assert.Equal(CandidateTid, candidate.TID);
            Assert.Equal(FiberTaskStatus.Running, candidate.Status);
            Assert.Equal(candidateReadySlot, candidate.ReadySlot);
            Assert.Equal((0UL, 129UL, 1UL, 98UL), (candidateCpu.ReadArmRegister(0), candidateCpu.ReadArmRegister(1),
                candidateCpu.ReadArmRegister(2), candidateCpu.ReadArmRegister(8)));
            Assert.True(candidateCpu.ReadArmRegister(3) > 0);

            var kernelRound = plan.KernelRound(0);
            Assert.Equal((1UL, 0UL, 0UL), (kernelRound.Futexes, kernelRound.Identities, kernelRound.Ticket));
            Assert.Equal((0UL, 0UL, 0), (kernelRound.Resumed, kernelRound.InlineWakes, kernelRound.Woken));
            Assert.Equal(CandidateCode + 5UL * sizeof(uint), kernelRound.LastPc);

            Assert.Equal(0u, plan.RunCounts[0]);
            Assert.Equal(1u, plan.RunCounts[PrimaryLane]);
            var run = plan.Runs[PrimaryLane * plan.MaxRuns];
            Assert.Equal((uint)PrimaryLane, run.Lane);
            Assert.Equal(0u, run.Slot);
            Assert.Equal((uint)NativeCpuAbi.FollowupReadyLease, run.Kind);
            Assert.Equal(buffers.Timings[PrimaryLane].HostThreadId, run.HostThreadId);
            Assert.NotEqual(0u, run.HostThreadId);

            Assert.Equal(1, fk_leases_end(leaseHandle, leaseGeneration));
            leaseGeneration = 0;
        }
        finally
        {
            if (generation != 0 && pool.CurrentGeneration != 0)
            {
                if (stop != 0) GuestSmpNative.RequestUrgentStop(stop);
                _ = pool.Advance(generation, AdvanceDrain);
            }
            if (leaseHandle != 0 && leaseGeneration != 0)
            {
                _ = fk_leases_end(leaseHandle, leaseGeneration);
                leaseGeneration = 0;
            }
            pool.ReleaseRound();
            if (preparedPrimary) primaryCpu.EndStructuredAArch64Slice();
            if (preparedCandidate) candidateCpu.EndStructuredAArch64Slice();
            primary.Status = previousPrimaryStatus;
            candidate.Status = previousCandidateStatus;
            if (stop != 0) GuestSmpNative.DestroyRoundStop(stop);
            if (leaseHandle != 0) fk_leases_drop(leaseHandle);
        }
    }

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

    private static void CleanupNativeCpuPool(NativeCpuPool pool, ulong generation, bool inlineAttempted = false)
    {
        try
        {
            if (generation != 0 && pool.CurrentGeneration != 0)
            {
                if (pool.InlineLaneZero && !inlineAttempted) _ = pool.Inline(generation);
                _ = pool.Advance(generation, AdvanceDrain);
            }
        }
        finally
        {
            try
            {
                pool.ReleaseRound();
            }
            finally
            {
                pool.Dispose();
            }
        }
    }

#if FIBER_AARCH64_SMP
    private static bool PrepareCooperativeRequest(NativeRoundBuffers buffers, int lane, int lanes, ulong submission,
        nint stop, FiberTask task, ulong budget = 64, bool shared = false)
    {
        var request = new NativeSliceRequest
        {
            Size = NativeCpuAbi.RequestSize,
            Version = NativeCpuAbi.Version,
            Kind = NativeCpuAbi.KindAArch64Cooperative,
            Flags = NativeCpuAbi.FlagNativeServices,
            Cpu = (ulong)task.CPU.State,
            Stop = (ulong)stop,
            Task = (ulong)task.NativeState.DangerousGetHandle(),
            DispatchGeneration = submission,
            AddressSpaceGeneration = task.Process.Mem.AddressSpaceIdentity,
            Budget = budget,
            Lane = (uint)lane,
            LaneCount = (uint)lanes,
            CacheLane = 0,
            PinnedCpu = (uint)lane
        };
        var canonical = AArch64Native.PrepareParallelCodeCache(task.CPU.State, lanes, shared ? 0 : 1) != 0;
        request.CacheLane = canonical ? 0u : (uint)lane;
        buffers.Requests[lane] = request;
        var faultMode = shared ? Engine.ParallelFaultMode.Shared : Engine.ParallelFaultMode.Exclusive;
        return task.CPU.BeginStructuredAArch64Slice(task, stepping: false, mixedOwner: false,
            faultMode, localResume: false, ref buffers.Requests[lane],
            ref buffers.KernelRound(lane), buffers.KernelRoundPointer(lane));
    }

    private static (Process Process, FiberTask Primary, FiberTask Candidate) CreateSharedTasks(
        MemoryRuntimeContext memory, KernelScheduler scheduler, Engine primaryCpu, Engine candidateCpu,
        int primaryTid, int candidateTid)
    {
        primaryCpu.SelectArchitecture(GuestArchitecture.AArch64);
        candidateCpu.SelectArchitecture(GuestArchitecture.AArch64);
        var mm = new VMAManager(memory);
        var process = new Process(primaryTid, mm, new SyscallManager(primaryCpu, mm, 0));
        scheduler.RegisterProcess(process);
        var primary = new FiberTask(primaryTid, process, primaryCpu, scheduler);
        var candidate = new FiberTask(candidateTid, process, candidateCpu, scheduler);
        process.Syscalls.RegisterEngine(candidateCpu);
        return (process, primary, candidate);
    }

    private static void MapExecutable(VMAManager mm, Engine engine, Process process, ulong address, byte[] code,
        string name)
    {
        Assert.Equal(address, mm.Mmap(address, PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, name, engine));
        Assert.True(engine.CopyToUser(address, code));
        Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(mm, engine, address, PageSize,
            Protection.Read | Protection.Exec, process));
    }

    private static void AssertSliceResult(NativeSliceResult result, int lane, ulong task, ulong submission,
        ulong addressSpace, ulong code)
    {
        Assert.Equal(NativeCpuAbi.ResultSize, result.Size);
        Assert.Equal(NativeCpuAbi.Version, result.Version);
        Assert.Equal(NativeCpuAbi.ExitBudget, result.Exit);
        Assert.Equal((uint)lane, result.Lane);
        Assert.Equal((uint)lane, result.PinnedCpu);
        Assert.Equal(task, result.Task);
        Assert.Equal(submission, result.DispatchGeneration);
        Assert.Equal(addressSpace, result.AddressSpaceGeneration);
        Assert.True(result.ConsumedWork > 0);
        Assert.True(result.Pc > code);
    }

    [DllImport(NativeKernel.Library)] private static extern nint fk_leases_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_leases_drop(nint handle);
    [DllImport(NativeKernel.Library)]
    private static extern unsafe ulong fk_leases_begin_owned(nint handle, NativeExitCoordinator coord,
        KernelScheduler.OwnedRoute* routes, nuint count, ulong active);
    [DllImport(NativeKernel.Library)] private static extern int fk_leases_end(nint handle, ulong generation);

    private static NativeExitCoordinator GetExitCoordinator(KernelScheduler scheduler) =>
        Assert.IsType<NativeExitCoordinator>(typeof(KernelScheduler)
            .GetField("_exit", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(scheduler));

    private static unsafe ulong BeginOwnedReadyLease(nint handle, NativeExitCoordinator coordinator,
        KernelScheduler.OwnedRoute route, ulong active) =>
        fk_leases_begin_owned(handle, coordinator, &route, 1, active);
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
