#if FIBER_NATIVE_KERNEL
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.VFS;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Syscalls;

internal static class NativeDirectory
{
    private const string Lib = NativeKernel.Library;
    internal static int Size(int nameLength, bool wide) => fk_dirent_size((nuint)nameLength, wide ? 1 : 0);
    internal static unsafe bool Pack(bool wide, ulong inode, long next, byte kind, ReadOnlySpan<byte> name, Span<byte> output)
    {
        fixed (byte* n = name) fixed (byte* o = output)
            return fk_dirent_pack(wide ? 1 : 0, inode, next, kind, n, (nuint)name.Length, o, (nuint)output.Length) == output.Length;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct FuseEntry
    {
        internal ulong Ino, Next;
        internal nuint NameOffset, NameLength;
        internal uint Kind;
        internal int RecordLength;
        internal nuint Advance;
    }
    internal static unsafe int FuseParse(byte[] data, int position, int remaining, out FuseEntry entry)
    {
        fixed (byte* ptr = data) return fk_fuse_dirent(ptr, (nuint)data.Length, (nuint)position, remaining, out entry);
    }
    [DllImport(Lib)] private static extern unsafe int fk_fuse_dirent(byte* data, nuint length, nuint position, int remaining, out FuseEntry entry);
    [DllImport(Lib)] private static extern int fk_dirent_size(nuint nameLength, int wide);
    [DllImport(Lib)] private static extern unsafe int fk_dirent_pack(int wide, ulong inode, long next, byte kind, byte* name, nuint length, byte* output, nuint capacity);
}
internal sealed class NativeNameReservations : SafeHandleZeroOrMinusOneIsInvalid
{
    private sealed class Identity { internal readonly ulong Value = unchecked((ulong)Interlocked.Increment(ref _next)); }
    private static long _next;
    private static readonly ConditionalWeakTable<MemoryRuntimeContext, NativeNameReservations> Domains = new();
    private readonly ConditionalWeakTable<object, Identity> _ids = new();
    private NativeNameReservations() : base(true) => SetHandle(fk_name_reservations_new());
    internal static unsafe IDisposable? Reserve(Dentry parent, FsName name, FiberTask? task = null)
    {
        var owner = Domains.GetValue(parent.SuperBlock.MemoryContext, static _ => new NativeNameReservations());
        var id = owner._ids.GetValue((object?)parent.Inode ?? parent, static _ => new Identity()).Value;
        var bytes = name.Bytes;
        ulong token;
        fixed (byte* ptr = bytes) token = fk_name_reserve(owner, id, ptr, (nuint)bytes.Length);
        if (token == 0) return null;
        try { return Track(task, new Reservation(owner, token)); }
        catch { fk_name_release(owner, token); throw; }
    }
    // A retired task may never resume its async method to execute a finally block.
    // Register the lease with the task scope as well as the normal using scope.
    internal static IDisposable? Track(FiberTask? task, IDisposable? reservation)
    {
        if (reservation == null || task == null) return reservation;
        if (!task.TryEnterAsyncOperation(null, out var operation) || operation == null)
        {
            reservation.Dispose();
            return null;
        }
        try
        {
            if (operation.TryAddRegistration(TaskAsyncRegistration.From(reservation)))
                return new ScopedReservation(operation, reservation);
            operation.TryCompleteWithoutScheduling();
            reservation.Dispose();
            return null;
        }
        catch
        {
            operation.TryCompleteWithoutScheduling();
            reservation.Dispose();
            throw;
        }
    }
    private sealed class ScopedReservation(TaskAsyncOperationHandle operation, IDisposable reservation) : IDisposable
    {
        private TaskAsyncOperationHandle? _operation = operation;
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _operation, null);
            if (current == null) return;
            current.TryCompleteWithoutScheduling();
            reservation.Dispose();
        }
    }
    private sealed class Reservation(NativeNameReservations owner, ulong token) : IDisposable
    {
        private NativeNameReservations? _owner = owner;
        public void Dispose() { var current = Interlocked.Exchange(ref _owner, null); if (current != null) fk_name_release(current, token); }
    }
    protected override bool ReleaseHandle() { fk_name_reservations_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_name_reservations_new();
    [DllImport(Lib)] private static extern void fk_name_reservations_drop(nint owner);
    [DllImport(Lib)] private static extern unsafe ulong fk_name_reserve(NativeNameReservations owner, ulong parent, byte* name, nuint len);
    [DllImport(Lib)] private static extern void fk_name_release(NativeNameReservations owner, ulong token);
}
internal sealed class NativeRenameExchange : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeRenameExchange() : base(true) => SetHandle(fk_exchange_new());
    internal int Next(int result) => fk_exchange_next(this, result);
    protected override bool ReleaseHandle() { fk_exchange_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_exchange_new();
    [DllImport(Lib)] private static extern void fk_exchange_drop(nint state);
    [DllImport(Lib)] private static extern int fk_exchange_next(NativeRenameExchange state, int result);
}
#endif
