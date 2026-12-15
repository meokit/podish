using System.Collections;
using System.Runtime.InteropServices;
using Fiberish.Native;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

// Plain host ABI, independent of guest pointer width and of the runtime's
// Nullable<T> layout. Never pass CLR references into the kernel queue.
[StructLayout(LayoutKind.Sequential)]
internal struct NativeSignalInfo
{
    private long _utime, _stime;
    private ulong _value, _armFaultAddress;
    private long _band;
    private int _signo, _errno, _code, _owner;
    private uint _trapNumber, _trapError, _faultCr2;
    private int _pid;
    private uint _uid;
    private int _status;
    private uint _addr;
    private int _timerId, _overrun, _fd;
    private uint _flags;

    internal NativeSignalInfo(SigInfo s)
    {
        _utime = s.Utime;
        _stime = s.Stime;
        _value = s.Value;
        _armFaultAddress = s.ArmFaultAddress.GetValueOrDefault();
        _band = s.Band;
        _signo = s.Signo;
        _errno = s.Errno;
        _code = s.Code;
        _owner = s.QueueOwnerUid.GetValueOrDefault();
        _trapNumber = s.TrapNumber;
        _trapError = s.TrapError;
        _faultCr2 = s.FaultCr2;
        _pid = s.Pid;
        _uid = s.Uid;
        _status = s.Status;
        _addr = s.Addr;
        _timerId = s.TimerId;
        _overrun = s.Overrun;
        _fd = s.Fd;
        _flags = (s.QueueOwnerUid.HasValue ? 1u : 0) | (s.PendingWithoutInfo ? 2u : 0) |
                 (s.HasFdPayload ? 4u : 0) | (s.ArmFaultAddress.HasValue ? 8u : 0) | (s.HasAddr ? 16u : 0);
    }

    internal readonly SigInfo ToManaged() => new()
    {
        Signo = _signo, Errno = _errno, Code = _code,
        QueueOwnerUid = (_flags & 1) != 0 ? _owner : null,
        PendingWithoutInfo = (_flags & 2) != 0, HasFdPayload = (_flags & 4) != 0,
        TrapNumber = _trapNumber, TrapError = _trapError, FaultCr2 = _faultCr2,
        Pid = _pid, Uid = _uid, Status = _status, Utime = _utime, Stime = _stime, Value = _value,
        Addr = _addr, ArmFaultAddress = (_flags & 8) != 0 ? _armFaultAddress : null,
        HasAddr = (_flags & 16) != 0, TimerId = _timerId, Overrun = _overrun, Band = _band, Fd = _fd
    };
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeSignalTarget
{
    internal int Tid, Leader, Prefers, Ignored, Blocked;
}

internal enum SignalSelection { Visible, Deliver, Interrupt, SignalFd }

internal static class NativeSignalRules
{
    private const string Lib = NativeKernel.Library;

    internal static bool NeverRestart(uint syscall, uint arg1, uint arg2, bool socketTimeout) =>
        fk_signal_never_restart(syscall, arg1, arg2, socketTimeout ? 1 : 0) != 0;

    internal static bool StopInterrupts(uint syscall, uint arg1, bool socketTimeout) =>
        fk_signal_stop_interrupts(syscall, arg1, socketTimeout ? 1 : 0) != 0;

    internal static int RestartDecision(int result, ulong handler, uint flags, bool neverRestart) =>
        fk_signal_restart_decision(result, handler, flags, neverRestart ? 1 : 0);

    internal static bool PtraceRestart(int signal, ulong handler, uint flags, int result,
        bool neverRestart, bool isStop, bool stopInterrupts) =>
        fk_signal_ptrace_restart(signal, handler, flags, result, neverRestart ? 1 : 0,
            isStop ? 1 : 0, stopInterrupts ? 1 : 0) != 0;

    internal static int DefaultAction(int sig) => fk_signal_default_action(sig);

    internal static bool IsIgnored(Process process, int sig)
    {
        if (sig is < 1 or > 64) return false;
        if (process.SignalActions.TryGetValue(sig, out var action))
            return action.Handler == 1 || (action.Handler == 0 && DefaultAction(sig) == 0);
        return DefaultAction(sig) == 0;
    }

    internal static unsafe int SelectTarget(NativeSignalTarget* candidates, int count) =>
        fk_signal_select_target(candidates, (nuint)count);

