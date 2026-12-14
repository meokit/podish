#if FIBER_NATIVE_KERNEL && FIBER_AARCH64_SMP
using System.Runtime.CompilerServices;

namespace Fiberish.Memory;

// Managed roots remain on the reservation; only stable opaque IDs cross ABI.
internal static class NativeParallelFaultIdentity
{
    private sealed class Identity(ulong value) { internal readonly ulong Value = value; }
    private static readonly ConditionalWeakTable<object, Identity> Identities = new();
    private static long _nextId;
    internal static ulong Get(object? value) => value == null ? 0 : Identities.GetValue(value,
        static _ => new Identity(unchecked((ulong)Interlocked.Increment(ref _nextId)))).Value;
}
#endif
