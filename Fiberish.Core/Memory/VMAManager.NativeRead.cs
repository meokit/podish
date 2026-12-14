#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.Memory;

public partial class VMAManager
{
    internal enum ReadPurpose { Prepare, Populate, Fault }
    internal enum ReadDecision { Done, Install, Retry, Skip, Stop, Segv, Oom }

    [DllImport(NativeKernel.Library)]
    private static extern ReadDecision fk_vm_read_finish(NativeVmaIndex index, ulong generation,
        ReadPurpose kind, int live, int current, int expected, int result, int installed);

    [DllImport(NativeKernel.Library)]
    private static extern NativeFaultAccess fk_area_populate_access(NativeRangeHandle area);

    // This runs on owner ingress, without an await between revalidation and publication.
    // The adapter supplies managed identity and driver results. Rust arbitrates stale
    // replies, short reads and errors differently for each fault entry point.
    internal ReadDecision FinishFileRead(FiberTask task, ulong address, NativeFaultAccess access,
        in FilePageRead request, ReadPurpose kind, int count, byte[] data, VmArea? required = null)
    {
        var live = !task.IsRetiring && !task.Exited && ReferenceEquals(task.Process.Mem, this) &&
                   (required == null || ReferenceEquals(FindVmArea(address), required));
        FilePageRead current = default;
        var state = live && TryGetFilePageRead(address, access, out current) ? current == request ? 1 : 2 : 0;
        var action = fk_vm_read_finish(MappingIndex, request.Generation, kind, live ? 1 : 0, state, data.Length, count, -1);
        if (action != ReadDecision.Install) return action;
        var installed = current.Inode.InstallReadMappingPage(current.PageIndex, data);
        return fk_vm_read_finish(MappingIndex, request.Generation, kind, 1, state, data.Length, count, installed ? 1 : 0);
    }
}
#endif
