using System.Buffers.Binary;

namespace Podish.Core.Graphics;

// Immutable, reviewed LP64 physical-device capability snapshot. Per-resource
// limits are not reservations and are independent of device/container quotas.
internal sealed class DirectVulkanPhysicalProfile
{
    internal const uint ImageSideCap = 2048, CubeSideCap = 512, ArrayLayerCap = 256, AllocationCountCap = 2048,
        PushBytesCap = 128, DescriptorSlotsCap = 1024, DescriptorSetsCap = 4, ColorAttachmentCap = 8;
    internal const uint VertexAttributeCap = 16, VertexBindingCap = 16, VertexStrideCap = 2048, VertexOffsetCap = 2047;
    internal const uint UniformDescriptorCap = 72, InputAttachmentCap = 4;
    internal const uint VaryingLocationCap = 16, VaryingComponentCap = 64;
    internal const uint VertexElementsCap = 1024, IndexElementsCap = 3072;
    internal const ulong AllocationBytesCap = 32UL * 1024 * 1024, BufferBytesCap = 16UL * 1024 * 1024;

    internal readonly record struct MemoryType(uint Flags, uint HeapIndex, ulong HeapSize);

    private readonly byte[] _nativeProperties, _guestProperties, _memory;
    private readonly MemoryType[] _memoryTypes;
    internal ReadOnlySpan<MemoryType> MemoryTypes => _memoryTypes;
    internal readonly uint NativeAllocationCount, AllocationCount, ImageSide, CubeSide, ArrayLayers,
        FramebufferWidth, FramebufferHeight, ViewportWidth, ViewportHeight, PushBytes, DescriptorSlots, DescriptorSets, ColorAttachments, FramebufferLayers, TexelElements, UniformRange, StorageRange;
    internal readonly uint DynamicUniforms, DynamicStorages;
    internal readonly uint VertexAttributes, VertexBindings, VertexStride, VertexAttributeOffset, MaxDrawIndex, VertexOutputComponents, FragmentInputComponents;
    internal readonly ulong AllocationBytes, BufferBytes;
    internal readonly bool NativePointOne, NativeLineOne;
    internal uint NativeApi => U32(_nativeProperties, 0);
    internal ReadOnlySpan<byte> NativeProperties => _nativeProperties;
    internal ReadOnlySpan<byte> GuestProperties => _guestProperties;
    internal ReadOnlySpan<byte> NativeMemoryProperties => _memory;

    private DirectVulkanPhysicalProfile(ReadOnlySpan<byte> properties, ReadOnlySpan<byte> memory,
        uint nativeDescriptorSlots, ulong nativeAllocationBytes, MemoryType[] types)
    {
        _nativeProperties = properties.ToArray();
        _guestProperties = properties.ToArray();
        _memory = memory.ToArray();
        _memoryTypes = types;
        NativeAllocationCount = U32(properties, 332);
        // Preserve independent bridge-owned native backing headroom even
        // if a future host's native allocation count is below our cap. The
        // combined native allocation limit includes both kinds of objects.
        uint reserved = Math.Min(DirectVulkanMemoryBudget.InternalAllocationCap, NativeAllocationCount - 1);
        AllocationCount = Clamp(332, Math.Min(AllocationCountCap, NativeAllocationCount - reserved));
        ImageSide = Clamp(300, ImageSideCap);
        CubeSide = Clamp(308, Math.Min(ImageSide, CubeSideCap));
        ArrayLayers = Clamp(312, ArrayLayerCap);
        PushBytes = Clamp(328, PushBytesCap);
        DescriptorSlots = Math.Min(nativeDescriptorSlots, DescriptorSlotsCap);
        AllocationBytes = Math.Min(nativeAllocationBytes, AllocationBytesCap);
        BufferBytes = Math.Min(AllocationBytes, BufferBytesCap);
        TexelElements = Clamp(316, (uint)(BufferBytes / 4));
        UniformRange = Clamp(320, (uint)BufferBytes);
        StorageRange = Clamp(324, (uint)BufferBytes);
        FramebufferWidth = Clamp(660, ImageSide);
        FramebufferHeight = Clamp(664, ImageSide);
        ViewportWidth = Clamp(576, ImageSide);
        ViewportHeight = Clamp(580, ImageSide);
        DescriptorSets = Clamp(360, DescriptorSetsCap); // maxBoundDescriptorSets
        uint pipelineSlots = DescriptorSlots * DescriptorSets;
        // Previously the raw native descriptor limits escaped into the
        // guest snapshot (often >1 million). Publish only bounded layout
        // capacity, and track actual statically consumed shader capacity
        // separately. The large SSBO layout is retained for the verified
        // 1024-element + output sparse-array path.
        Clamp(368, Math.Min(UniformDescriptorCap, pipelineSlots));
        uint uniformTotal = Clamp(396, Math.Min(UniformDescriptorCap, pipelineSlots));
        Clamp(364, Math.Min(48u, pipelineSlots)); Clamp(392, Math.Min(96u, pipelineSlots));
        Clamp(376, Math.Min(48u, pipelineSlots)); Clamp(412, Math.Min(96u, pipelineSlots));
        Clamp(372, Math.Min(1025u, pipelineSlots)); uint storageTotal = Clamp(404, Math.Min(1025u, pipelineSlots));
        Clamp(380, Math.Min(2u, pipelineSlots)); Clamp(416, Math.Min(2u, pipelineSlots));
        uint inputCap = Math.Min(InputAttachmentCap, Math.Min(pipelineSlots,
            Math.Min(U32(properties, 688), Math.Min(U32(properties, 500), U32(properties, 508)))));
        Clamp(384, inputCap); Clamp(420, inputCap); // N color outputs -> N input attachments, then one independent output
        Clamp(388, Math.Min(1025u, pipelineSlots + ColorAttachmentCap));
        DynamicUniforms = Clamp(400, Math.Min(8, Math.Min(DescriptorSlots, uniformTotal)));
        DynamicStorages = Clamp(408, Math.Min(4, Math.Min(DescriptorSlots, storageTotal)));
        VertexAttributes = Clamp(424, VertexAttributeCap);
        VertexBindings = Clamp(428, VertexBindingCap);
        VertexAttributeOffset = Clamp(432, VertexOffsetCap);
        VertexStride = Clamp(436, VertexStrideCap);
        MaxDrawIndex = Clamp(556, VertexElementsCap - 1);
        VertexOutputComponents = Clamp(440, VaryingComponentCap);
        FragmentInputComponents = Clamp(496, VaryingComponentCap);
        NativePointOne = UnitRange(properties, 740);
        NativeLineOne = UnitRange(properties, 748);
        if (NativePointOne) ClampUnitRange(740);
        if (NativeLineOne) ClampUnitRange(748);
        // The compute profile validates only these reviewed local shapes;
        // no larger native size or invocation count is exposed.
        uint nativeInvocations = U32(properties, 528), nativeX = U32(properties, 532),
            nativeY = U32(properties, 536), nativeZ = U32(properties, 540);
        bool lineCompute = new DirectVulkanComputeWorkgroup(8, 1, 1).FitsNative(nativeInvocations, nativeX, nativeY, nativeZ);
        bool tileCompute = new DirectVulkanComputeWorkgroup(4, 4, 1).FitsNative(nativeInvocations, nativeX, nativeY, nativeZ);
        bool wideCompute = new DirectVulkanComputeWorkgroup(16, 8, 1).FitsNative(nativeInvocations, nativeX, nativeY, nativeZ);
        Clamp(512, wideCompute ? DirectVulkanWorkgroupArrayState.WideByteCap : DirectVulkanWorkgroupArrayState.SmallByteCap);
        Clamp(528, wideCompute ? 128u : tileCompute ? 16u : lineCompute ? 8u : 1u); // maxComputeWorkGroupInvocations
        Clamp(532, wideCompute ? 16u : lineCompute ? 8u : tileCompute ? 4u : 1u); // maxComputeWorkGroupSize[0]
        Clamp(536, wideCompute ? 8u : tileCompute ? 4u : 1u); Clamp(540, 1);
        Clamp(572, 1); // maxViewports
        FramebufferLayers = Clamp(668, ArrayLayers); // ordinary framebuffer layers (not multiview view count)
        ColorAttachments = Math.Min(ColorAttachmentCap, Math.Min(U32(properties, 688), Math.Min(U32(properties, 500), U32(properties, 508))));
        Clamp(688, ColorAttachments); // maxColorAttachments
        Clamp(500, ColorAttachments); // maxFragmentOutputAttachments
        BinaryPrimitives.WriteUInt32LittleEndian(_guestProperties, 1u << 22); // guest 1.0
    }

