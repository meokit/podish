#if PODISH_NATIVE_VULKAN
using Fiberish.Core;
using Fiberish.Native;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private sealed record ExtensionDefinition(GuestExtension Bit, byte[] Name, uint Version);
    private static readonly ExtensionDefinition[] GuestExtensions =
    [
        new(GuestExtension.ShaderViewportIndexLayer, "VK_EXT_shader_viewport_index_layer\0"u8.ToArray(), 1),
        new(GuestExtension.ShaderDrawParameters, "VK_KHR_shader_draw_parameters\0"u8.ToArray(), 1),
        new(GuestExtension.RelaxedBlockLayout, "VK_KHR_relaxed_block_layout\0"u8.ToArray(), 1),
        new(GuestExtension.Storage16, "VK_KHR_16bit_storage\0"u8.ToArray(), 1),
        new(GuestExtension.StorageBufferStorageClass, "VK_KHR_storage_buffer_storage_class\0"u8.ToArray(), 1),
        new(GuestExtension.DeviceGroup, "VK_KHR_device_group\0"u8.ToArray(), 4),
        new(GuestExtension.DeviceGroupCreation, "VK_KHR_device_group_creation\0"u8.ToArray(), 1),
        new(GuestExtension.ExternalMemoryCapabilities, "VK_KHR_external_memory_capabilities\0"u8.ToArray(), 1),
        new(GuestExtension.ExternalFenceCapabilities, "VK_KHR_external_fence_capabilities\0"u8.ToArray(), 1),
        new(GuestExtension.ExternalSemaphoreCapabilities, "VK_KHR_external_semaphore_capabilities\0"u8.ToArray(), 1),
        new(GuestExtension.Properties2, "VK_KHR_get_physical_device_properties2\0"u8.ToArray(), 2),
        new(GuestExtension.DescriptorUpdateTemplate, "VK_KHR_descriptor_update_template\0"u8.ToArray(), 1),
        new(GuestExtension.DedicatedAllocation, "VK_KHR_dedicated_allocation\0"u8.ToArray(), 3),
        new(GuestExtension.Requirements2, "VK_KHR_get_memory_requirements2\0"u8.ToArray(), 1),
        new(GuestExtension.BindMemory2, "VK_KHR_bind_memory2\0"u8.ToArray(), 1),
        new(GuestExtension.MapMemory2, "VK_KHR_map_memory2\0"u8.ToArray(), 1),
        new(GuestExtension.DriverProperties, "VK_KHR_driver_properties\0"u8.ToArray(), 1),
        new(GuestExtension.CopyCommands2, "VK_KHR_copy_commands2\0"u8.ToArray(), 1),
        new(GuestExtension.Maintenance3, "VK_KHR_maintenance3\0"u8.ToArray(), 1),
        new(GuestExtension.Synchronization2, "VK_KHR_synchronization2\0"u8.ToArray(), 1),
        new(GuestExtension.DynamicRendering, "VK_KHR_dynamic_rendering\0"u8.ToArray(), 1),
        new(GuestExtension.DepthStencilResolve, "VK_KHR_depth_stencil_resolve\0"u8.ToArray(), 1),
        new(GuestExtension.RenderPass2, "VK_KHR_create_renderpass2\0"u8.ToArray(), 1),
        new(GuestExtension.Multiview, "VK_KHR_multiview\0"u8.ToArray(), 1),
        new(GuestExtension.Maintenance2, "VK_KHR_maintenance2\0"u8.ToArray(), 1),
        new(GuestExtension.Maintenance1, "VK_KHR_maintenance1\0"u8.ToArray(), 2),
        new(GuestExtension.TimelineSemaphore, "VK_KHR_timeline_semaphore\0"u8.ToArray(), 2),
        new(GuestExtension.NativeBuffer, "VK_ANDROID_native_buffer\0"u8.ToArray(), 7),
    ];

    private GuestExtension CommonDeviceExtensions(Session s) =>
        DirectVulkanCapabilityPolicy.DeviceExtensions(_hostInstanceVersion, _hostMinimumPhysicalVersion, s.InstanceExtensions);

    private GuestExtension AvailableDeviceExtensions(Session s, nint physical) =>
        CommonDeviceExtensions(s) |
        (NativeShaderViewportIndexLayer(s, physical) ? GuestExtension.ShaderViewportIndexLayer : GuestExtension.None) |
        (NativeDrawParameters(s, physical) ? GuestExtension.ShaderDrawParameters : GuestExtension.None) |
        (DirectVulkanCapabilityPolicy.StorageBufferStorageClass(s.NativeApi, s.PhysicalProfiles[physical].NativeApi, _shaderValidator != null)
            ? GuestExtension.RelaxedBlockLayout : GuestExtension.None) |
        (NativeStorage16(s, physical) ? GuestExtension.Storage16 : GuestExtension.None) |
        (DirectVulkanCapabilityPolicy.StorageBufferStorageClass(s.NativeApi, s.PhysicalProfiles[physical].NativeApi, _shaderValidator != null)
            ? GuestExtension.StorageBufferStorageClass : GuestExtension.None) |
        (NativeDeviceGroup(s, physical) ? GuestExtension.DeviceGroup : GuestExtension.None) |
        (NativeDynamicRendering(s, physical) != NativeDynamicRenderingPath.None ? GuestExtension.DynamicRendering : GuestExtension.None) |
        (NativeDepthResolve(s, physical).Path != NativeDepthResolvePath.None ? GuestExtension.DepthStencilResolve : GuestExtension.None) |
        (NativeRenderPass2(s, physical) != NativeRenderPass2Path.None ? GuestExtension.RenderPass2 : GuestExtension.None) |
        (NativeMultiview(s, physical).Path != NativeMultiviewPath.None ? GuestExtension.Multiview : GuestExtension.None) |
        (NativeMaintenance2(s, physical) != NativeMaintenance2Path.None ? GuestExtension.Maintenance2 : GuestExtension.None) |
        (NativeMaintenance1(s, physical) != NativeMaintenance1Path.None ? GuestExtension.Maintenance1 : GuestExtension.None) |
        ((s.InstanceExtensions & GuestExtension.Properties2) != 0 && NativeSync2(s, physical) != NativeSync2Path.None
            ? GuestExtension.Synchronization2 : GuestExtension.None) |
        ((s.InstanceExtensions & GuestExtension.Properties2) != 0 && NativeTimeline(s, physical).Path != NativeTimelinePath.None
            ? GuestExtension.TimelineSemaphore : GuestExtension.None) | (NativeBufferCapability(s, physical) != 0 ? GuestExtension.NativeBuffer : GuestExtension.None);

    private static int EnumerateExtensions(FiberTask task, GuestExtension available, ulong countAddress, ulong output)
    {
        uint count = 0;
        foreach (var definition in GuestExtensions)
            if ((available & definition.Bit) != 0) count++;
        if (output == 0)
        {
            WriteCount(task, countAddress, count);
            return Success;
        }
        uint capacity = Math.Min(ReadCount(task, countAddress), count), written = 0;
        Span<byte> property = stackalloc byte[260];
        foreach (var definition in GuestExtensions)
        {
            if (written == capacity) break;
            if ((available & definition.Bit) == 0) continue;
            property.Clear();
            definition.Name.CopyTo(property);
            Put32(property, 256, definition.Version);
            Write(task, GuestOffset(output, written * 260UL), property);
            written++;
        }
        WriteCount(task, countAddress, written);
        return written == count ? Success : Incomplete;
    }

    private static bool TryExtensions(FiberTask task, uint count, ulong names, GuestExtension available, out GuestExtension enabled)
    {
        enabled = GuestExtension.None;
        if (count > GuestExtensions.Length) return false;
        Span<byte> name = stackalloc byte[256], pointer = stackalloc byte[8];
        for (uint i = 0; i < count; i++)
        {
            Read(task, GuestOffset(names, i * 8UL), pointer);
            ulong address = U64(pointer, 0);
            int length = 0;
            do
            {
                Read(task, GuestOffset(address, (ulong)length), name.Slice(length, 1));
            } while (name[length++] != 0 && length < name.Length);
            if (name[length - 1] != 0) return false;
            GuestExtension found = GuestExtension.None;
            foreach (var definition in GuestExtensions)
                if (name[..length].SequenceEqual(definition.Name)) { found = definition.Bit; break; }
            if (found == GuestExtension.None || (available & found) == 0 || (enabled & found) != 0) return false;
            enabled |= found;
        }
        return true;
    }

    private static ulong GuestOffset(ulong address, ulong offset)
    {
        if (address == 0 || offset > ulong.MaxValue - address) throw new GuestTransferException(Errno.EFAULT);
        return address + offset;
    }

    // The guest resolver only returns addresses within its own ELF. A
    // locally matched extension opcode must first check the exact live
    // owner and extension state; no guest-supplied native function address.
    private int ResolvePromoted(Session s, ReadOnlySpan<ulong> f)
    {
        var bit = (GuestExtension)DirectVulkanAbi.RequiredExtension(f[2]);
        if (bit == GuestExtension.None || f[3] > 1 || s.Instance == 0) return InitializationFailed;
        if (f[3] == 1)
            return (bit & InstanceExtensionMask) == 0 && s.Devices.TryGetValue(f[1], out var device) &&
                (device.Extensions & bit) != 0 ? Success : ExtensionNotPresent;
        if (f[1] != s.Token) return InitializationFailed;
        var available = CommonDeviceExtensions(s);
        if (_hostAnyMaintenance1) available |= GuestExtension.Maintenance1;
        if (bit == GuestExtension.DeviceGroup && AnyNativeDeviceGroup(s)) available |= bit;
        if (bit == GuestExtension.RenderPass2 && AnyRenderPass2(s)) available |= bit;
        if (bit == GuestExtension.DynamicRendering && AnyDynamicRendering(s)) available |= bit;
        if ((s.InstanceExtensions & GuestExtension.Properties2) != 0 && _hostAnySync2) available |= GuestExtension.Synchronization2;
        if ((s.InstanceExtensions & GuestExtension.Properties2) != 0 && _hostAnyTimeline) available |= GuestExtension.TimelineSemaphore;
        return (((bit & InstanceExtensionMask) != 0 ? s.InstanceExtensions : available) & bit) != 0
            ? Success : ExtensionNotPresent;
    }

    // A generated registry-backed LP64 size/type table is authoritative.
    // All inputs/outputs are copied through the guest MMU. Chain traversal
    // is explicit per operation, at most one reviewed extension node in
    // this slice; unknown nodes and cycles fail closed without native call.
    private static bool ReadPromotedInput(FiberTask task, ulong address, DirectVulkanStruct type, Span<byte> bytes)
    {
        int size = DirectVulkanAbi.StructureSize(type);
        if (size == 0 || bytes.Length != size || (address & 7) != 0) return false;
        Read(task, address, bytes);
        return Header(bytes, (uint)type);
    }

    private static bool ReadChainedInput(FiberTask task, ulong address, DirectVulkanStruct type, Span<byte> bytes)
    {
        if (address == 0 || (address & 7) != 0 || bytes.Length != DirectVulkanAbi.StructureSize(type)) return false;
        Read(task, address, bytes);
        return U32(bytes, 0) == (uint)type;
    }

    private static bool ReadPromotedOutput(FiberTask task, ulong address, DirectVulkanStruct type, out ulong next)
    {
        next = 0;
        int size = DirectVulkanAbi.StructureSize(type);
        if (size == 0 || (address & 7) != 0 || address == 0 || address > ulong.MaxValue - (ulong)size) return false;
        Span<byte> header = stackalloc byte[16];
        Read(task, address, header);
        next = U64(header, 8);
        return U32(header, 0) == (uint)type;
    }

    private static bool PlainPromotedOutput(FiberTask task, ulong address, DirectVulkanStruct type) =>
        ReadPromotedOutput(task, address, type, out ulong next) && next == 0;

    private int DispatchPromotedPhysical(Session s, FiberTask task, nint physical, ReadOnlySpan<ulong> f)
    {
        var bit = (GuestExtension)DirectVulkanAbi.RequiredExtension(f[0]);
        if ((s.InstanceExtensions & bit) == 0) return ExtensionNotPresent;
        if ((bit & ExternalCapabilityMask) != 0)
            return QueryExternalProperties(s, task, physical, f, bit);
        if (bit != GuestExtension.Properties2) return ExtensionNotPresent;
        switch ((DirectVulkanOperation)f[0])
        {
            case DirectVulkanOperation.GetPhysicalDeviceFeatures2:
                return FeaturesPromoted(s, task, physical, f[2]);
            case DirectVulkanOperation.GetPhysicalDeviceProperties2:
                return PropertiesPromoted(s, task, physical, f[2]);
            case DirectVulkanOperation.GetPhysicalDeviceMemoryProperties2:
                if (!PlainPromotedOutput(task, f[2], DirectVulkanStruct.PhysicalDeviceMemoryProperties2)) return InitializationFailed;
                WriteMemoryProperties(s, task, physical, GuestOffset(f[2], 16));
                return Success;
            case DirectVulkanOperation.GetPhysicalDeviceFormatProperties2:
                if (!PlainPromotedOutput(task, f[3], DirectVulkanStruct.FormatProperties2)) return InitializationFailed;
                return FormatProperties(s, task, physical, (uint)f[2], GuestOffset(f[3], 16));
            case DirectVulkanOperation.GetPhysicalDeviceImageFormatProperties2:
                return QueryImageFormatPromoted(s, task, physical, f[2], f[3]);
            case DirectVulkanOperation.GetPhysicalDeviceQueueFamilyProperties2:
                return QueuesPromoted(s, task, physical, f[2], f[3]);
            case DirectVulkanOperation.GetPhysicalDeviceSparseImageFormatProperties2:
            {
                Span<byte> input = stackalloc byte[40];
                if (!ReadPromotedInput(task, f[2], DirectVulkanStruct.PhysicalDeviceSparseImageFormatInfo2, input) ||
                    U32(input, 20) > 2 || U32(input, 24) is not (1 or 2 or 4 or 8 or 16 or 32 or 64) ||
                    U32(input, 28) == 0 || U32(input, 32) > 1) return InitializationFailed;
                // No sparse features or sparse resource creation are exposed.
                WriteCount(task, f[3], 0);
                return Success;
            }
            default: return InitializationFailed;
        }
    }

    private int PropertiesPromoted(Session s, FiberTask task, nint physical, ulong output)
    {
        if (!ReadPromotedOutput(task, output, DirectVulkanStruct.PhysicalDeviceProperties2, out ulong next))
            return InitializationFailed;
        Span<ulong> nodes = stackalloc ulong[7];
        Span<DirectVulkanStruct> types = stackalloc DirectVulkanStruct[7];
        Span<byte> header = stackalloc byte[16];
        int count = 0;
        while (next != 0)
        {
            if (count == nodes.Length || (next & 7) != 0 || next == output) return InitializationFailed;
            Read(task, next, header);
            var type = (DirectVulkanStruct)U32(header, 0);
            var required = type switch
            {
                DirectVulkanStruct.PhysicalDeviceIDProperties => ExternalCapabilityMask,
                DirectVulkanStruct.PhysicalDeviceDriverProperties => GuestExtension.DriverProperties,
                DirectVulkanStruct.PhysicalDeviceMaintenance3Properties => GuestExtension.Maintenance3,
                DirectVulkanStruct.PhysicalDeviceTimelineSemaphoreProperties => GuestExtension.TimelineSemaphore,
                DirectVulkanStruct.PhysicalDevicePointClippingProperties => GuestExtension.Maintenance2,
                DirectVulkanStruct.PhysicalDeviceMultiviewProperties => GuestExtension.Multiview,
                DirectVulkanStruct.PhysicalDeviceDepthStencilResolveProperties => GuestExtension.DepthStencilResolve,
                _ => GuestExtension.None
            };
            if (required == GuestExtension.None || ((required & ExternalCapabilityMask) != 0 ? (s.InstanceExtensions & required) == 0 : (AvailableDeviceExtensions(s, physical) & required) == 0) ||
                !ReadPromotedOutput(task, next, type, out ulong following)) return InitializationFailed;
            for (int i = 0; i < count; i++)
                if (types[i] == type || nodes[i] == next) return InitializationFailed;
            nodes[count] = next; types[count++] = type; next = following;
        }
        Span<byte> root = stackalloc byte[840], native = stackalloc byte[536];
        for (int i = 0; i < count; i++)
        {
            var type = types[i];
            InitHeader(native, (uint)type);
            InitHeader(root, (uint)DirectVulkanStruct.PhysicalDeviceProperties2);
            fixed (byte* d = native, p = root)
            {
                PutPointer(root, 8, d);
                ((delegate* unmanaged<nint, void*, void>)s.Properties2)(physical, p);
            }
            if (type == DirectVulkanStruct.PhysicalDeviceIDProperties)
            {
                if (!VirtualizeExternalIdentity(native)) return InitializationFailed;
            }
            else if (type == DirectVulkanStruct.PhysicalDeviceDriverProperties)
            {
                if (U32(native, 16) != 28) return InitializationFailed;
                native[20..].Clear();
                "Podish Direct Vulkan (KosmicKrisp)\0"u8.CopyTo(native[20..]);
                "Restricted Vulkan 1.0 guest profile; promoted KHR extensions\0"u8.CopyTo(native[276..]);
            }
            else if (type == DirectVulkanStruct.PhysicalDeviceMaintenance3Properties)
            {
                Put32(native, 16, s.PhysicalProfiles[physical].DescriptorSlots);
                Put64(native, 24, s.PhysicalProfiles[physical].AllocationBytes);
            }
            else if (type == DirectVulkanStruct.PhysicalDeviceTimelineSemaphoreProperties)
                Put64(native, 16, NativeTimeline(s, physical).MaxDifference);
            else if (type == DirectVulkanStruct.PhysicalDeviceMultiviewProperties)
            {
                var capability = NativeMultiview(s, physical);
                Put32(native, 16, capability.ViewCount); Put32(native, 20, capability.InstanceIndex);
            }
            else if (type == DirectVulkanStruct.PhysicalDeviceDepthStencilResolveProperties)
            {
                var capability = NativeDepthResolve(s, physical);
                Put32(native, 16, capability.DepthModes); Put32(native, 20, capability.StencilModes);
                Put32(native, 24, capability.IndependentNone ? 1u : 0u); Put32(native, 28, capability.Independent ? 1u : 0u);
            }
            else if (type == DirectVulkanStruct.PhysicalDevicePointClippingProperties && U32(native, 16) > 1)
                return InitializationFailed;
            Write(task, GuestOffset(nodes[i], 16), native.Slice(16, DirectVulkanAbi.StructureSize(type) - 16));
        }
        Write(task, GuestOffset(output, 16), s.PhysicalProfiles[physical].GuestProperties);
        return Success;
    }

    private static int QueuesPromoted(Session s, FiberTask task, nint physical, ulong countAddress, ulong output)
    {
        var query = (delegate* unmanaged<nint, uint*, void*, void>)s.Queues;
        uint count = 0;
        query(physical, &count, null);
        if (count > MaxQueueFamilies) return InitializationFailed;
        if (output != 0)
        {
            count = Math.Min(count, ReadCount(task, countAddress));
            uint capacity = count;
            int stride = DirectVulkanAbi.StructureSize(DirectVulkanStruct.QueueFamilyProperties2);
            for (int i = 0; i < count; i++)
                if (!PlainPromotedOutput(task, GuestOffset(output, (ulong)i * (ulong)stride), DirectVulkanStruct.QueueFamilyProperties2))
                    return InitializationFailed;
            Span<byte> bytes = stackalloc byte[(int)count * 24]; bytes.Clear();
            if (count != 0)
            {
                fixed (byte* ptr = bytes) query(physical, &count, ptr);
                if (count > capacity) return InitializationFailed;
                for (int i = 0; i < count; i++)
                {
                    var entry = bytes.Slice(i * 24, 24);
                    Put32(entry, 0, U32(entry, 0) & ~8u);
                    Put32(entry, 4, Math.Min(U32(entry, 4), 1u)); // single supported queue
                    Write(task, GuestOffset(output, (ulong)i * (ulong)stride + 16), entry);
                }
            }
        }
        WriteCount(task, countAddress, count);
        return Success;
    }

    private int DispatchPromotedDevice(Session s, Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        var bit = (GuestExtension)DirectVulkanAbi.RequiredExtension(f[0]);
        if ((bit & InstanceExtensionMask) != 0 || (d.Extensions & bit) == 0) return ExtensionNotPresent;
        if (d.Lost) return DeviceLost;
        switch ((DirectVulkanOperation)f[0])
        {
            case DirectVulkanOperation.GetDeviceGroupPeerMemoryFeatures:
                // Singleton has no pair of distinct valid indices. Leave
                // the void API's output untouched; never forward invalid peer queries.
                return InitializationFailed;
            case DirectVulkanOperation.CreateRenderPass2:
                return CreateRenderPass2(s, d, task, f[2], f[3], f[4]);
            case DirectVulkanOperation.TrimCommandPool:
                return TrimPool(d, f[2], (uint)f[3]);
            case DirectVulkanOperation.GetSemaphoreCounterValue:
            case DirectVulkanOperation.SignalSemaphore:
                return DispatchTimeline(d, task, f);
            case DirectVulkanOperation.WaitSemaphores:
                return PrepareTimelineWait(null, 0, d, task, f, false, out _);
            case DirectVulkanOperation.CreateDescriptorUpdateTemplate:
                return CreateDescriptorTemplate(s, d, task, f[2], f[3], f[4]);
            case DirectVulkanOperation.DestroyDescriptorUpdateTemplate:
                return DestroyDescriptorTemplate(d, f[2], f[3]);
            case DirectVulkanOperation.UpdateDescriptorSetWithTemplate:
                return UpdateDescriptorTemplate(d, task, f[2], f[3], f[4]);
            case DirectVulkanOperation.GetDescriptorSetLayoutSupport:
                return DescriptorLayoutSupport(d, task, f[2], f[3]);
            case DirectVulkanOperation.GetBufferMemoryRequirements2:
            case DirectVulkanOperation.GetImageMemoryRequirements2:
            case DirectVulkanOperation.GetImageSparseMemoryRequirements2:
                return RequirementsPromoted(d, task, f);
            case DirectVulkanOperation.BindBufferMemory2:
            case DirectVulkanOperation.BindImageMemory2:
                return BindPromoted(d, task, f, f[0] == (ulong)DirectVulkanOperation.BindImageMemory2);
            case DirectVulkanOperation.MapMemory2:
            {
                Span<byte> input = stackalloc byte[48];
                if (!ReadPromotedInput(task, f[2], DirectVulkanStruct.MemoryMapInfo, input)) return MemoryMapFailed;
                return Map(d, task, U64(input, 24), U64(input, 32), U64(input, 40), U32(input, 16), f[3]);
            }
            case DirectVulkanOperation.UnmapMemory2:
            {
                Span<byte> input = stackalloc byte[32];
                if (!ReadPromotedInput(task, f[2], DirectVulkanStruct.MemoryUnmapInfo, input) || U32(input, 16) != 0)
                    return InitializationFailed;
                return Unmap(d, task, U64(input, 24));
            }
            default: return InitializationFailed;
        }
    }

    private static int RequirementsPromoted(Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        var op = (DirectVulkanOperation)f[0];
        var type = op switch
        {
            DirectVulkanOperation.GetBufferMemoryRequirements2 => DirectVulkanStruct.BufferMemoryRequirementsInfo2,
            DirectVulkanOperation.GetImageMemoryRequirements2 => DirectVulkanStruct.ImageMemoryRequirementsInfo2,
            _ => DirectVulkanStruct.ImageSparseMemoryRequirementsInfo2
        };
        Span<byte> input = stackalloc byte[24];
        if (!ReadPromotedInput(task, f[2], type, input)) return InitializationFailed;
        ulong token = U64(input, 16);
        MemoryRequirements requirements;
        DedicatedRequirements dedicated;
        bool imported = false;
        if (op == DirectVulkanOperation.GetBufferMemoryRequirements2)
        {
            if (!d.Buffers.TryGetValue(token, out var buffer)) return InitializationFailed;
            requirements = buffer.Requirements; dedicated = buffer.Dedicated;
        }
        else
        {
            if (!d.Images.TryGetValue(token, out var image)) return InitializationFailed;
            if (op == DirectVulkanOperation.GetImageSparseMemoryRequirements2)
            {
                WriteCount(task, f[3], 0); // all accepted images are non-sparse
                return Success;
            }
            requirements = image.Requirements; dedicated = image.Dedicated; imported = image.Imported != null;
        }
        if (!ReadPromotedOutput(task, f[3], DirectVulkanStruct.MemoryRequirements2, out ulong next)) return InitializationFailed;
        if (next != 0)
        {
            if ((d.Extensions & GuestExtension.DedicatedAllocation) == 0 || imported || Overlap(next, 24, f[3], 40) ||
                !PlainPromotedOutput(task, next, DirectVulkanStruct.MemoryDedicatedRequirements)) return InitializationFailed;
            Span<byte> flags = stackalloc byte[8];
            Put32(flags, 0, dedicated.Preferred ? 1u : 0u);
            Put32(flags, 4, dedicated.Required ? 1u : 0u);
            Write(task, GuestOffset(next, 16), flags);
        }
        Span<byte> data = stackalloc byte[24]; data.Clear();
        Put64(data, 0, requirements.Size); Put64(data, 8, requirements.Alignment); Put32(data, 16, requirements.TypeBits);
        Write(task, GuestOffset(f[3], 16), data);
        return Success;
    }

    private static int BindPromoted(Device d, FiberTask task, ReadOnlySpan<ulong> f, bool images)
    {
        uint count = (uint)f[2];
        if (count == 0 || count > (images ? MaxImages : MaxBuffers)) return InitializationFailed;
        var type = images ? DirectVulkanStruct.BindImageMemoryInfo : DirectVulkanStruct.BindBufferMemoryInfo;
        int stride = DirectVulkanAbi.StructureSize(type);
        if ((f[3] & 7) != 0) return InitializationFailed;
        Span<byte> input = stackalloc byte[(int)count * stride], native = stackalloc byte[input.Length],
            group = stackalloc byte[(int)count * 48];
        uint singleIndex = 0;
        Read(task, f[3], input);
        // Validate the entire snapshot before a single host batch call. This
        // includes overlapping new bindings, not only already-live ones.
        for (int i = 0; i < count; i++)
        {
            var b = input.Slice(i * stride, stride);
            if (U32(b, 0) != (uint)type) return InitializationFailed;
            if (U64(b, 8) != 0 && !ReadGroupBind(d, task, U64(b, 8), images,
                group.Slice(i * 48, images ? 48 : 32))) return InitializationFailed;
            ulong token = U64(b, 16), memoryToken = U64(b, 24), offset = U64(b, 32);
            ulong handle, nativeMemory, size;
            if (images)
            {
                if (!ValidateImageBinding(d, token, memoryToken, offset, out var image, out var allocation))
                    return InitializationFailed;
                handle = image.Handle; nativeMemory = allocation.Handle; size = image.Requirements.Size;
            }
            else
            {
                if (!ValidateBufferBinding(d, token, memoryToken, offset, out var buffer, out var allocation))
                    return InitializationFailed;
                handle = buffer.Handle; nativeMemory = allocation.Handle; size = buffer.Requirements.Size;
            }
            for (int j = 0; j < i; j++)
            {
                var previous = input.Slice(j * stride, stride);
                ulong other = U64(previous, 16);
                if (other == token) return InitializationFailed;
                if (U64(previous, 24) == memoryToken &&
                    (images || Overlap(offset, size, U64(previous, 32), d.Buffers[other].Requirements.Size)))
                    return InitializationFailed;
            }
            var translated = native.Slice(i * stride, stride);
            InitHeader(translated, (uint)type);
            Put64(translated, 16, handle); Put64(translated, 24, nativeMemory); Put64(translated, 32, offset);
        }
        nint proc = images ? d.BindImage2 : d.BindBuffer2;
        if (proc == 0) return FeatureNotPresent;
        // Reserve reverse-binding capacity for the complete validated
        // batch before the driver can make any native binding live.
        if (!images)
        {
            var counts = new Dictionary<ulong, int>((int)count);
            for (int i = 0; i < count; i++)
            {
                ulong memoryToken = U64(input.Slice(i * stride, stride), 24);
                counts[memoryToken] = counts.GetValueOrDefault(memoryToken) + 1;
            }
            foreach (var (memoryToken, additional) in counts)
                ReserveBufferBindings(d.Allocations[memoryToken], additional);
        }
        int rc;
        fixed (byte* p = native, g = group)
        {
            for (int i = 0; i < count; i++)
                if (U64(input.Slice(i * stride, stride), 8) != 0)
                {
                    var node = group.Slice(i * 48, images ? 48 : 32);
                    PutPointer(node, 24, U32(node, 16) == 0 ? null : &singleIndex);
                    PutPointer(native.Slice(i * stride, stride), 8, g + i * 48);
                }
            rc = ((delegate* unmanaged<nint, uint, void*, int>)proc)(d.Handle, count, p);
        }
        if (rc != Success)
        {
            // Native failure need not leave all members unbound. Quarantine
            // further resource use/free; ordered whole-device teardown alone
            // can destroy potentially bound objects before allocations.
            d.BindStateUnknown = true;
            MarkDeviceLost(d);
            return rc;
        }
        for (int i = 0; i < count; i++)
        {
            var b = input.Slice(i * stride, stride);
            ulong token = U64(b, 16), memoryToken = U64(b, 24);
            if (images)
            {
                CommitImageBinding(d.Images[token], token, d.Allocations[memoryToken], memoryToken);
            }
            else
            {
                CommitBufferBinding(d.Buffers[token], token, d.Allocations[memoryToken], memoryToken, U64(b, 32));
            }
        }
        return Success;
    }
}
#endif
