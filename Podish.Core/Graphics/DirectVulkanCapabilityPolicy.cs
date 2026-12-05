namespace Podish.Core.Graphics;

// Generated wire policy identities in graphics/bridge/abi.py. These are
// not native feature bits. Kept platform-independent for capability tests.
[Flags]
internal enum GuestExtension : uint
{
    None = 0, Properties2 = 1, Requirements2 = 2, BindMemory2 = 4,
    MapMemory2 = 8, DriverProperties = 16, NativeBuffer = 32, CopyCommands2 = 64,
    Maintenance3 = 128, Synchronization2 = 256,
}

internal enum NativeSync2Path { None, Core, Khr }

internal static class DirectVulkanCapabilityPolicy
{
    internal static NativeSync2Path Sync2(uint hostInstance, uint hostPhysical, bool extension, bool feature)
    {
        if (!feature) return NativeSync2Path.None;
        const uint v13 = (1u << 22) | (3u << 12);
        if (Math.Min(hostInstance, hostPhysical) >= v13) return NativeSync2Path.Core;
        return extension ? NativeSync2Path.Khr : NativeSync2Path.None;
    }

    // The production ICD has its own stronger identity/version floor.
    // This policy deliberately handles lower API combinations as well:
    // lowered semantics do not need the promoted native entrypoint;
    // genuine native queries/batches do.
    internal static GuestExtension DeviceExtensions(uint hostInstanceApi, uint hostPhysicalApi, GuestExtension guestInstance)
    {
        const uint v11 = (1u << 22) | (1u << 12), v12 = (1u << 22) | (2u << 12);
        uint api = Math.Min(hostInstanceApi, hostPhysicalApi);
        var result = GuestExtension.Requirements2 | GuestExtension.MapMemory2;
        if (api >= v11) result |= GuestExtension.BindMemory2;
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
