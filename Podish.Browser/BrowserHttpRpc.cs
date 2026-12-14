using System.Buffers;
using System.Text;
using System.Runtime.Versioning;
using Fiberish.Core;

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

    // Each outstanding range has one stream. Any subscribed task can advance
    // it on the scheduler owner, even after the original reader has exited.
    internal sealed class RangeRequest(string url, long start, int length, int timeoutMs) : IDisposable
    {
        private long _started = Environment.TickCount64;
        private int _requestId;
        private int _received;
        private MemoryHandle _pin;
        private byte[] _buffer = [];
        public ReadOnlySpan<byte> Data => _buffer.AsSpan(0, _received);
        public int? Result { get; private set; }

        public unsafe bool Poll(out int remaining)
        {
            remaining = 0;
            if (Result.HasValue) return true;
            if (_requestId == 0)
            {
                var id = BeginStreamGet(url, start, length, timeoutMs, asynchronous: true);
                if (id == BrowserSabInterop.HttpRpcResultNoFreeSlot) return Pending(out remaining);
                if (id <= 0) return Finish(id == 0 ? BrowserSabInterop.HttpRpcResultNetworkError : id);

                // Only lend a private transport buffer to the page. No guest
                // pointer or individual reader's Memory survives suspension.
                try
                {
                    _buffer = new byte[length];
                    _pin = _buffer.AsMemory().Pin();
                    _requestId = id;
                }
                catch
                {
                    CloseRequest(id);
                    throw;
                }
                _started = Environment.TickCount64;
            }

            while (_received < length)
            {
                var chunk = BrowserSabInterop.HttpRpcTryReadStreamChunk(_requestId, (nint)_pin.Pointer + _received,
                    length - _received);
                if (chunk == BrowserSabInterop.HttpRpcResultPending) return Pending(out remaining);
                if (chunk < 0) return Finish(chunk);
                if (chunk == 0) break;
                if (chunk > length - _received) return Finish(BrowserSabInterop.HttpRpcResultInvalidRequest);
                _received += chunk;
                _started = Environment.TickCount64;
            }
            return Finish(_received);
        }

        private bool Pending(out int remaining)
        {
            remaining = ComputeRemainingTimeout(_started, timeoutMs);
            return remaining == 0 && Finish(BrowserSabInterop.HttpRpcResultTimeout);
        }

        private bool Finish(int result)
        {
            Result = result;
            Dispose();
            return true;
        }

        public void Dispose()
        {
            var id = Interlocked.Exchange(ref _requestId, 0);
            if (id <= 0) return;
            // Fence any write already claimed by the page before unpinning.
            CloseRequest(id);
            _pin.Dispose();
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

    internal static int ComputeRemainingTimeout(long startedAt, int timeoutMs)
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
