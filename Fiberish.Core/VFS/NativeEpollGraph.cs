#if FIBER_NATIVE_KERNEL
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed class NativeEpollGraph : SafeHandleZeroOrMinusOneIsInvalid
{
    private sealed class Identity { internal readonly ulong Id = unchecked((ulong)Interlocked.Increment(ref _next)); }
    private static long _next;
    private readonly ConditionalWeakTable<object, Identity> _ids = new();
    private static readonly ConditionalWeakTable<MemoryRuntimeContext, NativeEpollGraph> Graphs = new();
    internal static NativeEpollGraph For(MemoryRuntimeContext runtime) => Graphs.GetValue(runtime, static _ => new NativeEpollGraph());
    private NativeEpollGraph() : base(true) => SetHandle(fk_epoll_graph_new());
    private ulong Id(object value) => _ids.GetValue(value, static _ => new Identity()).Id;
    internal int Add(EpollInode owner, int fd, LinuxFile file, EpollInode? child) =>
        fk_epoll_graph_add(this, Id(owner), fd, Id(file), child == null ? 0 : Id(child));
    internal int Remove(EpollInode owner, int fd, LinuxFile file) => fk_epoll_graph_remove(this, Id(owner), fd, Id(file));
    internal bool Contains(EpollInode owner, int fd, LinuxFile file) => fk_epoll_graph_contains(this, Id(owner), fd, Id(file)) != 0;
    protected override bool ReleaseHandle() { fk_epoll_graph_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_epoll_graph_new();
    [DllImport(Lib)] private static extern void fk_epoll_graph_drop(nint graph);
    [DllImport(Lib)] private static extern int fk_epoll_graph_add(NativeEpollGraph graph, ulong owner, int fd, ulong file, ulong child);
    [DllImport(Lib)] private static extern int fk_epoll_graph_remove(NativeEpollGraph graph, ulong owner, int fd, ulong file);
    [DllImport(Lib)] private static extern int fk_epoll_graph_contains(NativeEpollGraph graph, ulong owner, int fd, ulong file);
}
#endif
