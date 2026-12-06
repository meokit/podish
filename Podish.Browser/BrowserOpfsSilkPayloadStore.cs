using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Fiberish.Memory;
using Fiberish.SilkFS;
using Fiberish.VFS;

namespace Podish.Browser;

/// <summary>Owns the worker's exclusive OPFS directory lease.</summary>
[SupportedOSPlatform("browser")]
internal sealed partial class BrowserOpfsVolume(int token) : IDisposable
{
    private bool _closed;

    public SilkSuperBlock Open(DeviceNumberManager devices, MemoryRuntimeContext memory, long quota = 0)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        var rc = RegisterVfs();
        if (rc != 0) throw new IOException($"Could not register OPFS SQLite VFS: {rc}.");
        var options = new SilkFsOptions
        {
            RootPath = $"/podish-opfs/{token.ToString(CultureInfo.InvariantCulture)}",
            MetadataVfs = "podish-opfs",
            PayloadStore = new BrowserOpfsSilkPayloadStore(token),
            InlineThresholdBytes = 4096,
            PageCacheMode = SilkFsPageCacheMode.Software,
            QuotaBytes = quota
        };
        var fs = new SilkFileSystem(devices, memory);
        return (SilkSuperBlock)fs.ReadSuper(new FileSystemType { Name = "silkfs" }, 0, options.RootPath, options);
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        BrowserOpfsInterop.Close(token);
    }

    [DllImport("sqlite3", EntryPoint = "podish_sqlite_register_opfs")]
    private static extern int RegisterVfs();
}

/// <summary>Inode-addressed external payloads. Physical handles are pooled by the OPFS I/O worker.</summary>
[SupportedOSPlatform("browser")]
internal sealed partial class BrowserOpfsSilkPayloadStore(int token) : ISilkPayloadStore
{
    private static string Name(long ino) => ino.ToString(CultureInfo.InvariantCulture);

    public ISilkOpenHandle Open(long ino, FileMode mode, FileAccess access)
    {
        var name = Name(ino);
        BrowserOpfsInterop.Check(OpenPayload(token, name, (int)mode), "open");
        return new OpenHandle(token, name, access);
    }

    public bool Exists(long ino) => BrowserOpfsInterop.Check(ExistsPayload(token, Name(ino)), "exists") != 0;
    public void Delete(long ino) => BrowserOpfsInterop.Check(DeletePayload(token, Name(ino)), "delete");

    private sealed class OpenHandle(int token, string name, FileAccess access) : ISilkOpenHandle
    {
        private bool _disposed;
        public bool CanRead => (access & FileAccess.Read) != 0;
        public bool CanWrite => (access & FileAccess.Write) != 0;
        public long Length
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return BrowserOpfsInterop.CheckLength(PayloadLength(token, name));
            }
        }

        public unsafe int Read(Span<byte> buffer, long offset)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!CanRead) throw new UnauthorizedAccessException();
            if (buffer.IsEmpty) return 0;
            fixed (byte* pointer = buffer)
                return BrowserOpfsInterop.Check(ReadPayload(token, name, offset, (nint)pointer, buffer.Length), "read");
        }

        public unsafe void Write(ReadOnlySpan<byte> buffer, long offset)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!CanWrite) throw new UnauthorizedAccessException();
            while (!buffer.IsEmpty)
            {
                int n;
                fixed (byte* pointer = buffer)
                    n = BrowserOpfsInterop.Check(WritePayload(token, name, offset, (nint)pointer, buffer.Length), "write");
                if (n <= 0 || n > buffer.Length) throw new IOException("Short OPFS payload write.");
                offset += n;
                buffer = buffer[n..];
            }
        }

        public void SetLength(long length)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!CanWrite) throw new UnauthorizedAccessException();
            BrowserOpfsInterop.Check(TruncatePayload(token, name, length), "truncate");
        }

        public void Flush()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            BrowserOpfsInterop.Check(FlushPayload(token, name), "flush");
        }

        // The descriptor is no longer usable; the bounded LRU retains physical
        // handles for subsequent opens and flushes/closes them on eviction.
        public void Dispose() => _disposed = true;
    }

    [JSImport("payloadOpen", "podish-data-volume")]
    private static partial int OpenPayload(int token, string name, int mode);
    [JSImport("payloadExists", "podish-data-volume")]
    private static partial int ExistsPayload(int token, string name);
    [JSImport("payloadDelete", "podish-data-volume")]
    private static partial int DeletePayload(int token, string name);
    [JSImport("payloadLength", "podish-data-volume")]
    private static partial double PayloadLength(int token, string name);
    [JSImport("payloadTruncate", "podish-data-volume")]
    private static partial int TruncatePayload(int token, string name, double length);
    [JSImport("payloadFlush", "podish-data-volume")]
    private static partial int FlushPayload(int token, string name);
    [JSImport("payloadRead", "podish-data-volume")]
    private static unsafe partial int ReadPayload(int token, string name, double offset, nint pointer, int length);
    [JSImport("payloadWrite", "podish-data-volume")]
    private static unsafe partial int WritePayload(int token, string name, double offset, nint pointer, int length);
}

[SupportedOSPlatform("browser")]
internal static partial class BrowserOpfsInterop
{
    public static int Check(int rc, string operation)
    {
        if (rc == -2) throw new FileNotFoundException($"OPFS {operation}: file not found.");
        if (rc < 0) throw new IOException($"OPFS {operation} failed: errno {-rc}.");
        return rc;
    }

    public static long CheckLength(double value)
    {
        if (value < 0) Check((int)value, "stat");
        return checked((long)value);
    }

    [JSImport("dataVolumeClose", "podish-data-volume")]
    public static partial void Close(int token);
}
