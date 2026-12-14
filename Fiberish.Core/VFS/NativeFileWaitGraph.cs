#if FIBER_NATIVE_KERNEL
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed class NativeFileWaitGraph : SafeHandleZeroOrMinusOneIsInvalid
{
    private sealed class Identity { internal readonly ulong Id = unchecked((ulong)Interlocked.Increment(ref _next)); }
    private static long _next;
    private readonly ConditionalWeakTable<object, Identity> _ids = new();
    private readonly Dictionary<ulong, object[]> _roots = [];
    private readonly Lock _gate = new();
    private static readonly ConditionalWeakTable<MemoryRuntimeContext, NativeFileWaitGraph> Graphs = new();
    internal static NativeFileWaitGraph For(MemoryRuntimeContext runtime) => Graphs.GetValue(runtime, static _ => new NativeFileWaitGraph());
    private NativeFileWaitGraph() : base(true) => SetHandle(fk_lock_wait_graph_new());
    private ulong Id(object owner) => _ids.GetValue(owner, static _ => new Identity()).Id;
    internal bool Register(object owner, List<object> blockers)
    {
        lock (_gate)
        {
            var id = Id(owner);
            var ids = blockers.Select(Id).ToArray();
            var roots = new object[blockers.Count + 1];
            roots[0] = owner;
            blockers.CopyTo(roots, 1);
            _roots.EnsureCapacity(checked(_roots.Count + 1));
            if (fk_lock_wait_graph_register(this, id, ids, (nuint)ids.Length) == 0) return false;
            _roots[id] = roots;
            return true;
        }
    }
    internal void Clear(object owner)
    {
        lock (_gate)
        {
            var id = Id(owner);
            fk_lock_wait_graph_clear(this, id);
            _roots.Remove(id);
        }
    }

    protected override bool ReleaseHandle() { fk_lock_wait_graph_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_lock_wait_graph_new();
    [DllImport(Lib)] private static extern void fk_lock_wait_graph_drop(nint graph);
    [DllImport(Lib)] private static extern int fk_lock_wait_graph_register(NativeFileWaitGraph graph, ulong owner, ulong[] blockers, nuint count);
    [DllImport(Lib)] private static extern void fk_lock_wait_graph_clear(NativeFileWaitGraph graph, ulong owner);
}
#endif
