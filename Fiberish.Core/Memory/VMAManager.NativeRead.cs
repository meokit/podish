using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.Memory;

public partial class VMAManager
{
    internal enum ReadPurpose { Prepare, Populate, Fault }
    internal enum ReadDecision { Done, Install, Retry, Skip, Stop, Segv, Oom }

    [DllImport(NativeKernel.Library)]
    private static extern ReadDecision fk_page_read_finish(ulong observed, ulong generation,
        ReadPurpose kind, int live, int current, int expected, int result, int installed);

#if FIBER_NATIVE_KERNEL
    [DllImport(NativeKernel.Library)]
    private static extern NativeFaultAccess fk_area_populate_access(NativeRangeHandle area);
#endif

    // This runs on owner ingress, without an await between revalidation and publication.
    // The adapter supplies managed identity and driver results. Rust arbitrates stale
    // replies, short reads and errors differently for each fault entry point.
    internal ReadDecision FinishFileRead(FiberTask task, ulong address, NativeFaultAccess access,
        in FilePageRead request, ReadPurpose kind, int count, byte[] data, VmArea? required = null)
    {
        var live = !task.IsRetiring && !task.Exited && ReferenceEquals(task.Process.Mem, this) &&
                   (required == null || ReferenceEquals(FindVmArea(address), required));
        FilePageRead current = default;
        var planned = live && TryGetFilePageRead(address, access, out current);
        var state = !planned ? 0 : current == request ? 1 : 2;
#if FIBER_NATIVE_KERNEL
        var observed = MappingGeneration;
#else
        var observed = current.Generation;
#endif
        var action = fk_page_read_finish(observed, request.Generation, kind,
            live ? 1 : 0, state, data.Length, count, -1);
#if PODISH_BROWSER_SYNC && FIBER_AARCH64_SMP
        if (kind == ReadPurpose.Fault && action == ReadDecision.Skip && state == 2)
            task.CommonKernel.BrowserServices?.RecordStaleFault();
#endif
        if (action != ReadDecision.Install) return action;
        var installed = current.Inode.PublishReadMappingPage(current.Mapping.File, current.PageIndex, current.Offset, data);
#if FIBER_NATIVE_KERNEL
        observed = MappingGeneration;
#else
        observed = FindVmArea(address)?.FileReadGeneration ?? 0;
#endif
        return fk_page_read_finish(observed, request.Generation, kind, 1, state, data.Length, count, installed ? 1 : 0);
    }
}
