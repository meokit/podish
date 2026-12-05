#if PODISH_NATIVE_VULKAN
using Fiberish.Core;
namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const uint DispatchBaseFlag = 0x10;

    private sealed partial class Device
    {
        internal nint SetDeviceMask, DispatchBase;
        internal uint MaxDispatchX, MaxDispatchY, MaxDispatchZ;
        internal bool DeviceGroupEnabled => SetDeviceMask != 0;
    }

    private bool NativeDeviceGroup(Session s, nint physical)
    {
        // Headless only: no group WSI capability/present entrypoints.
        if (NativeBufferMode(s) || _shaderValidator == null ||
            (s.InstanceExtensions & GuestExtension.DeviceGroupCreation) == 0 || !EnsureSingletonGroups(s)) return false;
        foreach (var group in s.SingletonGroups!)
            if (group.Physical == physical) return true;
        return false;
    }

    private bool AnyNativeDeviceGroup(Session s) =>
        (s.InstanceExtensions & GuestExtension.DeviceGroupCreation) != 0 && !NativeBufferMode(s) &&
        EnsureSingletonGroups(s) && s.PhysicalDevices!.Any(physical => NativeDeviceGroup(s, physical));

    private static bool InitializeDeviceGroup(Session s, Device d)
    {
        d.SetDeviceMask = DeviceProc(s, d.Handle, "vkCmdSetDeviceMask\0"u8);
        d.DispatchBase = DeviceProc(s, d.Handle, "vkCmdDispatchBase\0"u8);
        return d.SetDeviceMask != 0 && d.DispatchBase != 0 &&
            DeviceProc(s, d.Handle, "vkGetDeviceGroupPeerMemoryFeatures\0"u8) != 0 &&
            d.MaxDispatchX != 0 && d.MaxDispatchY != 0 && d.MaxDispatchZ != 0;
    }

    private static bool ReadAllocationChain(Device d, FiberTask task, ulong chain, ulong size, uint type,
        Span<byte> dedicated, Span<byte> group, out ulong dedicatedToken, out bool imageOnly, out bool hasGroup)
    {
        dedicatedToken = 0; imageOnly = hasGroup = false;
        bool seenDedicated = false;
        Span<byte> header = stackalloc byte[16];
        for (int i = 0; chain != 0; i++)
        {
            if (i == 2 || (chain & 7) != 0) return false;
            Read(task, chain, header);
            var st = (DirectVulkanStruct)U32(header, 0);
            if (st == DirectVulkanStruct.MemoryDedicatedAllocateInfo && !seenDedicated)
            {
                if (!ReadChainedInput(task, chain, st, dedicated)) return false;
                chain = U64(dedicated, 8);
                if (!TranslateDedicatedAllocation(d, size, type, dedicated, out dedicatedToken, out imageOnly)) return false;
                seenDedicated = true;
            }
            else if (st == DirectVulkanStruct.MemoryAllocateFlagsInfo && !hasGroup && d.DeviceGroupEnabled)
            {
                if (!ReadChainedInput(task, chain, st, group)) return false;
                chain = U64(group, 8); uint flags = U32(group, 16);
                if (flags > 1 || flags == 1 && U32(group, 20) != 1) return false;
                InitHeader(group, 1000060000); Put32(group, 16, flags);
                Put32(group, 20, flags == 1 ? 1u : 0u);
                hasGroup = true;
            }
            else return false;
        }
        return true;
    }

    private static bool ReadGroupBind(Device d, FiberTask task, ulong address, bool image, Span<byte> node)
    {
        var type = image ? DirectVulkanStruct.BindImageMemoryDeviceGroupInfo : DirectVulkanStruct.BindBufferMemoryDeviceGroupInfo;
        if (!d.DeviceGroupEnabled || !ReadPromotedInput(task, address, type, node) ||
            U32(node, 16) > 1 || image && U32(node, 32) != 0) return false;
        uint count = U32(node, 16);
        if (count != 0 && ReadCount(task, U64(node, 24)) != 0) return false;
        InitHeader(node, (uint)type); Put32(node, 16, count);
        return true;
    }

    private static bool AllGroupValues(FiberTask task, ulong address, uint count, uint expected)
    {
        if (count == 0) return true;
        Span<uint> values = stackalloc uint[(int)count];
        Read(task, address, System.Runtime.InteropServices.MemoryMarshal.AsBytes(values));
        foreach (uint value in values) if (value != expected) return false;
        return true;
    }

    private static bool ReadSubmitChain(Device d, FiberTask task, ulong chain, uint wc, uint cc, uint sc,
        Span<byte> timeline, Span<byte> group, out bool hasTimeline, out bool hasGroup)
    {
        hasTimeline = hasGroup = false;
        timeline.Clear();
        Span<byte> header = stackalloc byte[16];
        for (int i = 0; chain != 0; i++)
        {
            if (i == 2 || (chain & 7) != 0) return false;
            Read(task, chain, header);
            var st = (DirectVulkanStruct)U32(header, 0);
            if (st == DirectVulkanStruct.TimelineSemaphoreSubmitInfo && d.TimelineEnabled && !hasTimeline)
            {
                if (!ReadChainedInput(task, chain, st, timeline)) return false;
                chain = U64(timeline, 8); Put64(timeline, 8, 0); hasTimeline = true;
            }
            else if (st == DirectVulkanStruct.DeviceGroupSubmitInfo && d.DeviceGroupEnabled && !hasGroup)
            {
                if (!ReadChainedInput(task, chain, st, group) ||
                    U32(group, 16) != wc || U32(group, 32) != cc || U32(group, 48) != sc ||
                    !AllGroupValues(task, U64(group, 24), wc, 0) ||
                    !AllGroupValues(task, U64(group, 40), cc, 1) ||
                    !AllGroupValues(task, U64(group, 56), sc, 0)) return false;
                chain = U64(group, 8); hasGroup = true;
            }
            else return false;
        }
        return true;
    }

    private static void NativeGroupSubmit(Span<byte> group, uint wc, uint cc, uint sc,
        uint* waitIndices, uint* commandMask, uint* signalIndices, void* next)
    {
        InitHeader(group, 1000060005); PutPointer(group, 8, next);
        Put32(group, 16, wc); PutPointer(group, 24, wc == 0 ? null : waitIndices);
        Put32(group, 32, cc); PutPointer(group, 40, cc == 0 ? null : commandMask);
        Put32(group, 48, sc); PutPointer(group, 56, sc == 0 ? null : signalIndices);
    }

    private static bool ReadGroupRenderBegin(Device d, FiberTask task, ulong address, Span<byte> node,
        Span<byte> rect, uint width, uint height)
    {
        if (!d.DeviceGroupEnabled ||
            !ReadPromotedInput(task, address, DirectVulkanStruct.DeviceGroupRenderPassBeginInfo, node) ||
            U32(node, 16) != 1 || U32(node, 20) > 1) return false;
        uint count = U32(node, 20);
        if (count != 0)
        {
            Read(task, U64(node, 24), rect);
            if (U32(rect, 0) != 0 || U32(rect, 4) != 0 || U32(rect, 8) != width || U32(rect, 12) != height)
                return false;
        }
        InitHeader(node, 1000060003); Put32(node, 16, 1); Put32(node, 20, count);
        return true;
    }

    private static bool GroupDependencyFlags(Device d, uint flags) => flags == 0 || d.DeviceGroupEnabled && flags == 4;

    private static int RecordDeviceMask(Device d, CommandBuffer c, uint mask)
    {
        if (!d.DeviceGroupEnabled || mask != 1 || c.State != CommandState.Recording ||
            !c.NativeRecording || c.ImageOperations >= MaxCommandOperations) return Poison(c);
        ((delegate* unmanaged<nint, uint, void>)d.SetDeviceMask)(c.Handle, 1);
        c.ImageOperations++;
        return Success;
    }

    private static int RecordDispatchBase(Device d, CommandBuffer c, uint bx, uint by, uint bz,
        uint x, uint y, uint z)
    {
        if (!d.DeviceGroupEnabled || x != 1 || y != 1 || z != 1 ||
            bx >= d.MaxDispatchX || by >= d.MaxDispatchY || bz >= d.MaxDispatchZ ||
            !GetGraphics(d, c.BoundCompute, GraphicsKind.ComputePipeline, out var pipeline) ||
            pipeline.Shader?.ComputeDomain is not { Multi: false } ||
            (bx != 0 || by != 0 || bz != 0) && !pipeline.DispatchBase ||
            !RecordComputeResources(d, c)) return Poison(c);
        ((delegate* unmanaged<nint, uint, uint, uint, uint, uint, uint, void>)d.DispatchBase)
            (c.Handle, bx, by, bz, x, y, z);
        ComputeBarrier(d, c); c.ImageOperations++;
        return Success;
    }
}
#endif
