#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Syscalls;

internal sealed class NativePathParts : SafeHandleZeroOrMinusOneIsInvalid
{
    internal const LookupFlags OpenCreate = (LookupFlags)(1 << 13);
    internal enum Entry : uint { Walk, LastComponent, MiddleComponent, DotDot, Link, ForceLink }
    internal enum Action
    {
        Done, Dot, BeginUp, CrossUp, Parent, Stay, Refresh, Directory, Search, SaveName,
        Cached, Revalidate, Evict, Lookup, Cache, Mount, CrossDown, Inspect, Accept, AcceptLast,
        Magic, ReadLink, Finish, RefreshFinal, CheckFinal, Missing = 26
    }

    internal unsafe NativePathParts(ReadOnlySpan<byte> bytes, in NameDataState nd, Entry entry) : base(true)
    {
        fixed (byte* ptr = bytes)
            SetHandle(fk_path_start(ptr, (nuint)bytes.Length, entry == Entry.Walk ? (nuint)nd.PathPosition : 0,
                (uint)nd.Flags, (uint)nd.Depth, (uint)nd.TotalLinkCount, entry));
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Step
    {
        private readonly nint _bytes;
        private readonly nuint _length;
        internal readonly nuint Position;
        internal readonly int Depth, Links;
        // A frame retains its bytes until the next step. The caller holds the
        // SafeHandle in a using scope and copies names before publishing them.
        internal unsafe ReadOnlySpan<byte> Name => new((void*)_bytes, checked((int)_length));
    }

    internal static unsafe int Validate(byte[] bytes, int length)
    {
        fixed (byte* ptr = bytes.AsSpan(0, length)) return fk_path_validate(ptr, (nuint)length);
    }
    internal static unsafe int Split(byte[] bytes, int length, out int slash, out int end)
    {
        fixed (byte* ptr = bytes.AsSpan(0, length)) return fk_path_split(ptr, (nuint)length, out slash, out end);
    }
    internal unsafe int Push(byte[]? bytes)
    {
        fixed (byte* ptr = bytes) return fk_path_push_link(this, ptr, (nuint)(bytes?.Length ?? 0));
    }
    internal Action Next(int reply, out Step step) => fk_path_step(this, reply, out step);
    protected override bool ReleaseHandle() { fk_path_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern unsafe int fk_path_validate(byte* bytes, nuint length);
    [DllImport(Lib)] private static extern unsafe int fk_path_split(byte* bytes, nuint length, out int slash, out int end);
    [DllImport(Lib)] private static extern unsafe nint fk_path_start(byte* bytes, nuint length, nuint pos,
        uint flags, uint depth, uint links, Entry entry);
    [DllImport(Lib)] private static extern unsafe int fk_path_push_link(NativePathParts walk, byte* bytes, nuint length);
    [DllImport(Lib)] private static extern Action fk_path_step(NativePathParts walk, int reply, out Step step);
    [DllImport(Lib)] private static extern void fk_path_drop(nint walk);
}
#endif
