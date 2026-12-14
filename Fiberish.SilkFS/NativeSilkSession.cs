using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.SilkFS;

// See Fiberish.Kernel/src/silk_db/wire.rs. Responses own their bytes and
// outlive the call, even if another request closes the session.
internal sealed unsafe class NativeSilkSession : SafeHandleZeroOrMinusOneIsInvalid
{
    private const string Library = "fiberish_netstack";

    internal enum Request
    {
        Apply, CreateInode, InodeExists, GetInode, HighWater, ListInodes, ListOrphans,
        Lookup, ListDentries, Children, HasDentries, GetInline, GetXAttr, ListXAttrs, HasWhiteout, IsOpaque
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Output
    {
        internal readonly long Number;
        private readonly byte* _data;
        private readonly nuint _length;
        internal ReadOnlySpan<byte> Bytes => new(_data, checked((int)_length));

        internal void Release()
        {
            if (_data != null) fk_silk_db_release(_data, _length);
        }

        internal Exception Error()
        {
            try { return new InvalidOperationException(Encoding.UTF8.GetString(Bytes)); }
            finally { Release(); }
        }
    }

    internal readonly ref struct Result(bool found, Output output)
    {
        internal bool Found => found;
        internal long Number => output.Number;
        internal ReadOnlySpan<byte> Bytes => output.Bytes;
        public void Dispose() => output.Release();
    }

    internal NativeSilkSession(string path, string? vfs, bool initialize) : base(true)
    {
        var filename = Encoding.UTF8.GetBytes(path);
        var driver = vfs == null ? [] : Encoding.UTF8.GetBytes(vfs);
        fixed (byte* p = filename)
        fixed (byte* v = driver)
        {
            SetHandle(fk_silk_db_open(p, (nuint)filename.Length, v, (nuint)driver.Length,
                initialize ? 1 : 0, out var error));
            if (IsInvalid) throw error.Error();
        }
    }

    internal Result Call(Request request, long argument = 0, scoped ReadOnlySpan<byte> data = default)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        fixed (byte* p = data)
        {
            var status = fk_silk_db_call(this, request, argument, p, (nuint)data.Length, out var output);
            if (status < 0) throw output.Error();
            return new Result(status != 0, output);
        }
    }

    protected override bool ReleaseHandle()
    {
        fk_silk_db_close(handle);
        return true;
    }

    [DllImport(Library)] private static extern nint fk_silk_db_open(byte* path, nuint pathLen, byte* vfs,
        nuint vfsLen, int initialize, out Output error);
    [DllImport(Library)] private static extern void fk_silk_db_close(nint session);
    [DllImport(Library)] private static extern int fk_silk_db_call(NativeSilkSession session, Request op,
        long arg, byte* data, nuint length, out Output output);
    [DllImport(Library)] private static extern void fk_silk_db_release(byte* data, nuint length);
}
