using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed unsafe class NativeOverlayCopy : SafeHandleZeroOrMinusOneIsInvalid
{
    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Source(Dentry lower, Dentry entry)
    {
        private readonly long _lower = lower.Id;
        private readonly long _parent = entry.Parent?.Id ?? 0;
        private readonly long _entry = entry.Id;
        private readonly long _version = (lower.Inode as MappingBackedInode)?.MappingReadVersion ?? 0;
        private readonly ulong _size = lower.Inode!.Size;
    }

    internal enum Action { Reuse = 1, Mkdir, Symlink, Mknod, Create }

    internal NativeOverlayCopy(Source source) : base(true) => SetHandle(fk_overlay_copy_new(in source));

    protected override bool ReleaseHandle()
    {
        fk_overlay_copy_free(handle);
        return true;
    }

    internal int Next(out long offset) => fk_overlay_copy_next(this, out offset);

    internal int Append(ReadOnlySpan<byte> buffer, int received)
    {
        if (received > buffer.Length) return -(int)Fiberish.Native.Errno.EIO;
        fixed (byte* p = buffer)
            return fk_overlay_copy_append(this, p, received);
    }

    internal int Seal(Source source, bool attached, bool promoted) =>
        fk_overlay_copy_seal(this, in source, attached ? 1 : 0, promoted ? 1 : 0);

    internal int Take(Span<byte> buffer, out long offset)
    {
        fixed (byte* p = buffer)
            return fk_overlay_copy_take(this, p, buffer.Length, out offset);
    }

    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_overlay_copy_new(in Source source);
    [DllImport(Lib)] private static extern void fk_overlay_copy_free(nint copy);
    [DllImport(Lib)] private static extern int fk_overlay_copy_next(NativeOverlayCopy copy, out long offset);
    [DllImport(Lib)] private static extern int fk_overlay_copy_append(NativeOverlayCopy copy, byte* bytes, int count);
    [DllImport(Lib)] private static extern int fk_overlay_copy_seal(NativeOverlayCopy copy, in Source source,
        int attached, int promoted);
    [DllImport(Lib)] private static extern int fk_overlay_copy_take(NativeOverlayCopy copy, byte* bytes, int capacity,
        out long offset);
    [DllImport(Lib, EntryPoint = "fk_overlay_copy_action")]
    internal static extern Action Plan(InodeType type, InodeType existing, int staged);
    [DllImport(Lib, EntryPoint = "fk_overlay_copy_written")]
    internal static extern int Written(int expected, int result);
}
