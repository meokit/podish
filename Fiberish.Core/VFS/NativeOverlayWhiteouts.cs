using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

// All instance calls (including both halves of a snapshot) run under the
// overlay namespace gate. The handle owns only native names and inode keys.
internal sealed unsafe class NativeOverlayWhiteouts : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeOverlayWhiteouts() : base(true) => SetHandle(fk_ovl_whiteouts_new());

    protected override bool ReleaseHandle()
    {
        fk_ovl_whiteouts_free(handle);
        return true;
    }

    internal void Set(InodeKey key, ReadOnlySpan<byte> name, bool add)
    {
        fixed (byte* p = name)
            if (fk_ovl_whiteout_set(this, key.Dev, key.Ino, p, (nuint)name.Length, add ? 1 : 0) != 0)
                throw new ArgumentException("Invalid whiteout component.", nameof(name));
    }

    internal void MarkOpaque(InodeKey key) => fk_ovl_mark_opaque(this, key.Dev, key.Ino);

    internal void ForgetDirectory(InodeKey key) => fk_ovl_forget_dir(this, key.Dev, key.Ino);

    [Flags]
    internal enum Visibility { Hidden = 1, Opaque = 2 }

    internal Visibility Resolve(InodeKey key, ReadOnlySpan<byte> name, bool encodedWhiteout, bool encodedOpaque)
    {
        fixed (byte* p = name)
            return (Visibility)fk_ovl_visibility(this, key.Dev, key.Ino, p, (nuint)name.Length,
                encodedWhiteout ? 1 : 0, encodedOpaque ? 1 : 0);
    }

    internal IReadOnlyCollection<FsName> Names(InodeKey key)
    {
        var size = checked((int)fk_ovl_whiteout_names(this, key.Dev, key.Ino, null, 0));
        if (size == 0) return [];
        var bytes = new byte[size];
        fixed (byte* p = bytes)
            if (fk_ovl_whiteout_names(this, key.Dev, key.Ino, p, (nuint)size) != (nuint)size)
                throw new InvalidOperationException("Overlay whiteout snapshot changed.");

        var names = new List<FsName>();
        ReadOnlySpan<byte> remaining = bytes;
        while (!remaining.IsEmpty)
        {
            var len = remaining.IndexOf((byte)0);
            names.Add(FsName.FromBytes(remaining[..len]));
            remaining = remaining[(len + 1)..];
        }
        return names;
    }

    internal void AssertCovered(HashSet<InodeKey> seen)
    {
        var count = checked((int)fk_ovl_whiteout_dirs(this, null, 0));
        if (count == 0) return;
        var pairs = new ulong[checked(count * 2)];
        fixed (ulong* p = pairs)
            if (fk_ovl_whiteout_dirs(this, p, (nuint)count) != (nuint)count)
                throw new InvalidOperationException("Overlay directory snapshot changed.");
        for (var i = 0; i < pairs.Length; i += 2)
            if (!seen.Contains(new InodeKey((uint)pairs[i], pairs[i + 1])))
                throw new NotSupportedException("Overlay has unreachable logical whiteout or opaque state.");
    }

    // A positive result gives the target offset inside a prefixed name.
    internal const int OpaqueMarker = -1;
    internal const int DeviceMarker = -3;

    internal static int Marker(ReadOnlySpan<byte> name, Inode? inode = null)
    {
        var type = inode?.Type ?? InodeType.Unknown;
        fixed (byte* p = name)
            return fk_ovl_marker(p, (nuint)name.Length, (int)type, type == InodeType.CharDev ? inode!.Rdev : 0);
    }

    internal static int Encode(ReadOnlySpan<byte> name, Span<byte> buffer)
    {
        fixed (byte* p = name)
        fixed (byte* dest = buffer)
            return checked((int)fk_ovl_encode_marker(p, (nuint)name.Length, dest, (nuint)buffer.Length));
    }

    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_ovl_whiteouts_new();
    [DllImport(Lib)] private static extern void fk_ovl_whiteouts_free(nint state);
    [DllImport(Lib)] private static extern int fk_ovl_whiteout_set(NativeOverlayWhiteouts state, uint dev, ulong ino,
        byte* name, nuint length, int add);
    [DllImport(Lib)] private static extern void fk_ovl_mark_opaque(NativeOverlayWhiteouts state, uint dev, ulong ino);
    [DllImport(Lib)] private static extern void fk_ovl_forget_dir(NativeOverlayWhiteouts state, uint dev, ulong ino);
    [DllImport(Lib)] private static extern int fk_ovl_visibility(NativeOverlayWhiteouts state, uint dev, ulong ino,
        byte* name, nuint length, int encodedWhiteout, int encodedOpaque);
    [DllImport(Lib)] private static extern nuint fk_ovl_whiteout_names(NativeOverlayWhiteouts state, uint dev,
        ulong ino, byte* output, nuint capacity);
    [DllImport(Lib)] private static extern nuint fk_ovl_whiteout_dirs(NativeOverlayWhiteouts state,
        ulong* output, nuint capacity);
    [DllImport(Lib)] private static extern int fk_ovl_marker(byte* name, nuint length, int type, uint rdev);
    [DllImport(Lib)] private static extern nuint fk_ovl_encode_marker(byte* name, nuint length, byte* output,
        nuint capacity);
}
