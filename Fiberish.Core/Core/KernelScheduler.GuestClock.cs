namespace Fiberish.Core;

public partial class KernelScheduler
{
    // A zero offset retains the legacy boot clock. A restored runtime can rebase
    // independently once all guest timestamp producers use this domain.
    private long _guestMonotonicOffsetNs;
    // Worker clock reads share Stopwatch's System.Native epoch. Include the
    // checkpoint rebase so switching execution paths cannot reset guest time.
    internal long GuestMonotonicOriginNs => checked(MonotonicClock.OriginNanoseconds - Volatile.Read(ref _guestMonotonicOffsetNs));
    public long GuestMonotonicNanoseconds => checked(MonotonicClock.Nanoseconds + Volatile.Read(ref _guestMonotonicOffsetNs));
    public long GuestMonotonicMilliseconds => GuestMonotonicNanoseconds / 1_000_000;

    public ulong GuestMonotonicFromHostNanoseconds(ulong timestamp)
    {
        if (timestamp == 0) return 0;
        var relative = MonotonicClock.FromHostNanoseconds(timestamp);
        var offset = Volatile.Read(ref _guestMonotonicOffsetNs);
        if (relative > long.MaxValue) return long.MaxValue;
        var translated = (long)relative;
        if (offset > 0 && translated > long.MaxValue - offset) return long.MaxValue;
        if (offset < 0 && translated < -offset) return 0;
        return (ulong)(translated + offset);
    }

    internal void RebaseGuestMonotonic(long savedNanoseconds)
    {
        if (savedNanoseconds < 0) throw new InvalidDataException("Invalid guest monotonic clock.");
        Volatile.Write(ref _guestMonotonicOffsetNs, checked(savedNanoseconds - MonotonicClock.Nanoseconds));
    }
}
