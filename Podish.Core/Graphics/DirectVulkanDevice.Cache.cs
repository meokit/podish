#if PODISH_NATIVE_VULKAN
using System.Buffers;
using System.Runtime.InteropServices;
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const int MaxCacheBytes = 1024 * 1024;
    private sealed partial class Device
    {
        internal nint CreateCache, DestroyCache, GetCacheData, MergeCaches, CreateSampler, DestroySampler, RenderAreaGranularity;
    }

    private static bool InitializeCache(Session s, Device d)
    {
        d.CreateCache = DeviceProc(s, d.Handle, "vkCreatePipelineCache\0"u8);
        d.DestroyCache = DeviceProc(s, d.Handle, "vkDestroyPipelineCache\0"u8);
        d.GetCacheData = DeviceProc(s, d.Handle, "vkGetPipelineCacheData\0"u8);
        d.MergeCaches = DeviceProc(s, d.Handle, "vkMergePipelineCaches\0"u8);
        d.CreateSampler = DeviceProc(s, d.Handle, "vkCreateSampler\0"u8);
        d.DestroySampler = DeviceProc(s, d.Handle, "vkDestroySampler\0"u8);
        d.RenderAreaGranularity = DeviceProc(s, d.Handle, "vkGetRenderAreaGranularity\0"u8);
        return d.CreateCache != 0 && d.DestroyCache != 0 && d.GetCacheData != 0 && d.MergeCaches != 0 &&
            d.CreateSampler != 0 && d.DestroySampler != 0 && d.RenderAreaGranularity != 0;
    }

    private int DispatchCache(Session s, Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        var op = (DirectVulkanOperation)f[0];
        switch (op)
        {
            case DirectVulkanOperation.DestroyPipelineCache: return DestroyGraphics(d, GraphicsKind.Cache, f[2], f[3]);
            case DirectVulkanOperation.DestroySampler: return DestroyGraphics(d, GraphicsKind.Sampler, f[2], f[3]);
        }
        if (d.Lost) return DeviceLost;
        switch (op)
        {
            case DirectVulkanOperation.CreatePipelineCache:
                if (f[3] != 0 || d.Graphics.Count >= MaxGraphicsObjects) return InitializationFailed;
                Span<byte> cacheInfo = stackalloc byte[40];
                Read(task, f[2], cacheInfo);
                // Never deserialize an untrusted opaque native driver blob.
                // Empty creation, genuine export and native merge are supported.
                if (!CreateHeader(cacheInfo, 17) || U64(cacheInfo, 24) != 0) return InitializationFailed;
                InitHeader(cacheInfo, 17);
                fixed (byte* info = cacheInfo)
                    return CreateGraphicsObject(s, d, task, f[4], GraphicsKind.Cache, d.CreateCache, info);
            case DirectVulkanOperation.CreateSampler:
                if (f[3] != 0 || d.Graphics.Count >= MaxGraphicsObjects) return InitializationFailed;
                return CreateSampler(s, d, task, f[2], f[4]);
            case DirectVulkanOperation.GetPipelineCacheData:
                return GetCacheData(d, task, f[2], f[3], f[4]);
            case DirectVulkanOperation.MergePipelineCaches:
                return MergeCaches(d, task, f[2], (uint)f[3], f[4]);
            case DirectVulkanOperation.GetRenderAreaGranularity:
                if (!GetGraphics(d, f[2], GraphicsKind.RenderPass, out var pass)) return InitializationFailed;
                Span<uint> extent = stackalloc uint[2];
                extent.Clear();
                fixed (uint* pointer = extent)
                    ((delegate* unmanaged<nint, ulong, uint*, void>)d.RenderAreaGranularity)(d.Handle, pass.Handle, pointer);
                Write(task, f[3], MemoryMarshal.AsBytes(extent));
                return Success;
            default: return InitializationFailed;
        }
    }

    private int CreateSampler(Session s, Device d, FiberTask task, ulong address, ulong output)
    {
        Span<byte> b = stackalloc byte[80];
        Read(task, address, b);
        if (!CreateHeader(b, 31) ||
            U32(b, 20) > 1 || U32(b, 24) > 1 || U32(b, 28) > 1 ||
            U32(b, 32) > 3 || U32(b, 36) > 3 || U32(b, 40) > 3 ||
            F32(b, 44) != 0 || U32(b, 48) != 0 || U32(b, 56) > 1 ||
            U32(b, 60) > 7 || U32(b, 72) > 5 || U32(b, 76) != 0 ||
            !float.IsFinite(F32(b, 64)) || !float.IsFinite(F32(b, 68)) ||
            F32(b, 64) < 0 || F32(b, 68) < F32(b, 64)) return InitializationFailed;
        // Anisotropy is disabled, normalize the ignored field.
        Put32(b, 52, 0x3f800000);
        bool compare = U32(b, 56) != 0;
        bool sampleAllowed = !compare && (U32(b, 32) != 3 && U32(b, 36) != 3 && U32(b, 40) != 3 || (U32(b, 72) & 1) == 0);
        if (compare)
            sampleAllowed = U32(b, 20) == 0 && U32(b, 24) == 0 && U32(b, 28) == 0 &&
                U32(b, 32) == 2 && U32(b, 36) == 2 && U32(b, 40) == 2 && F32(b, 64) == 0 && F32(b, 68) == 0;
        fixed (byte* pointer = b)
            return CreateGraphicsObject(s, d, task, output, GraphicsKind.Sampler, d.CreateSampler, pointer, sampleAllowed: sampleAllowed, sampleCompare: compare, sampleLinear: U32(b, 20) == 1 || U32(b, 24) == 1 || U32(b, 28) == 1);
    }

    private static int GetCacheData(Device d, FiberTask task, ulong token, ulong sizeAddress, ulong output)
    {
        if (!GetGraphics(d, token, GraphicsKind.Cache, out var cache)) return InitializationFailed;
        var get = (delegate* unmanaged<nint, ulong, nuint*, void*, int>)d.GetCacheData;
        nuint size = 0;
        if (output == 0)
        {
            int rc = get(d.Handle, cache.Handle, &size, null);
            if (rc == Success) WriteToken(task, sizeAddress, size);
            return rc;
        }
        Span<byte> wire = stackalloc byte[8];
        Read(task, sizeAddress, wire);
        ulong capacity = U64(wire, 0);
        if (capacity > MaxCacheBytes) return InitializationFailed;
        size = (nuint)capacity;
        byte[] storage = ArrayPool<byte>.Shared.Rent(Math.Max((int)size, 1));
        try
        {
            // Clear before the native write, even for a partial result.
            var data = storage.AsSpan(0, Math.Max((int)size, 1));
            data.Clear();
            int rc;
            fixed (byte* pointer = data) rc = get(d.Handle, cache.Handle, &size, pointer);
            if (rc is Success or 5) // VK_INCOMPLETE
            {
                if ((ulong)size > capacity) return InitializationFailed;
                if (size != 0) Write(task, output, data[..(int)size]);
                WriteToken(task, sizeAddress, size);
            }
            return rc;
        }
        finally { ArrayPool<byte>.Shared.Return(storage, clearArray: true); }
    }

    private static int MergeCaches(Device d, FiberTask task, ulong destination, uint count, ulong sources)
    {
        if (!GetGraphics(d, destination, GraphicsKind.Cache, out var dst) || count is 0 or > MaxSyncBatch)
            return InitializationFailed;
        Span<ulong> tokens = stackalloc ulong[(int)count], handles = stackalloc ulong[(int)count];
        Read(task, sources, MemoryMarshal.AsBytes(tokens));
        for (int i = 0; i < count; i++)
        {
            if (tokens[i] == destination || tokens[..i].Contains(tokens[i]) ||
                !GetGraphics(d, tokens[i], GraphicsKind.Cache, out var src)) return InitializationFailed;
            handles[i] = src.Handle;
        }
        fixed (ulong* pointer = handles)
            return ((delegate* unmanaged<nint, ulong, uint, ulong*, int>)d.MergeCaches)
                (d.Handle, dst.Handle, count, pointer);
    }
}
#endif
