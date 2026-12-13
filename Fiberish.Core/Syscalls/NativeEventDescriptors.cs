using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Syscalls;

[StructLayout(LayoutKind.Sequential)]
internal struct TimerFdState
{
    internal long Generation, Interval, Deadline, Absolute;
    internal ulong Expirations;
    internal int Owner, CancelOnSet;
    internal readonly bool IsAbsolute => Absolute != 0;
    internal readonly bool CancelsOnSet => CancelOnSet != 0;
}

#if FIBER_NATIVE_KERNEL
internal sealed class NativeEventCounter : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeEventCounter(ulong value, bool semaphore) : base(true) =>
        SetHandle(fk_event_new(value, semaphore ? 1 : 0));
    protected override bool ReleaseHandle() { fk_event_free(handle); return true; }
    internal bool Retire() => fk_event_close(this) != 0;
    internal short Poll() => fk_event_poll(this);
    internal int Read(out ulong value) => fk_event_read(this, out value);
    internal int Write(ulong value) => fk_event_write(this, value);

    internal EventFdFileCheckpoint Capture()
    {
        var mode = fk_event_snapshot(this, out var value);
        if (mode < 0) throw new NotSupportedException("Cannot capture a retired eventfd.");
        return new(value, mode != 0);
    }

    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_event_new(ulong value, int semaphore);
    [DllImport(Lib)] private static extern void fk_event_free(nint state);
    [DllImport(Lib)] private static extern int fk_event_close(NativeEventCounter state);
    [DllImport(Lib)] private static extern short fk_event_poll(NativeEventCounter state);
    [DllImport(Lib)] private static extern int fk_event_read(NativeEventCounter state, out ulong value);
    [DllImport(Lib)] private static extern int fk_event_write(NativeEventCounter state, ulong value);
    [DllImport(Lib)] private static extern int fk_event_snapshot(NativeEventCounter state, out ulong value);
}

internal sealed class NativeTimerCounter : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeTimerCounter() : base(true) => SetHandle(fk_timerfd_new());
    protected override bool ReleaseHandle() { fk_timerfd_free(handle); return true; }
    internal TimerFdState Snapshot() { fk_timerfd_snapshot(this, out var result); return result; }
    internal void Restore(TimerFdState state) => fk_timerfd_restore(this, state);
    internal void Retire() => fk_timerfd_retire(this);
    internal short Poll() => fk_timerfd_poll(this);
    internal ulong Read() => fk_timerfd_read(this);
    internal long Fire(long generation, long now) => fk_timerfd_fire(this, generation, now);
    internal long Arm(long interval, long value, long absoluteNow, long now, int owner, bool cancel, out long generation) =>
        fk_timerfd_set(this, interval, value, absoluteNow, now, owner, cancel ? 1 : 0, out generation);

    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_timerfd_new();
    [DllImport(Lib)] private static extern void fk_timerfd_free(nint state);
    [DllImport(Lib)] private static extern void fk_timerfd_retire(NativeTimerCounter state);
    [DllImport(Lib)] private static extern short fk_timerfd_poll(NativeTimerCounter state);
    [DllImport(Lib)] private static extern ulong fk_timerfd_read(NativeTimerCounter state);
    [DllImport(Lib)] private static extern void fk_timerfd_snapshot(NativeTimerCounter state, out TimerFdState result);
    [DllImport(Lib)] private static extern void fk_timerfd_restore(NativeTimerCounter state, in TimerFdState snapshot);
    [DllImport(Lib)] private static extern long fk_timerfd_fire(NativeTimerCounter state, long generation, long now);
    [DllImport(Lib)] private static extern long fk_timerfd_set(NativeTimerCounter state, long interval, long value,
        long absoluteNow, long now, int owner, int cancel, out long generation);
}
#endif
