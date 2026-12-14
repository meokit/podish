#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativeCoherence : SafeHandleZeroOrMinusOneIsInvalid
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Range { internal ulong Start, Length; }
    internal static int WriterAction(TbCohWriterPolicy policy, nuint identity) => fk_coherence_writer_action((int)policy.Kind, policy.ExecIdentity, identity);
    internal static int SyncWpAction(bool hasVma, bool writable, bool mapped) => fk_coherence_sync_wp(hasVma ? 1 : 0, writable ? 1 : 0, mapped ? 1 : 0);
    internal static bool NeedsWx(MapFlags flags, Protection perms) => fk_coherence_needs_wx((uint)flags, (uint)perms) != 0;
    internal static bool RolesChanged(MapFlags flags, Protection oldPerms, Protection newPerms) => fk_coherence_roles_changed((uint)flags, (uint)oldPerms, (uint)newPerms) != 0;
    internal NativeCoherence() : base(true) => SetHandle(fk_coherence_new());
    internal long Sequence => fk_coherence_sequence(this);
    internal ulong WriteProtectSequence => fk_coherence_wp_sequence(this);
    internal long Bump() => fk_coherence_bump(this);
    internal void Record(long sequence, ulong start, ulong length) => fk_coherence_record(this, sequence, start, length);
    internal void Prune(long sequence) => fk_coherence_prune(this, sequence);
    internal bool Protected(ulong page) => fk_coherence_wp(this, page, 0) != 0;
    internal bool Mark(ulong page) => fk_coherence_wp(this, page, 1) != 0;
    internal bool Unmark(ulong page) => fk_coherence_wp(this, page, 2) != 0;
    internal bool ClearProtected(ulong start, ulong end) => fk_coherence_wp_clear(this, start, end) != 0;
    internal void AddRemap(ulong start, ulong length) => fk_coherence_remap_add(this, start, length);
    internal void ClearRemaps() => fk_coherence_remap_clear(this);
    internal bool TakeRemap(ulong page, out VMAManager.NativeRange range)
    {
        var found = fk_coherence_remap_take(this, page, out var value) != 0;
        range = found ? new(value.Start, value.Length) : default;
        return found;
    }
    internal unsafe bool HasRemaps => fk_coherence_remap_snapshot(this, null, 0) != 0;
    internal unsafe ulong[] ProtectedPages()
    {
        var capacity = checked((int)fk_coherence_wp_snapshot(this, null, 0));
        if (capacity == 0) return Array.Empty<ulong>();
        while (true)
        {
            var pages = new ulong[capacity];
            nuint count;
            fixed (ulong* p = pages) count = fk_coherence_wp_snapshot(this, p, (nuint)capacity);
            if (count > (nuint)capacity) { capacity = checked((int)count); continue; }
            if ((int)count != capacity) Array.Resize(ref pages, (int)count);
            return pages;
        }
    }
    internal unsafe VMAManager.NativeRange[] Remaps()
    {
        var capacity = checked((int)fk_coherence_remap_snapshot(this, null, 0));
        if (capacity == 0) return Array.Empty<VMAManager.NativeRange>();
        while (true)
        {
            var ranges = new Range[capacity];
            nuint count;
            fixed (Range* p = ranges) count = fk_coherence_remap_snapshot(this, p, (nuint)capacity);
            if (count > (nuint)capacity) { capacity = checked((int)count); continue; }
            var result = new VMAManager.NativeRange[(int)count];
            for (var i = 0; i < result.Length; i++) result[i] = new(ranges[i].Start, ranges[i].Length);
            return result;
        }
    }
    internal unsafe long Collect(long seen, List<VMAManager.NativeRange> output)
    {
        output.Clear();
        var capacity = checked((int)fk_coherence_collect(this, seen, null, 0, out var current));
        if (capacity == 0) return current;
        while (true)
        {
            var ranges = new Range[capacity];
            nuint count; long sequence;
            fixed (Range* p = ranges) count = fk_coherence_collect(this, seen, p, (nuint)capacity, out sequence);
            if (count > (nuint)capacity) { capacity = checked((int)count); continue; }
            for (var i = 0; i < (int)count; i++) output.Add(new(ranges[i].Start, ranges[i].Length));
            return sequence;
        }
    }
    protected override bool ReleaseHandle() { fk_coherence_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern int fk_coherence_writer_action(int policy, nuint execIdentity, nuint writerIdentity);
    [DllImport(NativeKernel.Library)] private static extern int fk_coherence_sync_wp(int hasVma, int writable, int mapped);
    [DllImport(NativeKernel.Library)] private static extern int fk_coherence_needs_wx(uint flags, uint perms);
    [DllImport(NativeKernel.Library)] private static extern int fk_coherence_roles_changed(uint flags, uint oldPerms, uint newPerms);
    [DllImport(NativeKernel.Library)] private static extern nint fk_coherence_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_coherence_drop(nint c);
    [DllImport(NativeKernel.Library)] private static extern ulong fk_coherence_wp_sequence(NativeCoherence c);
    [DllImport(NativeKernel.Library)] private static extern long fk_coherence_sequence(NativeCoherence c);
    [DllImport(NativeKernel.Library)] private static extern long fk_coherence_bump(NativeCoherence c);
    [DllImport(NativeKernel.Library)] private static extern void fk_coherence_record(NativeCoherence c, long seq, ulong start, ulong length);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_coherence_collect(NativeCoherence c, long seen, Range* ranges, nuint capacity, out long current);
    [DllImport(NativeKernel.Library)] private static extern void fk_coherence_prune(NativeCoherence c, long min);
    [DllImport(NativeKernel.Library)] private static extern int fk_coherence_wp(NativeCoherence c, ulong page, int op);
    [DllImport(NativeKernel.Library)] private static extern int fk_coherence_wp_clear(NativeCoherence c, ulong start, ulong end);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_coherence_wp_snapshot(NativeCoherence c, ulong* output, nuint capacity);
    [DllImport(NativeKernel.Library)] private static extern void fk_coherence_remap_add(NativeCoherence c, ulong start, ulong length);
    [DllImport(NativeKernel.Library)] private static extern int fk_coherence_remap_take(NativeCoherence c, ulong page, out Range output);
    [DllImport(NativeKernel.Library)] private static extern unsafe nuint fk_coherence_remap_snapshot(NativeCoherence c, Range* output, nuint capacity);
    [DllImport(NativeKernel.Library)] private static extern void fk_coherence_remap_clear(NativeCoherence c);
}
#endif
