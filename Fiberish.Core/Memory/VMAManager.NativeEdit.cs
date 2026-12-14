#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

public partial class VMAManager
{
    private enum EditKind : uint { Remove, Protect, DontFork, Wipe, Unlock, Split, Remap }

    [StructLayout(LayoutKind.Sequential)]
    private struct EditRequest
    {
        public ulong Start, End;
        public long Offset;
        public ulong Pgoff;
        public int First, After, Limit;
        public EditKind Kind;
        public uint Value, FileEdges;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EditSummary { public int Count, Output, Reset; }

    [StructLayout(LayoutKind.Sequential)]
    private struct EditStep
    {
        public ulong Start, End, OldEnd;
        public Protection OldPerms, Perms;
        public int Output, Pieces, Middle, Right;
    }

    // The Rust plan owns detached fragments until the entire window can be
    // published. Reserve the parallel host root array and all mapping holds
    // before writeback. No guest can observe a half-installed host window.
    private sealed class NativeEdit : SafeHandleZeroOrMinusOneIsInvalid
    {
        private const string Lib = NativeKernel.Library;
        [DllImport(Lib)] private static extern nint fk_vm_edit_new(NativeVmaIndex index, in EditRequest request, out EditSummary summary);
        [DllImport(Lib)] private static extern unsafe nint fk_vm_edit_metadata(NativeVmaIndex index, in EditRequest request,
            int file, char* data, int len, out EditSummary summary, out int error);
        [DllImport(Lib)] private static extern void fk_vm_edit_drop(nint edit);
        [DllImport(Lib)] private static extern int fk_vm_edit_step(NativeEdit edit, int n, out EditStep step);
        [DllImport(Lib)] private static extern nint fk_vm_edit_sibling(NativeEdit edit, int n);
        [DllImport(Lib)] private static extern int fk_vm_edit_commit(NativeEdit edit, NativeVmaIndex index);
        internal unsafe NativeEdit(NativeVmaIndex index, in EditRequest request, int file, string? name,
            out EditSummary summary, out int error) : base(true)
        {
            if (file < 0)
            {
                error = -(int)Errno.ENOMEM;
                SetHandle(fk_vm_edit_new(index, in request, out summary));
                return;
            }
            fixed (char* data = name)
                SetHandle(fk_vm_edit_metadata(index, in request, file, data, name?.Length ?? -1, out summary, out error));
        }
        protected override bool ReleaseHandle() { fk_vm_edit_drop(handle); return true; }
        internal EditStep Step(int n) => fk_vm_edit_step(this, n, out var step) != 0 ? step :
            throw new InvalidOperationException("Invalid native VMA edit step.");
        internal VmArea Sibling(int n, VmArea source) => new(fk_vm_edit_sibling(this, n), source);
        internal bool Commit(NativeVmaIndex index) => fk_vm_edit_commit(this, index) != 0;
    }

    private int NativeFlags(ulong start, ulong len, EditKind kind, bool value = false, string? name = null)
    {
        if (len == 0) return 0;
        if (len > ulong.MaxValue - start) return -(int)Errno.ENOMEM;
        return EditWindow(start, start + len, kind, out _, value ? 1u : 0u, name: name);
    }

