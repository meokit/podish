#if PODISH_NATIVE_VULKAN
namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private static readonly byte[] Maintenance1Name = "VK_KHR_maintenance1\0"u8.ToArray();
    private bool _hostAnyMaintenance1;
    private const int OutOfPoolMemory = -1000069000;

    private sealed partial class Session
    {
        internal Dictionary<nint, NativeMaintenance1Path>? Maintenance1Capabilities;
    }

    private sealed partial class Device
    {
        internal nint TrimCommandPool;
        internal bool Maintenance1Enabled => TrimCommandPool != 0;
    }

    private NativeMaintenance1Path QueryNativeMaintenance1(nint instance, uint instanceApi, nint physical, uint physicalApi)
    {
        var query = (delegate* unmanaged<nint, uint*, void*, void>)Proc(instance, "vkGetPhysicalDeviceQueueFamilyProperties\0"u8);
        if (query == null) return NativeMaintenance1Path.None;
        uint count = 0;
        query(physical, &count, null);
        if (count is 0 or > MaxQueueFamilies) return NativeMaintenance1Path.None;
        Span<byte> queues = stackalloc byte[(int)count * 24];
        uint capacity = count;
        fixed (byte* p = queues) query(physical, &count, p);
        if (count == 0 || count > capacity) return NativeMaintenance1Path.None;
        bool transferOnly = false;
        for (int i = 0; i < count; i++)
        {
            uint flags = U32(queues, i * 24);
            transferOnly |= U32(queues, i * 24 + 4) != 0 && (flags & 4) != 0 && (flags & 3) == 0;
        }
        bool extension = Math.Min(instanceApi, physicalApi) < Version11 &&
            HasNativeDeviceExtension(instance, physical, Maintenance1Name);
        return DirectVulkanCapabilityPolicy.Maintenance1(instanceApi, physicalApi, extension, transferOnly);
    }

    private NativeMaintenance1Path NativeMaintenance1(Session s, nint physical)
    {
        s.Maintenance1Capabilities ??= [];
        if (s.Maintenance1Capabilities.TryGetValue(physical, out var path)) return path;
        Span<byte> properties = stackalloc byte[824]; properties.Clear();
        fixed (byte* p = properties) ((delegate* unmanaged<nint, void*, void>)s.Properties)(physical, p);
        path = QueryNativeMaintenance1(s.Instance, s.NativeApi, physical, U32(properties, 0));
        s.Maintenance1Capabilities.Add(physical, path);
        return path;
    }

    private static bool InitializeMaintenance1(Session s, Device d, NativeMaintenance1Path path)
    {
        d.TrimCommandPool = DeviceProc(s, d.Handle, path == NativeMaintenance1Path.Core
            ? "vkTrimCommandPool\0"u8 : "vkTrimCommandPoolKHR\0"u8);
        return d.TrimCommandPool != 0;
    }

    private static int TrimPool(Device d, ulong token, uint flags)
    {
        if (!d.Maintenance1Enabled) return FeatureNotPresent;
        if (flags != 0 || !d.Pools.TryGetValue(token, out var pool)) return InitializationFailed;
        // Vulkan trim only releases unused pool memory, not allocated or
        // pending commands. The owner gate externally synchronizes pool access.
        ((delegate* unmanaged<nint, ulong, uint, void>)d.TrimCommandPool)(d.Handle, pool.Handle, 0);
        return Success;
    }

    private static int DescriptorPoolExhausted(Device d) => d.Maintenance1Enabled ? OutOfPoolMemory : OutOfDeviceMemory;
}
#endif
