#if FIBER_I386_SMP
using System.Runtime.InteropServices;
using Fiberish.Cpu.Native;
using Fiberish.Memory;
using Fiberish.X86.Native;

namespace Fiberish.Core;

public partial class Engine
{
    private const ulong I386OwnerWindowLimit = 1024;
    private static readonly bool HasI386OwnerMemoryWindow =
        RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
    private nuint _i386OwnerReplayMemory;
    private ulong _i386OwnerReplayPc = ulong.MaxValue;
    private bool _i386OwnerWindowPending;

    private bool _runningParallelI386;
    private bool _retryI386OnOwner;
    private uint? _parallelI386Interrupt;
    private List<(int Level, string Message)>? _parallelI386Logs;

    private bool HasPendingI386OwnerWindow =>
        _i386OwnerWindowPending && _i386OwnerReplayMemory == CurrentMmuIdentityInternal;

    internal bool CanRunParallelI386 =>
        !IsAArch64 && !HasPendingI386OwnerWindow && GuestSmpNative.CanRunI386CooperativeSlice(State) != 0;

    internal void SetI386VirtualCpuTopology(uint lane, uint count)
    {
        if (!IsAArch64) GuestSmpNative.SetI386VirtualCpuTopology(State, lane, count);
    }

    internal void RunParallelI386Round(ulong instructions, int lane, int laneCount, nint stop, bool exclusiveData)
    {
        AssertNotDisposed();
        _retryI386OnOwner = false;
        _parallelI386Interrupt = null;
        _runningParallelI386 = true;
        try
        {
            var started = exclusiveData
                ? GuestSmpNative.RunI386CooperativeSliceExclusive(State, instructions, lane, laneCount, stop)
                : GuestSmpNative.RunI386CooperativeSlice(State, instructions, lane, laneCount, stop);
            if (started == 0)
                _retryI386OnOwner = true;
            else if (GuestSmpNative.I386OwnerRetryRequested(State) != 0)
            {
                _retryI386OnOwner = true;
                if (HasI386OwnerMemoryWindow && GuestSmpNative.ParallelCross16OwnerReplay(State) != 0)
                {
                    var pc = InstructionPointer;
                    var memory = CurrentMmuIdentityInternal;
                    // The first two requests at the same saved EIP still each
                    // get their precise owner retry. Only the next fair dispatch
                    // gains a short serial slice to amortize repeated handoff.
                    _i386OwnerWindowPending = _i386OwnerReplayPc == pc && _i386OwnerReplayMemory == memory;
                    _i386OwnerReplayPc = _i386OwnerWindowPending ? ulong.MaxValue : pc;
                    _i386OwnerReplayMemory = memory;
                }
            }
        }
        finally
        {
            _runningParallelI386 = false;
        }
    }

    internal ulong TakeI386OwnerWindow(ulong instructionLimit)
    {
        if (!_i386OwnerWindowPending) return 0;
        var eligible = !IsAArch64 && HasPendingI386OwnerWindow;
        _i386OwnerWindowPending = false;
        return eligible ? Math.Min(instructionLimit, I386OwnerWindowLimit) : 0;
    }

    internal void ClearI386OwnerWindow()
    {
        _i386OwnerWindowPending = false;
        _i386OwnerReplayPc = ulong.MaxValue;
    }

    private bool TryDeferI386Fault()
    {
        if (!_runningParallelI386) return false;
        _retryI386OnOwner = true;
        return true;
    }

    private bool TryDeferI386Interrupt(uint vector)
    {
        if (!_runningParallelI386) return false;
        _parallelI386Interrupt ??= vector;
        X86Native.EmuYield(State);
        return true;
    }

    private bool TryDeferI386Log(int level, string message)
    {
        if (!_runningParallelI386) return false;
        (_parallelI386Logs ??= []).Add((level, message));
        return true;
    }

    // The worker has left native execution, and the owner has joined its peers.
    // An interrupt already advanced EIP. A fault/unsupported store left EIP at
    // a restartable instruction with any completed REP iterations accounted for.
    internal bool CompleteDeferredI386Service()
    {
        var interrupt = _parallelI386Interrupt;
        var retry = _retryI386OnOwner;
        var logs = _parallelI386Logs;
        _parallelI386Interrupt = null;
        _retryI386OnOwner = false;
        _parallelI386Logs = null;
        if (logs != null)
            foreach (var (level, message) in logs) LogHandler?.Invoke(this, level, message);
        if (interrupt is { } vector) _ = InterruptHandler?.Invoke(this, vector);
        return retry;
    }

    internal void RetryI386InstructionOnOwner(VMAManager memory)
    {
        AssertNotDisposed();
        if (HasI386OwnerMemoryWindow)
        {
            var request = GuestSmpNative.ParallelPrivateClaimRequest(State);
            if (request != ulong.MaxValue)
            {
                var eligible = request <= uint.MaxValue && memory.CanClaimI386PrivateBacking((uint)request);
                _ = GuestSmpNative.ReconcilePrivateClaim(State, eligible ? 1 : 0);
            }
        }
        var status = GuestSmpNative.RetryI386CooperativeInstruction(State);
        if (status < 0)
            throw new InvalidOperationException("Native guest execution cannot be re-entered from a callback.");
        if (_i386OwnerWindowPending && (EmuStatus)status is not (EmuStatus.Running or EmuStatus.Stopped))
            ClearI386OwnerWindow();
    }
}
#endif
