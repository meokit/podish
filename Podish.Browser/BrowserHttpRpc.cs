using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Runtime.Versioning;
using Fiberish.Core;
using Fiberish.Native;
using Microsoft.Extensions.Logging;

namespace Podish.Browser;

[SupportedOSPlatform("browser")]
internal static class BrowserHttpRpc
{
    private const int StackUrlUtf8Threshold = 1024;
    private const int StreamChunkSize = BrowserSabInterop.HttpRpcChunkCapacity;

    public static unsafe int BeginStreamGet(string url, long rangeStart = -1, int rangeLength = -1, int timeoutMs = -1,
        bool asynchronous = false)
    {
        ArgumentNullException.ThrowIfNull(url);

        var rangeMode = BrowserSabInterop.HttpRpcRangeModeNone;
        var rangeStartLow = 0;
        var rangeStartHigh = 0;

        if (rangeStart >= 0)
        {
            rangeMode = rangeLength >= 0
                ? BrowserSabInterop.HttpRpcRangeModeBounded
                : BrowserSabInterop.HttpRpcRangeModeOpenEnded;
            SplitInt64(rangeStart, out rangeStartLow, out rangeStartHigh);
        }
        else if (rangeLength >= 0)
        {
            return BrowserSabInterop.HttpRpcResultInvalidRequest;
        }

        var urlByteCount = Encoding.UTF8.GetByteCount(url);
        byte[]? rented = null;

        try
        {
            var urlUtf8 = urlByteCount <= StackUrlUtf8Threshold
                ? stackalloc byte[StackUrlUtf8Threshold]
                : (rented = ArrayPool<byte>.Shared.Rent(urlByteCount));
            var written = Encoding.UTF8.GetBytes(url, urlUtf8);
            fixed (byte* urlPtr = urlUtf8)
            {
                return BrowserSabInterop.HttpRpcBeginStreamGet(
                    (nint)urlPtr,
                    written,
                    rangeMode,
                    rangeStartLow,
                    rangeStartHigh,
                    rangeLength,
                    timeoutMs,
                    asynchronous);
            }
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static byte[] ReadAllBytes(string url, int timeoutMs = -1)
    {
        var requestId = BeginStreamGet(url, timeoutMs: timeoutMs);
        if (requestId <= 0)
            throw new InvalidOperationException($"Failed to start HTTP request for '{url}': {requestId}");

        var writer = new ArrayBufferWriter<byte>();
        var scratch = ArrayPool<byte>.Shared.Rent(StreamChunkSize);
        try
        {
            while (true)
            {
                var bytesRead = WaitAndReadStreamChunk(requestId, scratch.AsSpan(0, StreamChunkSize), timeoutMs);
                if (bytesRead == 0)
                    return writer.WrittenSpan.ToArray();
                if (bytesRead < 0)
                    throw new InvalidOperationException($"HTTP read failed for '{url}': {bytesRead}");

                writer.Write(scratch.AsSpan(0, bytesRead));
            }
        }
        finally
        {
            CloseRequest(requestId);
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    public static bool TryReadRange(string url, long rangeStart, Span<byte> destination, out int bytesRead,
        int timeoutMs = -1)
    {
        bytesRead = 0;
        if (rangeStart < 0)
            return false;
        if (destination.IsEmpty)
            return true;

        var requestId = BeginStreamGet(url, rangeStart, destination.Length, timeoutMs);
        if (requestId <= 0)
            return false;

        try
        {
            while (bytesRead < destination.Length)
            {
                var chunkRead = WaitAndReadStreamChunk(requestId, destination[bytesRead..], timeoutMs);
                if (chunkRead == 0)
                    return true;
                if (chunkRead < 0)
                    return false;

                bytesRead += chunkRead;
            }

            return true;
        }
        finally
        {
            CloseRequest(requestId);
        }
    }

    public static async ValueTask<int> ReadRangeAsync(string url, long rangeStart, Memory<byte> destination,
        FiberTask task, int timeoutMs = -1)
    {
        if (destination.IsEmpty) return 0;
        var started = Environment.TickCount64;
        int requestId;
        while ((requestId = BeginStreamGet(url, rangeStart, destination.Length, timeoutMs, asynchronous: true)) ==
               BrowserSabInterop.HttpRpcResultNoFreeSlot)
        {
            var remaining = ComputeRemainingTimeout(started, timeoutMs);
            if (remaining == 0) return BrowserSabInterop.HttpRpcResultTimeout;
            var reason = await new BrowserSchedulerHostBridge.HttpRpcWait(task, remaining);
            if (reason == WakeReason.Signal) return -(int)Errno.ERESTARTSYS;
            if (reason == WakeReason.Timer) return BrowserSabInterop.HttpRpcResultTimeout;
        }
        if (requestId <= 0) return requestId == 0 ? BrowserSabInterop.HttpRpcResultNetworkError : requestId;

        var lease = new RequestLease(requestId, destination);
        using var request = BrowserSchedulerHostBridge.TrackHttpRequest(task, lease);
        var bytesRead = 0;
        while (bytesRead < destination.Length)
        {
            var startedAt = Environment.TickCount64;
            int result;
            while ((result = BrowserSabInterop.HttpRpcTryReadStreamChunk(requestId, lease.Pointer + bytesRead,
                       destination.Length - bytesRead)) ==
                   BrowserSabInterop.HttpRpcResultPending)
            {
                var remaining = ComputeRemainingTimeout(startedAt, timeoutMs);
                if (remaining == 0) return BrowserSabInterop.HttpRpcResultTimeout;
                var reason = await new BrowserSchedulerHostBridge.HttpRpcWait(task, remaining);
                if (reason == WakeReason.Signal) return -(int)Errno.ERESTARTSYS;
                if (reason == WakeReason.Timer) return BrowserSabInterop.HttpRpcResultTimeout;
            }

            if (result == 0) return bytesRead;
            if (result < 0) return result;
            bytesRead += result;
        }

        return bytesRead;
    }

    private sealed class RequestLease : IDisposable
    {
        private int _requestId;
        private MemoryHandle _pin;
        public nint Pointer { get; }

        public unsafe RequestLease(int requestId, Memory<byte> destination)
        {
            try
            {
                _pin = destination.Pin();
                Pointer = (nint)_pin.Pointer;
                _requestId = requestId;
            }
            catch
            {
                CloseRequest(requestId);
                throw;
            }
        }

        public void Dispose()
        {
            var id = Interlocked.Exchange(ref _requestId, 0);
            if (id <= 0) return;
            // Close fences a write already claimed by the page before the
            // guest can retire its file I/O buffer or return a pooled array.
            var closed = CloseRequest(id);
            _pin.Dispose();
            if (closed > 0)
                BrowserExports.SignalInterrupt(BrowserSabInterop.IrqHttpRpc);
        }
    }

    public static int GetRequestFlags(int requestId)
    {
        if (requestId <= 0)
            return BrowserSabInterop.HttpRpcResultInvalidRequest;

        return BrowserSabInterop.HttpRpcGetRequestFlags(requestId);
    }

    public static int CloseRequest(int requestId)
    {
        if (requestId <= 0)
            return BrowserSabInterop.HttpRpcResultInvalidRequest;

        return BrowserSabInterop.HttpRpcCloseRequest(requestId);
    }

    private static unsafe int WaitAndReadStreamChunk(int requestId, Span<byte> destination, int timeoutMs)
    {
        var startedAt = Environment.TickCount64;
        fixed (byte* pointer = destination)
        {
            var borrowed = true;
            try
            {
                while (true)
                {
                    var result = BrowserSabInterop.HttpRpcTryReadStreamChunk(requestId, (nint)pointer, destination.Length);
                    if (result != BrowserSabInterop.HttpRpcResultPending)
                    {
                        borrowed = false;
                        return result;
                    }

                    var remainingTimeout = ComputeRemainingTimeout(startedAt, timeoutMs);
                    if (remainingTimeout == 0)
                        return BrowserSabInterop.HttpRpcResultTimeout;

                    BrowserSchedulerHostBridge.WaitForEvent(remainingTimeout, "http-rpc");
                }
            }
            finally
            {
                // The synchronous pager can lend stack or unmanaged memory.
                // A timeout or exception revokes the loan inside the fixed scope.
                if (borrowed) CloseRequest(requestId);
            }
        }
    }

    private static int ComputeRemainingTimeout(long startedAt, int timeoutMs)
    {
        if (timeoutMs < 0)
            return -1;

        var elapsed = Environment.TickCount64 - startedAt;
        if (elapsed >= timeoutMs)
            return 0;

        return timeoutMs - (int)elapsed;
    }

    private static void SplitInt64(long value, out int low, out int high)
    {
        var bits = unchecked((ulong)value);
        low = unchecked((int)(bits & 0xFFFF_FFFF));
        high = unchecked((int)(bits >> 32));
    }
}
