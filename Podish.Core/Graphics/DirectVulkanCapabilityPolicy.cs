namespace Podish.Core.Graphics;

// Generated wire policy identities in graphics/bridge/abi.py. These are
// not native feature bits. Kept platform-independent for capability tests.
[Flags]
internal enum GuestExtension : uint
{
    None = 0, Properties2 = 1, Requirements2 = 2, BindMemory2 = 4,
    MapMemory2 = 8, DriverProperties = 16, NativeBuffer = 32, CopyCommands2 = 64,
    Maintenance3 = 128,
}

internal static class DirectVulkanCapabilityPolicy
{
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
