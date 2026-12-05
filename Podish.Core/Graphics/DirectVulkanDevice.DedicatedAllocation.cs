#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private readonly record struct DedicatedRequirements(bool Preferred, bool Required);

    private sealed partial class Device
    {
        internal nint BufferRequirements2, ImageRequirements2;
    }

    private static bool InitializeDedicatedAllocation(Session s, Device d)
    {
        // Production native API floor is 1.1. These queries are needed even
        // with the guest extension off: never bind an allocation lacking a
        // required dedicated chain to the native driver.
        d.BufferRequirements2 = DeviceProc(s, d.Handle, "vkGetBufferMemoryRequirements2\0"u8);
        d.ImageRequirements2 = DeviceProc(s, d.Handle, "vkGetImageMemoryRequirements2\0"u8);
        return d.BufferRequirements2 != 0 && d.ImageRequirements2 != 0;
    }

    private static bool QueryDedicatedRequirements(Device d, ulong handle, bool image,
        out MemoryRequirements requirements, out DedicatedRequirements dedicated)
    {
        requirements = default; dedicated = default;
        Span<byte> input = stackalloc byte[24], root = stackalloc byte[40], node = stackalloc byte[24];
        InitHeader(input, image ? 1000146001u : 1000146000u); Put64(input, 16, handle);
        InitHeader(root, 1000146003); InitHeader(node, 1000127000);
        fixed (byte* i = input, r = root, n = node)
        {
            PutPointer(root, 8, n);
            ((delegate* unmanaged<nint, void*, void*, void>)(image ? d.ImageRequirements2 : d.BufferRequirements2))(d.Handle, i, r);
        }
        requirements = new MemoryRequirements { Size = U64(root, 16), Alignment = U64(root, 24), TypeBits = U32(root, 32) };
        uint prefer = U32(node, 16), require = U32(node, 20);
        if (prefer > 1 || require > 1) return false;
        dedicated = new(prefer != 0, require != 0);
        return true;
    }

    private static bool ReadDedicatedAllocation(Device d, FiberTask task, ulong address, ulong size, uint type,
        Span<byte> native, out ulong token, out bool imageOnly)
    {
        token = 0; imageOnly = false;
        if ((d.Extensions & GuestExtension.DedicatedAllocation) == 0 ||
            !ReadPromotedInput(task, address, DirectVulkanStruct.MemoryDedicatedAllocateInfo, native)) return false;
        ulong image = U64(native, 16), buffer = U64(native, 24);
        if (image != 0 && buffer != 0) return false;
        if (image == 0 && buffer == 0) return true; // chain has no dedicated resource
        MemoryRequirements req;
        ulong handle;
        if (image != 0)
        {
            if (!d.Images.TryGetValue(image, out var target) || target.Bound) return false;
            req = target.Requirements; handle = target.Handle;
            token = image; imageOnly = true;
        }
        else
        {
            if (!d.Buffers.TryGetValue(buffer, out var target) || target.MemoryToken != 0) return false;
            req = target.Requirements; handle = target.Handle; token = buffer;
        }
        if (size != req.Size || (req.TypeBits & (1u << (int)type)) == 0) return false;
        foreach (var allocation in d.Allocations.Values)
            if (allocation.DedicatedToken == token) return false;
        InitHeader(native, 1000127001);
        Put64(native, imageOnly ? 16 : 24, handle);
        return true;
    }

    private static bool DedicatedBinding(Allocation memory, ulong resource, ulong offset, DedicatedRequirements requirements) =>
        memory.DedicatedToken != 0 ? memory.DedicatedToken == resource && offset == 0 : !requirements.Required;
}
#endif
