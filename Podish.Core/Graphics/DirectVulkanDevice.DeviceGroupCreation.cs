#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const GuestExtension InstanceExtensionMask = GuestExtension.Properties2 | GuestExtension.DeviceGroupCreation | ExternalCapabilityMask;
    private GuestExtension AvailableInstanceExtensions => GuestExtension.Properties2 |
        (_hostSingletonGroups ? GuestExtension.DeviceGroupCreation : GuestExtension.None) | _hostExternalCapabilities;

    private readonly record struct NativeSingletonGroup(nint Physical, bool SubsetAllocation);
    private sealed partial class Session
    {
        internal nint EnumerateGroups;
        internal NativeSingletonGroup[]? SingletonGroups;
    }

    // Only actual singleton native groups are exposed in the first slice.
    // Do not silently split native multi-device groups or invent peer memory.
    private static bool QuerySingletonGroups(nint instance, nint proc, ReadOnlySpan<nint> physical,
        out NativeSingletonGroup[] result)
    {
        result = [];
        if (proc == 0 || physical.Length is 0 or > MaxPhysicalDevices) return false;
        var enumerate = (delegate* unmanaged<nint, uint*, void*, int>)proc;
        uint count = 0;
        if (enumerate(instance, &count, null) != Success || count != physical.Length) return false;
        Span<byte> native = stackalloc byte[(int)count * 288];
        for (int i = 0; i < count; i++) InitHeader(native.Slice(i * 288, 288), 1000070000);
        uint capacity = count;
        fixed (byte* p = native)
            if (enumerate(instance, &count, p) != Success || count != capacity) return false;
        var groups = new NativeSingletonGroup[count];
        for (int i = 0; i < count; i++)
        {
            var node = native.Slice(i * 288, 288);
            if (U32(node, 16) != 1 || U32(node, 280) > 1) return false;
            nint handle = (nint)U64(node, 24);
            if (!physical.Contains(handle)) return false;
            for (int j = 0; j < i; j++)
                if (groups[j].Physical == handle) return false;
            groups[i] = new(handle, U32(node, 280) != 0);
        }
        result = groups;
        return true;
    }

    private bool EnsureSingletonGroups(Session s)
    {
        if (s.SingletonGroups != null) return true;
        if (EnsurePhysicalDevices(s) != Success ||
            !QuerySingletonGroups(s.Instance, s.EnumerateGroups, s.PhysicalDevices!, out var result)) return false;
        s.SingletonGroups = result;
        return true;
    }

    private int EnumerateGroups(Session s, FiberTask task, ulong countAddress, ulong output)
    {
        if (!EnsureSingletonGroups(s)) return InitializationFailed;
        var groups = s.SingletonGroups!;
        uint available = (uint)groups.Length;
        if (output == 0) { WriteCount(task, countAddress, available); return Success; }
        uint count = Math.Min(ReadCount(task, countAddress), available);
        Span<byte> node = stackalloc byte[288];
        // Validate all output nodes before publishing any group handles.
        for (int i = 0; i < count; i++)
            if (!PlainPromotedOutput(task, GuestOffset(output, (ulong)i * 288), DirectVulkanStruct.PhysicalDeviceGroupProperties))
                return InitializationFailed;
        for (int i = 0; i < count; i++)
        {
            int index = Array.IndexOf(s.PhysicalDevices!, groups[i].Physical);
            if (index < 0) return InitializationFailed;
            ulong wrapper = DispatchableOutput(s, task, DirectVulkanDispatchKind.PhysicalDevice, s.PhysicalTokens![index]);
            node.Clear(); Put32(node, 16, 1); Put64(node, 24, wrapper);
            Put32(node, 280, groups[i].SubsetAllocation ? 1u : 0u);
            Write(task, GuestOffset(output, (ulong)i * 288 + 16), node[16..284]);
        }
        WriteCount(task, countAddress, count);
        return count < available ? Incomplete : Success;
    }

    private bool ReadGroupDeviceRequest(Session s, FiberTask task, nint physical, ReadOnlySpan<byte> node,
        out bool explicitGroup)
    {
        explicitGroup = false;
        uint count = U32(node, 16);
        if (count == 0) return true; // ignored chain, ordinary device creation
        if (count != 1 || !EnsureSingletonGroups(s)) return false;
        Span<byte> identity = stackalloc byte[8];
        Read(task, U64(node, 24), identity);
        if (!ResolveDispatchable(s, task, DirectVulkanDispatchKind.PhysicalDevice, U64(identity, 0), out ulong token))
            return false;
        int index = Array.IndexOf(s.PhysicalTokens!, token);
        if (index < 0 || s.PhysicalDevices![index] != physical) return false;
        foreach (var group in s.SingletonGroups!)
            if (group.Physical == physical) { explicitGroup = true; return true; }
        return false;
    }
}
#endif
