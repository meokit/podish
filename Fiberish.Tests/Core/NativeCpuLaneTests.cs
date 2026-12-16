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
    public void NativeReadyLeaseCandidateExecutesGuestFutexWakeBeforeAdvance() => RunOwnedReadyWake(false);

    [Fact]
    public void NativeGuestWaitHandsOffToReadyWakerBeforeAdvance() => RunOwnedReadyWake(true);

    [Fact]
    public void NativeLocalFutexOwnedCandidateResumesGuestWakeBeforeAdvance() =>
        RunLocalFutexOwnedCandidateResume(waitBitset: false);

    [Fact]
    public void NativeLocalFutexBitsetOwnedCandidateResumesGuestWakeBeforeAdvance() =>
        RunLocalFutexOwnedCandidateResume(waitBitset: true);

    private static void RunLocalFutexOwnedCandidateResume(bool waitBitset)
    {
        const int Lanes = 2;
        const int PrimaryLane = 1;
        const int PrimaryTid = 252;
        const int CandidateTid = 253;
        const ulong ActiveMask = 1UL << PrimaryLane;
        const ulong SliceBudget = 250_000;
        const ulong CandidateBudget = 4096;
        const ulong WaitCode = Code + 0x10000;
        const ulong CandidateCode = WaitCode + 8 * sizeof(uint);
        const ulong FutexWord = 0x120000;
        const uint DistinctiveBitset = 0x40000001;
        const int AsyncPhaseNone = 0;
        const int AsyncPhaseParked = 1;
        const int AsyncPhaseClaimed = 3;
        var waitOperation = (uint)(LinuxConstants.FUTEX_PRIVATE_FLAG |
            (waitBitset ? LinuxConstants.FUTEX_WAIT_BITSET : LinuxConstants.FUTEX_WAIT));
        var waitMask = waitBitset ? DistinctiveBitset : LinuxConstants.FUTEX_BITSET_MATCH_ANY;
        Assert.Equal(64, Marshal.SizeOf(typeof(OwnedFutexRoute)));
        using var memory = new MemoryRuntimeContext();
        using var primaryCpu = new Engine(memory);
        using var candidateCpu = new Engine(memory);
        using var scheduler = new KernelScheduler(Lanes);
        using var lifetime = memory.Lifetime.EnterGuestExecution();
        using var pool = new NativeCpuPool(Lanes, 0);
        var (process, primary, candidate) = CreateSharedTasks(memory, scheduler, primaryCpu, candidateCpu,
            PrimaryTid, CandidateTid);
        var futex = process.Syscalls.Futex;
        var futexKey = FutexKey.Private(process.Mem, FutexWord, 0);
        var previousPrimaryStatus = primary.Status;
        var previousCandidateStatus = candidate.Status;
        var previousCandidateMode = candidate.ExecutionMode;
        Waiter? waiter = null;
        NativeFollowupPlan? plan = null;
        NativeRoundBuffers? buffers = null;
        nint stop = 0;
        ulong generation = 0;
        ulong ticket = 0;
        long operation = 0;
        var preparedPrimary = false;
        var preparedCandidate = false;
        var lanesBegan = false;
        var consumed = false;
        try
        {
            Assert.Equal(process.Mem.AddressSpaceIdentity, primaryCpu.CurrentMmuIdentityInternal);
            Assert.Equal(primaryCpu.CurrentMmuIdentityInternal, candidateCpu.CurrentMmuIdentityInternal);
            MapExecutable(process.Mem, primaryCpu, process, Code, Words(
                0xd290d403, // movz x3, #0x86a0
                0xf2a00023, // movk x3, #1, lsl #16 (100000 loop iterations before the SVC gates Begin)
                0xf1000463, // subs x3, x3, #1
                0x54ffffe1, // b.ne back to subs
                0xd2a00240, // movz x0, #0x12, lsl #16 (FutexWord)
                0xd2800c48, // mov x8, #98 (futex)
                0xd2801021, // mov x1, #129 (FUTEX_WAKE_PRIVATE)
                0xd2800022, // mov x2, #1 (wake count)
                0xd4000001, // svc #0
                0x14000000  // b .
            ), "[native-local-primary]");
            MapExecutable(process.Mem, candidateCpu, process, WaitCode, Words(
                0xd2800025, // movz x5, #1
                0xf2a80005, // movk x5, #0x4000, lsl #16 (distinctive 0x40000001 bitset)
                0xd2a00240, // movz x0, #0x12, lsl #16 (FutexWord)
                0xd2800c48, // mov x8, #98 (futex)
                waitBitset ? 0xd2801121u : 0xd2801001u, // mov x1, #137 (WAIT_BITSET_PRIVATE) or #128 (WAIT_PRIVATE)
                0xd2800002, // movz x2, #0 (expected word value)
                0xd2800003, // movz x3, #0 (no timeout)
                0xd4000001, // svc #0 (real WAIT parks and advances PC to CandidateCode)
                0xaa0003e4, // mov x4, x0 (preserve resumed x0=0)
                0xd2800c48, // mov x8, #98 (futex)
                0xd2801021, // mov x1, #129 (FUTEX_WAKE_PRIVATE)
                0xd2800022, // mov x2, #1 (wake count)
                0xd2a00240, // movz x0, #0x12, lsl #16 (empty wake on the same key)
                0xd4000001, // svc #0
                0x91000483, // add x3, x4, #1 (bounded compute after the resume)
                0x14000000  // b .
            ), "[native-local-candidate]");
            PrepareSharedGuestMemory(process.Mem, primaryCpu, candidateCpu, process, WaitCode, FutexWord,
                "[native-local-futex]");
            primaryCpu.InstructionPointer = Code;
            candidateCpu.InstructionPointer = WaitCode;
            candidateCpu.WriteArmRegister(4, 0x555);

            // First independent round: execute a real AArch64 WAIT_PRIVATE SVC on the
            // Native kernel path, then run the engine/scheduler finish path exactly as
            // FinishParallelFutexes and CompleteParallelGuestSlice do after a terminal round.
            void RunGuestWaitRound()
            {
                nint waitStop = 0;
                ulong waitGeneration = 0;
                NativeRoundBuffers? waitBuffers = null;
                var waitSlicePrepared = false;
                var released = false;
                var epochBeforeWait = futex.ReadEpoch(futexKey);
                try
                {
                    waitStop = GuestSmpNative.CreateRoundStop();
                    GuestSmpNative.BeginRound(waitStop, 0, 0);
                    var waitSubmission = pool.NextSubmission();
                    waitBuffers = pool.AcquireRound(null);
                    AArch64Native.PrepareStagedFaultPages(candidateCpu.State);
                    waitSlicePrepared = true;
                    Assert.True(PrepareCooperativeRequest(waitBuffers, PrimaryLane, Lanes, waitSubmission, waitStop,
                        candidate, budget: SliceBudget, shared: true));
                    waitGeneration = pool.Begin(waitBuffers);
                    Assert.NotEqual(0UL, waitGeneration);
                    Assert.Equal(waitGeneration, pool.CurrentGeneration);
                    Assert.Equal(NativeCpuPool.AdvanceDrainedSuccess, pool.Advance(waitGeneration, AdvanceWait));
                    Assert.Equal(0UL, pool.CurrentGeneration);
                    waitGeneration = 0;

                    var waitResult = waitBuffers.Results[PrimaryLane];
                    AssertSliceResult(waitResult, PrimaryLane,
                        (ulong)candidate.NativeState.DangerousGetHandle(), waitSubmission,
                        process.Mem.AddressSpaceIdentity, WaitCode, expectedExit: NativeCpuAbi.ExitWait);
                    Assert.Equal(1u, waitResult.StopRequested);
                    Assert.Equal(CandidateCode, waitResult.Pc);
                    Assert.Equal(CandidateCode, candidateCpu.InstructionPointer);
                    Assert.Equal(FutexWord, candidateCpu.ReadArmRegister(0));
                    Assert.Equal((ulong)waitOperation, candidateCpu.ReadArmRegister(1));
                    Assert.Equal(0UL, candidateCpu.ReadArmRegister(2));
                    Assert.Equal(0UL, candidateCpu.ReadArmRegister(3));
                    Assert.Equal(0x555UL, candidateCpu.ReadArmRegister(4));
                    Assert.Equal((ulong)DistinctiveBitset, candidateCpu.ReadArmRegister(5));
                    Assert.Equal(98UL, candidateCpu.ReadArmRegister(8));

                    var waitRound = waitBuffers.KernelRound(PrimaryLane);
                    Assert.Equal((1UL, 0UL, 0UL, 0UL), (waitRound.Futexes, waitRound.Identities,
                        waitRound.Resumed, waitRound.InlineWakes));
                    Assert.Equal(0, waitRound.Woken);
                    Assert.Equal(FutexWord, waitRound.Address);
                    Assert.Equal(waitMask, waitRound.Mask);
                    Assert.Equal(1, waitRound.Created);
                    Assert.Equal(CandidateCode, waitRound.LastPc);
                    Assert.True(waitRound.Ticket > 0);
                    var parkTicket = waitRound.Ticket;
                    Assert.Equal(epochBeforeWait, futex.ReadEpoch(futexKey));

                    candidateCpu.ApplyKernelRound(candidate, ref waitBuffers.KernelRound(PrimaryLane));
                    candidateCpu.EndStructuredAArch64Slice();
                    waitSlicePrepared = false;
                    pool.ReleaseRound();
                    released = true;
                    candidateCpu.CommitStagedFaultPages();

                    Assert.NotNull(candidateCpu.StagedFutexWait);
                    var parkedWaiter = candidateCpu.StagedFutexWait!;
                    Assert.Equal(parkTicket, parkedWaiter.Ticket);
                    Assert.Equal(futexKey, parkedWaiter.Key);
                    Assert.Equal(waitMask, parkedWaiter.BitsetMask);
                    waiter = parkedWaiter;
                    futex.PublishWait(parkedWaiter);
                    FinishStagedFutexWaitWithoutInterruptHandler(candidateCpu, futex);
                    Assert.Null(candidateCpu.StagedFutexWait);
                    candidate.CompleteParallelGuestSlice(false);

                    Assert.Equal(CandidateCode, candidateCpu.InstructionPointer);
                    Assert.Equal(FutexWord, candidateCpu.ReadArmRegister(0));
                    Assert.Equal(CandidateCode - 4, candidate.SyscallEip);
                    Assert.Equal(FiberTaskStatus.Waiting, candidate.Status);
                    Assert.Equal(FiberTaskStatus.Waiting, NativeTask.fk_task_status(candidate.NativeState));
                    Assert.Equal(TaskExecutionMode.WaitingAsyncSyscall, candidate.ExecutionMode);
                    Assert.Equal((uint)X86SyscallNumbers.futex_time64, candidate.SyscallNr);
                    Assert.Equal((uint)FutexWord, candidate.SyscallArg1);
                    Assert.Equal(waitOperation, candidate.SyscallArg2);
                    Assert.Equal(0u, candidate.SyscallArg3);
                    Assert.Equal(98u, candidate.PtraceSyscallNumber);
                    Assert.Equal(FutexWord, candidate.PtraceSyscallArg0);
                    Assert.True(candidate.PtraceInSyscall);
                    Assert.NotNull(candidate.PendingSyscall);
                    Assert.False(candidate.PendingSyscall!.Value.IsCompleted);
                    Assert.False(candidate.IsReadyQueued);
                    Assert.True(candidate.ReadySlot < 0);
                    Assert.Equal(1, futex.CheckpointTotalWaiterCount);
                    Assert.Equal(1, futex.GetWaiterCount(futexKey));
                    ticket = candidate.LocalFutexTicket(long.MaxValue, out var parkedOperation);
                    operation = parkedOperation;
                    Assert.Equal(parkTicket, ticket);
                    Assert.Equal(parkedWaiter.Ticket, ticket);
                    Assert.True(ticket > 0);
                    Assert.True(operation > 0, "Expected a parked positive async operation id.");
                    Assert.Equal(AsyncPhaseParked, NativeTask.fk_task_async_phase(candidate.NativeState, operation));
                }
                finally
                {
                    if (waitGeneration != 0 && pool.CurrentGeneration != 0)
                    {
                        if (waitStop != 0) GuestSmpNative.RequestUrgentStop(waitStop);
                        _ = pool.Advance(waitGeneration, AdvanceDrain);
                    }
                    if (waitSlicePrepared) candidateCpu.EndStructuredAArch64Slice();
                    if (!released) pool.ReleaseRound();
                    if (waitStop != 0) GuestSmpNative.DestroyRoundStop(waitStop);
                }
            }

            PrepareSharedScheduling(scheduler, candidate, primary, ActiveMask, PrimaryLane, []);
            RunGuestWaitRound();

            Assert.Equal(FiberTaskStatus.Ready, primary.Status);
            Assert.True(primary.ReadySlot < 0);
            Assert.True(primary.TryClaimReady());
            Assert.Equal(FiberTaskStatus.Running, primary.Status);
            Assert.True(primary.ReadySlot < 0);
            Assert.Equal(FiberTaskStatus.Waiting, candidate.Status);
            Assert.False(candidate.IsReadyQueued);
            Assert.True(candidate.ReadySlot < 0);

            stop = GuestSmpNative.CreateRoundStop();
            GuestSmpNative.BeginRound(stop, 0, 0);
            var nativeTable = futex.NativeTable;
            var route = new OwnedFutexRoute
            {
                Ticket = ticket,
                Allowed = ActiveMask & candidate.AllowedCpus,
                Preferred = candidate.LastVirtualCpu,
                Rank = candidate.EffectiveRank,
                Epoch = candidate.LifecycleEpoch,
                Task = (ulong)(nuint)candidate.NativeState.DangerousGetHandle(),
                State = (ulong)(nuint)candidate.CPU.State,
                Operation = operation,
                Tid = candidate.TID,
                Reserved = 0
            };
            Assert.Equal(1, BeginOwnedLocalFutex(nativeTable, GetExitCoordinator(scheduler), route, (uint)Lanes));
            lanesBegan = true;

            var submission = pool.NextSubmission();
            plan = pool.AcquireFollowupPlan(NativeCpuAbi.FollowupLocalFutex, Lanes, 1, 1, (ulong)stop);
            buffers = pool.AcquireRound(plan);
            plan.HoldSource(nativeTable);
            plan.Source = (ulong)(nuint)nativeTable.DangerousGetHandle();
            plan.Roots[0] = candidate;
            plan.Prepared[0] = true;
            plan.Tickets[0] = ticket;

            AArch64Native.PrepareStagedFaultPages(primaryCpu.State);
            preparedPrimary = true;
            Assert.True(PrepareCooperativeRequest(buffers, PrimaryLane, Lanes, submission, stop, primary,
                budget: SliceBudget, shared: true));

            plan.Requests[0] = CreateCandidateRequest(Lanes, submission, stop, candidate,
                NativeCpuAbi.FlagLocalFutexResume, CandidateBudget, 0, 0);
            preparedCandidate = true;
            plan.KernelUsed[0] = candidateCpu.BeginStructuredAArch64Slice(candidate, stepping: false,
                mixedOwner: false, Engine.ParallelFaultMode.None, localResume: true,
                ref plan.Requests[0], ref plan.KernelRound(0), plan.KernelRoundPointer(0),
                preparingCandidate: true);
            Assert.True(plan.KernelUsed[0]);

            Assert.Equal(FiberTaskStatus.Running, primary.Status);
            Assert.True(primary.ReadySlot < 0);
            Assert.Equal(FiberTaskStatus.Waiting, candidate.Status);
            Assert.NotNull(candidate.PendingSyscall);
            Assert.False(candidate.IsReadyQueued);
            Assert.True(candidate.ReadySlot < 0);

            var epochBefore = futex.ReadEpoch(futexKey);
            generation = pool.Begin(buffers);
            Assert.NotEqual(0UL, generation);
            Assert.Equal(generation, pool.CurrentGeneration);
            Assert.True(SpinWait.SpinUntil(() => futex.ReadEpoch(futexKey) == epochBefore + 2,
                    TimeSpan.FromSeconds(5)),
                "The owned local-futex candidate did not resume and execute its second guest wake before owner Advance.");
            Assert.Equal(epochBefore + 2, futex.ReadEpoch(futexKey));

            Assert.Equal(NativeCpuPool.AdvanceDrainedSuccess, pool.Advance(generation, AdvanceWait));
            Assert.Equal(0UL, pool.CurrentGeneration);
            Assert.Equal(epochBefore + 2, futex.ReadEpoch(futexKey));

            var primaryResult = buffers.Results[PrimaryLane];
            AssertSliceResult(primaryResult, PrimaryLane,
                (ulong)primary.NativeState.DangerousGetHandle(), submission, process.Mem.AddressSpaceIdentity, Code,
                expectedExit: NativeCpuAbi.ExitService);
            Assert.Equal(1u, primaryResult.StopRequested);
            Assert.Equal(Code + 9UL * sizeof(uint), primaryResult.Pc);
            Assert.Equal(PrimaryTid, primary.TID);
            Assert.Equal((0UL, 1UL), (primaryCpu.ReadArmRegister(3), primaryCpu.ReadArmRegister(0)));
            Assert.Equal((129UL, 1UL, 98UL), (primaryCpu.ReadArmRegister(1), primaryCpu.ReadArmRegister(2),
                primaryCpu.ReadArmRegister(8)));

            Assert.Same(candidate, plan.Roots[0]);
            Assert.Equal(ticket, plan.Tickets[0]);
            var candidateResult = plan.Results[0];
            AssertSliceResult(candidateResult, PrimaryLane,
                (ulong)candidate.NativeState.DangerousGetHandle(), submission,
                process.Mem.AddressSpaceIdentity, CandidateCode, expectedExit: NativeCpuAbi.ExitService);
            Assert.Equal(1u, candidateResult.StopRequested);
            Assert.Equal(CandidateCode + 7UL * sizeof(uint), candidateResult.Pc);
            Assert.Equal(CandidateTid, candidate.TID);
            Assert.Equal((0UL, 0UL, 129UL, 1UL, 98UL, 1UL), (candidateCpu.ReadArmRegister(0),
                candidateCpu.ReadArmRegister(4), candidateCpu.ReadArmRegister(1),
                candidateCpu.ReadArmRegister(2), candidateCpu.ReadArmRegister(8),
                candidateCpu.ReadArmRegister(3)));

            var primaryRound = buffers.KernelRound(PrimaryLane);
            Assert.Equal((1UL, 0UL, 0UL, 0UL, 0UL), (primaryRound.Futexes, primaryRound.Identities,
                primaryRound.Ticket, primaryRound.InlineWakes, primaryRound.Resumed));
            Assert.Equal(1, primaryRound.Woken);
            Assert.Equal(FutexWord, primaryRound.Address);
            Assert.Equal(Code + 9UL * sizeof(uint), primaryRound.LastPc);

            var candidateRound = plan.KernelRound(0);
            Assert.Equal((1UL, 0UL, 0UL, 0UL, 0UL), (candidateRound.Futexes, candidateRound.Identities,
                candidateRound.Ticket, candidateRound.InlineWakes, candidateRound.Resumed));
            Assert.Equal(0, candidateRound.Woken);
            Assert.Equal(CandidateCode + 6UL * sizeof(uint), candidateRound.LastPc);

            Assert.Equal(0u, plan.RunCounts[0]);
            Assert.Equal(1u, plan.RunCounts[PrimaryLane]);
            var run = plan.Runs[PrimaryLane * plan.MaxRuns];
            Assert.Equal(NativeCpuAbi.BorrowedRunSize, run.Size);
            Assert.Equal((uint)PrimaryLane, run.Lane);
            Assert.Equal(0u, run.Slot);
            Assert.Equal((uint)NativeCpuAbi.FollowupLocalFutex, run.Kind);
            Assert.Equal(ticket, run.Ticket);
            Assert.Equal(buffers.Timings[PrimaryLane].HostThreadId, run.HostThreadId);
            Assert.NotEqual(0u, run.HostThreadId);

            Assert.False(candidate.IsReadyQueued);
            Assert.True(candidate.ReadySlot < 0);
            Assert.Equal(FiberTaskStatus.Running, candidate.Status);
            Assert.Equal(AsyncPhaseClaimed, NativeTask.fk_task_async_phase(candidate.NativeState, operation));
            Assert.Equal(1, futex.CheckpointTotalWaiterCount);
            Assert.Equal(0, futex.GetWaiterCount(futexKey));

            fk_lanes_end(nativeTable);
            lanesBegan = false;
            candidate.ConsumeLocalFutex(ticket);
            consumed = true;
            Assert.Null(candidate.PendingSyscall);
            Assert.Equal(1, futex.CheckpointTotalWaiterCount);
            futex.DrainParallel(futexKey);
            Assert.Equal(0, futex.CheckpointTotalWaiterCount);
            Assert.Equal(0, futex.GetWaiterCount(futexKey));
            Assert.Equal(AsyncPhaseNone, NativeTask.fk_task_async_phase(candidate.NativeState, operation));
            Assert.Equal(FiberTaskStatus.Running, candidate.Status);
            Assert.Equal(TaskExecutionMode.RunningGuest, candidate.ExecutionMode);
            Assert.False(candidate.IsReadyQueued);
            Assert.True(candidate.ReadySlot < 0);
            Assert.Null(candidate.Continuation);
        }
        finally
        {
            if (generation != 0 && pool.CurrentGeneration != 0)
            {
                if (stop != 0) GuestSmpNative.RequestUrgentStop(stop);
                _ = pool.Advance(generation, AdvanceDrain);
            }
            if (lanesBegan)
                fk_lanes_end(futex.NativeTable);
            if (pool.CurrentGeneration == 0)
            {
                if (!consumed && candidate.PendingSyscall != null)
                {
                    var cleanupTicket = ticket != 0 ? ticket : waiter?.Ticket ?? 0UL;
                    if (cleanupTicket != 0)
                        candidate.ConsumeLocalFutex(cleanupTicket);
                }
                if (waiter != null && futex.GetWaiterCount(futexKey) > 0)
                    futex.CancelWait(futexKey, waiter);
                if (futex.CheckpointTotalWaiterCount != 0)
                    futex.DrainParallel(futexKey);
            }
            pool.ReleaseRound();
            if (preparedPrimary) primaryCpu.EndStructuredAArch64Slice();
            if (preparedCandidate) candidateCpu.EndStructuredAArch64Slice();
            primary.Status = previousPrimaryStatus;
            candidate.Status = previousCandidateStatus;
            candidate.ExecutionMode = previousCandidateMode;
            if (stop != 0) GuestSmpNative.DestroyRoundStop(stop);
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
    private static void FinishStagedFutexWaitWithoutInterruptHandler(Engine cpu, FutexManager futex)
    {
        var original = cpu.InterruptHandler!;
        var invocations = 0;
        cpu.InterruptHandler = (engine, vector) =>
        {
            invocations++;
            return original(engine, vector);
        };
        try
        {
            cpu.FinishStagedFutexWait(futex);
        }
        finally
        {
            cpu.InterruptHandler = original;
        }
        Assert.Equal(0, invocations);
    }

    private static void RunOwnedReadyWake(bool parkPrimary)
    {
        const int Lanes = 2;
        const int PrimaryLane = 1;
        const ulong ActiveMask = 1UL << PrimaryLane;
        const ulong SliceBudget = 250_000;
        const ulong CandidateCode = Code + 0x10000;
        const ulong FutexWord = 0x120000;
        const ulong PostWait = Code + 10UL * sizeof(uint);
        const ulong PostWake = CandidateCode + 5UL * sizeof(uint);
        var primaryTid = parkPrimary ? 254 : 250;
        var candidateTid = parkPrimary ? 255 : 251;
        var primaryCode = parkPrimary
            ? Words(
                0xd290d403, 0xf2a00023, 0xf1000463, 0x54ffffe1, // 100k loop: movz/movk x3, subs, b.ne
                0xd2a00240, 0xd2800c48, 0xd2801001, 0xd2800002, // x0=FutexWord, x8=98, x1=WAIT_PRIVATE, x2=0
                0xd2800003, 0xd4000001, 0x14000000             // x3=timeout 0, svc, b .
            )
            : Words(0xd2800540, 0x14000000); // mov x0,#42; b .
        using var memory = new MemoryRuntimeContext();
        using var primaryCpu = new Engine(memory);
        using var candidateCpu = new Engine(memory);
        using var scheduler = new KernelScheduler(Lanes);
        using var lifetime = memory.Lifetime.EnterGuestExecution();
        using var pool = new NativeCpuPool(Lanes, 0);
        var (process, primary, candidate) = CreateSharedTasks(memory, scheduler, primaryCpu, candidateCpu,
            primaryTid, candidateTid);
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
            MapExecutable(process.Mem, primaryCpu, process, Code, primaryCode,
                parkPrimary ? "[native-guest-wait-primary]" : "[native-lease-primary]");
            MapExecutable(process.Mem, primaryCpu, process, CandidateCode, Words(
                0xd2800c48, 0xd2801021, 0xd2800022, 0xd2a00240, // x8=98, x1=WAKE_PRIVATE, x2=1, x0=FutexWord
                0xd4000001, 0x91000463, 0x14000000             // svc, add x3, b .
            ), "[native-lease-candidate]");
            PrepareSharedGuestMemory(process.Mem, primaryCpu, candidateCpu, process, CandidateCode, FutexWord,
                "[native-lease-futex]");
            primaryCpu.InstructionPointer = Code;
            candidateCpu.InstructionPointer = CandidateCode;
            candidateCpu.WriteArmRegister(3, 0);

            var rank = PrepareSharedScheduling(scheduler, primary, candidate, ActiveMask, PrimaryLane, [candidate]);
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

            plan.Requests[0] = CreateCandidateRequest(Lanes, submission, stop, candidate, 0, SliceBudget,
                PrimaryLane, PrimaryLane);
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
                parkPrimary
                    ? "The ready-lease worker did not hand the parked guest WAIT to the queued FUTEX_WAKE_PRIVATE before owner Advance."
                    : "The owned ready-lease candidate did not execute its guest FUTEX_WAKE_PRIVATE before owner Advance.");
            Assert.Equal(epochBefore + 1, futex.ReadEpoch(futexKey));

            Assert.Equal(NativeCpuPool.AdvanceDrainedSuccess, pool.Advance(generation, AdvanceWait));
            Assert.Equal(0UL, pool.CurrentGeneration);
            Assert.Equal(epochBefore + 1, futex.ReadEpoch(futexKey));

            Assert.Same(candidate, plan.Roots[0]);
            Assert.Equal(0u, plan.RunCounts[0]);
            Assert.Equal(1u, plan.RunCounts[PrimaryLane]);
            var run = plan.Runs[PrimaryLane * plan.MaxRuns];
            Assert.Equal((uint)PrimaryLane, run.Lane);
            Assert.Equal(0u, run.Slot);
            Assert.Equal((uint)NativeCpuAbi.FollowupReadyLease, run.Kind);
            Assert.Equal(buffers.Timings[PrimaryLane].HostThreadId, run.HostThreadId);
            Assert.NotEqual(0u, run.HostThreadId);
            Assert.Equal(FiberTaskStatus.Running, candidate.Status);
            Assert.Equal(candidateReadySlot, candidate.ReadySlot);

            var candidateRound = plan.KernelRound(0);
            if (!parkPrimary)
            {
                AssertSliceResult(buffers.Results[PrimaryLane], PrimaryLane,
                    (ulong)primary.NativeState.DangerousGetHandle(), submission, process.Mem.AddressSpaceIdentity, Code);
                Assert.Equal(primaryTid, primary.TID);
                Assert.Equal(42UL, primaryCpu.ReadArmRegister(0));

                AssertSliceResult(plan.Results[0], PrimaryLane,
                    (ulong)candidate.NativeState.DangerousGetHandle(), submission, process.Mem.AddressSpaceIdentity,
                    CandidateCode);
                Assert.Equal(candidateTid, candidate.TID);
                Assert.Equal((0UL, 129UL, 1UL, 98UL), (candidateCpu.ReadArmRegister(0), candidateCpu.ReadArmRegister(1),
                    candidateCpu.ReadArmRegister(2), candidateCpu.ReadArmRegister(8)));
                Assert.True(candidateCpu.ReadArmRegister(3) > 0);

                Assert.Equal((1UL, 0UL, 0UL), (candidateRound.Futexes, candidateRound.Identities, candidateRound.Ticket));
                Assert.Equal((0UL, 0UL, 0), (candidateRound.Resumed, candidateRound.InlineWakes, candidateRound.Woken));
                Assert.Equal(CandidateCode + 5UL * sizeof(uint), candidateRound.LastPc);
            }
            else
            {
                var primaryResult = buffers.Results[PrimaryLane];
                AssertSliceResult(primaryResult, PrimaryLane,
                    (ulong)primary.NativeState.DangerousGetHandle(), submission,
                    process.Mem.AddressSpaceIdentity, Code, expectedExit: NativeCpuAbi.ExitWait);
                Assert.Equal(1u, primaryResult.StopRequested);
                Assert.Equal(PostWait, primaryResult.Pc);
                Assert.Equal(PostWait, primaryCpu.InstructionPointer);
                Assert.Equal(primaryTid, primary.TID);
                Assert.Equal(FutexWord, primaryCpu.ReadArmRegister(0));
                Assert.Equal((ulong)(uint)(LinuxConstants.FUTEX_PRIVATE_FLAG | LinuxConstants.FUTEX_WAIT),
                    primaryCpu.ReadArmRegister(1));
                Assert.Equal(0UL, primaryCpu.ReadArmRegister(2));
                Assert.Equal(0UL, primaryCpu.ReadArmRegister(3));
                Assert.Equal(98UL, primaryCpu.ReadArmRegister(8));
                Assert.Equal(FiberTaskStatus.Running, primary.Status);
                Assert.True(primary.ReadySlot < 0);

                var primaryRound = buffers.KernelRound(PrimaryLane);
                Assert.Equal((1UL, 0UL, 0UL, 0UL), (primaryRound.Futexes, primaryRound.Identities,
                    primaryRound.Resumed, primaryRound.InlineWakes));
                Assert.Equal(0, primaryRound.Woken);
                Assert.Equal(FutexWord, primaryRound.Address);
                Assert.Equal(uint.MaxValue, primaryRound.Mask);
                Assert.Equal(1, primaryRound.Created);
                Assert.True(primaryRound.Ticket > 0);
                Assert.Equal(PostWait, primaryRound.LastPc);
                var parkTicket = primaryRound.Ticket;

                var candidateResult = plan.Results[0];
                AssertSliceResult(candidateResult, PrimaryLane,
                    (ulong)candidate.NativeState.DangerousGetHandle(), submission,
                    process.Mem.AddressSpaceIdentity, CandidateCode, expectedExit: NativeCpuAbi.ExitService);
                Assert.Equal(1u, candidateResult.StopRequested);
                Assert.Equal(PostWake, candidateResult.Pc);
                Assert.Equal(EmuStatus.Yield, candidateCpu.Status);
                Assert.Equal(candidateResult.Pc, candidateCpu.InstructionPointer);
                Assert.Equal(candidateTid, candidate.TID);
                Assert.Equal((1UL, 129UL, 1UL, 98UL), (candidateCpu.ReadArmRegister(0), candidateCpu.ReadArmRegister(1),
                    candidateCpu.ReadArmRegister(2), candidateCpu.ReadArmRegister(8)));
                Assert.Equal(0UL, candidateCpu.ReadArmRegister(3));

                Assert.Equal((1UL, 0UL, 0UL, 0UL, 0UL), (candidateRound.Futexes, candidateRound.Identities,
                    candidateRound.Ticket, candidateRound.Resumed, candidateRound.InlineWakes));
                Assert.Equal(1, candidateRound.Woken);
                Assert.Equal(FutexWord, candidateRound.Address);
                Assert.Equal(PostWake, candidateRound.LastPc);

                primaryCpu.ApplyKernelRound(primary, ref buffers.KernelRound(PrimaryLane));
                candidateCpu.ApplyKernelRound(candidate, ref plan.KernelRound(0));
                primaryCpu.EndStructuredAArch64Slice();
                preparedPrimary = false;
                candidateCpu.EndStructuredAArch64Slice();
                preparedCandidate = false;
                pool.ReleaseRound();
                primaryCpu.CommitStagedFaultPages();

                Assert.NotNull(primaryCpu.StagedFutexWait);
                var originalWaiter = primaryCpu.StagedFutexWait!;
                Assert.Equal(parkTicket, originalWaiter.Ticket);
                Assert.Equal(futexKey, originalWaiter.Key);
                Assert.Equal(uint.MaxValue, originalWaiter.BitsetMask);
                Assert.False(originalWaiter.IsCompleted);
                Assert.NotNull(candidateCpu.StagedFutexWake);
                Assert.Equal(futexKey, candidateCpu.StagedFutexWake!.Value);
                Assert.Equal(0, futex.CheckpointTotalWaiterCount);

                futex.PublishWait(originalWaiter);
                Assert.Equal(1, futex.CheckpointTotalWaiterCount);
                Assert.False(originalWaiter.IsCompleted);
                candidateCpu.StagedFutexWake = null;
                Assert.Null(candidateCpu.StagedFutexWake);
                futex.DrainParallel(futexKey);
                Assert.True(originalWaiter.IsCompleted);
                Assert.True(originalWaiter.Result);
                Assert.Same(originalWaiter, primaryCpu.StagedFutexWait);
                Assert.Equal(0, futex.CheckpointTotalWaiterCount);

                FinishStagedFutexWaitWithoutInterruptHandler(primaryCpu, futex);
                Assert.Null(primaryCpu.StagedFutexWait);
                Assert.Equal(0UL, primaryCpu.ReadArmRegister(0));
                Assert.Equal(PostWait, primaryCpu.InstructionPointer);
                Assert.Equal(PostWait - sizeof(uint), primary.SyscallEip);
                Assert.Null(primary.PendingSyscall);
                Assert.Null(candidate.PendingSyscall);
                Assert.Equal(FiberTaskStatus.Running, primary.Status);
                Assert.False(primary.IsReadyQueued);
                Assert.True(primary.ReadySlot < 0);
                Assert.Equal(FiberTaskStatus.Running, candidate.Status);
                Assert.Equal(candidateReadySlot, candidate.ReadySlot);
                Assert.True(candidate.IsReadyQueued);
                Assert.Equal(0, futex.CheckpointTotalWaiterCount);
                Assert.Equal(0, futex.GetWaiterCount(futexKey));
                Assert.Equal(epochBefore + 1, futex.ReadEpoch(futexKey));
            }

            Assert.Equal(1, fk_leases_end(leaseHandle, leaseGeneration));
            leaseGeneration = 0;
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
                    if (leaseHandle != 0 && leaseGeneration != 0)
                    {
                        _ = fk_leases_end(leaseHandle, leaseGeneration);
                        leaseGeneration = 0;
                    }
                }
                finally
                {
                    try
                    {
                        pool.ReleaseRound();
                        if (preparedPrimary) primaryCpu.EndStructuredAArch64Slice();
                        if (preparedCandidate) candidateCpu.EndStructuredAArch64Slice();
                        primary.Status = previousPrimaryStatus;
                        candidate.Status = previousCandidateStatus;
                    }
                    finally
                    {
                        if (stop != 0) GuestSmpNative.DestroyRoundStop(stop);
                        if (leaseHandle != 0) fk_leases_drop(leaseHandle);
                    }
                }
            }
        }
    }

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

    private static void PrepareSharedGuestMemory(VMAManager mm, Engine primaryCpu, Engine candidateCpu,
        Process process, ulong candidateCode, ulong futexWord, string futexName)
    {
        Assert.Equal(futexWord, mm.Mmap(futexWord, PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, futexName, primaryCpu));
        Assert.True(primaryCpu.CopyToUser(futexWord, new byte[sizeof(uint)]));
        Assert.True(mm.PrefaultRange(Code, PageSize, primaryCpu, false));
        Assert.True(mm.PrefaultRange(candidateCode, PageSize, candidateCpu, false));
        Assert.True(mm.PrefaultRange(futexWord, PageSize, candidateCpu, false));
        ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, primaryCpu, process);
        ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, candidateCpu, process);
    }

    private static int PrepareSharedScheduling(KernelScheduler scheduler, FiberTask primary, FiberTask candidate,
        ulong activeMask, int primaryLane, FiberTask[] readyQueue)
    {
        var rank = candidate.EffectiveRank;
        primary.Affinity = candidate.Affinity = activeMask;
        primary.LastVirtualCpu = candidate.LastVirtualCpu = primaryLane;
        primary.DispatchRank = candidate.DispatchRank = rank;
        scheduler.RestoreCheckpointRunQueues([], readyQueue);
        Assert.True(primary.TryClaimReady());
        Assert.Equal(FiberTaskStatus.Running, primary.Status);
        Assert.True(primary.ReadySlot < 0);
        return rank;
    }

    private static NativeSliceRequest CreateCandidateRequest(int lanes, ulong submission, nint stop,
        FiberTask candidate, uint flags, ulong budget, int lane, int cacheLane) => new()
    {
        Size = NativeCpuAbi.RequestSize,
        Version = NativeCpuAbi.Version,
        Kind = NativeCpuAbi.KindAArch64Cooperative,
        Flags = flags,
        Cpu = (ulong)candidate.CPU.State,
        Stop = (ulong)stop,
        Task = (ulong)candidate.NativeState.DangerousGetHandle(),
        DispatchGeneration = submission,
        AddressSpaceGeneration = candidate.Process.Mem.AddressSpaceIdentity,
        Budget = budget,
        Lane = (uint)lane,
        LaneCount = (uint)lanes,
        CacheLane = (uint)cacheLane,
        PinnedCpu = (uint)candidate.LastVirtualCpu
    };

    private static void AssertSliceResult(NativeSliceResult result, int lane, ulong task, ulong submission,
        ulong addressSpace, ulong code, uint expectedExit = NativeCpuAbi.ExitBudget)
    {
        Assert.Equal(NativeCpuAbi.ResultSize, result.Size);
        Assert.Equal(NativeCpuAbi.Version, result.Version);
        Assert.Equal(expectedExit, result.Exit);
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

    [StructLayout(LayoutKind.Sequential)]
    private struct OwnedFutexRoute
    {
        internal ulong Ticket;
        internal ulong Allowed;
        internal int Preferred;
        internal int Rank;
        internal ulong Epoch;
        internal ulong Task;
        internal ulong State;
        internal long Operation;
        internal int Tid;
        internal uint Reserved;
    }

    [DllImport(NativeKernel.Library)]
    private static extern unsafe int fk_lanes_begin_owned(NativeFutex table, NativeExitCoordinator coord,
        OwnedFutexRoute* routes, nuint count, uint cpus);
    [DllImport(NativeKernel.Library)]
    private static extern void fk_lanes_end(NativeFutex table);

    private static unsafe int BeginOwnedLocalFutex(NativeFutex table, NativeExitCoordinator coordinator,
        OwnedFutexRoute route, uint cpus) =>
        fk_lanes_begin_owned(table, coordinator, &route, 1, cpus);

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
