using System.Diagnostics;

namespace Fiberish.Core;

/// <summary>
///     One boot-relative monotonic domain for guest timestamps and absolute deadlines.
///     Stopwatch's host origin is unspecified (and can be epoch-sized in Browser).
///     Keep scheduler-local durations separate and translate host presentation times
///     explicitly at the guest boundary.
/// </summary>
public static class MonotonicClock
{
    private static readonly long OriginTicks = Stopwatch.GetTimestamp();

    // An explicit initializer makes the first scheduler construction establish the
    // origin even if the guest has not yet asked for a clock.
    static MonotonicClock() { }
    internal static void Initialize() { }

    internal static long OriginNanoseconds => ToNanoseconds(OriginTicks);

    public static long Nanoseconds => ToNanoseconds(Stopwatch.GetTimestamp() - OriginTicks);

    public static long Milliseconds => Nanoseconds / 1_000_000;

    /// <summary>
    ///     The host Stopwatch timestamp in nanoseconds, i.e. the domain the renderer
    ///     and fence writers report in. Guests only ever see <see cref="Nanoseconds"/>;
    ///     this exists so boundary code and its tests can name the input domain.
    /// </summary>
    public static ulong HostNanoseconds => (ulong)ToNanoseconds(Stopwatch.GetTimestamp());

    private static long ToNanoseconds(long ticks)
    {
        var frequency = Stopwatch.Frequency;
        return ticks / frequency * 1_000_000_000L + ticks % frequency * 1_000_000_000L / frequency;
    }

    /// <summary>Translate a host Stopwatch-domain nanosecond timestamp; zero means no presentation.</summary>
    public static ulong FromHostNanoseconds(ulong timestamp)
    {
        var origin = (ulong)OriginNanoseconds;
        return timestamp > origin ? timestamp - origin : 0;
    }
}
