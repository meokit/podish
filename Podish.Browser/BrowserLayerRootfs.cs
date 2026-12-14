using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Runtime.Versioning;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using Podish.Core;

namespace Podish.Browser;

[SupportedOSPlatform("browser")]
internal static class BrowserLayerRootfs
{
    private const int MinimumReadAheadBytes = 128 * 1024;

    public static Func<KernelRuntime, SuperBlock> CreateRootFileSystemFactory(string imageJsonUrl, int timeoutMs = -1, bool readOnlyRoot = false, bool androidBootStorage = false, int? androidHwTimeoutMultiplier = null, bool requireSoftwareHwc = false, bool hostNavigation = false, Func<OverlayCheckpoint?>? checkpoint = null, Action<OverlayCheckpointRestore>? restored = null, bool requireAarch64 = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imageJsonUrl);

        var imageUri = new Uri(imageJsonUrl, UriKind.Absolute);
        var storedImage = ReadJson(imageUri.ToString(), PodishJsonContext.Default.OciStoredImage, timeoutMs)
                          ?? throw new InvalidOperationException($"Failed to parse stored image metadata from '{imageJsonUrl}'.");
        if (requireAarch64 && !string.Equals(storedImage.Architecture, "arm64", StringComparison.Ordinal))
            throw new NotSupportedException("Browser checkpoints require an AArch64 image.");
        if (storedImage.Layers.Count == 0)
            throw new InvalidOperationException($"Stored image '{imageJsonUrl}' has no layers.");

        var digestToBlobUrl = new Dictionary<string, string>(StringComparer.Ordinal);
        var layerEntries = new List<IReadOnlyList<LayerIndexEntry>>(storedImage.Layers.Count);
        foreach (var layer in storedImage.Layers)
        {
            var indexUrl = new Uri(imageUri, layer.IndexPath).ToString();
            var blobUrl = new Uri(imageUri, layer.BlobPath).ToString();
            var entries = ReadJson(indexUrl, PodishJsonContext.Default.ListLayerIndexEntry, timeoutMs)
                          ?? throw new InvalidOperationException($"Failed to parse layer index '{indexUrl}'.");
            layerEntries.Add(entries);
            digestToBlobUrl[layer.Digest] = blobUrl;
        }

