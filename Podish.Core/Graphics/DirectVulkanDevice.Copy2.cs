#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    // All six copy_commands2 calls lower to the original native 1.0
    // semantic path. Only its reviewed single-region profile is accepted;
    // no native 1.3 API or additional feature is required.
    private static int RecordCopy2(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if ((d.Extensions & GuestExtension.CopyCommands2) == 0 || !CanRecord(d, c))
            return Poison(c);
        var op = (DirectVulkanOperation)f[0];
        var (infoType, regionType, countOffset, pointerOffset, bytes) = op switch
        {
            DirectVulkanOperation.CmdCopyBuffer2 => (DirectVulkanStruct.CopyBufferInfo2, DirectVulkanStruct.BufferCopy2, 32, 40, 24),
            DirectVulkanOperation.CmdCopyImage2 => (DirectVulkanStruct.CopyImageInfo2, DirectVulkanStruct.ImageCopy2, 44, 48, 68),
            DirectVulkanOperation.CmdCopyBufferToImage2 => (DirectVulkanStruct.CopyBufferToImageInfo2, DirectVulkanStruct.BufferImageCopy2, 36, 40, 56),
            DirectVulkanOperation.CmdCopyImageToBuffer2 => (DirectVulkanStruct.CopyImageToBufferInfo2, DirectVulkanStruct.BufferImageCopy2, 40, 48, 56),
            DirectVulkanOperation.CmdBlitImage2 => (DirectVulkanStruct.BlitImageInfo2, DirectVulkanStruct.ImageBlit2, 44, 48, 80),
            DirectVulkanOperation.CmdResolveImage2 => (DirectVulkanStruct.ResolveImageInfo2, DirectVulkanStruct.ImageResolve2, 44, 48, 68),
            _ => throw new InvalidOperationException("Unexpected copy2 opcode")
        };
        Span<byte> info = stackalloc byte[DirectVulkanAbi.StructureSize(infoType)];
        Span<byte> wire = stackalloc byte[DirectVulkanAbi.StructureSize(regionType)];
        if (!ReadPromotedInput(task, f[2], infoType, info) || U32(info, countOffset) != 1 ||
            !ReadPromotedInput(task, U64(info, pointerOffset), regionType, wire)) return Poison(c);
        ReadOnlySpan<byte> region = wire.Slice(16, bytes);
        if (op == DirectVulkanOperation.CmdCopyBuffer2)
            return RecordCopyRegion(d, c, U64(info, 16), U64(info, 24), region);

        Span<ulong> args = stackalloc ulong[10]; args.Clear();
        args[2] = U64(info, 16);
        if (op == DirectVulkanOperation.CmdCopyBufferToImage2)
        {
            args[3] = U64(info, 24); args[4] = U32(info, 32); args[5] = 1;
            return CopyBufferImageRegion(d, c, args, region);
        }
        args[3] = U32(info, 24); args[4] = U64(info, 32);
        if (op == DirectVulkanOperation.CmdCopyImageToBuffer2)
        {
            args[5] = 1;
            return CopyImageRegion(d, c, args, region);
        }
        args[5] = U32(info, 40); args[6] = 1;
        if (op == DirectVulkanOperation.CmdResolveImage2)
            return ResolveColorImageRegion(d, c, args, region);
        bool blit = op == DirectVulkanOperation.CmdBlitImage2;
        if (blit) args[9] = U32(info, 56);
        return CopyImagePairRegion(d, c, args, region, blit);
    }
}
#endif
