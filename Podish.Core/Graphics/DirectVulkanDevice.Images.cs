#if PODISH_NATIVE_VULKAN
using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const uint Rgba8 = DirectVulkanTextureCopyLayout.Rgba8, Image2D = 1, ColorAttachment = 16, SampledImage = 4, StorageImage = 8, Depth16 = 124, Depth32 = 126, DepthStencil = 130, DepthAttachment = 32, TransientAttachment = 64, InputAttachment = 128;
    private const uint Undefined = 0, GeneralLayout = 1, ColorLayout = 2, DepthLayout = 3, ShaderReadLayout = 5, TransferSrcLayout = 6, TransferDstLayout = 7;
    private const uint ColorStage = 0x400, ColorWrite = 0x100, TopStage = 1, DepthStage = 0x300, DepthAccess = 0x600;
    private const uint IgnoredFamily = uint.MaxValue;
    private const int MaxImages = 8, FormatNotSupported = -11;
    private const uint TextureMipCap = 4, CubeCompatible = 0x10;

    private sealed class Image(ulong handle, uint width, uint height, uint usage, uint tiling, MemoryRequirements requirements, uint samples, uint format, uint layers = 1, DedicatedRequirements dedicated = default, uint mips = 1, uint flags = 0)
    {
        internal readonly ulong Handle = handle;
        internal readonly uint Width = width, Height = height, Usage = usage, Tiling = tiling, Samples = samples, Format = format, Layers = layers, Mips = mips;
        internal readonly uint Flags = flags;
        internal uint Aspect => FormatAspect(Format);
        internal readonly MemoryRequirements Requirements = requirements;
        internal readonly DedicatedRequirements Dedicated = dedicated;
        internal ulong MemoryToken;
        internal ImportedImage? Imported;
        internal bool Bound => MemoryToken != 0 || Imported != null;
        internal uint Layout;
        internal bool Defined;
        // Owned multi-subresource optimal images share one per-cell
        // layout/definition model for transfers, sampling and attachments.
        // Single-subresource/linear/PGR1 paths retain their original identity.
        internal readonly ImageState[]? SubresourceStates =
            tiling == 0 && (mips > 1 || layers > 1) ? new ImageState[mips * layers] : null;
        internal ImageState State(int index) => SubresourceStates == null ? new(Layout, Defined) : SubresourceStates[index];
        internal void SetState(int index, uint layout, bool defined)
        {
            if (SubresourceStates == null) { Layout = layout; Defined = defined; }
            else SubresourceStates[index] = new(layout, defined);
        }
        internal int Subresource(uint mip, uint layer) => SubresourceStates == null ? -1 : (int)(mip * Layers + layer);
        internal uint MipWidth(uint mip) => Math.Max(1u, Width >> (int)mip);
        internal uint MipHeight(uint mip) => Math.Max(1u, Height >> (int)mip);
    }

    private readonly record struct ImageState(uint Layout, bool Defined);
    private readonly record struct ImageSelection(uint Mip, uint Levels, uint Layer, uint Layers);

    private sealed class ImageUse(ulong token, uint initialLayout, bool initialDefined, ulong epoch, int subresource = -1)
    {
        internal readonly ulong Token = token;
        internal readonly uint InitialLayout = initialLayout;
        internal readonly bool InitialDefined = initialDefined;
        internal readonly ulong Epoch = epoch;
        internal readonly int Subresource = subresource;
        internal uint Layout = initialLayout;
        internal bool Defined = initialDefined, Rendered, DepthReady;
    }

    private sealed partial class Device
    {
        internal nint CreateImage, DestroyImage, ImageRequirements, BindImage, ClearImage, CopyImageToBuffer, ClearDepthStencil;
        internal nint ImageFormatQuery, Physical;
        internal nint CopyBufferToImage, CopyImageRegion, BlitImage, ImageSubresourceLayout, ResolveImage;
        internal uint OptimalFormatFeatures, LinearFormatFeatures, BufferFormatFeatures, VertexFormatFeatures;
        internal readonly Dictionary<ulong, Image> Images = [];
        internal readonly Dictionary<uint, uint> ExtraTextureFeatures = [];
        internal readonly HashSet<uint> DepthComparisonFormats = [];
        internal uint OptimalFeatures(uint format) => format == Rgba8 ? OptimalFormatFeatures : ExtraTextureFeatures.GetValueOrDefault(format);
    }

    private static void Put32(Span<byte> b, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b[offset..], value);
    private static void Put64(Span<byte> b, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(b[offset..], value);
    private static float F32(ReadOnlySpan<byte> b, int offset) => BitConverter.UInt32BitsToSingle(U32(b, offset));
    private static bool ColorValue(ReadOnlySpan<byte> b, uint format = Rgba8)
    {
        float min = format == DirectVulkanTextureCopyLayout.Rgba16Float ? -65504f : 0;
        float max = format == DirectVulkanTextureCopyLayout.Rgba16Float ? 65504f : 1;
        for (int i = 0; i < 16; i += 4)
        {
            float v = F32(b, i);
            if (!float.IsFinite(v) || v < min || v > max) return false;
        }
        return true;
    }

    private static bool Header(ReadOnlySpan<byte> b, uint type) => U32(b, 0) == type && U64(b, 8) == 0;
    private static bool DepthOnlyFormat(uint format) => format is Depth16 or Depth32;
    private static bool DepthFormat(uint format) => DepthOnlyFormat(format) || format == DepthStencil;
    private static uint FormatAspect(uint format) => DepthOnlyFormat(format) ? 2u : format == DepthStencil ? 6u : 1u;
    private static bool TextureFormat(uint format) => DirectVulkanTextureCopyLayout.IsTexture(format);
    private static bool OrdinaryColorFormat(uint format) => TextureFormat(format) && !DirectVulkanTextureCopyLayout.IsCompressed(format);
    private static bool ImageUsage(uint usage, uint format) => format switch
    {
        Rgba8 => usage == (ColorAttachment | TransientAttachment) ||
            usage != 0 && ((usage & StorageImage) != 0
                ? (usage & ~(StorageImage | TransferSource | TransferDestination | SampledImage)) == 0
                : (usage & ~(TransferSource | TransferDestination | ColorAttachment | SampledImage | InputAttachment)) == 0 &&
                    ((usage & InputAttachment) == 0 || (usage & ColorAttachment) != 0)),
        Depth16 or Depth32 => usage != 0 && (usage & ~(DepthAttachment | TransferDestination | SampledImage)) == 0,
        DepthStencil => usage != 0 && (usage & ~(DepthAttachment | TransferDestination)) == 0,
        _ => TextureFormat(format) && usage != 0 && (usage & ~(TransferSource | TransferDestination | SampledImage |
            (OrdinaryColorFormat(format) ? ColorAttachment : 0u))) == 0
    };
    private static bool TextureDomain(uint format, uint tiling, uint usage) =>
        TextureFormat(format) && tiling == 0 && (usage & SampledImage) != 0 &&
        (usage & ~(SampledImage | TransferSource | TransferDestination)) == 0;

    private static bool ReadImageSelection(ReadOnlySpan<byte> b, Image image, out ImageSelection selected)
    {
        selected = default;
        if (image.SubresourceStates == null)
        {
            if (!WholeRange(b, image.Aspect, image.Layers)) return false;
            selected = new(0, 1, 0, image.Layers);
            return true;
        }
        uint mip = U32(b, 4), levels = U32(b, 8), layer = U32(b, 12), layers = U32(b, 16);
        if (U32(b, 0) != image.Aspect || mip >= image.Mips || layer >= image.Layers) return false;
        if (levels == uint.MaxValue) levels = image.Mips - mip;
        if (layers == uint.MaxValue) layers = image.Layers - layer;
        if (levels == 0 || levels > image.Mips - mip || layers == 0 || layers > image.Layers - layer) return false;
        selected = new(mip, levels, layer, layers);
        return true;
    }

    private static void WriteImageSelection(Span<byte> b, Image image, ImageSelection selected)
    {
        Put32(b, 0, image.Aspect); Put32(b, 4, selected.Mip); Put32(b, 8, selected.Levels);
        Put32(b, 12, selected.Layer); Put32(b, 16, selected.Layers);
    }

    // A native operation may select a bounded contiguous range. Project and
    // validate each cell before any native recording. An unsuccessful
    // operation poisons the command, so partially tracked cells cannot submit.
    private static bool TrackImageSelection(Device d, CommandBuffer c, Image image, ulong token, uint layout,
        ImageSelection selected, bool requireDefined = false, bool define = false, uint? next = null)
    {
        bool Track(int index)
        {
            var use = UseImage(d, c, image, token, layout, index);
            if (use == null || requireDefined && !use.Defined) return false;
            if (define) use.Defined = true;
            if (next is { } target)
            {
                use.Layout = target;
                use.DepthReady = AttachmentDepthLayout(target);
            }
            return true;
        }
        if (image.SubresourceStates == null) return Track(-1);
        for (uint mip = selected.Mip; mip < selected.Mip + selected.Levels; mip++)
            for (uint layer = selected.Layer; layer < selected.Layer + selected.Layers; layer++)
                if (!Track(image.Subresource(mip, layer))) return false;
        return true;
    }

    private static bool WholeColorRange(ReadOnlySpan<byte> b, uint layers = 1) => WholeRange(b, 1, layers);
    private static bool WholeRange(ReadOnlySpan<byte> b, uint aspect, uint layers = 1) => U32(b, 0) == aspect && U32(b, 4) == 0 &&
        U32(b, 8) is 1 or uint.MaxValue && U32(b, 12) == 0 && (U32(b, 16) == layers || U32(b, 16) == uint.MaxValue);
    private static void ColorRange(Span<byte> b, uint layers = 1) => ImageRange(b, 1, layers);
    private static void ImageRange(Span<byte> b, uint aspect, uint layers = 1)
    {
        b[..20].Clear();
        Put32(b, 0, aspect); Put32(b, 8, 1); Put32(b, 16, layers);
    }

    private int FormatProperties(Session s, FiberTask task, nint physical, uint format, ulong output)
    {
        Span<byte> p = stackalloc byte[12];
        p.Clear();
        if (s.FormatProperties != 0 && !TextureFormat(format) && DirectVulkanVertexFormats.TryGet(format, out _, out _))
        {
            fixed (byte* ptr = p) ((delegate* unmanaged<nint, uint, void*, void>)s.FormatProperties)(physical, format, ptr);
            uint buffer = U32(p, 8) & 0x40u; p.Clear(); Put32(p, 8, buffer);
        }
        else if (s.FormatProperties != 0 && format == Rgba8)
        {
            fixed (byte* ptr = p) ((delegate* unmanaged<nint, uint, void*, void>)s.FormatProperties)(physical, format, ptr);
            uint linear = U32(p, 0) & 0xcc00u, optimal = U32(p, 4) & 0xdd83u, buffer = U32(p, 8) & 0x58u;
            p.Clear(); Put32(p, 0, linear); Put32(p, 4, optimal); Put32(p, 8, buffer);
        }
        else if (s.FormatProperties != 0 && TextureFormat(format))
        {
            fixed (byte* ptr = p) ((delegate* unmanaged<nint, uint, void*, void>)s.FormatProperties)(physical, format, ptr);
            uint optimal = U32(p, 4) & (OrdinaryColorFormat(format) ? 0xd181u : 0xd401u);
            p.Clear(); Put32(p, 4, optimal);
        }
        else if (s.FormatProperties != 0 && DepthFormat(format))
        {
            fixed (byte* ptr = p) ((delegate* unmanaged<nint, uint, void*, void>)s.FormatProperties)(physical, format, ptr);
            uint optimal = U32(p, 4) & (DepthOnlyFormat(format) ? 0x9201u : 0x8200u);
            p.Clear(); Put32(p, 4, optimal);
        }
        if (NativeMaintenance1(s, physical) == NativeMaintenance1Path.None)
        {
            // Transfer feature bits belong to maintenance1/core 1.1.
            Put32(p, 0, U32(p, 0) & ~0xc000u);
            Put32(p, 4, U32(p, 4) & ~0xc000u);
        }
        Write(task, output, p);
        return Success;
    }

    private static int ImageFormat(DirectVulkanPhysicalProfile profile, nint proc, nint physical, uint usage, uint tiling, Span<byte> p, uint format = Rgba8, uint flags = 0)
    {
        if (proc == 0 || !ImageUsage(usage, format) || tiling > 1 || (DepthFormat(format) && tiling != 0) || (tiling == 1 && (usage & ~(TransferSource | TransferDestination)) != 0)) return FormatNotSupported;
        if (format != Rgba8 && format != DepthStencil && (tiling != 0 || flags != 0)) return FormatNotSupported;
        if ((usage & (StorageImage | InputAttachment)) != 0 && (format != Rgba8 || tiling != 0 || flags != 0)) return FormatNotSupported;
        if (flags != 0 && (flags != CubeCompatible || !TextureDomain(format, tiling, usage) ||
            profile.CubeSide == 0 || profile.ArrayLayers < 6)) return FormatNotSupported;
        p.Clear();
        int rc;
        fixed (byte* ptr = p)
            rc = ((delegate* unmanaged<nint, uint, uint, uint, uint, uint, void*, int>)proc)
                (physical, format, Image2D, tiling, usage, flags, ptr);
        if (rc != Success) return rc;
        if (U32(p, 0) == 0 || U32(p, 4) == 0 || U32(p, 8) == 0 || U32(p, 12) == 0 ||
            U32(p, 16) == 0 || (U32(p, 20) & 1) == 0) return FormatNotSupported;
        uint side = flags == CubeCompatible ? profile.CubeSide : profile.ImageSide;
        if (flags == CubeCompatible && U32(p, 16) < 6) return FormatNotSupported;
        Put32(p, 0, Math.Min(U32(p, 0), side)); Put32(p, 4, Math.Min(U32(p, 4), side));
        Put32(p, 8, 1); Put32(p, 12, TextureDomain(format, tiling, usage) ? Math.Min(U32(p, 12), TextureMipCap) : 1u); uint layerCap = tiling == 1 || (usage & (StorageImage | InputAttachment)) != 0 ? 1u : profile.ArrayLayers;
        if (DepthOnlyFormat(format)) layerCap = (usage & SampledImage) != 0 ? Math.Min(layerCap, 4u) : 1u;
        Put32(p, 16, Math.Min(U32(p, 16), layerCap)); Put32(p, 20, U32(p, 20) & (tiling == 0 && (format == Rgba8 && (usage & ColorAttachment) != 0 && (usage & (SampledImage | TransientAttachment | InputAttachment)) == 0 || DepthFormat(format) && (usage & DepthAttachment) != 0 && (usage & SampledImage) == 0) ? 5u : 1u));
        Put64(p, 24, Math.Min(U64(p, 24), profile.AllocationBytes));
        return Success;
    }

    private static int QueryImageFormat(Session s, FiberTask task, nint physical, ReadOnlySpan<ulong> f)
    {
        if (!TextureFormat((uint)f[2]) && !DepthFormat((uint)f[2]) || (uint)f[3] != Image2D || (uint)f[4] > 1)
            return FormatNotSupported;
        Span<byte> p = stackalloc byte[32];
        int rc = ImageFormat(s.PhysicalProfiles[physical], s.ImageFormatProperties, physical, (uint)f[5], (uint)f[4], p, (uint)f[2], (uint)f[6]);
        if (rc == Success) Write(task, f[8], p);
        return rc;
    }

    private bool NativeDepthComparison(Session s, nint physical, uint format)
    {
        uint api = Math.Min(s.NativeApi, s.PhysicalProfiles[physical].NativeApi);
        if (api < Version13 && !HasNativeDeviceExtension(s.Instance, physical, "VK_KHR_format_feature_flags2\0"u8))
            return false;
        nint proc = Proc(s.Instance, "vkGetPhysicalDeviceFormatProperties2\0"u8);
        if (proc == 0) return false;
        // VkFormatProperties2 / VkFormatProperties3 LP64 native snapshots.
        Span<byte> root = stackalloc byte[32], features = stackalloc byte[40];
        InitHeader(root, 1000059002); InitHeader(features, 1000360000);
        fixed (byte* r = root, f = features)
        {
            PutPointer(root, 8, f);
            ((delegate* unmanaged<nint, uint, void*, void>)proc)(physical, format, r);
        }
        return (U64(features, 24) & 0x200000000UL) != 0;
    }

    private bool InitializeImages(Session s, Device d, nint physical)
    {
        d.Physical = physical;
        d.ImageFormatQuery = s.ImageFormatProperties;
        d.CreateImage = DeviceProc(s, d.Handle, "vkCreateImage\0"u8);
        d.DestroyImage = DeviceProc(s, d.Handle, "vkDestroyImage\0"u8);
        d.ImageRequirements = DeviceProc(s, d.Handle, "vkGetImageMemoryRequirements\0"u8);
        d.BindImage = DeviceProc(s, d.Handle, "vkBindImageMemory\0"u8);
        d.ClearDepthStencil = DeviceProc(s, d.Handle, "vkCmdClearDepthStencilImage\0"u8);
        d.ClearImage = DeviceProc(s, d.Handle, "vkCmdClearColorImage\0"u8);
        d.CopyImageToBuffer = DeviceProc(s, d.Handle, "vkCmdCopyImageToBuffer\0"u8);
        d.CopyBufferToImage = DeviceProc(s, d.Handle, "vkCmdCopyBufferToImage\0"u8);
        d.CopyImageRegion = DeviceProc(s, d.Handle, "vkCmdCopyImage\0"u8);
        d.BlitImage = DeviceProc(s, d.Handle, "vkCmdBlitImage\0"u8);
        d.ResolveImage = DeviceProc(s, d.Handle, "vkCmdResolveImage\0"u8);
        d.ImageSubresourceLayout = DeviceProc(s, d.Handle, "vkGetImageSubresourceLayout\0"u8);
        Span<byte> features = stackalloc byte[12]; features.Clear();
        if (s.FormatProperties == 0) return false;
        fixed (byte* p = features)
            ((delegate* unmanaged<nint, uint, void*, void>)s.FormatProperties)(physical, Rgba8, p);
        d.OptimalFormatFeatures = U32(features, 4);
        d.LinearFormatFeatures = U32(features, 0);
        d.BufferFormatFeatures = U32(features, 8);
        foreach (var layout in DirectVulkanTextureCopyLayout.ExtraFormats)
        {
            uint format = layout.Format;
            features.Clear();
            fixed (byte* p = features)
                ((delegate* unmanaged<nint, uint, void*, void>)s.FormatProperties)(physical, format, p);
            d.ExtraTextureFeatures.Add(format, U32(features, 4));
        }
        foreach (uint format in new uint[] {Depth16, Depth32})
        {
            features.Clear();
            fixed (byte* p = features)
                ((delegate* unmanaged<nint, uint, void*, void>)s.FormatProperties)(physical, format, p);
            // Native sampled-linear feature gates hardware depth compare
            // filtering at descriptor consumption.
            d.ExtraTextureFeatures.Add(format, U32(features, 4) & 0x9201u);
            if ((U32(features, 4) & 1) != 0 && NativeDepthComparison(s, physical, format))
                d.DepthComparisonFormats.Add(format);
        }
        var vertexFormats = DirectVulkanVertexFormats.All;
        for (int i = 0; i < vertexFormats.Length; i++)
        {
            uint format = vertexFormats[i].Format;
            uint bufferFeatures = d.BufferFormatFeatures;
            if (format != Rgba8)
            {
                features.Clear();
                fixed (byte* p = features)
                    ((delegate* unmanaged<nint, uint, void*, void>)s.FormatProperties)(physical, format, p);
                bufferFeatures = U32(features, 8);
            }
            if ((bufferFeatures & 0x40u) != 0) d.VertexFormatFeatures |= 1u << i;
        }
        return d.ImageFormatQuery != 0 && d.CreateImage != 0 && d.DestroyImage != 0 && d.ImageRequirements != 0 &&
            d.BindImage != 0 && d.ClearDepthStencil != 0 && d.ClearImage != 0 && d.CopyImageToBuffer != 0 &&
            d.CopyBufferToImage != 0 && d.CopyImageRegion != 0 && d.BlitImage != 0 && d.ImageSubresourceLayout != 0 && d.ResolveImage != 0;
    }

    private int DispatchImages(Session s, Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        switch ((DirectVulkanOperation)f[0])
        {
            case DirectVulkanOperation.GetImageSubresourceLayout:
                return d.Lost ? DeviceLost : GetSubresourceLayout(d, task, f[2], f[3], f[4]);
            case DirectVulkanOperation.CreateImage:
                return d.Lost ? DeviceLost : CreateImage(s, d, task, f[2], f[3], f[4]);
            case DirectVulkanOperation.DestroyImage:
                if (f[3] != 0) return InitializationFailed;
                if (f[2] == 0) return Success;
                if (PendingImage(d, f[2]) || ReferencedByGraphics(d, f[2]) || !d.Images.Remove(f[2], out var removed)) return InitializationFailed;
                foreach (var command in d.Commands.Values)
                    foreach (var use in command.UsedImages)
                        if (use.Token == f[2]) command.State = CommandState.Invalid;
                DestroyImage(d, f[2], removed);
                return Success;
            case DirectVulkanOperation.GetImageMemoryRequirements:
                if (!d.Images.TryGetValue(f[2], out var image)) return InitializationFailed;
                Span<byte> p = stackalloc byte[24];
                p.Clear(); Put64(p, 0, image.Requirements.Size); Put64(p, 8, image.Requirements.Alignment);
                Put32(p, 16, image.Requirements.TypeBits); Write(task, f[3], p);
                return Success;
            case DirectVulkanOperation.BindImageMemory:
                return d.Lost ? DeviceLost : BindImage(d, f[2], f[3], f[4]);
            case DirectVulkanOperation.GetImageSparseMemoryRequirements:
                // All accepted images are non-sparse (creation flags zero).
                if (!d.Images.ContainsKey(f[2])) return InitializationFailed;
                WriteCount(task, f[3], 0);
                return Success;
            default:
                return DispatchGraphics(s, d, task, f);
        }
    }

    private int CreateImage(Session s, Device d, FiberTask task, ulong address, ulong allocator, ulong output)
    {
        if (allocator != 0 || d.Images.Count >= MaxImages) return InitializationFailed;
        Span<byte> b = stackalloc byte[88];
        Read(task, address, b);
        if (U64(b, 8) != 0)
            return d.ExtensionQueueBusy ? FeatureNotPresent : CreateNativeBufferImage(s, d, task, b, output);
        uint width = U32(b, 28), height = U32(b, 32), samples = U32(b, 48), format = U32(b, 24), usage = U32(b, 56), tiling = U32(b, 52), layers = U32(b, 44), mips = U32(b, 40);
        uint flags = U32(b, 16);
        if (!Header(b, 14) || flags is not (0 or CubeCompatible) || U32(b, 20) != Image2D || !TextureFormat(format) && !DepthFormat(format) ||
            width == 0 || width > d.Profile.ImageSide || height == 0 || height > d.Profile.ImageSide || U32(b, 36) != 1 ||
            mips == 0 || mips > TextureMipCap || mips > 1 && (!TextureDomain(format, tiling, usage) || samples != 1) || layers == 0 || layers > d.Profile.ArrayLayers || samples is not (1 or 4) || tiling > 1 ||
            !ImageUsage(usage, format) || U32(b, 60) != 0 || U32(b, 64) != 0 || U32(b, 80) != Undefined)
            return FormatNotSupported;
        if ((usage & InputAttachment) != 0 && (format != Rgba8 || tiling != 0 || layers != 1 || mips != 1 || samples != 1 || flags != 0)) return FormatNotSupported;
        if ((usage & StorageImage) != 0 && (format != Rgba8 || tiling != 0 || layers != 1 || mips != 1 || samples != 1 || flags != 0 || (d.OptimalFeatures(format) & 2u) == 0)) return FormatNotSupported;
        if ((usage & SampledImage) != 0 && (TextureFormat(format) || DepthOnlyFormat(format)) && (d.OptimalFeatures(format) & 1u) == 0 ||
            (usage & ColorAttachment) != 0 && (d.OptimalFeatures(format) & 0x80u) == 0) return FormatNotSupported;
        if (flags == CubeCompatible && (width != height || layers < 6 || samples != 1)) return FormatNotSupported;
        Span<byte> props = stackalloc byte[32];
        int rc = ImageFormat(d.Profile, d.ImageFormatQuery, d.Physical, usage, tiling, props, format, flags);
        if (rc != Success) return rc;
        if (width > U32(props, 0) || height > U32(props, 4) || layers > U32(props, 16) || mips > U32(props, 12) ||
            mips > 1 + System.Numerics.BitOperations.Log2(Math.Max(width, height)) || (U32(props, 20) & samples) == 0) return FormatNotSupported;
        WriteToken(task, output, 0);
        ulong token = Token((uint)s.Token);
        b.Clear(); Put32(b, 0, 14); Put32(b, 16, flags); Put32(b, 20, Image2D); Put32(b, 24, format);
        Put32(b, 28, width); Put32(b, 32, height); Put32(b, 36, 1);
        Put32(b, 40, mips); Put32(b, 44, layers); Put32(b, 48, samples); Put32(b, 52, tiling); Put32(b, 56, usage);
        ulong native = 0;
        fixed (byte* ptr = b)
            rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)d.CreateImage)(d.Handle, ptr, null, &native);
        if (rc != Success) return rc;
        if (native == 0) return InitializationFailed;
        try
        {
            if (!QueryDedicatedRequirements(d, native, true, out var req, out var dedicated) ||
                dedicated.Required && (d.Extensions & GuestExtension.DedicatedAllocation) == 0)
                return FormatNotSupported;
            uint types = 0;
            for (int i = 0; i < d.MemoryTypes.Length; i++)
                if ((d.MemoryTypes[i].Flags & ~0xfu) == 0 ||
                    (usage & TransientAttachment) != 0 && d.MemoryTypes[i].Flags == (1 | LazyMemory))
                    types |= 1u << i;
            req.TypeBits &= types;
            if (req.Size == 0 || req.Size > d.Profile.AllocationBytes || !IsPowerOfTwo(req.Alignment) || req.TypeBits == 0)
                return FormatNotSupported;
            d.Images.Add(token, new Image(native, width, height, usage, tiling, req, samples, format, layers, dedicated, mips, flags));
            WriteToken(task, output, token);
            native = 0;
            return Success;
        }
        finally
        {
            if (native != 0)
            {
                d.Images.Remove(token);
                ((delegate* unmanaged<nint, ulong, void*, void>)d.DestroyImage)(d.Handle, native, null);
            }
        }
    }

    private static int GetSubresourceLayout(Device d, FiberTask task, ulong token, ulong subresource, ulong output)
    {
        if (!d.Images.TryGetValue(token, out var image) || image.Tiling != 1) return InitializationFailed;
        Span<byte> sub = stackalloc byte[12]; Read(task, subresource, sub);
        if (U32(sub, 0) != 1 || U32(sub, 4) != 0 || U32(sub, 8) != 0) return InitializationFailed;
        Span<byte> data = stackalloc byte[40]; data.Clear();
        fixed (byte* p = sub, layout = data)
            ((delegate* unmanaged<nint, ulong, void*, void*, void>)d.ImageSubresourceLayout)(d.Handle, image.Handle, p, layout);
        ulong offset = U64(data, 0), size = U64(data, 8), pitch = U64(data, 16);
        if (pitch < (ulong)image.Width * 4 || !Contains(image.Requirements.Size, offset, size) ||
            pitch > image.Requirements.Size || (ulong)(image.Height - 1) * pitch + image.Width * 4 > size)
            return InitializationFailed;
        Write(task, output, data);
        return Success;
    }

    private static bool ValidateImageBinding(Device d, ulong token, ulong memoryToken, ulong offset,
        out Image image, out Allocation memory)
    {
        // Images use exclusive allocation to avoid bufferImageGranularity
        // aliasing and raw tiled CPU access.
        image = null!; memory = null!;
        if (offset != 0 || PendingMemory(d, memoryToken) || !d.Images.TryGetValue(token, out image!) || image.Bound ||
            !d.Allocations.TryGetValue(memoryToken, out memory!) || memory.Map != null ||
            !DedicatedBinding(memory, token, offset, image.Dedicated) ||
            (image.Requirements.TypeBits & (1u << (int)memory.Type)) == 0 || image.Requirements.Size > memory.Size)
            return false;
        return !memory.HasBindings;
    }

    private static int BindImage(Device d, ulong token, ulong memoryToken, ulong offset)
    {
        if (!ValidateImageBinding(d, token, memoryToken, offset, out var image, out var memory))
            return InitializationFailed;
        int rc = ((delegate* unmanaged<nint, ulong, ulong, ulong, int>)d.BindImage)(d.Handle, image.Handle, memory.Handle, 0);
        if (rc == Success) CommitImageBinding(image, token, memory, memoryToken);
        return rc;
    }

    private static void CommitImageBinding(Image image, ulong token, Allocation memory, ulong memoryToken)
    {
        image.MemoryToken = memoryToken;
        memory.BoundImage = token;
        memory.ImageOnly = true;
    }

    private void DestroyImage(Device d, ulong token, Image image)
    {
        var imported = image.Imported;
        imported?.PendingAcquire?.CancelLocked();
        if (imported is { CopyPool: not 0 })
            ((delegate* unmanaged<nint, ulong, void*, void>)d.DestroyPool)(d.Handle, imported.CopyPool, null);
        ((delegate* unmanaged<nint, ulong, void*, void>)d.DestroyImage)(d.Handle, image.Handle, null);
        if (image.MemoryToken != 0 && d.Allocations.TryGetValue(image.MemoryToken, out var memory) && memory.BoundImage == token)
            memory.BoundImage = 0;
        if (imported != null)
        {
            ((delegate* unmanaged<nint, ulong, void*, void>)d.DestroyBuffer)(d.Handle, imported.Buffer, null);
            ((delegate* unmanaged<nint, ulong, void*, void>)d.FreeMemory)(d.Handle, imported.RenderMemory, null);
            ((delegate* unmanaged<nint, ulong, void*, void>)d.FreeMemory)(d.Handle, imported.Memory, null);
            imported.RenderCharge.Dispose();
            imported.ImportCharge.Dispose();
            imported.WriteEpoch?.Dispose();
            imported.Lease.Dispose();
        }
    }

    private void CloseImages(Device d)
    {
        foreach (var (token, image) in d.Images) DestroyImage(d, token, image);
        d.Images.Clear();
    }

    private static bool CanImageRecord(Device d, CommandBuffer c) => CanRecord(d, c) && c.ImageOperations < MaxCommandOperations;

    private static ImageUse? UseImage(Device d, CommandBuffer command, Image image, ulong token, uint layout, int subresource = -1)
    {
        if (image.Imported is { Acquired: false } ||
            (image.SubresourceStates == null ? subresource != -1 : subresource < 0 || subresource >= image.SubresourceStates.Length))
            return null;
        foreach (var use in command.UsedImages)
            if (use.Token == token && use.Subresource == subresource)
            {
                if (layout == Undefined) return null;
                return use.Layout == layout ? use : null;
            }
        var projected = ProjectImage(d, image, token, subresource);
        if (layout != Undefined && projected.Layout != layout) return null;
        var created = new ImageUse(token, layout, layout != Undefined && projected.Defined, image.Imported?.Epoch ?? 0, subresource);
        command.UsedImages.Add(created);
        return created;
    }

    private static bool LayoutAccess(uint layout, out uint stage, out uint access, out uint usage)
    {
        (stage, access, usage) = layout switch
        {
            Undefined => (TopStage, 0u, 0u),
            GeneralLayout => (ComputeStage, ShaderRead | ShaderWrite, StorageImage),
            TransferDstLayout => (TransferStage, TransferWriteAccess, TransferDestination),
            TransferSrcLayout => (TransferStage, TransferReadAccess, TransferSource),
            ColorLayout => (ColorStage, ColorWrite, ColorAttachment),
            DepthLayout or DepthReadOnlyStencilLayout or DepthStencilReadOnlyLayout => (DepthStage, DepthAccess, DepthAttachment),
            ShaderReadLayout => (0x80u, 0x20u, SampledImage),
            _ => (0u, 0u, 0u)
        };
        return stage != 0;
    }

    private static int DispatchImageCommand(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        switch ((DirectVulkanOperation)f[0])
        {
            case DirectVulkanOperation.CmdPipelineBarrier:
                return (uint)f[10] == 0
                    ? BufferMemoryBarrier(d, c, task, f) : ImageBarrier(d, c, task, f);
            case DirectVulkanOperation.CmdClearColorImage: return ClearColor(d, c, task, f);
            case DirectVulkanOperation.CmdClearDepthStencilImage: return ClearDepthStencilImage(d, c, task, f);
            case DirectVulkanOperation.CmdCopyImageToBuffer: return CopyImage(d, c, task, f);
            case DirectVulkanOperation.CmdCopyBufferToImage: return CopyBufferImage(d, c, task, f);
            case DirectVulkanOperation.CmdCopyImage: return CopyImagePair(d, c, task, f, false);
            case DirectVulkanOperation.CmdBlitImage: return CopyImagePair(d, c, task, f, true);
            case DirectVulkanOperation.CmdResolveImage: return ResolveColorImage(d, c, task, f);
            default: return DispatchGraphicsCommand(d, c, task, f);
        }
    }

    // Explicit ordinary transfer/host dependency, in addition to the
    // bridge's conservative automatic barriers. Useful for fully legal
    // stock-loader transfer programs; no arbitrary resource barrier ABI.
    private static int BufferMemoryBarrier(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        uint src = (uint)f[2], dst = (uint)f[3];
        if (!CanImageRecord(d, c) || !GroupDependencyFlags(d, (uint)f[4]) || src != TransferStage ||
            dst is not (TransferStage or HostStage)) return Poison(c);
        uint mc = (uint)f[5], bc = (uint)f[8];
        if (mc > MaxSyncBatch || bc > MaxSyncBatch || mc + bc == 0) return Poison(c);
        Span<byte> memories = stackalloc byte[(int)mc * 24], buffers = stackalloc byte[(int)bc * 56];
        uint allowed = dst == TransferStage ? TransferReadAccess | TransferWriteAccess : HostReadAccess;
        for (int i = 0; i < mc; i++)
        {
            var b = memories.Slice(i * 24, 24);
            Read(task, GuestOffset(f[6], (ulong)i * 24), b);
            uint source = U32(b, 16), target = U32(b, 20);
            if (!Header(b, 46) || source == 0 || (source & ~(TransferReadAccess | TransferWriteAccess)) != 0 ||
                target == 0 || (target & ~allowed) != 0) return Poison(c);
        }
        for (int i = 0; i < bc; i++)
        {
            var b = buffers.Slice(i * 56, 56);
            Read(task, GuestOffset(f[9], (ulong)i * 56), b);
            uint source = U32(b, 16), target = U32(b, 20);
            ulong token = U64(b, 32), offset = U64(b, 40);
            if (!Header(b, 44) || source == 0 || (source & ~(TransferReadAccess | TransferWriteAccess)) != 0 ||
                target == 0 || (target & ~allowed) != 0 ||
                U32(b, 24) != IgnoredFamily || U32(b, 28) != IgnoredFamily ||
                !d.Buffers.TryGetValue(token, out var buffer) ||
                !d.Allocations.TryGetValue(buffer.MemoryToken, out var allocation) ||
                !RangeLength(buffer.Size, offset, U64(b, 48), out ulong length) ||
                !Contains(allocation.Size, buffer.MemoryOffset + offset, length) || !TrackBoundBuffer(c, token))
                return Poison(c);
            c.BarrierRanges.Add(new(token, buffer.MemoryToken, buffer.MemoryOffset + offset, length));
            Put64(b, 32, buffer.Handle); Put64(b, 48, length);
        }
        fixed (byte* m = memories, b = buffers)
            ((delegate* unmanaged<nint, uint, uint, uint, uint, void*, uint, void*, uint, void*, void>)d.Barrier)
                (c.Handle, src, dst, (uint)f[4], mc, mc == 0 ? null : m, bc, bc == 0 ? null : b, 0, null);
        c.ImageOperations++;
        return Success;
    }

    // Fixed-function depth/stencil resolve uses COLOR_ATTACHMENT_OUTPUT
    // and COLOR_ATTACHMENT_{READ,WRITE}, even for depth/stencil formats.
    // Keep the existing narrow layout domain, accepting the explicit
    // resolve union and conservatively widening native depth barriers.
    private const uint ResolveDepthStage = DepthStage | ColorStage, ResolveDepthAccess = DepthAccess | 0x180u;
    private static bool ResolveDepthBarrier(Device d, uint layout) =>
        layout == DepthLayout && d.DepthResolveCapability.Path != NativeDepthResolvePath.None;
    private static uint SampledStages(Device d) =>
        ((d.QueueFlags & 1) != 0 ? 0x8u | 0x80u : 0u) | ((d.QueueFlags & 2) != 0 ? ComputeStage : 0u);
    private static bool SampledScope(Device d, ulong stage) => stage != 0 && (stage & ~((ulong)SampledStages(d))) == 0;
    private static bool ExtendedAttachmentScope(Device d, uint layout, ulong stage, ulong access) =>
        ResolveDepthBarrier(d, layout) && stage == ResolveDepthStage && access == ResolveDepthAccess ||
        layout == ColorLayout && stage == ColorStage && access == 0x180u ||
        layout == ShaderReadLayout && SampledScope(d, stage) && access == 0x20u ||
        layout == GeneralLayout && stage == ComputeStage && access != 0 && (access & ~(ulong)(ShaderRead | ShaderWrite)) == 0;

    private static int ImageBarrier(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (!CanImageRecord(d, c) || !GroupDependencyFlags(d, (uint)f[4]) || (uint)f[5] != 0 || (uint)f[8] != 0 || (uint)f[10] != 1)
            return Poison(c);
        Span<byte> b = stackalloc byte[72];
        Read(task, f[11], b);
        uint old = U32(b, 24), next = U32(b, 28);
        ulong token = U64(b, 40);
        if (old == PresentLayout || next == PresentLayout)
            return d.Images.TryGetValue(token, out var presented) ? NativePresentBarrier(d, c, presented, token, b, f) : Poison(c);
        if (!Header(b, 45) || !d.Maintenance2Enabled && (MixedDepthLayout(old) || MixedDepthLayout(next)) || !LayoutAccess(old, out uint srcStage, out uint srcAccess, out uint srcUsage) ||
            !LayoutAccess(next, out uint dstStage, out uint dstAccess, out uint dstUsage) || next == Undefined || (old == next && !AttachmentDepthLayout(old)) ||
            ((uint)f[2] != srcStage || U32(b, 16) != srcAccess) && !ExtendedAttachmentScope(d, old, (uint)f[2], U32(b, 16)) ||
            ((uint)f[3] != dstStage || U32(b, 20) != dstAccess) && !ExtendedAttachmentScope(d, next, (uint)f[3], U32(b, 20)) ||
            U32(b, 32) != IgnoredFamily || U32(b, 36) != IgnoredFamily || !d.Images.TryGetValue(token, out var image) || !image.Bound || DepthOnlyFormat(image.Format) && (MixedDepthLayout(old) || MixedDepthLayout(next)) || !ReadImageSelection(b[48..], image, out var selected) ||
            (image.Usage & (srcUsage | dstUsage)) != (srcUsage | dstUsage) ||
            ((old == GeneralLayout || next == GeneralLayout) && (d.QueueFlags & 2) == 0) ||
            ((old == ColorLayout || next == ColorLayout || AttachmentDepthLayout(old) || AttachmentDepthLayout(next)) && (d.QueueFlags & 1) == 0) ||
            old == ShaderReadLayout && !SampledScope(d, (uint)f[2]) ||
            next == ShaderReadLayout && !SampledScope(d, (uint)f[3])) return Poison(c);
        if (!TrackImageSelection(d, c, image, token, old, selected, next: next)) return Poison(c);
        if (old == ShaderReadLayout) srcStage = SampledStages(d);
        if (next == ShaderReadLayout) dstStage = SampledStages(d);
        if (old == ColorLayout) srcAccess = 0x180u;
        if (next == ColorLayout) dstAccess = 0x180u;
        if (ResolveDepthBarrier(d, old)) { srcStage = ResolveDepthStage; srcAccess = ResolveDepthAccess; }
        if (ResolveDepthBarrier(d, next)) { dstStage = ResolveDepthStage; dstAccess = ResolveDepthAccess; }
        b.Clear(); Put32(b, 0, 45); Put32(b, 16, srcAccess); Put32(b, 20, dstAccess);
        Put32(b, 24, old); Put32(b, 28, next); Put32(b, 32, IgnoredFamily); Put32(b, 36, IgnoredFamily);
        Put64(b, 40, image.Handle); WriteImageSelection(b[48..], image, selected);
        fixed (byte* ptr = b)
            ((delegate* unmanaged<nint, uint, uint, uint, uint, void*, uint, void*, uint, void*, void>)d.Barrier)
                (c.Handle, srcStage, dstStage, (uint)f[4], 0, null, 0, null, 1, ptr);
        c.ImageOperations++;
        return Success;
    }

    private static bool DepthStencilValue(ReadOnlySpan<byte> b, uint aspect) =>
        ((aspect & 2) == 0 || float.IsFinite(F32(b, 0)) && F32(b, 0) is >= 0 and <= 1) &&
        ((aspect & 4) == 0 || U32(b, 4) <= 255);

    private static int ClearDepthStencilImage(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (!CanImageRecord(d, c) || (d.QueueFlags & 1) == 0 || (uint)f[3] != TransferDstLayout || (uint)f[5] != 1 ||
            !d.Images.TryGetValue(f[2], out var image) || !image.Bound || !DepthFormat(image.Format) ||
            (image.Usage & TransferDestination) == 0) return Poison(c);
        Span<byte> value = stackalloc byte[8], range = stackalloc byte[20];
        Read(task, f[4], value); Read(task, f[6], range);
        if (!DepthStencilValue(value, image.Aspect) || !ReadImageSelection(range, image, out var selected) ||
            !TrackImageSelection(d, c, image, f[2], TransferDstLayout, selected, define: true)) return Poison(c);
        WriteImageSelection(range, image, selected);
        fixed (byte* clr = value, sub = range)
            ((delegate* unmanaged<nint, ulong, uint, void*, uint, void*, void>)d.ClearDepthStencil)
                (c.Handle, image.Handle, TransferDstLayout, clr, 1, sub);
        TransferBarrier(d, c);
        c.ImageOperations++;
        return Success;
    }

    private static int ClearColor(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (!CanImageRecord(d, c) || (uint)f[3] != TransferDstLayout || (uint)f[5] != 1 ||
            !d.Images.TryGetValue(f[2], out var image) || !image.Bound || !TextureFormat(image.Format) || DirectVulkanTextureCopyLayout.IsCompressed(image.Format) || (image.Usage & TransferDestination) == 0)
            return Poison(c);
        Span<byte> color = stackalloc byte[16]; Span<byte> range = stackalloc byte[20];
        Read(task, f[4], color); Read(task, f[6], range);
        if (!ColorValue(color, image.Format) || !ReadImageSelection(range, image, out var selected) ||
            !TrackImageSelection(d, c, image, f[2], TransferDstLayout, selected, define: true)) return Poison(c);
        WriteImageSelection(range, image, selected);
        fixed (byte* clr = color, sub = range)
            ((delegate* unmanaged<nint, ulong, uint, void*, uint, void*, void>)d.ClearImage)
                (c.Handle, image.Handle, TransferDstLayout, clr, 1, sub);
        TransferBarrier(d, c);
        c.ImageOperations++;
        return Success;
    }

    private static int CopyImage(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (!CanImageRecord(d, c) || (uint)f[5] != 1) return Poison(c);
        Span<byte> b = stackalloc byte[56]; Read(task, f[6], b);
        return CopyImageRegion(d, c, f, b);
    }

    private static int CopyImageRegion(Device d, CommandBuffer c, ReadOnlySpan<ulong> f, ReadOnlySpan<byte> b)
    {
        if (!CanImageRecord(d, c) || (uint)f[3] != TransferSrcLayout || (uint)f[5] != 1 ||
            !d.Images.TryGetValue(f[2], out var image) || !image.Bound || !TextureFormat(image.Format) || (image.Usage & TransferSource) == 0)
            return Poison(c);

        if (image.Samples != 1 || !BufferImageRegion(b, image, false, out var selected, out ulong length) ||
            !TryResourceRange(d, f[4], U64(b, 0), length, TransferDestination, out var buffer, out var write) ||
            !TrackImageSelection(d, c, image, f[2], TransferSrcLayout, selected, requireDefined: true)) return Poison(c);
        fixed (byte* ptr = b)
            ((delegate* unmanaged<nint, ulong, uint, ulong, uint, void*, void>)d.CopyImageToBuffer)
                (c.Handle, image.Handle, TransferSrcLayout, buffer.Handle, 1, ptr);
        TransferBarrier(d, c);
        c.Transfers.Add(new Transfer(null, write)); c.TransferRows++;
        c.ImageOperations++;
        return Success;
    }
    private static bool ColorLayers(ReadOnlySpan<byte> b, uint layers) => U32(b, 0) == 1 && U32(b, 4) == 0 &&
        U32(b, 8) == 0 && U32(b, 12) == layers;
    private static bool ZeroOffset(ReadOnlySpan<byte> b) => b[..12].IndexOfAnyExcept((byte)0) < 0;
    private static bool FullExtent(ReadOnlySpan<byte> b, Image image) =>
        U32(b, 0) == image.Width && U32(b, 4) == image.Height && U32(b, 8) == 1;
    private static bool TransferSelection(ReadOnlySpan<byte> b, Image image, out ImageSelection selected)
    {
        selected = default;
        uint mip = U32(b, 4), layer = U32(b, 8), layers = U32(b, 12);
        if (U32(b, 0) != 1 || mip >= image.Mips || layer >= image.Layers ||
            layers == 0 || layers > image.Layers - layer ||
            (image.SubresourceStates == null && (mip != 0 || layer != 0 || layers != image.Layers))) return false;
        selected = new(mip, 1, layer, layers);
        return true;
    }
    private static bool MipExtent(ReadOnlySpan<byte> b, Image image, uint mip) =>
        U32(b, 0) == image.MipWidth(mip) && U32(b, 4) == image.MipHeight(mip) && U32(b, 8) == 1;
    private static bool BufferImageRegion(ReadOnlySpan<byte> b, Image image, bool upload, out ImageSelection selected, out ulong length)
    {
        selected = default; length = 0;
        if (!TransferSelection(b[16..], image, out selected) || !ZeroOffset(b[32..]) ||
            !MipExtent(b[44..], image, selected.Mip)) return false;
        return DirectVulkanTextureCopyLayout.TryFootprint(image.Format, image.MipWidth(selected.Mip), image.MipHeight(selected.Mip),
            selected.Layers, U64(b, 0), U32(b, 8), U32(b, 12), upload, out length);
    }

    private static int CopyBufferImage(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (!CanImageRecord(d, c) || (uint)f[5] != 1) return Poison(c);
        Span<byte> b = stackalloc byte[56]; Read(task, f[6], b);
        return CopyBufferImageRegion(d, c, f, b);
    }

    private static int CopyBufferImageRegion(Device d, CommandBuffer c, ReadOnlySpan<ulong> f, ReadOnlySpan<byte> b)
    {
        if (!CanImageRecord(d, c) || (uint)f[4] != TransferDstLayout || (uint)f[5] != 1 ||
            !d.Images.TryGetValue(f[3], out var image) || !image.Bound || !TextureFormat(image.Format) || (image.Usage & TransferDestination) == 0)
            return Poison(c);

        if (image.Samples != 1 || !BufferImageRegion(b, image, true, out var selected, out ulong length) ||
            !TryResourceRange(d, f[2], U64(b, 0), length, TransferSource, out var buffer, out var read) ||
            !TrackImageSelection(d, c, image, f[3], TransferDstLayout, selected, define: true)) return Poison(c);
        fixed (byte* ptr = b)
            ((delegate* unmanaged<nint, ulong, ulong, uint, uint, void*, void>)d.CopyBufferToImage)
                (c.Handle, buffer.Handle, image.Handle, TransferDstLayout, 1, ptr);
        TransferBarrier(d, c);
        c.Transfers.Add(new Transfer(read, null)); c.TransferRows++;
        c.ImageOperations++;
        return Success;
    }

    private static int CopyImagePair(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f, bool blit)
    {
        if (!CanImageRecord(d, c) || (uint)f[6] != 1) return Poison(c);
        Span<byte> b = stackalloc byte[blit ? 80 : 68]; Read(task, f[8], b);
        return CopyImagePairRegion(d, c, f, b, blit);
    }

    private static bool CompressedCopyRegion(ReadOnlySpan<byte> offset, ReadOnlySpan<byte> extent,
        Image image, uint mip, out bool whole)
    {
        whole = false;
        return U32(offset, 8) == 0 && U32(extent, 8) == 1 &&
            DirectVulkanTextureCopyLayout.TryRegion(image.Format, image.MipWidth(mip), image.MipHeight(mip),
                U32(offset, 0), U32(offset, 4), U32(extent, 0), U32(extent, 4), out whole);
    }

    private static int CopyImagePairRegion(Device d, CommandBuffer c, ReadOnlySpan<ulong> f, ReadOnlySpan<byte> b, bool blit)
    {
        if (!CanImageRecord(d, c) || f[2] == f[4] || (uint)f[3] != TransferSrcLayout ||
            (uint)f[5] != TransferDstLayout || (uint)f[6] != 1 ||
            !d.Images.TryGetValue(f[2], out var src) || !d.Images.TryGetValue(f[4], out var dst) ||
            !src.Bound || !dst.Bound || !TextureFormat(src.Format) || src.Samples != 1 || dst.Samples != 1 ||
            (src.Usage & TransferSource) == 0 || (dst.Usage & TransferDestination) == 0)
            return Poison(c);

        ImageSelection sourceSelection, destinationSelection;
        bool wholeDestination = true;
        if (blit)
        {
            // Full selected subresources, no flips. In addition to the
            // original RGBA8 nearest domain, native compressed formats may
            // decode into an owned optimal RGBA8 UNORM target.
            uint filter = (uint)f[9];
            bool compressed = DirectVulkanTextureCopyLayout.IsCompressed(src.Format);
            uint srcFeatures = src.Tiling == 0 ? d.OptimalFeatures(src.Format) : d.LinearFormatFeatures;
            uint dstFeatures = dst.Tiling == 0 ? d.OptimalFeatures(dst.Format) : d.LinearFormatFeatures;
            if (dst.Format != Rgba8 || (compressed
                    ? src.Tiling != 0 || dst.Tiling != 0 || src.Imported != null || dst.Imported != null || filter > 1
                    : src.Format != Rgba8 || filter != 0) ||
                (d.QueueFlags & 1) == 0 || (srcFeatures & 0x400u) == 0 || (dstFeatures & 0x800u) == 0 ||
                filter == 1 && (srcFeatures & 0x1000u) == 0 ||
                !TransferSelection(b, src, out sourceSelection) || !ZeroOffset(b[16..]) || !MipExtent(b[28..], src, sourceSelection.Mip) ||
                !TransferSelection(b[40..], dst, out destinationSelection) || !ZeroOffset(b[56..]) || !MipExtent(b[68..], dst, destinationSelection.Mip)) return Poison(c);
        }
        else
        {
            if (src.Format != dst.Format || !TransferSelection(b, src, out sourceSelection) || !TransferSelection(b[28..], dst, out destinationSelection)) return Poison(c);
            if (DirectVulkanTextureCopyLayout.IsCompressed(src.Format))
            {
                if (!CompressedCopyRegion(b[16..], b[56..], src, sourceSelection.Mip, out _) ||
                    !CompressedCopyRegion(b[44..], b[56..], dst, destinationSelection.Mip, out wholeDestination)) return Poison(c);
            }
            else if (!ZeroOffset(b[16..]) || !ZeroOffset(b[44..]) ||
                !MipExtent(b[56..], src, sourceSelection.Mip) || !MipExtent(b[56..], dst, destinationSelection.Mip)) return Poison(c);
        }
        if (sourceSelection.Layers != destinationSelection.Layers ||
            !TrackImageSelection(d, c, src, f[2], TransferSrcLayout, sourceSelection, requireDefined: true) ||
            // Preserve the per-cell definition invariant. A partial overwrite
            // cannot make previously undefined bytes safe for later reads.
            !TrackImageSelection(d, c, dst, f[4], TransferDstLayout, destinationSelection,
                requireDefined: !wholeDestination, define: true)) return Poison(c);
        fixed (byte* ptr = b)
        {
            if (blit)
                ((delegate* unmanaged<nint, ulong, uint, ulong, uint, uint, void*, uint, void>)d.BlitImage)
                    (c.Handle, src.Handle, TransferSrcLayout, dst.Handle, TransferDstLayout, 1, ptr, (uint)f[9]);
            else
                ((delegate* unmanaged<nint, ulong, uint, ulong, uint, uint, void*, void>)d.CopyImageRegion)
                    (c.Handle, src.Handle, TransferSrcLayout, dst.Handle, TransferDstLayout, 1, ptr);
        }
        TransferBarrier(d, c);
        c.ImageOperations++;
        return Success;
    }

    private static int ResolveColorImage(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (!CanImageRecord(d, c) || (uint)f[6] != 1) return Poison(c);
        Span<byte> b = stackalloc byte[68]; Read(task, f[8], b);
        return ResolveColorImageRegion(d, c, f, b);
    }

    private static int ResolveColorImageRegion(Device d, CommandBuffer c, ReadOnlySpan<ulong> f, ReadOnlySpan<byte> b)
    {
        if (!CanImageRecord(d, c) || (d.QueueFlags & 1) == 0 || f[2] == f[4] ||
            (uint)f[3] != TransferSrcLayout || (uint)f[5] != TransferDstLayout || (uint)f[6] != 1 ||
            !d.Images.TryGetValue(f[2], out var src) || !d.Images.TryGetValue(f[4], out var dst) ||
            !src.Bound || !dst.Bound || src.Format != Rgba8 || dst.Format != Rgba8 ||
            src.Samples != 4 || dst.Samples != 1 || src.Layers != dst.Layers || dst.Tiling != 0 || (d.OptimalFormatFeatures & 0x80u) == 0 ||
            (src.Usage & TransferSource) == 0 || (dst.Usage & TransferDestination) == 0 ||
            src.Width != dst.Width || src.Height != dst.Height) return Poison(c);

        if (!ColorLayers(b, src.Layers) || !ZeroOffset(b[16..]) || !ColorLayers(b[28..], dst.Layers) ||
            !ZeroOffset(b[44..]) || !FullExtent(b[56..], src)) return Poison(c);
        var selection = new ImageSelection(0, 1, 0, src.Layers);
        if (!TrackImageSelection(d, c, src, f[2], TransferSrcLayout, selection, requireDefined: true) ||
            !TrackImageSelection(d, c, dst, f[4], TransferDstLayout, selection, define: true)) return Poison(c);
        fixed (byte* ptr = b)
            ((delegate* unmanaged<nint, ulong, uint, ulong, uint, uint, void*, void>)d.ResolveImage)
                (c.Handle, src.Handle, TransferSrcLayout, dst.Handle, TransferDstLayout, 1, ptr);
        TransferBarrier(d, c);
        c.ImageOperations++;
        return Success;
    }
}
#endif