        var mergedIndex = OciLayerIndexMerger.Merge(layerEntries);
        // Fail before /init when the profile asks for the software compositor but the
        // image cannot provide it; see AndroidSoftwareDisplay for the exact paths.
        if (requireSoftwareHwc)
            AndroidSoftwareDisplay.RequireHwc([.. mergedIndex.Entries.Values], storedImage.Architecture, imageJsonUrl);
        if (androidBootStorage)
            AndroidBootStorage.PrepareIndex(mergedIndex);
        var contentProvider = new BrowserHttpLayerContentProvider(digestToBlobUrl, timeoutMs);
        if (androidHwTimeoutMultiplier is int multiplier)
            AndroidBootProperties.ApplyTimeoutMultiplier(mergedIndex, contentProvider, multiplier, hostNavigation);
        return runtime =>
        {
            var devices = runtime.DeviceNumbers;
            var memory = runtime.MemoryContext;
            var lowerType = FileSystemRegistry.Get("layerfs")!;
            var lowerSuper = lowerType.CreateFileSystem(devices, memory).ReadSuper(
                lowerType,
                0,
                imageJsonUrl,
                new LayerMountOptions
                {
                    Index = mergedIndex,
                    ContentProvider = contentProvider,
                    MinimumReadAheadBytes = MinimumReadAheadBytes
                });

            if (readOnlyRoot)
                return lowerSuper;

            if (checkpoint?.Invoke() is { } savedOverlay)
            {
                var result = savedOverlay.Restore([(LayerSuperBlock)lowerSuper], FileSystemRegistry.Get("overlay")!,
                    FileSystemRegistry.Get("tmpfs")!, devices, memory);
                restored?.Invoke(result);
                return result.SuperBlock;
            }

            var upperType = FileSystemRegistry.Get("tmpfs")!;
            var upperSuper = upperType.CreateFileSystem(devices, memory)
                .ReadSuper(upperType, 0, "browser-upper-tmpfs", null);

            var overlayType = FileSystemRegistry.Get("overlay")!;
            return overlayType.CreateFileSystem(devices, memory).ReadSuper(
                overlayType,
                0,
                "browser-overlay-rootfs",
                new OverlayMountOptions
                {
                    Lower = lowerSuper,
                    Upper = upperSuper,
                    LowerRoots = [lowerSuper.Root!],
                    UpperRoot = upperSuper.Root
                });
        };
    }

    private static T? ReadJson<T>(string url, JsonTypeInfo<T> jsonTypeInfo, int timeoutMs)
    {
        var payload = BrowserHttpRpc.ReadAllBytes(url, timeoutMs);
        var jsonPayload = NormalizeJsonPayload(payload);
        BrowserExports.EmitDiagnosticLog(LogLevel.Information,
            $"[layer-rootfs] json-read url={url} rawLength={payload.Length} normalizedLength={jsonPayload.Length} rawTail={DescribeTailBytes(payload)} normalizedTail={DescribeTailBytes(jsonPayload)}");
        return JsonSerializer.Deserialize(jsonPayload, jsonTypeInfo);
    }

    private static ReadOnlySpan<byte> NormalizeJsonPayload(byte[] payload)
    {
        var start = 0;
        var end = payload.Length;

        if (payload.Length >= 3 && payload[0] == 0xEF && payload[1] == 0xBB && payload[2] == 0xBF)
            start = 3;

        while (start < end && IsIgnorableJsonBoundaryByte(payload[start]))
            start++;

        while (end > start && IsIgnorableJsonBoundaryByte(payload[end - 1]))
            end--;

        return payload.AsSpan(start, end - start);
    }

    private static bool IsIgnorableJsonBoundaryByte(byte value)
    {
        return value == 0 || value == (byte)' ' || value == (byte)'\t' || value == (byte)'\r' ||
               value == (byte)'\n';
    }

    private static string DescribeTailBytes(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
            return "<empty>";

        const int maxTailBytes = 16;
        var start = Math.Max(0, payload.Length - maxTailBytes);
        return Convert.ToHexString(payload[start..]);
    }

    private sealed class BrowserHttpLayerContentProvider(
        IReadOnlyDictionary<string, string> digestToBlobUrl,
        int timeoutMs) : IAsyncLayerContentProvider
    {
        private readonly Lock _sync = new();
        private readonly NativeLayerCache _cache = new();
        // Rust maps immutable ranges to tickets and counts readers. Managed
        // roots only keep the live browser transports and their buffers alive.
        private readonly Dictionary<long, BrowserHttpRpc.RangeRequest> _requests = [];

        public bool TryRead(LayerIndexEntry entry, long offset, Span<byte> buffer, out int bytesRead)
        {
            bytesRead = 0;
            var count = GetReadLength(entry, offset, buffer.Length);
            if (count <= 0) return count == 0;
            if (TryReadInline(entry, offset, buffer[..count], out bytesRead)) return true;
            if (!TryGetReadWindow(entry, offset, count, out var start, out var length, out var skip, out var url))
                return false;

            var cached = _cache.Read(entry.BlobDigest, start, length, skip, buffer[..count]);
            if (cached >= 0)
            {
                bytesRead = cached;
                return true;
            }
            if (cached != -(int)Errno.EAGAIN) return false;

            var window = new byte[length];
            if (!BrowserHttpRpc.TryReadRange(url, start, window, out var received, timeoutMs)) return false;
            _cache.Store(entry.BlobDigest, start, length, window.AsSpan(0, received));
            bytesRead = CopyWindow(window.AsSpan(0, received), skip, buffer[..count]);
            return true;
        }

        public async ValueTask<int> ReadAsync(LayerIndexEntry entry, long offset, Memory<byte> buffer, FiberTask task,
            bool noWait)
        {
            var count = GetReadLength(entry, offset, buffer.Length);
            if (count <= 0) return count;
            if (TryReadInline(entry, offset, buffer.Span[..count], out var bytesRead)) return bytesRead;
            if (!TryGetReadWindow(entry, offset, count, out var start, out var length, out var skip, out var url))
                return -(int)Errno.EIO;

            var started = Environment.TickCount64;
            long ticket;
            while (true)
            {
                lock (_sync)
                {
                    var cached = _cache.Read(entry.BlobDigest, start, length, skip, buffer.Span[..count]);
                    if (cached != -(int)Errno.EAGAIN || noWait) return cached;
                    ticket = _cache.Join(entry.BlobDigest, start, length);
                    if (ticket > 0) break;
                    if (ticket != -(int)Errno.EAGAIN) return -(int)Errno.EIO;
                }
                // All ticket slots are live. Wait without allocating a buffer.
                var wait = BrowserHttpRpc.ComputeRemainingTimeout(started, timeoutMs);
                if (wait == 0) return -(int)Errno.EIO;
                var reason = await new BrowserSchedulerHostBridge.HostIoWait(task, wait);
                if (reason == WakeReason.Signal) return -(int)Errno.ERESTARTSYS;
                if (reason == WakeReason.Timer) return -(int)Errno.EIO;
            }

            var reader = new Reader(this, ticket);
            using var registration = BrowserSchedulerHostBridge.TrackHostIoRequest(task, reader);
            while (true)
            {
                var remaining = -1;
                lock (_sync)
                {
                    if (reader.Released) return -(int)Errno.ERESTARTSYS;
                    if (!_requests.TryGetValue(ticket, out var request))
                        _requests.Add(ticket, request = new BrowserHttpRpc.RangeRequest(url, start, length, timeoutMs));
                    if (request.Result == null && request.Poll(out remaining))
                    {
                        var accepted = request.Result < 0
                            ? _cache.Fail(ticket)
                            : _cache.Complete(ticket, request.Data);
                        if (!accepted) return -(int)Errno.EIO;
                        // A submission failure can have no stream and hence no close IRQ.
                        BrowserExports.SignalInterrupt(BrowserSabInterop.IrqHttpRpc);
                    }
                    // Keep the terminal reply until the last subscriber leaves.
                    // Another request may already have evicted or retried this key.
                    if (request.Result is int result)
                        return result < 0 ? -(int)Errno.EIO : CopyWindow(request.Data, skip, buffer.Span[..count]);
                }
                var reason = await new BrowserSchedulerHostBridge.HostIoWait(task, remaining);
                if (reason == WakeReason.Signal) return -(int)Errno.ERESTARTSYS;
            }
        }

        private sealed class Reader(BrowserHttpLayerContentProvider owner, long ticket) : IDisposable
        {
            public bool Released { get; private set; }

            public void Dispose()
            {
                lock (owner._sync)
                {
                    if (Released) return;
                    Released = true;
                    if (!owner._cache.Leave(ticket)) return;
                    if (owner._requests.Remove(ticket, out var request)) request.Dispose();
                    BrowserExports.SignalInterrupt(BrowserSabInterop.IrqHttpRpc);
                }
            }
        }

        private static int GetReadLength(LayerIndexEntry entry, long offset, int bufferLength)
        {
            if (offset < 0) return -(int)Errno.EINVAL;
            if (entry.Type != InodeType.File || (ulong)offset >= entry.Size) return 0;
            return (int)Math.Min((ulong)bufferLength, entry.Size - (ulong)offset);
        }

        private static bool TryReadInline(LayerIndexEntry entry, long offset, Span<byte> buffer, out int bytesRead)
        {
            bytesRead = 0;
            if (entry.DataOffset >= 0 && !string.IsNullOrWhiteSpace(entry.BlobDigest)) return false;
            if (entry.InlineData is not { } data) return false;
            if (offset < data.Length)
            {
                bytesRead = Math.Min(buffer.Length, data.Length - (int)offset);
                data.AsSpan((int)offset, bytesRead).CopyTo(buffer);
            }
            return true;
        }

        private bool TryGetReadWindow(LayerIndexEntry entry, long offset, int count,
            out long start, out int length, out int skip, out string url)
        {
            url = string.Empty;
            if (_cache.Plan(entry.DataOffset, offset, count, out start, out length, out skip) != 0 ||
                string.IsNullOrWhiteSpace(entry.BlobDigest) ||
                !digestToBlobUrl.TryGetValue(entry.BlobDigest, out var blobUrl))
                return false;
            url = blobUrl;
            return true;
        }

        private static int CopyWindow(ReadOnlySpan<byte> window, int skip, Span<byte> buffer)
        {
            var available = Math.Clamp(window.Length - skip, 0, buffer.Length);
            if (available > 0) window.Slice(skip, available).CopyTo(buffer);
            return available;
        }
    }
}
