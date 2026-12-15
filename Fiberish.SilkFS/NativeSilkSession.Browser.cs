#if PODISH_BROWSER_SYNC
using System.Buffers.Binary;
using System.Runtime.InteropServices.JavaScript;
using System.Text;

// Compiled only for the shared-memory browser runtime.
#pragma warning disable CA1416
namespace Fiberish.SilkFS;

internal sealed unsafe partial class NativeSilkSession
{
    private const string Module = "podish-data-volume";

    [JSImport("dbOpen", Module)] private static partial int DbOpen(string path, int initialize);
    [JSImport("dbCall", Module)]
    [return: JSMarshalAs<JSType.Array<JSType.Number>>]
    private static partial byte[] DbCall(int session, int op, [JSMarshalAs<JSType.BigInt>] long argument,
        nint pointer, int length);
    [JSImport("dbClose", Module)] private static partial void DbClose(int session);
    [JSImport("dbBegin", Module)] private static partial int DbBegin(int session, nint pointer, int length);
    [JSImport("dbPoll", Module)] private static partial int DbPoll(int session, int ticket);
    [JSImport("dbCancel", Module)] private static partial void DbCancel(int session, int ticket);

    internal readonly ref struct Result(byte[] data)
    {
        internal bool Found => BinaryPrimitives.ReadInt32LittleEndian(data) != 0;
        internal long Number => BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(4));
        internal ReadOnlySpan<byte> Bytes => data.AsSpan(12);
        public void Dispose() { }
    }

    internal NativeSilkSession(string path, string? vfs, bool initialize) : base(true)
    {
        if (vfs != "podish-opfs") throw new NotSupportedException($"Unsupported Browser metadata VFS {vfs}");
        try { SetHandle(DbOpen(path, initialize ? 1 : 0)); }
        catch (JSException ex) { throw new InvalidOperationException(ex.Message, ex); }
    }

    internal Result Call(Request request, long argument = 0, scoped ReadOnlySpan<byte> data = default)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        try
        {
            fixed (byte* p = data)
            {
                var bytes = DbCall((int)handle, (int)request, argument, (nint)p, data.Length);
                if (bytes.Length < 12) throw new InvalidOperationException("Invalid metadata reply.");
                if (BinaryPrimitives.ReadInt32LittleEndian(bytes) < 0)
                    throw new InvalidOperationException(Encoding.UTF8.GetString(bytes.AsSpan(12)));
                return new Result(bytes);
            }
        }
        catch (JSException ex) { throw new InvalidOperationException(ex.Message, ex); }
    }

    internal Ticket? TrySubmit(ReadOnlySpan<byte> data, Action wake)
    {
        // The storage worker posts the shared I/O IRQ directly.
        ObjectDisposedException.ThrowIf(IsClosed, this);
        fixed (byte* p = data)
        {
            int id = DbBegin((int)handle, (nint)p, data.Length);
            if (id == -11) return null;
            if (id <= 0) throw new InvalidOperationException("Metadata submit failed.");
            return new Ticket((int)handle, id);
        }
    }

    internal sealed class Ticket(int session, int id) : IDisposable
    {
        internal int Poll() => DbPoll(session, id);
        public void Dispose() => DbCancel(session, id);
    }

    protected override bool ReleaseHandle()
    {
        try { DbClose((int)handle); return true; }
        catch (JSException) { return false; }
    }
}
#endif
