namespace Podish.Core.Graphics;

// Generated wire policy identities in graphics/bridge/abi.py. These are
// not native feature bits. Kept platform-independent for capability tests.
[Flags]
internal enum GuestExtension : uint
{
    None = 0, Properties2 = 1, Requirements2 = 2, BindMemory2 = 4,
    MapMemory2 = 8, DriverProperties = 16, NativeBuffer = 32, CopyCommands2 = 64,
    Maintenance3 = 128, Synchronization2 = 256, TimelineSemaphore = 512, Maintenance1 = 1024, Maintenance2 = 2048, Multiview = 4096, RenderPass2 = 8192, DepthStencilResolve = 16384, DynamicRendering = 32768, DedicatedAllocation = 65536, DescriptorUpdateTemplate = 131072, DeviceGroupCreation = 262144, DeviceGroup = 524288, ExternalMemoryCapabilities = 1048576, ExternalFenceCapabilities = 2097152, ExternalSemaphoreCapabilities = 4194304, StorageBufferStorageClass = 8388608, Storage16 = 16777216, RelaxedBlockLayout = 33554432, ShaderDrawParameters = 67108864, ShaderViewportIndexLayer = 134217728,
}

// Exact SPIRV-Tools target enum values for the pinned libspirv.h.
internal enum ShaderTarget { Vulkan10 = 1, Vulkan11 = 18 }
internal readonly record struct NativeSubgroupCapability(uint Size, uint Stages, uint Operations)
{
    internal bool BasicCompute => Size != 0 && (Size & (Size - 1)) == 0 && (Stages & 32) != 0 && (Operations & 1) != 0;
}

internal enum NativeSync2Path { None, Core, Khr }
internal enum NativeTimelinePath { None, Core, Khr }
internal enum NativeMaintenance1Path { None, Core, Khr }
internal enum NativeMaintenance2Path { None, Core, Khr }
internal enum NativeMultiviewPath { None, Core, Khr }
internal enum NativeDynamicRenderingPath { None, Core, Khr }
internal enum NativeDepthResolvePath { None, Core, Khr }
internal readonly record struct NativeDepthResolveCapability(NativeDepthResolvePath Path, uint DepthModes, uint StencilModes, bool IndependentNone, bool Independent)
{
    internal bool Supports(uint depth, uint stencil) => Path != NativeDepthResolvePath.None &&
        (depth != 0 || stencil != 0) && Valid(depth, DepthModes) && Valid(stencil, StencilModes) &&
        (depth == stencil || (depth == 0 || stencil == 0 ? IndependentNone : Independent));
    // Independence flags apply only to a combined depth/stencil attachment.
    internal bool SupportsDepthOnly(uint depth, uint stencil) =>
        Path != NativeDepthResolvePath.None && depth != 0 && stencil == 0 && Valid(depth, DepthModes);
    private static bool Valid(uint mode, uint modes) => mode == 0 || (mode & (mode - 1)) == 0 && (mode & modes) != 0;
}
internal enum NativeRenderPass2Path { None, Core, Khr }
internal readonly record struct NativeMultiviewCapability(NativeMultiviewPath Path, uint ViewCount, uint InstanceIndex);

internal static class DirectVulkanCapabilityPolicy
{
    internal static ShaderTarget ShaderEnvironment(uint guestApi, uint nativeInstanceApi, uint nativePhysicalApi) =>
        Math.Min(guestApi, Math.Min(nativeInstanceApi, nativePhysicalApi)) >= ((1u << 22) | (1u << 12))
            ? ShaderTarget.Vulkan11 : ShaderTarget.Vulkan10;

    internal static bool SpirvVersionSupported(ShaderTarget target, uint version) =>
        version == 0x00010000 || target == ShaderTarget.Vulkan11 &&
            version is 0x00010100 or 0x00010200 or 0x00010300;

