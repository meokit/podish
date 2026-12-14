#if FIBER_NATIVE_KERNEL
using System.Buffers;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

// One registry is held in a ConditionalWeakTable keyed by the MM. Its managed
// roots retain engines only while that MM remains reachable.
internal sealed class NativeAddressSpaceRegistry : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly Dictionary<Engine, ulong> _ids = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ulong, Engine> _roots = [];
    private ulong _next;
    internal NativeAddressSpaceRegistry() : base(true) => SetHandle(fk_engine_set_new());
    internal bool Register(Engine engine)
    {
        if (_ids.ContainsKey(engine)) return false;
        _ids.EnsureCapacity(checked(_ids.Count + 1));
        _roots.EnsureCapacity(checked(_roots.Count + 1));
        var id = checked(++_next);
        if (fk_engine_set_add(this, id, engine.AddressSpaceCodeCacheSequenceSeen) == 0) return false;
        _ids.Add(engine, id);
        _roots.Add(id, engine);
        return true;
    }
    internal void Unregister(Engine engine)
    {
        if (!_ids.Remove(engine, out var id)) return;
        if (fk_engine_set_remove(this, id) == 0) throw new InvalidOperationException("Native engine registration was lost.");
        _roots.Remove(id);
    }
    internal long MinSeen()
    {
        // State can become zero during disposal. Refresh liveness under the
        // host registry gate before Rust computes the minimum.
        foreach (var (engine, id) in _ids)
            fk_engine_set_refresh(this, id, engine.AddressSpaceCodeCacheSequenceSeen, engine.State != IntPtr.Zero ? 1 : 0);
        return fk_engine_set_min(this);
    }
    internal unsafe void Fill(List<Engine> engines, HashSet<IntPtr>? seenStates = null)
    {
        var count = _roots.Count;
        if (count == 0) return;
        var rented = count > 64 ? ArrayPool<ulong>.Shared.Rent(count) : null;
        try
        {
            Span<ulong> ids = rented != null ? rented.AsSpan(0, count) : stackalloc ulong[count];
            fixed (ulong* p = ids)
                if (fk_engine_set_snapshot(this, p, (nuint)count) != (nuint)count)
                    throw new InvalidOperationException("Native engine registry changed during snapshot.");
            foreach (var id in ids)
            {
                var engine = _roots[id];
                var state = engine.State;
                if (state == IntPtr.Zero || (seenStates != null && !seenStates.Add(state))) continue;
                engines.Add(engine);
            }
        }
        finally { if (rented != null) ArrayPool<ulong>.Shared.Return(rented); }
    }
    protected override bool ReleaseHandle() { fk_engine_set_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_engine_set_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_engine_set_drop(nint set);
    [DllImport(NativeKernel.Library)] private static extern int fk_engine_set_add(NativeAddressSpaceRegistry set, ulong id, long seen);
    [DllImport(NativeKernel.Library)] private static extern int fk_engine_set_remove(NativeAddressSpaceRegistry set, ulong id);
    [DllImport(NativeKernel.Library)] private static extern void fk_engine_set_refresh(NativeAddressSpaceRegistry set, ulong id, long seen, int alive);
    [DllImport(NativeKernel.Library)] private static extern long fk_engine_set_min(NativeAddressSpaceRegistry set);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_engine_set_snapshot(NativeAddressSpaceRegistry set, ulong* output, nuint capacity);
}
#endif