    [DllImport(Lib)] private static extern int fk_signal_never_restart(uint syscall, uint arg1, uint arg2, int socketTimeout);
    [DllImport(Lib)] private static extern int fk_signal_stop_interrupts(uint syscall, uint arg1, int socketTimeout);
    [DllImport(Lib)] private static extern int fk_signal_restart_decision(int result, ulong handler, uint flags, int neverRestart);
    [DllImport(Lib)] private static extern int fk_signal_ptrace_restart(int signal, ulong handler, uint flags, int result, int neverRestart, int isStop, int stopInterrupts);
    [DllImport(Lib)] private static extern int fk_signal_default_action(int sig);
    [DllImport(Lib)] private static extern unsafe int fk_signal_select_target(NativeSignalTarget* candidates, nuint count);
}

public sealed class NativeSignalQueue
{
    private sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) => SetHandle(fk_signal_new());
        protected override bool ReleaseHandle() { fk_signal_free(handle); return true; }
    }

    private readonly Handle _state = new();
    internal ulong Pending { get => fk_signal_pending(_state); set => fk_signal_set_pending(_state, value); }
    internal ulong Mask { get => fk_signal_mask(_state); set => fk_signal_set_mask(_state, value); }

    internal int Count(int? owner = null) =>
        checked((int)fk_signal_count(_state, owner.HasValue ? 1 : 0, owner.GetValueOrDefault()));

    internal void Enqueue(SigInfo info) => fk_signal_enqueue(_state, new NativeSignalInfo(info));
    internal SigInfo? Dequeue(int sig) => fk_signal_take(_state, sig, out var info) != 0 ? info.ToManaged() : null;
    internal void Clear() => fk_signal_set_pending(_state, 0);
    internal ulong Visible(Process process, SignalSelection mode, ulong filter = ulong.MaxValue) =>
        fk_signal_visible(_state, process.PendingProcessSignalQueue._state, mode, filter);

    internal bool TryTake(Process process, SignalSelection mode, ulong filter, out SigInfo info)
    {
        var found = fk_signal_select(_state, process.PendingProcessSignalQueue._state, mode, filter, out var raw);
        info = found != 0 ? raw.ToManaged() : default;
        return found != 0;
    }

    internal void Enter(Process process, int sig, SigAction action) =>
        fk_signal_enter(_state, process.PendingProcessSignalQueue._state, sig, action);

    // Checkpoint/inspection only. No managed collection is retained on the hot path.
    public unsafe SigInfo[] Snapshot()
    {
        int capacity = Count();
        while (true)
        {
            var raw = new NativeSignalInfo[capacity];
            int size;
            fixed (NativeSignalInfo* ptr = raw)
                size = checked((int)fk_signal_snapshot(_state, ptr, (nuint)capacity));
            if (size > capacity) { capacity = size; continue; }
            var result = new SigInfo[size];
            for (var i = 0; i < size; i++) result[i] = raw[i].ToManaged();
            return result;
        }
    }

    internal void Restore(IEnumerable<SigInfo> items)
    {
        foreach (var item in items) Enqueue(item);
    }

    public sealed class Actions : IEnumerable<KeyValuePair<int, SigAction>>
    {
        internal NativeSignalQueue Queue { get; } = new();

        public SigAction this[int sig]
        {
            get => TryGetValue(sig, out var a) ? a : throw new KeyNotFoundException();
            set
            {
                if (fk_signal_set_action(Queue._state, sig, value, 0) == 0)
                    throw new ArgumentOutOfRangeException(nameof(sig));
            }
        }

        public bool TryGetValue(int sig, out SigAction action) => fk_signal_action(Queue._state, sig, out action) != 0;
        public bool ContainsKey(int sig) => TryGetValue(sig, out _);
        public bool Remove(int sig) => fk_signal_remove_action(Queue._state, sig) != 0;
        public void Add(int sig, SigAction action)
        {
            if (fk_signal_set_action(Queue._state, sig, action, 1) == 0)
                throw new ArgumentException("Invalid or duplicate signal", nameof(sig));
        }

        internal void Inherit(Actions parent) => fk_signal_fork(parent.Queue._state, Queue._state);
        internal void ResetForExec() => fk_signal_exec(Queue._state);

        public IEnumerator<KeyValuePair<int, SigAction>> GetEnumerator()
        {
            for (int sig = 1; sig <= 64; sig++)
                if (TryGetValue(sig, out var action)) yield return new(sig, action);
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_signal_new();
    [DllImport(Lib)] private static extern void fk_signal_free(nint state);
    [DllImport(Lib)] private static extern ulong fk_signal_pending(Handle state);
    [DllImport(Lib)] private static extern void fk_signal_set_pending(Handle state, ulong value);
    [DllImport(Lib)] private static extern ulong fk_signal_mask(Handle state);
    [DllImport(Lib)] private static extern void fk_signal_set_mask(Handle state, ulong value);
    [DllImport(Lib)] private static extern void fk_signal_enqueue(Handle state, in NativeSignalInfo info);
    [DllImport(Lib)] private static extern int fk_signal_take(Handle state, int sig, out NativeSignalInfo info);
    [DllImport(Lib)] private static extern nuint fk_signal_count(Handle state, int byOwner, int uid);
    [DllImport(Lib)] private static extern unsafe nuint fk_signal_snapshot(Handle state, NativeSignalInfo* output, nuint capacity);
    [DllImport(Lib)] private static extern int fk_signal_action(Handle state, int sig, out SigAction action);
    [DllImport(Lib)] private static extern int fk_signal_set_action(Handle state, int sig, in SigAction action, int addOnly);
    [DllImport(Lib)] private static extern int fk_signal_remove_action(Handle state, int sig);
    [DllImport(Lib)] private static extern void fk_signal_fork(Handle parent, Handle child);
    [DllImport(Lib)] private static extern void fk_signal_exec(Handle state);
    [DllImport(Lib)] private static extern void fk_signal_enter(Handle task, Handle process, int sig, in SigAction action);
    [DllImport(Lib)] private static extern ulong fk_signal_visible(Handle task, Handle process, SignalSelection mode, ulong filter);
    [DllImport(Lib)] private static extern int fk_signal_select(Handle task, Handle process, SignalSelection mode, ulong filter, out NativeSignalInfo info);
}