    internal const uint MultiviewMinimumViews = 6, MultiviewMinimumInstanceIndex = (1u << 27) - 1;
    // Exact reviewed LP64 VkDeviceQueueInfo2 (protected queues disabled).
    internal static bool Queue2Request(ReadOnlySpan<byte> info, uint family)
    {
        if (info.Length != 32) return false;
        static uint U32(ReadOnlySpan<byte> b, int offset) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b[offset..]);
        return U32(info, 0) == 1000145003 && U32(info, 8) == 0 && U32(info, 12) == 0 &&
            U32(info, 16) == 0 && U32(info, 20) == family && U32(info, 24) == 0;
    }

    internal static NativeMultiviewCapability Multiview(uint instanceApi, uint physicalApi, bool extension,
        bool feature, uint views, uint instanceIndex, uint arrayLayers)
    {
        if (!feature || views < MultiviewMinimumViews || instanceIndex < MultiviewMinimumInstanceIndex ||
            arrayLayers < MultiviewMinimumViews) return default;
        var path = Math.Min(instanceApi, physicalApi) >= ((1u << 22) | (1u << 12))
            ? NativeMultiviewPath.Core : extension ? NativeMultiviewPath.Khr : NativeMultiviewPath.None;
        return path == NativeMultiviewPath.None ? default :
            new(path, MultiviewMinimumViews, MultiviewMinimumInstanceIndex);
    }

    internal static NativeRenderPass2Path RenderPass2(uint instanceApi, uint physicalApi, bool extension)
    {
        if (Math.Min(instanceApi, physicalApi) >= ((1u << 22) | (2u << 12))) return NativeRenderPass2Path.Core;
        return extension ? NativeRenderPass2Path.Khr : NativeRenderPass2Path.None;
    }

    internal static NativeDynamicRenderingPath DynamicRendering(uint instanceApi, uint physicalApi, bool extension, bool feature)
    {
        if (!feature) return NativeDynamicRenderingPath.None;
        if (Math.Min(instanceApi, physicalApi) >= ((1u << 22) | (3u << 12))) return NativeDynamicRenderingPath.Core;
        return extension ? NativeDynamicRenderingPath.Khr : NativeDynamicRenderingPath.None;
    }

    internal static NativeDepthResolveCapability DepthResolve(uint instanceApi, uint physicalApi, bool extension,
        uint depthModes, uint stencilModes, bool independentNone, bool independent, bool multisample)
    {
        if (!multisample || (depthModes & stencilModes & 1) == 0) return default;
        var path = Math.Min(instanceApi, physicalApi) >= ((1u << 22) | (2u << 12))
            ? NativeDepthResolvePath.Core : extension ? NativeDepthResolvePath.Khr : NativeDepthResolvePath.None;
        return path == NativeDepthResolvePath.None ? default : new(path, depthModes & 15, stencilModes & 13, independentNone, independent);
    }

    internal static bool RenderPass2Dependencies(GuestExtension enabled) =>
        (enabled & (GuestExtension.Multiview | GuestExtension.Maintenance2)) ==
        (GuestExtension.Multiview | GuestExtension.Maintenance2);

    internal static NativeMaintenance2Path Maintenance2(uint hostInstance, uint hostPhysical, bool extension)
    {
        uint api = Math.Min(hostInstance, hostPhysical);
        if (api >= ((1u << 22) | (1u << 12))) return NativeMaintenance2Path.Core;
        return extension ? NativeMaintenance2Path.Khr : NativeMaintenance2Path.None;
    }

    internal static NativeMaintenance1Path Maintenance1(uint hostInstance, uint hostPhysical, bool extension, bool hasTransferOnlyQueue)
    {
        // Current fill/copy/format domain only supports graphics/compute
        // families. Do not advertise maintenance1 on an exposed transfer-only queue.
        if (hasTransferOnlyQueue) return NativeMaintenance1Path.None;
        const uint v11 = (1u << 22) | (1u << 12);
        if (Math.Min(hostInstance, hostPhysical) >= v11) return NativeMaintenance1Path.Core;
        return extension ? NativeMaintenance1Path.Khr : NativeMaintenance1Path.None;
    }

    internal static NativeSync2Path Sync2(uint hostInstance, uint hostPhysical, bool extension, bool feature)
    {
        if (!feature) return NativeSync2Path.None;
        const uint v13 = (1u << 22) | (3u << 12);
        if (Math.Min(hostInstance, hostPhysical) >= v13) return NativeSync2Path.Core;
        return extension ? NativeSync2Path.Khr : NativeSync2Path.None;
    }

    internal static NativeTimelinePath Timeline(uint hostInstance, uint hostPhysical, bool extension, bool feature, ulong maxDifference)
    {
        if (!feature || maxDifference < int.MaxValue) return NativeTimelinePath.None;
        const uint v12 = (1u << 22) | (2u << 12);
        if (Math.Min(hostInstance, hostPhysical) >= v12) return NativeTimelinePath.Core;
        return extension ? NativeTimelinePath.Khr : NativeTimelinePath.None;
    }

    internal static long TimelineDelayMilliseconds(ulong elapsedTicks, ulong frequency, ulong timeoutNs)
    {
        if (timeoutNs == ulong.MaxValue) return -1;
        UInt128 elapsed = (UInt128)elapsedTicks * 1_000_000_000 / frequency;
        if (elapsed >= timeoutNs) return 0;
        UInt128 ms = ((UInt128)timeoutNs - elapsed + 999_999) / 1_000_000;
        return (long)UInt128.Min(ms, 60_000);
    }

    // The production ICD has its own stronger identity/version floor.
    // This policy deliberately handles lower API combinations as well:
    // lowered semantics do not need the promoted native entrypoint;
    // genuine native queries/batches do.
    internal static bool StorageBufferStorageClass(uint instanceApi, uint physicalApi, bool validator) =>
        validator && Math.Min(instanceApi, physicalApi) >= ((1u << 22) | (1u << 12));

    internal static GuestExtension DeviceExtensions(uint hostInstanceApi, uint hostPhysicalApi, GuestExtension guestInstance)
    {
        const uint v11 = (1u << 22) | (1u << 12), v12 = (1u << 22) | (2u << 12);
        uint api = Math.Min(hostInstanceApi, hostPhysicalApi);
        var result = GuestExtension.Requirements2 | GuestExtension.MapMemory2;
        if (api >= v11) result |= GuestExtension.BindMemory2 | GuestExtension.DedicatedAllocation | GuestExtension.DescriptorUpdateTemplate;
        // Guest core is 1.0: the extension dependency is the enabled
        // properties2 instance extension, not the *native* core version.
        if ((guestInstance & GuestExtension.Properties2) != 0)
        {
            result |= GuestExtension.CopyCommands2;
            if (api >= v11) result |= GuestExtension.Maintenance3;
            if (api >= v12) result |= GuestExtension.DriverProperties;
        }
        return result;
    }
}
