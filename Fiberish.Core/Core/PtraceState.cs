using Fiberish.Native;
using Fiberish.Syscalls;

namespace Fiberish.Core;

[Flags]
internal enum PtraceOptions : uint
{
    Sysgood = 1,
    Fork = 2,
    Vfork = 4,
    Clone = 8,
    Exec = 16,
    VforkDone = 32,
    Exit = 64,
    ExitKill = 0x100000
}

internal enum PtraceEvent
{
    Fork = 1,
    Vfork,
    Clone,
    Exec,
    VforkDone,
    Exit,
    Stop = 128
}

internal enum PtraceStop
{
    Signal,
    Event,
    SyscallEntry,
    SyscallExit
}

internal sealed class PtraceState(FiberTask tracer, FiberTask tracee, bool seized, PtraceOptions options)
{
    internal FiberTask Tracer { get; } = tracer;
    internal FiberTask Tracee { get; } = tracee;
    internal bool Seized { get; } = seized;
    internal PtraceOptions Options { get; set; } = options;
    internal bool Stopped { get; private set; }
    internal bool Waitable { get; set; }
    internal bool Listening { get; set; }
    internal bool InterruptPending { get; set; }
    internal bool SyscallTracing { get; set; }
    internal bool SingleStep { get; set; }
    internal PtraceStop StopKind { get; private set; }
    internal PtraceEvent Event { get; private set; }
    internal ulong Message { get; private set; }
    internal SigInfo SignalInfo { get; set; }
    internal int Status { get; private set; }
    internal bool Exited { get; private set; }
    internal bool IsLeader => Tracee.TID == Tracee.Process.TGID;

    internal static void Attach(FiberTask tracer, FiberTask tracee, bool seized, PtraceOptions options)
    {
        var state = new PtraceState(tracer, tracee, seized, options);
        tracee.Ptrace = state;
        (tracer.Process.PtraceChildren ??= []).Add(tracee.TID, state);
        tracer.Process.PtraceWaitEvent ??= new AsyncWaitQueue(tracer.CommonKernel);
    }

    internal void Stop(PtraceStop kind, int signal, PtraceEvent ev = 0, ulong message = 0, SigInfo info = default)
    {
        StopKind = kind;
        Event = ev;
        Message = message;
        SignalInfo = info;
        Stopped = true;
        Listening = false;
        Waitable = true;
        Status = ((int)ev << 16) | (signal << 8) | 0x7f;
        Tracee.Status = FiberTaskStatus.Waiting;
        NotifyTracer(signal, 4); // CLD_TRAPPED
    }

    internal void ReportExit(int status, SigInfo info)
    {
        Exited = true;
        Stopped = false;
        Waitable = true;
        Status = status;
        SignalInfo = info;
        NotifyTracer(info.Status, info.Code);
    }

    private void NotifyTracer(int status, int code)
    {
        Tracer.Process.PtraceWaitEvent?.Set();
        Tracer.CommonKernel.SignalProcessInfo(Tracer.PID, (int)Signal.SIGCHLD, new SigInfo
        {
            Signo = (int)Signal.SIGCHLD,
            Pid = Tracee.TID,
            Uid = (uint)Tracee.Process.UID,
            Status = status,
            Code = code
        });
    }

    internal void Resume(int signal)
    {
        if (StopKind == PtraceStop.Signal && signal != 0)
            Tracee.PtraceResumeSignal = signal == SignalInfo.Signo
                ? SignalInfo
                : new SigInfo { Signo = signal, Pid = Tracer.PID, Uid = (uint)Tracer.Process.UID };

        Stopped = false;
        Waitable = false;
        Listening = false;
        Tracee.CommonKernel.Schedule(Tracee);
    }

    internal void Detach(int signal = 0, bool tracerExiting = false)
    {
        Tracer.Process.PtraceChildren!.Remove(Tracee.TID);
        Tracer.Process.PtraceWaitEvent?.Set();
        Tracee.Ptrace = null;
        if (Tracee.Process.PtraceExit == this)
        {
            Tracee.Process.PtraceExit = null;
            if (Exited) SyscallManager.NotifyParentOfProcessExit(Tracee);
        }

        if (Exited || Tracee.IsRetiring) return;
        if (tracerExiting && (Options & PtraceOptions.ExitKill) != 0)
            Tracee.PostSignal((int)Signal.SIGKILL);
        if (Stopped || Listening) Resume(signal);
    }

    internal bool Matches(FiberTask waiter, int pid, bool ownThreadOnly)
    {
        if (ownThreadOnly && Tracer != waiter) return false;
        return pid switch
        {
            -1 => true,
            0 => Tracee.Process.PGID == waiter.Process.PGID,
            > 0 => Tracee.TID == pid,
            _ => Tracee.Process.PGID == -pid
        };
    }
}