    private static bool UnitRange(ReadOnlySpan<byte> properties, int offset)
    {
        float min = BitConverter.UInt32BitsToSingle(U32(properties, offset)),
            max = BitConverter.UInt32BitsToSingle(U32(properties, offset + 4));
        return float.IsFinite(min) && float.IsFinite(max) && min <= 1 && max >= 1;
    }

    private void ClampUnitRange(int offset)
    {
        // largePoints/wideLines are not enabled in the guest base feature
        // policy. Only the verified core size/width one is exposed.
        BinaryPrimitives.WriteUInt32LittleEndian(_guestProperties.AsSpan(offset), 0x3f800000);
        BinaryPrimitives.WriteUInt32LittleEndian(_guestProperties.AsSpan(offset + 4), 0x3f800000);
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static ulong U64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);
    private uint Clamp(int offset, uint cap)
    {
        uint value = Math.Min(U32(_nativeProperties, offset), cap);
        BinaryPrimitives.WriteUInt32LittleEndian(_guestProperties.AsSpan(offset), value);
        return value;
    }

    internal static bool TryCreate(ReadOnlySpan<byte> properties, ReadOnlySpan<byte> memory,
        uint nativeDescriptorSlots, ulong nativeAllocationBytes, out DirectVulkanPhysicalProfile profile)
    {
        profile = null!;
        if (properties.Length != 824 || memory.Length != 520 ||
            U32(properties, 0) < ((1u << 22) | (1u << 12)) ||
            nativeDescriptorSlots == 0 || nativeAllocationBytes == 0 ||
            U32(properties, 300) == 0 || U32(properties, 312) == 0 ||
            U32(properties, 328) == 0 || U32(properties, 332) == 0 ||
            U32(properties, 576) == 0 || U32(properties, 580) == 0 ||
            U32(properties, 660) == 0 || U32(properties, 664) == 0 ||
            U32(properties, 668) == 0 || U32(properties, 688) == 0 || U32(properties, 500) == 0 || U32(properties, 508) == 0)
            return false;
        uint types = U32(memory, 0), heaps = U32(memory, 260);
        if (types is 0 or > 32 || heaps is 0 or > 16) return false;
        var values = new MemoryType[types];
        for (int i = 0; i < values.Length; i++)
        {
            uint flags = U32(memory, 4 + i * 8), heap = U32(memory, 8 + i * 8);
            if (heap >= heaps) return false;
            ulong size = U64(memory, 264 + (int)heap * 16);
            if (size == 0) return false;
            values[i] = new(flags, heap, size);
        }
        profile = new(properties, memory, nativeDescriptorSlots, nativeAllocationBytes, values);
        return true;
    }
}
