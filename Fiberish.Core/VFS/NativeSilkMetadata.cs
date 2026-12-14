using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.SilkFS;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed unsafe class NativeSilkMetadata : SafeHandleZeroOrMinusOneIsInvalid
{
    private const string Lib = NativeKernel.Library;
    internal NativeSilkMetadata() : base(true) => SetHandle(fk_silk_metadata_new());
    protected override bool ReleaseHandle()
    {
        fk_silk_metadata_free(handle);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private record struct Row(long Ino, long Links, long Size, long Kind);
    [StructLayout(LayoutKind.Sequential)]
    private record struct Edge(long Parent, long Ino, long Length);
    [StructLayout(LayoutKind.Sequential)]
    internal struct Counts
    {
        internal long From, To, Victim;
    }

    internal (long Used, ArraySegment<long> Orphans, ArraySegment<int> Order) Plan(
        long high, List<SilkInodeRecord> records, List<SilkDentryRecord> entries)
    {
        var rows = new Row[records.Count];
        for (var i = 0; i < rows.Length; i++)
        {
            var r = records[i];
            rows[i] = new(r.Ino, r.Nlink, r.Size, (long)r.Kind);
        }
        var edges = new Edge[entries.Count];
        for (var i = 0; i < edges.Length; i++)
        {
            var e = entries[i];
            edges[i] = new(e.ParentIno, e.Ino, e.Name.Length);
        }
        var orphans = new long[rows.Length];
        var order = new int[edges.Length];
        fixed (Row* r = rows)
        fixed (Edge* e = edges)
        fixed (long* o = orphans)
        fixed (int* p = order)
        {
            var count = fk_silk_mount(this, high, r, (nuint)rows.Length, e, (nuint)edges.Length,
                o, p, out var orphanCount, out var used);
            if (count < 0) throw new InvalidDataException("Invalid SilkFS inode or directory graph.");
            return (used, new(orphans, 0, orphanCount), new(order, 0, count));
        }
    }

    internal ulong Allocate()
    {
        var ino = fk_silk_alloc_ino(this);
        return ino > 0 ? (ulong)ino : throw new IOException("SilkFS inode numbers exhausted.");
    }

    internal long DentryId(ulong parent, ReadOnlySpan<byte> name, long id = 0)
    {
        fixed (byte* p = name)
            return fk_silk_dentry(this, parent, p, (nuint)name.Length, id);
    }

    internal static Counts Detach(Inode from, Inode to, Inode? moved, Inode? victim)
    {
        var counts = new Counts { From = from.LinkCount, To = to.LinkCount, Victim = victim?.LinkCount ?? 0 };
        fk_silk_detach(ref counts, moved?.Type == InodeType.Directory ? 1 : 0,
            from != to ? 1 : 0, victim?.Type == InodeType.Directory ? 1 : 0);
        return counts;
    }

    [DllImport(Lib)] private static extern nint fk_silk_metadata_new();
    [DllImport(Lib)] private static extern void fk_silk_metadata_free(nint state);
    [DllImport(Lib)] private static extern long fk_silk_alloc_ino(NativeSilkMetadata state);
    [DllImport(Lib)] private static extern long fk_silk_dentry(NativeSilkMetadata state, ulong parent,
        byte* name, nuint len, long id);
    [DllImport(Lib)] private static extern int fk_silk_mount(NativeSilkMetadata state, long high, Row* rows,
        nuint rowCount, Edge* edges, nuint edgeCount, long* orphans, int* order, out int orphanCount, out long used);
    [DllImport(Lib)] private static extern void fk_silk_detach(ref Counts counts, int movingDir, int cross, int victimDir);
}
