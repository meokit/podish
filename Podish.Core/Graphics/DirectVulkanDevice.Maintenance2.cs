#if PODISH_NATIVE_VULKAN
namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const uint DepthReadOnlyStencilLayout = 1000117000, DepthStencilReadOnlyLayout = 1000117001;
    private static readonly byte[] Maintenance2Name = "VK_KHR_maintenance2\0"u8.ToArray();

    private sealed partial class Session
    {
        internal Dictionary<nint, NativeMaintenance2Path>? Maintenance2Capabilities;
    }

    private sealed partial class Device
    {
        internal bool Maintenance2Enabled => (Extensions & GuestExtension.Maintenance2) != 0;
    }

    private NativeMaintenance2Path NativeMaintenance2(Session s, nint physical)
    {
        s.Maintenance2Capabilities ??= [];
        if (s.Maintenance2Capabilities.TryGetValue(physical, out var path)) return path;
        Span<byte> properties = stackalloc byte[824]; properties.Clear();
        fixed (byte* p = properties) ((delegate* unmanaged<nint, void*, void>)s.Properties)(physical, p);
        uint api = U32(properties, 0);
        bool extension = Math.Min(s.NativeApi, api) < Version11 &&
            HasNativeDeviceExtension(s.Instance, physical, Maintenance2Name);
        path = DirectVulkanCapabilityPolicy.Maintenance2(s.NativeApi, api, extension);
        s.Maintenance2Capabilities.Add(physical, path);
        return path;
    }

    private static bool MixedDepthLayout(uint layout) =>
        layout is DepthReadOnlyStencilLayout or DepthStencilReadOnlyLayout;

    private static bool AttachmentDepthLayout(uint layout) =>
        layout == DepthLayout || MixedDepthLayout(layout);

    private static bool ValidDepthLayout(Device d, uint layout) =>
        layout == DepthLayout || d.Maintenance2Enabled && MixedDepthLayout(layout);

    private static bool AspectWritable(uint layout, uint aspect) =>
        !(layout == DepthReadOnlyStencilLayout && (aspect & 2) != 0 ||
          layout == DepthStencilReadOnlyLayout && (aspect & 4) != 0);
}
#endif