    private int EditWindow(ulong start, ulong end, EditKind kind, out bool reset, uint value = 0,
        Engine? engine = null, TbCohWorkSet? work = null, string? name = null, long offset = 0, ulong pgoff = 0,
        HashSet<IntPtr>? unmapped = null,
        List<(AnonVma AnonVma, uint StartPageIndex, uint EndPageIndexExclusive)>? pending = null,
        bool setName = false)
    {
        reset = false;
        if (!TryGetVmAreaWindow(start, end, out var first, out var after))
            return kind == EditKind.Remove ? 0 : -(int)Errno.ENOMEM;
        var request = new EditRequest
        {
            Start = start, End = end, Kind = kind, Value = value, Offset = offset, Pgoff = pgoff,
            First = first, After = after, Limit = MemoryContext.MaxMapCount,
            FileEdges = (_vmas[first].IsFileBacked ? 1u : 0u) | (_vmas[after - 1].IsFileBacked ? 2u : 0u)
        };
        int file = -1;
        if (setName || kind == EditKind.Wipe)
        {
            file = 0;
            for (int i = first; i < after; i++)
                if (_vmas[i].IsFileBacked) { file = 1; break; }
        }
        using var plan = new NativeEdit(_vmas.Index, in request, file, name, out var summary, out var error);
        if (plan.IsInvalid) return error;
        var generation = MappingGeneration;
        var steps = new EditStep[summary.Count];
        var originals = new VmArea[summary.Count];
        var roots = new VmArea[summary.Output];
        _vmas.EnsureCapacity(_vmas.Count - summary.Count + summary.Output);
        var detached = 0;
        var committed = false;
        try
        {
            for (int i = 0; i < steps.Length; i++)
            {
                var source = originals[i] = _vmas[first + i];
                var step = steps[i] = plan.Step(i);
                if (step.Pieces == 0) continue;
                roots[step.Output] = source;
                for (int j = step.Output + 1; j < step.Output + step.Pieces; j++)
                    roots[j] = plan.Sibling(j, source);
            }
            if (kind == EditKind.Remove)
            {
                for (int i = 0; i < steps.Length; i++)
                {
                    var step = steps[i];
                    var source = originals[i];
                    SyncVmArea(source, engine!, step.Start, step.End, PageWritebackMode.WritebackOnly);
                    if (MappingGeneration != generation) return -(int)Errno.EAGAIN;
                    CollectHostPagesForVmaRange(source, step.Start, step.End, unmapped!);
                    QueueUnmappedObjectPages(source, step.Start, step.End, pending!);
                }
            }
            if (kind is EditKind.Remove or EditKind.Remap)
                for (; detached < originals.Length; detached++)
                    UnregisterVmAreaAttachments(originals[detached]);

            if (!plan.Commit(_vmas.Index)) return -(int)Errno.EAGAIN;
            committed = true;
            _vmas.ReplaceRoots(first, originals.Length, roots);
            reset = summary.Reset != 0;
            if (kind == EditKind.Remap)
            {
                TearDownNativeMappings(engine!, start, end - start, false, true);
                ReleaseGuestPageLocksInRange(start, end);
            }

            for (int i = 0; i < steps.Length; i++)
            {
                var source = originals[i];
                var step = steps[i];
                if (step.Pieces == 0)
                {
                    TrackMappedInodeOnVmaRemoved(source);
                    continue;
                }
                for (int j = step.Output + 1; j < step.Output + step.Pieces; j++)
                    TrackMappedInodeOnVmaAdded(roots[j]);
                if (kind is EditKind.Remove or EditKind.Remap)
                {
                    for (int j = step.Output; j < step.Output + step.Pieces; j++)
                        RegisterVmAreaAttachments(roots[j]);
                    continue;
                }

                var mid = roots[step.Middle];
                var right = step.Right < 0 ? null : roots[step.Right];
                if (ReferenceEquals(source, mid))
                    UpdateTbCohRolesForVmaRange(source, step.Start, step.End, step.OldPerms, step.Perms, work);
                else
                    RebindRmapRefsForVmaRange(source, mid, step.Start, step.End, step.OldPerms, step.Perms, work);
                if (right != null)
                    RebindRmapRefsForVmaRange(source, right, step.End, step.OldEnd, step.OldPerms, step.OldPerms, work);
                if (step.Pieces > 1)
                    ResetVmAreaAttachmentsForSplit(source, source == mid ? right : mid, source == mid ? null : right);
            }
            // Driver close callbacks may reenter the VM. Only release the
            // retired holds after every surviving fragment has been attached.
            for (int i = 0; i < steps.Length; i++)
                if (steps[i].Pieces == 0) ReleaseFragment(originals[i]);
            return 0;
        }
        finally
        {
            if (!committed)
            {
                for (int i = 0; i < detached; i++) RegisterVmAreaAttachments(originals[i]);
                foreach (var step in steps)
                    for (int j = step.Output + 1; j < step.Output + step.Pieces; j++)
                        if (roots[j] != null) ReleaseFragment(roots[j]);
                ReleasePendingObjectPages(pending, false);
            }
        }
    }

    private static void ReleaseFragment(VmArea area)
    {
        area.VmMapping?.Release();
        area.VmAnonVma?.Release();
        area.FileMapping?.Release();
    }
}
#endif
