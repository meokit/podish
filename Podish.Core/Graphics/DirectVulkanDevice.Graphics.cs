#if PODISH_NATIVE_VULKAN
using System.Buffers;
using Fiberish.Core;
using Fiberish.Native;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const int MaxGraphicsObjects = 32;
    private enum GraphicsKind : byte { View, Shader, RenderPass, Framebuffer, Layout, Pipeline, Cache, Sampler, BufferView, ComputePipeline }
    private sealed class GraphicsObject(GraphicsKind kind, ulong handle, ulong parentA = 0, ulong parentB = 0,
        uint width = 0, uint height = 0, DirectVulkanShaderValidator.Shader? shader = null, DirectVulkanShaderValidator.UniformRequirement[]? uniform = null, VertexLayout? vertex = null, uint dynamicMask = 0, DirectVulkanShaderValidator.StorageRequirement[]? storage = null, DirectVulkanPushCoverage pushCoverage = default, uint subpassCount = 1, uint subpassIndex = 0, uint samples = 1, ulong parentC = 0, bool hasDepth = false, uint viewUsage = 0, uint depthAttachmentLayout = DepthLayout, uint viewMask = 0, bool requiresInstanceZero = false, ulong parentD = 0, bool hasDepthResolve = false, bool dynamicRendering = false, bool dispatchBase = false, ulong[]? setLayouts = null, DirectVulkanShaderValidator.SampleRequirement[]? textureSamples = null, uint viewType = 0, bool sampleAllowed = false, bool sampleLinear = false, ImageSelection viewSelection = default, ColorAttachmentMetadata[]? colors = null, ulong[]? colorViews = null, uint colorCount = 1, uint frameLayers = 1, uint? layerIndex = null, uint topology = DirectVulkanPrimitives.TriangleList, bool primitiveRestart = false, uint[]? inputAttachmentMap = null, DirectVulkanShaderValidator.InputAttachmentRequirement[]? inputAttachments = null, uint depthFormat = 0, bool sampleCompare = false)
    {
        internal readonly uint[] InputAttachmentMap = inputAttachmentMap ?? [];
        internal bool InputAttachmentPass => InputAttachmentMap.Length != 0;
        internal uint SubpassColorCount(uint subpass) =>
            InputAttachmentPass ? subpass == 0 ? (uint)InputAttachmentMap.Length : 1u : ColorCount;
        internal readonly DirectVulkanShaderValidator.InputAttachmentRequirement[] InputAttachments = inputAttachments ?? [];
        internal readonly uint? LayerIndex = layerIndex;
        internal readonly uint Topology = topology;
        internal readonly bool PrimitiveRestart = primitiveRestart;
        internal readonly GraphicsKind Kind = kind;
        internal readonly ulong Handle = handle, ParentA = parentA, ParentB = parentB, ParentC = parentC, ParentD = parentD;
        internal readonly ulong[] SetLayouts = setLayouts ?? [];
        internal readonly ColorAttachmentMetadata[] Colors = colors ?? [];
        internal readonly ulong[] ColorViews = colorViews ?? [];
        internal readonly uint ColorCount = colorCount, FrameLayers = frameLayers;
        internal readonly DirectVulkanShaderValidator.SampleRequirement[] TextureSamples = textureSamples ?? [];
        internal readonly uint ViewType = viewType;
        internal readonly ImageSelection ViewSelection = viewSelection;
        internal readonly bool SampleAllowed = sampleAllowed, SampleLinear = sampleLinear, SampleCompare = sampleCompare;
        internal readonly uint Width = width, Height = height;
        internal readonly DirectVulkanShaderValidator.Shader? Shader = shader;
        internal readonly DirectVulkanShaderValidator.UniformRequirement[] Uniforms = uniform ?? [];
        internal readonly VertexLayout? Vertex = vertex;
        internal readonly uint DynamicMask = dynamicMask;
        internal readonly DirectVulkanShaderValidator.StorageRequirement[] Storages = storage ?? [];
        internal readonly DirectVulkanPushCoverage PushCoverage = pushCoverage;
        internal readonly uint SubpassCount = subpassCount, SubpassIndex = subpassIndex, Samples = samples;
        internal readonly bool HasDepth = hasDepth, HasDepthResolve = hasDepthResolve;
        internal readonly uint DepthFormat = depthFormat;
        internal readonly uint ViewUsage = viewUsage, DepthAttachmentLayout = depthAttachmentLayout, ViewMask = viewMask;
        internal readonly bool RequiresInstanceZero = requiresInstanceZero, DynamicRendering = dynamicRendering, DispatchBase = dispatchBase;
    }

    private sealed partial class Device
    {
        internal nint CreateView, DestroyView, CreateShader, DestroyShader, CreateRenderPass, DestroyRenderPass;
        internal nint CreateFramebuffer, DestroyFramebuffer, CreateLayout, DestroyLayout, CreatePipeline, DestroyPipeline;
        internal nint BeginRenderPass, EndRenderPass, NextSubpass, BindPipeline, Draw, ClearAttachments;
        internal nint CreateBufferView, DestroyBufferView;
        internal ulong TexelAlignment;
        internal uint MaxTexelElements;
        internal readonly Dictionary<ulong, GraphicsObject> Graphics = [];
        internal bool NativeTriangleFan;
    }

    private bool InitializeGraphics(Session s, Device d)
    {
        // Triangle fans are core, except a portability-subset implementation
        // may omit them. This profile does not enable portability features;
        // require a successful native extension query establishing absence.
        d.NativeTriangleFan = TryNativeDeviceExtension(s.Instance, d.Physical, "VK_KHR_portability_subset\0"u8,
            out bool portability) && !portability;
        d.CreateView = DeviceProc(s, d.Handle, "vkCreateImageView\0"u8);
        d.DestroyView = DeviceProc(s, d.Handle, "vkDestroyImageView\0"u8);
        d.CreateShader = DeviceProc(s, d.Handle, "vkCreateShaderModule\0"u8);
        d.DestroyShader = DeviceProc(s, d.Handle, "vkDestroyShaderModule\0"u8);
        d.CreateRenderPass = DeviceProc(s, d.Handle, "vkCreateRenderPass\0"u8);
        d.DestroyRenderPass = DeviceProc(s, d.Handle, "vkDestroyRenderPass\0"u8);
        d.CreateFramebuffer = DeviceProc(s, d.Handle, "vkCreateFramebuffer\0"u8);
        d.DestroyFramebuffer = DeviceProc(s, d.Handle, "vkDestroyFramebuffer\0"u8);
        d.CreateLayout = DeviceProc(s, d.Handle, "vkCreatePipelineLayout\0"u8);
        d.DestroyLayout = DeviceProc(s, d.Handle, "vkDestroyPipelineLayout\0"u8);
        d.CreatePipeline = DeviceProc(s, d.Handle, "vkCreateGraphicsPipelines\0"u8);
        d.DestroyPipeline = DeviceProc(s, d.Handle, "vkDestroyPipeline\0"u8);
        d.BeginRenderPass = DeviceProc(s, d.Handle, "vkCmdBeginRenderPass\0"u8);
        d.EndRenderPass = DeviceProc(s, d.Handle, "vkCmdEndRenderPass\0"u8);
        d.NextSubpass = DeviceProc(s, d.Handle, "vkCmdNextSubpass\0"u8);
        d.BindPipeline = DeviceProc(s, d.Handle, "vkCmdBindPipeline\0"u8);
        d.Draw = DeviceProc(s, d.Handle, "vkCmdDraw\0"u8);
        d.CreateBufferView = DeviceProc(s, d.Handle, "vkCreateBufferView\0"u8);
        d.DestroyBufferView = DeviceProc(s, d.Handle, "vkDestroyBufferView\0"u8);
        d.ClearAttachments = DeviceProc(s, d.Handle, "vkCmdClearAttachments\0"u8);
        return d.ClearAttachments != 0 && d.CreateView != 0 && d.DestroyView != 0 && d.CreateShader != 0 && d.DestroyShader != 0 &&
            d.CreateRenderPass != 0 && d.DestroyRenderPass != 0 && d.CreateFramebuffer != 0 && d.DestroyFramebuffer != 0 &&
            d.CreateLayout != 0 && d.DestroyLayout != 0 && d.CreatePipeline != 0 && d.DestroyPipeline != 0 &&
            d.BeginRenderPass != 0 && d.EndRenderPass != 0 && d.NextSubpass != 0 && d.BindPipeline != 0 && d.Draw != 0 && d.CreateBufferView != 0 && d.DestroyBufferView != 0;
    }

    private static bool GetGraphics(Device d, ulong token, GraphicsKind kind, out GraphicsObject obj)
    {
        if (d.Graphics.TryGetValue(token, out var found) && found.Kind == kind) { obj = found; return true; }
        obj = null!;
        return false;
    }

    private static nint DestroyProc(Device d, GraphicsKind kind) => kind switch
    {
        GraphicsKind.View => d.DestroyView, GraphicsKind.Shader => d.DestroyShader,
        GraphicsKind.RenderPass => d.DestroyRenderPass, GraphicsKind.Framebuffer => d.DestroyFramebuffer,
        GraphicsKind.Layout => d.DestroyLayout, GraphicsKind.Pipeline or GraphicsKind.ComputePipeline => d.DestroyPipeline,
        GraphicsKind.Cache => d.DestroyCache, GraphicsKind.Sampler => d.DestroySampler, GraphicsKind.BufferView => d.DestroyBufferView,
        _ => 0
    };

    private static void DestroyGraphicsNative(Device d, GraphicsKind kind, ulong handle) =>
        ((delegate* unmanaged<nint, ulong, void*, void>)DestroyProc(d, kind))(d.Handle, handle, null);

    private static bool ReferencedByGraphics(Device d, ulong token)
    {
        foreach (var child in d.Graphics.Values)
            if (child.ParentA == token || child.ParentB == token || child.ParentC == token || child.ParentD == token || child.SetLayouts.AsSpan().Contains(token) || child.ColorViews.AsSpan().Contains(token)) return true;
        return false;
    }

    private static int DestroyGraphics(Device d, GraphicsKind kind, ulong token, ulong allocator)
    {
        if (allocator != 0) return InitializationFailed;
        if (token == 0) return Success;
        if (PendingGraphics(d, token) || !GetGraphics(d, token, kind, out var obj) || ReferencedByGraphics(d, token) || ReferencedByDescriptors(d, token)) return InitializationFailed;
        d.Graphics.Remove(token);
        foreach (var command in d.Commands.Values)
            if (command.UsedGraphics.Contains(token)) command.State = CommandState.Invalid;
        DestroyGraphicsNative(d, kind, obj.Handle);
        return Success;
    }

    private static void CloseGraphics(Device d)
    {
        // No native command is in flight. Reverse dependency order.
        Span<GraphicsKind> order = [GraphicsKind.Pipeline, GraphicsKind.ComputePipeline, GraphicsKind.Framebuffer, GraphicsKind.Layout,
            GraphicsKind.Shader, GraphicsKind.RenderPass, GraphicsKind.View, GraphicsKind.Cache, GraphicsKind.Sampler, GraphicsKind.BufferView];
        foreach (var kind in order)
            foreach (var obj in d.Graphics.Values)
                if (obj.Kind == kind) DestroyGraphicsNative(d, kind, obj.Handle);
        d.Graphics.Clear();
    }

    private int DispatchGraphics(Session s, Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if ((DirectVulkanOperation)f[0] is >= DirectVulkanOperation.CreatePipelineCache and <= DirectVulkanOperation.GetRenderAreaGranularity)
            return DispatchCache(s, d, task, f);
        switch ((DirectVulkanOperation)f[0])
        {
            case DirectVulkanOperation.DestroyBufferView: return DestroyGraphics(d, GraphicsKind.BufferView, f[2], f[3]);
            case DirectVulkanOperation.CreateBufferView:
                if (d.Lost) return DeviceLost;
                if (f[3] != 0 || d.Graphics.Count >= MaxGraphicsObjects) return InitializationFailed;
                return CreateBufferView(s, d, task, f[2], f[4]);
            case DirectVulkanOperation.DestroyImageView: return DestroyGraphics(d, GraphicsKind.View, f[2], f[3]);
            case DirectVulkanOperation.DestroyShaderModule: return DestroyGraphics(d, GraphicsKind.Shader, f[2], f[3]);
            case DirectVulkanOperation.DestroyRenderPass: return DestroyGraphics(d, GraphicsKind.RenderPass, f[2], f[3]);
            case DirectVulkanOperation.DestroyFramebuffer: return DestroyGraphics(d, GraphicsKind.Framebuffer, f[2], f[3]);
            case DirectVulkanOperation.DestroyPipelineLayout: return DestroyGraphics(d, GraphicsKind.Layout, f[2], f[3]);
            case DirectVulkanOperation.DestroyPipeline:
                return DestroyGraphics(d, GetGraphics(d, f[2], GraphicsKind.ComputePipeline, out _) ?
                    GraphicsKind.ComputePipeline : GraphicsKind.Pipeline, f[2], f[3]);
        }
        if (d.Lost) return DeviceLost;
        if (d.Graphics.Count >= MaxGraphicsObjects) return InitializationFailed;
        var op = (DirectVulkanOperation)f[0];
        if (op == DirectVulkanOperation.CreateComputePipelines)
            return (d.QueueFlags & 2) != 0 ? CreateComputePipeline(s, d, task, f) : FeatureNotPresent;
        if ((d.QueueFlags & 1) == 0 && (op is not (DirectVulkanOperation.CreateShaderModule or DirectVulkanOperation.CreatePipelineLayout) ||
            (d.QueueFlags & 2) == 0)) return InitializationFailed;
        if (op == DirectVulkanOperation.CreateGraphicsPipelines)
            return CreatePipeline(s, d, task, f);
        if (f[3] != 0) return InitializationFailed;
        switch ((DirectVulkanOperation)f[0])
        {
            case DirectVulkanOperation.CreateImageView: return CreateView(s, d, task, f[2], f[4]);
            case DirectVulkanOperation.CreateShaderModule: return CreateShader(s, d, task, f[2], f[4]);
            case DirectVulkanOperation.CreateRenderPass: return CreateRenderPass(s, d, task, f[2], f[4]);
            case DirectVulkanOperation.CreateFramebuffer: return CreateFramebuffer(s, d, task, f[2], f[4]);
            case DirectVulkanOperation.CreatePipelineLayout: return CreateLayout(s, d, task, f[2], f[4]);
            default: return InitializationFailed;
        }
    }

    private int SaveGraphics(Device d, FiberTask task, ulong token, ulong output, GraphicsKind kind, ulong handle,
        ulong parentA, ulong parentB, uint width, uint height, DirectVulkanShaderValidator.Shader? shader, DirectVulkanShaderValidator.UniformRequirement[]? uniform = null, VertexLayout? vertex = null, uint dynamicMask = 0, DirectVulkanShaderValidator.StorageRequirement[]? storage = null, DirectVulkanPushCoverage pushCoverage = default, uint subpassCount = 1, uint subpassIndex = 0, uint samples = 1, ulong parentC = 0, bool hasDepth = false, uint viewUsage = 0, uint depthAttachmentLayout = DepthLayout, uint viewMask = 0, bool requiresInstanceZero = false, ulong parentD = 0, bool hasDepthResolve = false, bool dynamicRendering = false, bool dispatchBase = false, ulong[]? setLayouts = null, DirectVulkanShaderValidator.SampleRequirement[]? textureSamples = null, uint viewType = 0, bool sampleAllowed = false, bool sampleLinear = false, ImageSelection viewSelection = default, ColorAttachmentMetadata[]? colors = null, ulong[]? colorViews = null, uint colorCount = 1, uint frameLayers = 1, uint? layerIndex = null, uint topology = DirectVulkanPrimitives.TriangleList, bool primitiveRestart = false, uint[]? inputAttachmentMap = null, DirectVulkanShaderValidator.InputAttachmentRequirement[]? inputAttachments = null, uint depthFormat = 0, bool sampleCompare = false)
    {
        if (handle == 0) return InitializationFailed;
        try
        {
            d.Graphics.Add(token, new GraphicsObject(kind, handle, parentA, parentB, width, height, shader, uniform, vertex, dynamicMask, storage, pushCoverage, subpassCount, subpassIndex, samples, parentC, hasDepth, viewUsage, depthAttachmentLayout, viewMask, requiresInstanceZero, parentD, hasDepthResolve, dynamicRendering, dispatchBase, setLayouts, textureSamples, viewType, sampleAllowed, sampleLinear, viewSelection, colors, colorViews, colorCount, frameLayers, layerIndex, topology, primitiveRestart, inputAttachmentMap, inputAttachments, depthFormat, sampleCompare));
            WriteToken(task, output, token);
        }
        catch
        {
            d.Graphics.Remove(token);
            DestroyGraphicsNative(d, kind, handle);
            throw;
        }
        return Success;
    }

    private int CreateGraphicsObject(Session s, Device d, FiberTask task, ulong output, GraphicsKind kind, nint proc,
        void* info, ulong parentA = 0, ulong parentB = 0, uint width = 0, uint height = 0, DirectVulkanShaderValidator.Shader? shader = null,
        DirectVulkanPushCoverage pushCoverage = default, uint subpassCount = 1, uint samples = 1, ulong parentC = 0, bool hasDepth = false, uint viewUsage = 0, uint depthAttachmentLayout = DepthLayout, uint viewMask = 0, bool requiresInstanceZero = false, ulong parentD = 0, bool hasDepthResolve = false, bool dynamicRendering = false, bool dispatchBase = false, ulong[]? setLayouts = null, DirectVulkanShaderValidator.SampleRequirement[]? textureSamples = null, uint viewType = 0, bool sampleAllowed = false, bool sampleLinear = false, ImageSelection viewSelection = default, ColorAttachmentMetadata[]? colors = null, ulong[]? colorViews = null, uint colorCount = 1, uint frameLayers = 1, uint[]? inputAttachmentMap = null, uint depthFormat = 0, bool sampleCompare = false)
    {
        WriteToken(task, output, 0);
        ulong token = Token((uint)s.Token), handle = 0;
        int rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)proc)(d.Handle, info, null, &handle);
        return rc == Success ? SaveGraphics(d, task, token, output, kind, handle, parentA, parentB, width, height, shader, pushCoverage: pushCoverage, subpassCount: subpassCount, samples: samples, parentC: parentC, hasDepth: hasDepth, viewUsage: viewUsage, depthAttachmentLayout: depthAttachmentLayout, viewMask: viewMask, requiresInstanceZero: requiresInstanceZero, parentD: parentD, hasDepthResolve: hasDepthResolve, dynamicRendering: dynamicRendering, dispatchBase: dispatchBase, setLayouts: setLayouts, textureSamples: textureSamples, viewType: viewType, sampleAllowed: sampleAllowed, sampleLinear: sampleLinear, viewSelection: viewSelection, colors: colors, colorViews: colorViews, colorCount: colorCount, frameLayers: frameLayers, inputAttachmentMap: inputAttachmentMap, depthFormat: depthFormat, sampleCompare: sampleCompare) : rc;
    }

    private static bool CreateHeader(ReadOnlySpan<byte> b, uint type) => Header(b, type) && U32(b, 16) == 0;
    private static void InitHeader(Span<byte> b, uint type) { b.Clear(); Put32(b, 0, type); }
    private static void PutPointer(Span<byte> b, int offset, void* ptr) => Put64(b, offset, (ulong)ptr);

    private int CreateBufferView(Session s, Device d, FiberTask task, ulong address, ulong output)
    {
        Span<byte> b = stackalloc byte[56]; Read(task, address, b);
        ulong token = U64(b, 24), offset = U64(b, 40), requested = U64(b, 48);
        if (!CreateHeader(b, 13) || U32(b, 32) != Rgba8 ||
            !d.Buffers.TryGetValue(token, out var buffer) || buffer.MemoryToken == 0 ||
            offset >= buffer.Size || (offset & 3) != 0 || !IsPowerOfTwo(d.TexelAlignment) || offset % d.TexelAlignment != 0)
            return InitializationFailed;
        uint usage = buffer.Usage & 12u; // uniform/storage texel
        if (usage == 0 || (usage & 4) != 0 && (d.BufferFormatFeatures & 8) == 0 ||
            (usage & 8) != 0 && (d.BufferFormatFeatures & 16) == 0) return FormatNotSupported;
        ulong range = requested == ulong.MaxValue ? (buffer.Size - offset) & ~3UL : requested;
        if (range == 0 || (range & 3) != 0 || !Contains(buffer.Size, offset, range) || range / 4 > d.MaxTexelElements)
            return InitializationFailed;
        InitHeader(b, 13); Put64(b, 24, buffer.Handle); Put32(b, 32, Rgba8); Put64(b, 40, offset); Put64(b, 48, range);
        fixed (byte* ptr = b)
            return CreateGraphicsObject(s, d, task, output, GraphicsKind.BufferView, d.CreateBufferView, ptr, token);
    }

    private int CreateView(Session s, Device d, FiberTask task, ulong address, ulong output)
    {
        Span<byte> b = stackalloc byte[80]; Read(task, address, b);
        ulong token = U64(b, 24);
        uint viewType = U32(b, 32);
        if (U32(b, 0) != 15 || U32(b, 16) != 0 || viewType is not (1 or 3 or 5) || b[40..56].IndexOfAnyExcept((byte)0) >= 0 ||
            !d.Images.TryGetValue(token, out var image) || !image.Bound || U32(b, 36) != image.Format ||
            !ReadImageSelection(b[56..], image, out var selected) ||
            (viewType == 1 && selected.Layers != 1 || viewType == 3 && (image.Flags != CubeCompatible || selected.Layers != 6) || image.Imported != null && viewType != 1) ||
            selected.Levels > 1 && !TextureDomain(image.Format, image.Tiling, image.Usage)) return InitializationFailed;
        uint usage = image.Usage;
        Span<byte> extension = stackalloc byte[24]; extension.Clear();
        bool hasUsage = U64(b, 8) != 0;
        if (hasUsage)
        {
            if (!d.Maintenance2Enabled ||
                !ReadPromotedInput(task, U64(b, 8), DirectVulkanStruct.ImageViewUsageCreateInfo, extension))
                return FeatureNotPresent;
            usage = U32(extension, 16);
            if ((usage & ~image.Usage) != 0) return InitializationFailed;
        }
        if ((usage & (ColorAttachment | SampledImage | StorageImage | DepthAttachment | InputAttachment)) == 0) return InitializationFailed;
        InitHeader(b, 15); Put64(b, 24, image.Handle); Put32(b, 32, viewType); Put32(b, 36, image.Format); WriteImageSelection(b[56..], image, selected);
        fixed (byte* ptr = b, ext = extension)
        {
            if (hasUsage) PutPointer(b, 8, ext);
            return CreateGraphicsObject(s, d, task, output, GraphicsKind.View, d.CreateView, ptr, token,
                width: image.MipWidth(selected.Mip), height: image.MipHeight(selected.Mip), viewUsage: usage, viewType: viewType,
                viewSelection: selected);
        }
    }

    private int CreateShader(Session s, Device d, FiberTask task, ulong address, ulong output)
    {
        if (_shaderValidator == null) return FeatureNotPresent;
        Span<byte> b = stackalloc byte[40]; Read(task, address, b);
        ulong size = U64(b, 24), codeAddress = U64(b, 32);
        if (!CreateHeader(b, 16) || size < 20 || (size & 3) != 0 || codeAddress == 0 || (codeAddress & 3) != 0)
            return InitializationFailed;
        if (size > DirectVulkanShaderValidator.MaxModuleBytes) return FeatureNotPresent;
        byte[] rental = ArrayPool<byte>.Shared.Rent((int)size);
        try
        {
            Span<byte> code = rental.AsSpan(0, (int)size);
            Read(task, codeAddress, code);
            int rc = _shaderValidator.Check(code, d.MultiviewEnabled, d.DeviceGroupEnabled, (d.Extensions & GuestExtension.StorageBufferStorageClass) != 0, d.ShaderTarget, d.SubgroupBasic, out var shader, storage16: d.Storage16,
                relaxedLayout: (d.Extensions & GuestExtension.RelaxedBlockLayout) != 0,
                drawParameters: (d.Extensions & GuestExtension.ShaderDrawParameters) != 0,
                shaderViewportIndexLayer: (d.Extensions & GuestExtension.ShaderViewportIndexLayer) != 0);
            if (rc != Success || shader == null) return rc == Success ? FeatureNotPresent : rc;
            if (shader.StorageImages is { Length: > 0 } && (d.OptimalFeatures(Rgba8) & 2u) == 0) return FeatureNotPresent;
            if (shader.PointSizeOne && !d.Profile.NativePointOne) return FeatureNotPresent;
            if (shader.SharedBytes > U32(d.Profile.NativeProperties, 512)) return FeatureNotPresent;
            if (shader.ComputeDomain is { } domain && !domain.Workgroup.FitsNative(
                U32(d.Profile.NativeProperties, 528), U32(d.Profile.NativeProperties, 532),
                U32(d.Profile.NativeProperties, 536), U32(d.Profile.NativeProperties, 540))) return FeatureNotPresent;
            if (shader.LayerIndex is uint layer && layer >= d.Profile.FramebufferLayers) return FeatureNotPresent;
            if (shader.Stage == 1 && (!DirectVulkanShaderValidator.InterfaceFits(shader.Outputs, d.Profile.VertexOutputComponents) ||
                    shader.Inputs.Any(input => input.Location >= d.Profile.VertexAttributes)) ||
                shader.Stage == 16 && !DirectVulkanShaderValidator.InterfaceFits(shader.Inputs, d.Profile.FragmentInputComponents))
                return FeatureNotPresent;
            if (shader.Stage == 16 && shader.FragmentOutputMask >> (int)d.Profile.ColorAttachments != 0)
                return FeatureNotPresent;
            InitHeader(b, 16); Put64(b, 24, size);
            fixed (byte* ptr = b, words = code)
            {
                PutPointer(b, 32, words);
                return CreateGraphicsObject(s, d, task, output, GraphicsKind.Shader, d.CreateShader, ptr, shader: shader);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(rental, clearArray: true); }
    }

    private readonly record struct ColorAttachmentMetadata(uint Initial, uint Final, bool Load, bool Stored, uint Format);
    private readonly record struct RenderPassAttachmentMetadata(uint Samples, ColorAttachmentMetadata[] Colors,
        bool HasDepth, bool HasResolve, uint DepthLayout, uint DepthFormat);

    private static bool AttachmentShape(Device d, uint attachmentCount, uint colorCount, uint subpassCount,
        bool allowDepthResolve, out bool hasDepth, out bool hasResolve)
    {
        hasDepth = attachmentCount > colorCount;
        hasResolve = attachmentCount == colorCount + 2;
        return colorCount != 0 && colorCount <= d.Profile.ColorAttachments && attachmentCount >= colorCount &&
            attachmentCount - colorCount <= (allowDepthResolve ? 2u : 1u) &&
            (!hasResolve || colorCount == 1 && d.DepthResolveCapability.Path != NativeDepthResolvePath.None) &&
            (!hasDepth && colorCount == 1 || subpassCount == 1);
    }

    // Shared canonical attachment validation for both render pass ABIs.
    // Colors occupy ordered slots [0,colorCount), then optional depth
    // and depth resolve. Multi-color remains ordinary single-sample,
    // no multiview or imported presentation.
    private static int ValidateRenderPassAttachments(Device d, Span<byte> attachment, uint attachmentCount,
        uint colorCount, uint subpassCount, uint viewMask, bool allowDepthResolve, out RenderPassAttachmentMetadata metadata, bool inputAttachmentPass = false)
    {
        metadata = default;
        bool hasDepth = false, hasResolve = false;
        if (inputAttachmentPass ? attachmentCount != colorCount || colorCount > DirectVulkanPhysicalProfile.ColorAttachmentCap :
            !AttachmentShape(d, attachmentCount, colorCount, subpassCount, allowDepthResolve, out hasDepth, out hasResolve))
            return InitializationFailed;
        uint samples = U32(attachment, 8), depthLayout = DepthLayout, depthFormat = 0;
        if (colorCount > 1 && (samples != 1 || viewMask != 0)) return FeatureNotPresent;
        Span<byte> formatProperties = stackalloc byte[32];
        var colors = new ColorAttachmentMetadata[colorCount];
        for (int i = 0; i < colorCount; i++)
        {
            var color = attachment.Slice(i * 36, 36);
            uint format = U32(color, 4), initial = U32(color, 28), final = U32(color, 32);
            bool load = U32(color, 12) == 0, stored = U32(color, 16) == 0;
            bool present = initial == PresentLayout || final == PresentLayout;
            if (U32(color, 0) != 0 || !OrdinaryColorFormat(format) || samples is not (1 or 4) ||
                U32(color, 8) != samples || U32(color, 12) > 1 || load && initial == Undefined ||
                U32(color, 16) > 1 || U32(color, 20) != 2 || U32(color, 24) != 1 ||
                initial is not (Undefined or ColorLayout or PresentLayout) || final is not (ColorLayout or PresentLayout) ||
                present && (format != Rgba8 || colorCount != 1 || viewMask != 0 || d.NativeBufferAlignment == 0 || samples != 1 || subpassCount != 1 || hasDepth || !stored))
                return InitializationFailed;
            if ((d.OptimalFeatures(format) & 0x80u) == 0 ||
                ImageFormat(d.Profile, d.ImageFormatQuery, d.Physical, ColorAttachment, 0, formatProperties, format) != Success ||
                (U32(formatProperties, 20) & samples) == 0) return FormatNotSupported;
            colors[i] = new(initial, final, load, stored, format);
            if (initial == PresentLayout) Put32(color, 28, ColorLayout);
            if (final == PresentLayout) Put32(color, 32, ColorLayout);
        }
        if (hasDepth)
        {
            var depth = attachment[((int)colorCount * 36)..];
            depthLayout = U32(depth, 28); depthFormat = U32(depth, 4);
            if (samples != (hasResolve ? 4u : 1u) || U32(depth, 0) != 0 || !DepthFormat(depthFormat) || U32(depth, 8) != samples || DepthOnlyFormat(depthFormat) && (viewMask != 0 || depthLayout != DepthLayout) ||
                U32(depth, 12) != 0 || U32(depth, 16) != 0 || U32(depth, 20) != (DepthOnlyFormat(depthFormat) ? 2u : 0u) || U32(depth, 24) != (DepthOnlyFormat(depthFormat) ? 1u : 0u) ||
                !ValidDepthLayout(d, depthLayout) || U32(depth, 32) != depthLayout ||
                ImageFormat(d.Profile, d.ImageFormatQuery, d.Physical, DepthAttachment, 0, formatProperties, depthFormat) != Success ||
                (U32(formatProperties, 20) & samples) == 0) return FormatNotSupported;
            if (hasResolve)
            {
                var target = depth[36..];
                if (depthLayout != DepthLayout || viewMask != 0 || U32(target, 0) != 0 || U32(target, 4) != depthFormat ||
                    U32(target, 8) != 1 || U32(target, 12) != 0 || U32(target, 16) != 0 || U32(target, 20) != (DepthOnlyFormat(depthFormat) ? 2u : 0u) ||
                    U32(target, 24) != (DepthOnlyFormat(depthFormat) ? 1u : 0u) || U32(target, 28) != DepthLayout || U32(target, 32) != DepthLayout)
                    return FormatNotSupported;
            }
        }
        metadata = new(samples, colors, hasDepth, hasResolve, depthLayout, depthFormat);
        return Success;
    }

    // Restricted G-buffer domain: N distinct owned RGBA8 outputs in
    // subpass 0, a permutation of those N sources as input attachments
    // in subpass 1, and one disjoint color output. All are full-clear,
    // stored, single-sample and final COLOR_ATTACHMENT_OPTIMAL.
    private static int ValidateInputAttachmentPass(Device d, Span<byte> attachments, uint attachmentCount,
        uint colorCount, uint subpassCount, uint viewMask, out RenderPassAttachmentMetadata metadata)
    {
        metadata = default;
        if (colorCount == 0 || colorCount > DirectVulkanPhysicalProfile.InputAttachmentCap ||
            colorCount > d.Profile.ColorAttachments || colorCount > U32(d.Profile.GuestProperties, 384) ||
            colorCount > U32(d.Profile.GuestProperties, 420) || attachmentCount != colorCount + 1 ||
            subpassCount != 2 || viewMask != 0) return InitializationFailed;
        int result = ValidateRenderPassAttachments(d, attachments, attachmentCount, attachmentCount, 1, 0, false,
            out metadata, inputAttachmentPass: true);
        if (result != Success) return result;
        if (metadata.Samples != 1 || metadata.Colors.Any(a => a.Format != Rgba8 || a.Load || !a.Stored ||
            a.Initial is not (Undefined or ColorLayout) || a.Final != ColorLayout)) return FeatureNotPresent;
        Span<byte> properties = stackalloc byte[32];
        return ImageFormat(d.Profile, d.ImageFormatQuery, d.Physical, ColorAttachment | InputAttachment, 0, properties);
    }

    private static bool ValidateRenderPassDependency(Device d, ReadOnlySpan<byte> dependency, uint subpassCount, uint viewMask,
        bool inputAttachmentPass = false)
    {
        uint flags = U32(dependency, 24);
        if ((flags & 4) != 0 && !d.DeviceGroupEnabled) return false;
        flags &= ~4u;
        if (inputAttachmentPass)
            return U32(dependency, 0) == 0 && U32(dependency, 4) == 1 &&
                U32(dependency, 8) == ColorStage && U32(dependency, 12) == 0x80 &&
                U32(dependency, 16) == ColorWrite && U32(dependency, 20) == 0x10 && flags == 1;
        // Two inline color subpasses sharing one attachment, with a
        // real framebuffer-local dependency from 0 to 1.
        if (subpassCount == 1)
        {
            // Ordinary external->color render pass dependency. No
            // external queue ownership or memory outside this attachment.
            if (U32(dependency, 0) != uint.MaxValue || U32(dependency, 4) != 0 ||
                U32(dependency, 8) != ColorStage || U32(dependency, 12) != ColorStage ||
                U32(dependency, 16) != 0 || (U32(dependency, 20) != ColorWrite && U32(dependency, 20) != (ColorWrite | 0x80u)) ||
                flags > 1) return false;
        }
        else if (U32(dependency, 0) != 0 || U32(dependency, 4) != 1 ||
            U32(dependency, 8) != ColorStage || U32(dependency, 12) != ColorStage ||
            U32(dependency, 16) != ColorWrite || U32(dependency, 20) != (ColorWrite | 0x80u) ||
            (flags != 1 && !(viewMask != 0 && flags == 3))) return false;
        return true;
    }

    private int CreateRenderPass(Session s, Device d, FiberTask task, ulong address, ulong output)
    {
        Span<byte> b = stackalloc byte[64]; Read(task, address, b);
        uint subpassCount = U32(b, 32), dependencyCount = U32(b, 48), attachmentCount = U32(b, 20);
        uint depthLayout = DepthLayout;
        if (U32(b, 0) != 38 || U32(b, 16) != 0 || attachmentCount == 0 || attachmentCount > d.Profile.ColorAttachments + 1 ||
            subpassCount is 0 or > 2 ||
            dependencyCount != subpassCount - 1 && !(subpassCount == 1 && dependencyCount == 1)) return InitializationFailed;
        Span<byte> multiview = stackalloc byte[64];
        Span<uint> masks = stackalloc uint[2], correlations = stackalloc uint[(int)DirectVulkanCapabilityPolicy.MultiviewMinimumViews];
        Span<int> offsets = stackalloc int[1];
        masks.Clear(); correlations.Clear(); offsets.Clear(); multiview.Clear();
        bool hasMultiview = U64(b, 8) != 0;
        uint viewMask = 0;
        if (hasMultiview && !ReadMultiviewPass(d, task, U64(b, 8), subpassCount, dependencyCount,
            multiview, masks, offsets, correlations, out viewMask)) return InitializationFailed;
        Span<byte> attachment = stackalloc byte[(int)attachmentCount * 36], subpasses = stackalloc byte[(int)subpassCount * 72],
            references = stackalloc byte[(int)subpassCount * (int)DirectVulkanPhysicalProfile.ColorAttachmentCap * 8], depthReference = stackalloc byte[8], inputReference = stackalloc byte[(int)DirectVulkanPhysicalProfile.InputAttachmentCap * 8], dependency = stackalloc byte[28];
        Read(task, U64(b, 24), attachment); Read(task, U64(b, 40), subpasses);
        uint colorCount = U32(subpasses, 24);
        bool inputPass = subpassCount == 2 && U32(subpasses, 72 + 8) != 0;
        if (inputPass && hasMultiview) return FeatureNotPresent;
        int validated = inputPass
            ? ValidateInputAttachmentPass(d, attachment, attachmentCount, colorCount, subpassCount, viewMask, out var metadata)
            : ValidateRenderPassAttachments(d, attachment, attachmentCount, colorCount, subpassCount, viewMask, false, out metadata);
        if (validated != Success) return validated;
        depthLayout = metadata.DepthLayout; bool hasDepth = metadata.HasDepth;
        uint[] inputMap = inputPass ? new uint[colorCount] : [];
        for (int i = 0; i < subpassCount; i++)
        {
            var sub = subpasses.Slice(i * 72, 72);
            uint subColors = inputPass && i == 1 ? 1u : colorCount;
            var reference = references.Slice(i * (int)colorCount * 8, (int)subColors * 8);
            if (U32(sub, 0) != 0 || U32(sub, 4) != 0 || U32(sub, 8) != (inputPass && i == 1 ? colorCount : 0u) || U32(sub, 24) != subColors ||
                U64(sub, 40) != 0 || (U64(sub, 48) != 0) != hasDepth || U32(sub, 56) != 0) return InitializationFailed;
            Read(task, U64(sub, 32), reference);
            for (uint color = 0; color < subColors; color++)
                if (U32(reference, (int)color * 8) != (inputPass && i == 1 ? colorCount : color) || U32(reference, (int)color * 8 + 4) != ColorLayout)
                    return InitializationFailed;
            if (hasDepth)
            {
                Read(task, U64(sub, 48), depthReference);
                if (U32(depthReference, 0) != colorCount || U32(depthReference, 4) != depthLayout) return InitializationFailed;
            }
            if (inputPass && i == 1)
            {
                Read(task, U64(sub, 16), inputReference[..((int)colorCount * 8)]);
                for (int index = 0; index < colorCount; index++)
                {
                    uint source = U32(inputReference, index * 8);
                    if (source >= colorCount || U32(inputReference, index * 8 + 4) != ShaderReadLayout ||
                        inputMap.AsSpan(0, index).Contains(source)) return InitializationFailed;
                    inputMap[index] = source;
                }
            }
            sub.Clear(); Put32(sub, 24, subColors);
            if (inputPass && i == 1) Put32(sub, 8, colorCount);
        }
        if (dependencyCount != 0)
        {
            Read(task, U64(b, 56), dependency);
            if (!ValidateRenderPassDependency(d, dependency, subpassCount, viewMask, inputPass)) return InitializationFailed;
        }
        InitHeader(b, 38); Put32(b, 20, attachmentCount); Put32(b, 32, subpassCount); Put32(b, 48, dependencyCount);
        fixed (byte* ptr = b, att = attachment, sub = subpasses, rf = references, dep = dependency, ds = depthReference, ir = inputReference, mv = multiview)
        fixed (uint* m = masks, corr = correlations)
        fixed (int* o = offsets)
        {
            if (hasMultiview)
            {
                PutPointer(multiview, 24, U32(multiview, 16) == 0 ? null : m);
                PutPointer(multiview, 40, U32(multiview, 32) == 0 ? null : o);
                PutPointer(multiview, 56, U32(multiview, 48) == 0 ? null : corr);
                PutPointer(b, 8, mv);
            }
            for (int i = 0; i < subpassCount; i++) PutPointer(subpasses.Slice(i * 72, 72), 32, rf + i * (int)colorCount * 8);
            if (hasDepth) PutPointer(subpasses, 48, ds);
            if (inputPass) PutPointer(subpasses[72..], 16, ir);
            PutPointer(b, 24, att); PutPointer(b, 40, sub);
            if (dependencyCount != 0) PutPointer(b, 56, dep);
            return CreateGraphicsObject(s, d, task, output, GraphicsKind.RenderPass, d.CreateRenderPass, ptr,
                subpassCount: subpassCount, samples: metadata.Samples, hasDepth: metadata.HasDepth, depthAttachmentLayout: depthLayout, viewMask: viewMask,
                colors: metadata.Colors, colorCount: inputPass ? attachmentCount : colorCount, inputAttachmentMap: inputMap, depthFormat: metadata.DepthFormat);
        }
    }

    private int CreateFramebuffer(Session s, Device d, FiberTask task, ulong address, ulong output)
    {
        Span<byte> b = stackalloc byte[64]; Read(task, address, b);
        ulong passToken = U64(b, 24);
        uint width = U32(b, 48), height = U32(b, 52), layers = U32(b, 56);
        if (!CreateHeader(b, 37) || layers == 0 || layers > d.Profile.FramebufferLayers || width > d.Profile.FramebufferWidth || height > d.Profile.FramebufferHeight ||
            !GetGraphics(d, passToken, GraphicsKind.RenderPass, out var pass) ||
            layers > 1 && (pass.Samples != 1 || pass.HasDepthResolve || pass.ViewMask != 0 || pass.InputAttachmentPass) ||
            U32(b, 32) != pass.ColorCount + (pass.HasDepthResolve ? 2u : pass.HasDepth ? 1u : 0u)) return InitializationFailed;
        uint count = U32(b, 32);
        Span<byte> a = stackalloc byte[(int)count * 8]; Read(task, U64(b, 40), a);
        var colorViews = new ulong[pass.ColorCount];
        Span<ulong> imageTokens = stackalloc ulong[(int)DirectVulkanPhysicalProfile.ColorAttachmentCap];
        for (int i = 0; i < pass.ColorCount; i++)
        {
            ulong token = U64(a, i * 8);
            var color = pass.Colors[i];
            if (!GetGraphics(d, token, GraphicsKind.View, out var view) || width != view.Width || height != view.Height ||
                !d.Images.TryGetValue(view.ParentA, out var image) || image.Format != color.Format || imageTokens[..i].Contains(view.ParentA) ||
                !AttachmentViewCompatible(image, view, layers, pass.ViewMask) ||
                pass.ViewMask != 0 && color.Initial == Undefined && !FullViewMaskCovered(image.Layers, pass.ViewMask) ||
                (color.Initial == PresentLayout || color.Final == PresentLayout) && image.Imported is not { RenderTarget: true } ||
                pass.ColorCount > 1 && image.Imported != null || (view.ViewUsage & ColorAttachment) == 0 ||
                pass.InputAttachmentPass && i < pass.InputAttachmentMap.Length && !InputAttachmentView(d, token, out _, out _) ||
                image.Samples != pass.Samples || (image.Usage & TransientAttachment) != 0 && (color.Stored || pass.HasDepth))
                return InitializationFailed;
            imageTokens[i] = view.ParentA; colorViews[i] = token; Put64(a, i * 8, view.Handle);
        }
        ulong depthToken = 0, resolveToken = 0;
        int depthOffset = (int)pass.ColorCount * 8;
        if (pass.HasDepth)
        {
            depthToken = U64(a, depthOffset);
            if (!GetGraphics(d, depthToken, GraphicsKind.View, out var depthView) || width != depthView.Width || height != depthView.Height ||
                !d.Images.TryGetValue(depthView.ParentA, out var depthImage) || depthImage.Format != pass.DepthFormat ||
                depthImage.Samples != pass.Samples || !AttachmentViewCompatible(depthImage, depthView, layers, pass.ViewMask) || (depthView.ViewUsage & DepthAttachment) == 0) return InitializationFailed;
            Put64(a, depthOffset, depthView.Handle);
            if (pass.HasDepthResolve)
            {
                resolveToken = U64(a, depthOffset + 8);
                if (!GetGraphics(d, resolveToken, GraphicsKind.View, out var resolveView) ||
                    resolveView.ParentA == depthView.ParentA || resolveView.Width != width || resolveView.Height != height ||
                    !d.Images.TryGetValue(resolveView.ParentA, out var resolveImage) || resolveImage.Format != pass.DepthFormat ||
                    resolveImage.Samples != 1 || !AttachmentViewCompatible(resolveImage, resolveView, layers, pass.ViewMask) ||
                    (resolveView.ViewUsage & DepthAttachment) == 0) return InitializationFailed;
                Put64(a, depthOffset + 8, resolveView.Handle);
            }
        }
        InitHeader(b, 37); Put64(b, 24, pass.Handle); Put32(b, 32, count);
        Put32(b, 48, width); Put32(b, 52, height); Put32(b, 56, layers);
        fixed (byte* ptr = b, views = a)
        {
            PutPointer(b, 40, views);
            return CreateGraphicsObject(s, d, task, output, GraphicsKind.Framebuffer, d.CreateFramebuffer, ptr, passToken,
                colorViews[0], width, height, parentC: depthToken, hasDepth: pass.HasDepth, depthFormat: pass.DepthFormat, depthAttachmentLayout: pass.DepthAttachmentLayout,
                viewMask: pass.ViewMask, parentD: resolveToken, hasDepthResolve: pass.HasDepthResolve, colorViews: colorViews, colorCount: pass.ColorCount, frameLayers: layers);
        }
    }

    private int CreateLayout(Session s, Device d, FiberTask task, ulong address, ulong output)
    {
        Span<byte> b = stackalloc byte[48]; Read(task, address, b);
        uint count = U32(b, 20), pushCount = U32(b, 32);
        if (!CreateHeader(b, 30) || count > d.Profile.DescriptorSets || pushCount > 3) return InitializationFailed;
        Span<byte> push = stackalloc byte[36];
        DirectVulkanPushCoverage coverage = default;
        if (pushCount != 0)
        {
            Read(task, U64(b, 40), push[..((int)pushCount * 12)]);
            for (int i = 0; i < pushCount; i++)
            {
                var range = push.Slice(i * 12, 12);
                if (!coverage.TryAddRange(U32(range, 0), U32(range, 4), U32(range, 8),
                    d.Profile.PushBytes, out var next)) return InitializationFailed;
                coverage = next;
            }
        }
        ulong[] tokens = new ulong[count];
        Span<ulong> native = stackalloc ulong[(int)DirectVulkanPhysicalProfile.DescriptorSetsCap];
        if (count != 0) Read(task, U64(b, 24), System.Runtime.InteropServices.MemoryMarshal.AsBytes(tokens.AsSpan()));
        for (int i = 0; i < count; i++)
        {
            if (!d.DescriptorLayouts.TryGetValue(tokens[i], out var layout)) return InitializationFailed;
            native[i] = layout.Handle;
        }
        if (!ValidPipelineDescriptorLimits(d.Profile, d, tokens)) return InitializationFailed;
        InitHeader(b, 30); Put32(b, 20, count);
        fixed (byte* ptr = b, pr = push)
        fixed (ulong* sets = native)
        {
            if (count != 0) PutPointer(b, 24, sets);
            if (pushCount != 0) { Put32(b, 32, pushCount); PutPointer(b, 40, pr); }
            return CreateGraphicsObject(s, d, task, output, GraphicsKind.Layout, d.CreateLayout, ptr,
                pushCoverage: coverage, setLayouts: tokens);
        }
    }

    private static bool ReadStage(Device d, FiberTask task, Span<byte> b, uint stage, out byte[] name, out DirectVulkanShaderValidator.Shader? metadata)
    {
        name = []; metadata = null;
        if (!CreateHeader(b, 18) || U32(b, 20) != stage || U64(b, 40) != 0 ||
            !GetGraphics(d, U64(b, 24), GraphicsKind.Shader, out var module) || module.Shader is not { } shader || shader.Stage != stage)
            return false;
        Span<byte> guestName = stackalloc byte[shader.EntryPoint.Length];
        Read(task, U64(b, 32), guestName);
        if (!guestName.SequenceEqual(shader.EntryPoint)) return false;
        name = shader.EntryPoint; metadata = shader;
        InitHeader(b, 18); Put32(b, 20, stage); Put64(b, 24, module.Handle);
        return true;
    }

    private int CreatePipeline(Session s, Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if ((uint)f[3] != 1 || f[5] != 0) return InitializationFailed;
        ulong nativeCache = 0;
        if (f[2] != 0)
        {
            if (!GetGraphics(d, f[2], GraphicsKind.Cache, out var cache)) return InitializationFailed;
            nativeCache = cache.Handle;
        }
        Span<byte> b = stackalloc byte[144]; Read(task, f[4], b);
        ulong layoutToken = U64(b, 104), passToken = U64(b, 112);
        uint subpassIndex = U32(b, 120);
        if (U32(b, 0) != 28 || U32(b, 16) != 0 || U32(b, 20) != 2 || U64(b, 48) != 0 ||
            U64(b, 128) != 0 || unchecked((int)U32(b, 136)) != -1 ||
            !GetGraphics(d, layoutToken, GraphicsKind.Layout, out var layout)) return InitializationFailed;
        bool dynamicRendering = passToken == 0;
        Span<byte> rendering = stackalloc byte[40];
        uint passSamples = 0, passViewMask, passDepthLayout = DepthLayout, passDepthFormat, colorCount;
        Span<uint> colorFormats = stackalloc uint[(int)DirectVulkanPhysicalProfile.ColorAttachmentCap];
        bool passHasDepth; uint inputAttachmentCount = 0;
        ulong nativePass = 0;
        if (dynamicRendering)
        {
            if (subpassIndex != 0 || !ReadDynamicPipeline(d, task, U64(b, 8), rendering, colorFormats, out passViewMask, out passDepthFormat, out colorCount))
                return FeatureNotPresent;
            passHasDepth = passDepthFormat != 0;
        }
        else
        {
            if (U64(b, 8) != 0 || !GetGraphics(d, passToken, GraphicsKind.RenderPass, out var pass) ||
                subpassIndex >= pass.SubpassCount) return InitializationFailed;
            passSamples = pass.Samples; passViewMask = pass.ViewMask; passHasDepth = pass.HasDepth; passDepthFormat = pass.DepthFormat;
            colorCount = pass.SubpassColorCount(subpassIndex);
            if (pass.InputAttachmentPass && subpassIndex == 1) inputAttachmentCount = (uint)pass.InputAttachmentMap.Length;
            passDepthLayout = pass.DepthAttachmentLayout; nativePass = pass.Handle;
            for (int i = 0; i < colorCount; i++) colorFormats[i] = pass.Colors[inputAttachmentCount != 0 ? inputAttachmentCount : (uint)i].Format;
        }
        if (!ValidPipelineDescriptorLimits(d.Profile, d, layout.SetLayouts, colorCount)) return InitializationFailed;
        Span<byte> stages = stackalloc byte[96], vertex = stackalloc byte[48], assembly = stackalloc byte[32], viewport = stackalloc byte[48];
        Span<byte> raster = stackalloc byte[64], multisample = stackalloc byte[48], blend = stackalloc byte[56];
        Read(task, U64(b, 24), stages); Read(task, U64(b, 32), vertex); Read(task, U64(b, 40), assembly);
        Read(task, U64(b, 56), viewport); Read(task, U64(b, 64), raster); Read(task, U64(b, 72), multisample); Read(task, U64(b, 88), blend);
        if (dynamicRendering)
        {
            passSamples = U32(multisample, 20);
            Span<byte> properties = stackalloc byte[32];
            if (passSamples is not (1 or 4) || colorCount > 1 && (passSamples != 1 || passViewMask != 0) ||
                passHasDepth && (ImageFormat(d.Profile, d.ImageFormatQuery, d.Physical, DepthAttachment, 0, properties, passDepthFormat) != Success ||
                    (U32(properties, 20) & passSamples) == 0)) return FormatNotSupported;
            foreach (uint format in colorFormats[..(int)colorCount])
                if ((d.OptimalFeatures(format) & 0x80u) == 0 ||
                    ImageFormat(d.Profile, d.ImageFormatQuery, d.Physical, ColorAttachment, 0, properties, format) != Success ||
                    (U32(properties, 20) & passSamples) == 0) return FormatNotSupported;
        }
        if (!ReadStage(d, task, stages[..48], 1, out var vertexName, out var vertexShader) || !ReadStage(d, task, stages[48..], 16, out var fragmentName, out var fragmentShader) ||
            !CreateHeader(assembly, 20) || !DirectVulkanPrimitives.Supported(U32(assembly, 20), d.NativeTriangleFan, d.Profile.NativeLineOne, d.Profile.NativePointOne) || U32(assembly, 24) > 1 ||
            U32(assembly, 24) != 0 && !DirectVulkanPrimitives.RestartSupported(U32(assembly, 20)) ||
            !CreateHeader(viewport, 22) || U32(viewport, 20) != 1 || U32(viewport, 32) != 1 ||
            !CreateHeader(raster, 23) || U32(raster, 20) != 0 || U32(raster, 24) != 0 || U32(raster, 28) != 0 ||
            U32(raster, 32) != 0 || U32(raster, 36) > 1 || U32(raster, 40) > 1 || F32(raster, 56) != 1 ||
            !CreateHeader(multisample, 24) || U32(multisample, 20) != passSamples || U32(multisample, 24) != 0 ||
            U64(multisample, 32) != 0 || U32(multisample, 40) != 0 || U32(multisample, 44) != 0 ||
            !CreateHeader(blend, 26) || U32(blend, 20) != 0 || U32(blend, 28) != colorCount) return InitializationFailed;
        uint topology = U32(assembly, 20);
        bool primitiveRestart = U32(assembly, 24) != 0;
        Span<byte> vertexBinding = stackalloc byte[12 * (int)DirectVulkanPhysicalProfile.VertexBindingCap], vertexAttribute = stackalloc byte[16 * (int)DirectVulkanPhysicalProfile.VertexAttributeCap];
        if (passViewMask == 0 && (vertexShader!.Multiview || fragmentShader!.Multiview)) return FeatureNotPresent;
        if (vertexShader!.LayerIndex != null && (passViewMask != 0 || passSamples != 1)) return FeatureNotPresent;
        if (!DirectVulkanShaderValidator.VaryingsCompatible(vertexShader.Outputs, fragmentShader!.Inputs)) return FeatureNotPresent;
        if (!ReadVertexLayout(d, task, vertex, vertexShader.Inputs, vertexBinding, vertexAttribute, out var vertexLayout))
            return InitializationFailed;
        if (passViewMask != 0 && vertexLayout is { HasInstanceRate: true }) return FeatureNotPresent;
        if (topology != DirectVulkanPrimitives.TriangleList && vertexLayout == null) return FeatureNotPresent;
        if (topology <= DirectVulkanPrimitives.LineStrip &&
            (passSamples != 1 || passViewMask != 0 || vertexShader.LayerIndex != null ||
             topology == DirectVulkanPrimitives.PointList && !vertexShader.PointSizeOne)) return FeatureNotPresent;
        var pushRequired = DirectVulkanPushCoverage.ForStages(1, vertexShader.PushMask)
            .Union(DirectVulkanPushCoverage.ForStages(16, fragmentShader!.PushMask));
        if (!layout.PushCoverage.Covers(pushRequired) ||
            fragmentShader.FragmentOutputMask != (1u << (int)colorCount) - 1) return InitializationFailed;
        var uniform = DirectVulkanShaderValidator.MergeUniforms(vertexShader.Uniforms, fragmentShader.Uniforms);
        foreach (var requirement in uniform)
            if (!ShaderDescriptorCompatible(d, layout, requirement.Address, requirement.DeclaredCount, 6, requirement.Stages)) return InitializationFailed;
        var storageReads = DirectVulkanShaderValidator.MergeStorageReads(vertexShader.Storages, fragmentShader.Storages);
        foreach (var resource in storageReads)
            if (resource.Accesses.Any(access => access.Write || !access.Read) ||
                !ShaderDescriptorCompatible(d, layout, resource.Address, resource.DeclaredCount, 7, resource.Stages))
                return InitializationFailed;
        var inputs = fragmentShader.InputAttachments ?? [];
        if (inputs.Length > inputAttachmentCount) return FeatureNotPresent;
        foreach (var input in inputs)
            if (input.Index >= inputAttachmentCount || !ShaderDescriptorCompatible(d, layout, input.Address, 1, 10, 16)) return InitializationFailed;
        var textures = DirectVulkanShaderValidator.MergeSamples(vertexShader.Samples, fragmentShader.Samples);
        foreach (var texture in textures)
            if (!ShaderDescriptorCompatible(d, layout, texture.Image, texture.ImageCount, texture.Sampler.HasValue ? 2u : 1u, texture.Stages) ||
                texture.Sampler is { } sampler && !ShaderDescriptorCompatible(d, layout, sampler, 1, 0, texture.Stages))
                return InitializationFailed;
        Span<byte> dynamicInfo = stackalloc byte[32], dynamicStates = stackalloc byte[32];
        if (!ReadDynamicState(task, U64(b, 96), dynamicInfo, dynamicStates, out uint dynamicMask)) return InitializationFailed;
        bool depthBias = U32(raster, 40) != 0;
        Span<byte> dsInfo = stackalloc byte[104]; dsInfo.Clear();
        ulong depthAddress = U64(b, 80);
        const uint depthDynamic = DynamicDepthBias | DynamicStencilCompare | DynamicStencilWrite | DynamicStencilReference;
        if (!passHasDepth)
        {
            if (depthAddress != 0 || depthBias || (dynamicMask & depthDynamic) != 0) return FeatureNotPresent;
        }
        else
        {
            Read(task, depthAddress, dsInfo);
            if (!CreateHeader(dsInfo, 25) || U32(dsInfo, 20) > 1 || U32(dsInfo, 24) > 1 || U32(dsInfo, 28) > 7 ||
                U32(dsInfo, 32) != 0 || U32(dsInfo, 36) > 1 || DepthOnlyFormat(passDepthFormat) && U32(dsInfo, 36) != 0 ||
                passDepthLayout == DepthReadOnlyStencilLayout && U32(dsInfo, 24) != 0) return FeatureNotPresent;
            // No separate per-face stencil settings in this bounded profile.
            var frontState = dsInfo[40..68]; var backState = dsInfo[68..96];
            if (U32(dsInfo, 36) != 0)
            {
                for (int i = 0; i < 16; i += 4) if (U32(frontState, i) > 7) return InitializationFailed;
                // For read-only stencil require KEEP on all operations.
                // This remains safe even when dynamic write masks change.
                if (passDepthLayout == DepthStencilReadOnlyLayout &&
                    (U32(frontState, 0) != 0 || U32(frontState, 4) != 0 || U32(frontState, 8) != 0))
                    return FeatureNotPresent;
                for (int i = 16; i < 28; i += 4)
                {
                    uint bit = 1u << (i / 4 + 2);
                    if ((dynamicMask & bit) != 0) { Put32(frontState, i, 0); Put32(backState, i, 0); }
                    else if (U32(frontState, i) > 255) return InitializationFailed;
                }
                if (!frontState.SequenceEqual(backState)) return InitializationFailed;
            }
            else
            {
                if ((dynamicMask & (DynamicStencilCompare | DynamicStencilWrite | DynamicStencilReference)) != 0)
                    return InitializationFailed;
                frontState.Clear(); backState.Clear();
            }
            Put32(dsInfo, 96, 0); Put32(dsInfo, 100, 0x3f800000);
        }
        if ((dynamicMask & DynamicDepthBias) != 0 && !depthBias) return InitializationFailed;
        float biasConstant = depthBias && (dynamicMask & DynamicDepthBias) == 0 ? F32(raster, 44) : 0,
            biasClamp = depthBias && (dynamicMask & DynamicDepthBias) == 0 ? F32(raster, 48) : 0,
            biasSlope = depthBias && (dynamicMask & DynamicDepthBias) == 0 ? F32(raster, 52) : 0;
        if (!ValidDepthBias(biasConstant, biasClamp, biasSlope)) return FeatureNotPresent;
        Span<byte> vp = stackalloc byte[24], scissor = stackalloc byte[16], blendAtt = stackalloc byte[(int)colorCount * 32];
        Read(task, U64(blend, 32), blendAtt);
        uint width = 0, height = 0, front = U32(raster, 36);
        if ((dynamicMask & DynamicViewport) == 0)
        {
            Read(task, U64(viewport, 24), vp);
            if (!ViewportBounds(d.Profile, vp, d.Maintenance1Enabled, out width, out height) || F32(vp, 0) != 0 ||
                MathF.Min(F32(vp, 4), F32(vp, 4) + F32(vp, 12)) != 0)
                return InitializationFailed;
        }
        if ((dynamicMask & DynamicScissor) == 0)
        {
            Read(task, U64(viewport, 40), scissor);
            if (!ScissorBounds(d.Profile, scissor, out uint sw, out uint sh) || U32(scissor, 0) != 0 || U32(scissor, 4) != 0 ||
                width != 0 && (width != sw || height != sh)) return InitializationFailed;
            width = sw; height = sh;
        }
        for (int i = 0; i < colorCount; i++)
        {
            var att = blendAtt.Slice(i * 32, 32);
            if (U32(att, 0) > 1 || (U32(att, 28) & ~15u) != 0) return InitializationFailed;
            if (U32(att, 0) != 0)
            {
                // No dual-source blending; independentBlend is negotiated separately.
                if ((d.OptimalFeatures(colorFormats[i]) & 0x100u) == 0 || U32(att, 4) > 13 ||
                    U32(att, 8) > 13 || U32(att, 12) > 4 || U32(att, 16) > 13 ||
                    U32(att, 20) > 13 || U32(att, 24) > 4) return FeatureNotPresent;
            }
            else att[4..28].Clear();
            if (i != 0 && !d.IndependentBlend && !att.SequenceEqual(blendAtt[..32])) return FeatureNotPresent;
        }
        Span<byte> blendConstants = stackalloc byte[16];
        if ((dynamicMask & DynamicBlendConstants) == 0)
        {
            blend[40..56].CopyTo(blendConstants);
            if (!ColorValue(blendConstants)) return InitializationFailed;
        }
        else blendConstants.Clear();

        InitHeader(vertex, 19); InitHeader(assembly, 20); Put32(assembly, 20, topology); Put32(assembly, 24, primitiveRestart ? 1u : 0u);
        InitHeader(viewport, 22); Put32(viewport, 20, 1); Put32(viewport, 32, 1);
        InitHeader(raster, 23); Put32(raster, 36, front); Put32(raster, 56, 0x3f800000);
        Put32(raster, 40, depthBias ? 1u : 0u); Put32(raster, 44, BitConverter.SingleToUInt32Bits(biasConstant));
        Put32(raster, 48, BitConverter.SingleToUInt32Bits(biasClamp)); Put32(raster, 52, BitConverter.SingleToUInt32Bits(biasSlope));
        InitHeader(multisample, 24); Put32(multisample, 20, passSamples);
        InitHeader(blend, 26); Put32(blend, 28, colorCount); blendConstants.CopyTo(blend[40..]);
        InitHeader(b, 28); Put32(b, 20, 2); Put64(b, 104, layout.Handle); Put64(b, 112, nativePass); Put32(b, 120, subpassIndex); Put32(b, 136, uint.MaxValue);
        var pipelineColors = new ColorAttachmentMetadata[colorCount];
        for (int i = 0; i < colorCount; i++) pipelineColors[i] = new(0, 0, false, false, colorFormats[i]);
        WriteToken(task, f[6], 0);
        ulong token = Token((uint)s.Token), handle = 0;
        int rc;
        fixed (byte* ptr = b, st = stages, vi = vertex, ia = assembly, vs = viewport, rs = raster, ms = multisample,
            bs = blend, v = vp, sc = scissor, att = blendAtt, vertexEntry = vertexName, fragmentEntry = fragmentName,
            vb = vertexBinding, va = vertexAttribute, ds = dynamicInfo, states = dynamicStates, depthState = dsInfo, render = rendering)
        fixed (uint* formats = colorFormats)
        {
            if (dynamicRendering)
            {
                PutPointer(rendering, 24, formats);
                PutPointer(b, 8, render);
            }
            if (vertexLayout != null)
            {
                Put32(vertex, 20, (uint)vertexLayout.Bindings.Length); PutPointer(vertex, 24, vb);
                Put32(vertex, 32, vertexLayout.AttributeCount); PutPointer(vertex, 40, va);
            }
            PutPointer(stages, 32, vertexEntry); PutPointer(stages, 80, fragmentEntry);
            if ((dynamicMask & DynamicViewport) == 0) PutPointer(viewport, 24, v);
            if ((dynamicMask & DynamicScissor) == 0) PutPointer(viewport, 40, sc);
            if (dynamicMask != 0) { PutPointer(dynamicInfo, 24, states); PutPointer(b, 96, ds); }
            if (passHasDepth) PutPointer(b, 80, depthState);
            PutPointer(blend, 32, att);
            PutPointer(b, 24, st); PutPointer(b, 32, vi); PutPointer(b, 40, ia); PutPointer(b, 56, vs);
            PutPointer(b, 64, rs); PutPointer(b, 72, ms); PutPointer(b, 88, bs);
            rc = ((delegate* unmanaged<nint, ulong, uint, void*, void*, ulong*, int>)d.CreatePipeline)(d.Handle, nativeCache, 1, ptr, null, &handle);
        }
        if (rc != Success)
        {
            // vkCreateGraphicsPipelines may return a partial object on failure.
            if (handle != 0) DestroyGraphicsNative(d, GraphicsKind.Pipeline, handle);
            return rc;
        }
        return SaveGraphics(d, task, token, f[6], GraphicsKind.Pipeline, handle, layoutToken, passToken, width, height, null, uniform, vertexLayout, dynamicMask, storage: storageReads, pushCoverage: pushRequired, subpassIndex: subpassIndex, viewMask: passViewMask, requiresInstanceZero: vertexShader.RequiresInstanceZero || fragmentShader.RequiresInstanceZero, samples: passSamples, hasDepth: passHasDepth, depthFormat: passDepthFormat, dynamicRendering: dynamicRendering, textureSamples: textures, colors: pipelineColors, colorCount: colorCount, layerIndex: vertexShader.LayerIndex, topology: topology, primitiveRestart: primitiveRestart, inputAttachments: inputs);
    }

    private static bool CanGraphicsRecord(Device d, CommandBuffer c) => (d.QueueFlags & 1) != 0 &&
        c.State == CommandState.Recording && c.NativeRecording && c.ImageOperations < MaxCommandOperations;

    private static void UseGraphics(CommandBuffer c, ulong token)
    {
        if (!c.UsedGraphics.Contains(token)) c.UsedGraphics.Add(token);
    }

    private static int DispatchGraphicsCommand(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        switch ((DirectVulkanOperation)f[0])
        {
            case DirectVulkanOperation.CmdBeginRendering: return BeginDynamicRender(d, c, task, f[2]);
            case DirectVulkanOperation.CmdEndRendering: return EndDynamicRender(d, c);
            case DirectVulkanOperation.CmdBeginRenderPass2:
            case DirectVulkanOperation.CmdNextSubpass2:
            case DirectVulkanOperation.CmdEndRenderPass2: return RecordRenderPass2(d, c, task, f);
            case DirectVulkanOperation.CmdBeginRenderPass: return BeginRender(d, c, task, f[2], (uint)f[3]);
            case DirectVulkanOperation.CmdEndRenderPass: return EndRender(d, c);
            case DirectVulkanOperation.CmdNextSubpass: return NextGraphicsSubpass(d, c, (uint)f[2]);
            case DirectVulkanOperation.CmdBindPipeline:
                return (uint)f[2] == 1 ? BindComputePipeline(d, c, f[3]) : BindGraphicsPipeline(d, c, (uint)f[2], f[3]);
            case DirectVulkanOperation.CmdPushConstants: return RecordPushConstants(d, c, task, f);
            case DirectVulkanOperation.CmdDispatchIndirect: return RecordDispatchIndirect(d, c, f[2], f[3]);
            case DirectVulkanOperation.CmdDrawIndirect: return RecordDrawIndirect(d, c, f[2], f[3], (uint)f[4], (uint)f[5], false);
            case DirectVulkanOperation.CmdDrawIndexedIndirect: return RecordDrawIndirect(d, c, f[2], f[3], (uint)f[4], (uint)f[5], true);
            case DirectVulkanOperation.CmdDispatch: return RecordDispatch(d, c, (uint)f[2], (uint)f[3], (uint)f[4]);
            case DirectVulkanOperation.CmdSetViewport: return SetViewportOrScissor(d, c, task, f, true);
            case DirectVulkanOperation.CmdSetScissor: return SetViewportOrScissor(d, c, task, f, false);
            case DirectVulkanOperation.CmdSetLineWidth: return SetLineWidth(d, c, f[2]);
            case DirectVulkanOperation.CmdSetDepthBias: return SetDepthBias(d, c, f);
            case DirectVulkanOperation.CmdSetDepthBounds: return SetDepthBounds(d, c, f);
            case DirectVulkanOperation.CmdSetStencilCompareMask:
            case DirectVulkanOperation.CmdSetStencilWriteMask:
            case DirectVulkanOperation.CmdSetStencilReference: return SetStencil(d, c, f);
            case DirectVulkanOperation.CmdSetBlendConstants: return SetBlendConstants(d, c, task, f[2]);
            case DirectVulkanOperation.CmdClearAttachments: return ClearRenderAttachments(d, c, task, f);
            case DirectVulkanOperation.CmdBindVertexBuffers: return BindVertexBuffer(d, c, task, f);
            case DirectVulkanOperation.CmdBindIndexBuffer: return BindIndex(d, c, f[2], f[3], (uint)f[4]);
            case DirectVulkanOperation.CmdDrawIndexed: return DrawIndexedTriangle(d, c, (uint)f[2], (uint)f[3], (uint)f[4], unchecked((int)f[5]), (uint)f[6]);
            case DirectVulkanOperation.CmdBindDescriptorSets: return BindDescriptorSet(d, c, task, f);
            case DirectVulkanOperation.CmdDraw: return DrawTriangle(d, c, (uint)f[2], (uint)f[3], (uint)f[4], (uint)f[5]);
            default: return InitializationFailed;
        }
    }

    private readonly record struct ActiveColor(ImageUse[] Uses, uint Final, bool Stored, ImageUse[]? Resolves = null);

    private static void EndColorScope(CommandBuffer c)
    {
        foreach (var color in c.ActiveColors.AsSpan(0, c.ActiveColorCount))
        {
            foreach (var use in color.Uses) { use.Layout = color.Final; use.Defined = color.Stored; }
            if (color.Resolves != null)
                foreach (var resolve in color.Resolves) resolve.Defined = true;
        }
        Array.Clear(c.ActiveColors); c.ActiveColorCount = 0;
    }

    private static bool ActiveColorImage(CommandBuffer c, ImageUse image)
    {
        foreach (var color in c.ActiveColors.AsSpan(0, c.ActiveColorCount))
            if (Array.IndexOf(color.Uses, image) >= 0 ||
                color.Resolves != null && Array.IndexOf(color.Resolves, image) >= 0) return true;
        return false;
    }

    private static int ClearRenderAttachments(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        uint count = (uint)f[2];
        if (!CanGraphicsRecord(d, c) || count == 0 || count > d.Profile.ColorAttachments + 1 || (uint)f[4] != 1 ||
            !ScopeExtent(d, c, out uint width, out uint height)) return Poison(c);
        bool hasDepth;
        uint depthLayout, colorCount, layers, depthFormat;
        Span<uint> formats = stackalloc uint[(int)DirectVulkanPhysicalProfile.ColorAttachmentCap];
        if (c.Rendering is { } scope) { hasDepth = scope.HasDepth; depthFormat = scope.DepthFormat; depthLayout = DepthLayout; colorCount = (uint)c.ActiveColorCount; layers = scope.Layers; scope.Formats.CopyTo(formats); }
        else if (GetGraphics(d, c.ActiveFramebuffer, GraphicsKind.Framebuffer, out var frame))
        {
            if (!GetGraphics(d, frame.ParentA, GraphicsKind.RenderPass, out var pass)) return Poison(c);
            hasDepth = frame.HasDepth; depthFormat = frame.DepthFormat; depthLayout = frame.DepthAttachmentLayout;
            colorCount = pass.SubpassColorCount(c.ActiveSubpass); layers = frame.FrameLayers;
            for (int i = 0; i < colorCount; i++)
                formats[i] = pass.Colors[pass.InputAttachmentPass && c.ActiveSubpass == 1 ? pass.InputAttachmentMap.Length : i].Format;
        }
        else return Poison(c);
        Span<byte> attachments = stackalloc byte[(int)count * 24], rectangle = stackalloc byte[24];
        Read(task, f[3], attachments); Read(task, f[5], rectangle);
        uint colorMask = 0, depthMask = 0;
        for (int i = 0; i < count; i++)
        {
            var attachment = attachments.Slice(i * 24, 24);
            uint aspect = U32(attachment, 0), color = U32(attachment, 4);
            if (aspect == 1)
            {
                if (color >= colorCount || (colorMask & (1u << (int)color)) != 0 || !ColorValue(attachment[8..], formats[(int)color])) return Poison(c);
                colorMask |= 1u << (int)color;
            }
            else
            {
                if (!hasDepth || aspect is not (2 or 4 or 6) || (aspect & ~FormatAspect(depthFormat)) != 0 || (depthMask & aspect) != 0 ||
                    !AspectWritable(depthLayout, aspect) || !DepthStencilValue(attachment[8..], aspect)) return Poison(c);
                depthMask |= aspect;
                Put32(attachment, 4, 0);
                if ((aspect & 2) == 0) Put32(attachment, 8, 0);
                if ((aspect & 4) == 0) Put32(attachment, 12, 0);
                attachment[16..].Clear();
            }
        }
        if (!ScissorBounds(d.Profile, rectangle, out uint right, out uint bottom) || right > width || bottom > height ||
            U32(rectangle, 16) >= layers || U32(rectangle, 20) == 0 ||
            U32(rectangle, 20) > layers - U32(rectangle, 16)) return Poison(c);
        fixed (byte* att = attachments, rect = rectangle)
            ((delegate* unmanaged<nint, uint, void*, uint, void*, void>)d.ClearAttachments)(c.Handle, count, att, 1, rect);
        c.ImageOperations++;
        return Success;
    }

    private static int BeginRender(Device d, CommandBuffer c, FiberTask task, ulong address, uint contents, bool renderPass2 = false)
    {
        if (!CanGraphicsRecord(d, c) || c.InRenderScope || contents > 1) return Poison(c);
        Span<byte> b = stackalloc byte[64]; Read(task, address, b);
        ulong passToken = U64(b, 16), frameToken = U64(b, 24);
        if (U32(b, 0) != 43 || U32(b, 32) != 0 || U32(b, 36) != 0 ||
            !GetGraphics(d, passToken, GraphicsKind.RenderPass, out var pass) ||
            !GetGraphics(d, frameToken, GraphicsKind.Framebuffer, out var frame) || frame.ParentA != passToken ||
            (pass.HasDepth || pass.ViewMask != 0 || pass.ColorCount != 1 || frame.FrameLayers != 1) && contents != 0 ||
            U32(b, 40) != frame.Width || U32(b, 44) != frame.Height) return Poison(c);
        Span<byte> group = stackalloc byte[32], groupRect = stackalloc byte[16];
        bool hasGroup = U64(b, 8) != 0;
        if (hasGroup && !ReadGroupRenderBegin(d, task, U64(b, 8), group, groupRect, frame.Width, frame.Height))
            return Poison(c);
        if (c.ReadyGraphicsScope || renderPass2 || hasGroup || contents != 0 || pass.SubpassCount != 1 ||
            pass.ColorCount != 1 || pass.HasDepth || pass.Samples != 1 || pass.ViewMask != 0 ||
            frame.FrameLayers != 1 || pass.InputAttachmentPass || pass.Colors[0].Format != Rgba8)
            c.DeferredGraphicsOnly = false;
        else c.ReadyGraphicsScope = true;
        uint clearCount = U32(b, 48);
        if (clearCount > pass.ColorCount) return Poison(c);
        Span<byte> color = stackalloc byte[(int)pass.ColorCount * 16]; color.Clear();
        if (clearCount != 0) Read(task, U64(b, 56), color[..((int)clearCount * 16)]);
        for (int i = 0; i < pass.ColorCount; i++)
        {
            var metadata = pass.Colors[i];
            if (!metadata.Load && (i >= clearCount || !ColorValue(color.Slice(i * 16, 16), metadata.Format)) ||
                !GetGraphics(d, frame.ColorViews[i], GraphicsKind.View, out var view) ||
                !d.Images.TryGetValue(view.ParentA, out var image) || !image.Bound) return Poison(c);
            if (metadata.Load) color.Slice(i * 16, 16).Clear();
            var uses = StartAttachmentUses(d, c, image, view.ParentA, view, frame.FrameLayers, pass.ViewMask,
                metadata.Initial, ColorLayout, metadata.Load);
            if (uses == null) return Poison(c);
            c.ActiveColors[i] = new(uses, metadata.Final, metadata.Stored);
            UseGraphics(c, frame.ColorViews[i]);
        }
        c.ActiveColorCount = (int)pass.ColorCount;
        if (pass.HasDepth)
        {
            if (!GetGraphics(d, frame.ParentC, GraphicsKind.View, out var depthView) ||
                !d.Images.TryGetValue(depthView.ParentA, out var depthImage) || depthImage.MemoryToken == 0)
                return Poison(c);
            if (StartAttachmentUses(d, c, depthImage, depthView.ParentA, depthView, frame.FrameLayers, pass.ViewMask,
                pass.DepthAttachmentLayout, pass.DepthAttachmentLayout, true, depthReady: true) == null) return Poison(c);
            UseGraphics(c, frame.ParentC);
            if (pass.HasDepthResolve)
            {
                if (!GetGraphics(d, frame.ParentD, GraphicsKind.View, out var resolveView) ||
                    !d.Images.TryGetValue(resolveView.ParentA, out var resolveImage) || resolveImage.MemoryToken == 0)
                    return Poison(c);
                if (StartAttachmentUses(d, c, resolveImage, resolveView.ParentA, resolveView, frame.FrameLayers, pass.ViewMask,
                    DepthLayout, DepthLayout, true, depthReady: true) == null) return Poison(c);
                UseGraphics(c, frame.ParentD);
            }
        }
        InitHeader(b, 43); Put64(b, 16, pass.Handle); Put64(b, 24, frame.Handle); Put32(b, 40, frame.Width); Put32(b, 44, frame.Height); Put32(b, 48, clearCount);
        fixed (byte* ptr = b, clear = color, g = group, rect = groupRect)
        {
            if (hasGroup) { PutPointer(group, 24, U32(group, 20) == 0 ? null : rect); PutPointer(b, 8, g); }
            if (clearCount != 0) PutPointer(b, 56, clear);
            if (renderPass2)
            {
                Span<byte> beginInfo = stackalloc byte[24]; InitHeader(beginInfo, 1000109005); Put32(beginInfo, 16, contents);
                fixed (byte* subpass = beginInfo)
                    ((delegate* unmanaged<nint, void*, void*, void>)d.BeginRenderPass2)(c.Handle, ptr, subpass);
            }
            else ((delegate* unmanaged<nint, void*, uint, void>)d.BeginRenderPass)(c.Handle, ptr, contents);
        }
        UseGraphics(c, passToken); UseGraphics(c, frameToken);
        c.ActiveRenderPass2 = renderPass2; c.ActiveFramebuffer = frameToken; c.BoundPipeline = 0; c.ActiveSubpass = 0; c.SubpassContents = contents;
        c.ImageOperations++;
        return Success;
    }

    private static int EndRender(Device d, CommandBuffer c, bool renderPass2 = false)
    {
        if (!CanGraphicsRecord(d, c) || c.ActiveFramebuffer == 0 || c.ActiveColorCount == 0 || c.ActiveQuery != 0 ||
            !GetGraphics(d, c.ActiveFramebuffer, GraphicsKind.Framebuffer, out var frame) ||
            !GetGraphics(d, frame.ParentA, GraphicsKind.RenderPass, out var pass) ||
            c.ActiveSubpass + 1 != pass.SubpassCount || c.ActiveRenderPass2 != renderPass2) return Poison(c);
        if (renderPass2)
        {
            Span<byte> endInfo = stackalloc byte[16]; InitHeader(endInfo, 1000109006);
            fixed (byte* p = endInfo) ((delegate* unmanaged<nint, void*, void>)d.EndRenderPass2)(c.Handle, p);
        }
        else ((delegate* unmanaged<nint, void>)d.EndRenderPass)(c.Handle);
        EndColorScope(c);
        c.ActiveRenderPass2 = false; c.ActiveFramebuffer = 0; c.BoundPipeline = 0; c.ActiveSubpass = c.SubpassContents = 0;
        c.ImageOperations++;
        return Success;
    }

    private static int NextGraphicsSubpass(Device d, CommandBuffer c, uint contents, bool renderPass2 = false)
    {
        if (!CanGraphicsRecord(d, c) || contents > 1 || c.ActiveFramebuffer == 0 || c.ActiveColorCount == 0 ||
            c.ActiveQuery != 0 || !GetGraphics(d, c.ActiveFramebuffer, GraphicsKind.Framebuffer, out var frame) ||
            !GetGraphics(d, frame.ParentA, GraphicsKind.RenderPass, out var pass) ||
            c.ActiveSubpass + 1 >= pass.SubpassCount || (pass.ViewMask != 0 || pass.InputAttachmentPass) && contents != 0 || c.ActiveRenderPass2 != renderPass2) return Poison(c);
        if (renderPass2)
        {
            Span<byte> beginInfo = stackalloc byte[24], endInfo = stackalloc byte[16];
            InitHeader(beginInfo, 1000109005); Put32(beginInfo, 16, contents); InitHeader(endInfo, 1000109006);
            fixed (byte* b = beginInfo, e = endInfo)
                ((delegate* unmanaged<nint, void*, void*, void>)d.NextSubpass2)(c.Handle, b, e);
        }
        else ((delegate* unmanaged<nint, uint, void>)d.NextSubpass)(c.Handle, contents);
        if (pass.InputAttachmentPass)
        {
            // Full-scope clear in subpass 0 defines the source even
            // without a draw. The validated native dependency makes that
            // defined content visible as an input in subpass 1.
            foreach (uint source in pass.InputAttachmentMap)
                foreach (var use in c.ActiveColors[source].Uses) { use.Layout = ShaderReadLayout; use.Defined = true; }
        }
        c.ActiveSubpass++; c.SubpassContents = contents; c.BoundPipeline = 0; c.ImageOperations++;
        return Success;
    }

    private static int BindGraphicsPipeline(Device d, CommandBuffer c, uint bindPoint, ulong token)
    {
        if (!CanGraphicsRecord(d, c) || bindPoint != 0 || !ScopeExtent(d, c, out uint width, out uint height) ||
            !GetGraphics(d, token, GraphicsKind.Pipeline, out var pipeline) ||
            pipeline.Width != 0 && (pipeline.Width != width || pipeline.Height != height) ||
            c.Level == 1 && (pipeline.Uniforms.Length != 0 || pipeline.TextureSamples.Length != 0 || pipeline.Storages.Length != 0 || pipeline.InputAttachments.Length != 0 || pipeline.Vertex != null || !pipeline.PushCoverage.IsEmpty || pipeline.DynamicMask != 0))
            return Poison(c);
        if (c.Rendering is { } scope)
        {
            if (!pipeline.DynamicRendering || pipeline.Samples != scope.Samples || pipeline.DepthFormat != scope.DepthFormat ||
                pipeline.ViewMask != scope.ViewMask || pipeline.ColorCount != c.ActiveColorCount ||
                pipeline.LayerIndex is uint layer && layer >= scope.Layers) return Poison(c);
            for (int i = 0; i < scope.Formats.Length; i++)
                if (pipeline.Colors[i].Format != scope.Formats[i]) return Poison(c);
        }
        else if (pipeline.DynamicRendering || !GetGraphics(d, c.ActiveFramebuffer, GraphicsKind.Framebuffer, out var frame) ||
            pipeline.ParentB != frame.ParentA || pipeline.SubpassIndex != c.ActiveSubpass ||
            pipeline.LayerIndex is uint frameLayer && frameLayer >= frame.FrameLayers) return Poison(c);
        // Owned non-indexed vertex streams and ordinary fragment 2D
        // sampling may use ready retirement; complex shader/state
        // domains remain synchronous until their own acceptance.
        if (pipeline.TextureSamples.Any(t => t.ViewType != 1 || t.Compare || t.Stages != 16) || pipeline.Storages.Length != 0 ||
            !pipeline.PushCoverage.IsEmpty || pipeline.DynamicMask != 0)
            c.DeferredGraphicsOnly = false;
        if (pipeline.Vertex != null && pipeline.TextureSamples.Length != 0)
            c.ReadyGraphicsDomain |= 1u;
        ((delegate* unmanaged<nint, uint, ulong, void>)d.BindPipeline)(c.Handle, 0, pipeline.Handle);
        UseGraphics(c, token); c.BoundPipeline = token; c.DynamicSet &= pipeline.DynamicMask; c.ImageOperations++;
        return Success;
    }

    private static int DrawTriangle(Device d, CommandBuffer c, uint vertices, uint instances, uint firstVertex, uint firstInstance)
    {
        if (!CanGraphicsRecord(d, c) || !c.InRenderScope || c.BoundPipeline == 0 ||
            vertices > DirectVulkanPhysicalProfile.VertexElementsCap ||
            !GetGraphics(d, c.BoundPipeline, GraphicsKind.Pipeline, out var pipeline) || !DirectVulkanPrimitives.ValidCount(pipeline.Topology, vertices) || !ValidDrawInstances(d, pipeline, instances, firstInstance) || !DynamicDrawReady(d, c, pipeline) || !PushReady(c, pipeline) || !RecordVertexRead(d, c, pipeline, firstVertex, vertices, firstInstance, instances) || !RecordGraphicsDescriptorReads(d, c, pipeline)) return Poison(c);
        ((delegate* unmanaged<nint, uint, uint, uint, uint, void>)d.Draw)(c.Handle, vertices, instances, firstVertex, firstInstance);
        c.ImageOperations++;
        return Success;
    }
}
#endif
