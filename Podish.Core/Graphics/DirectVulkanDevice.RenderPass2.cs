#if PODISH_NATIVE_VULKAN
using Fiberish.Core;
using System.Runtime.InteropServices;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private static readonly byte[] RenderPass2Name = "VK_KHR_create_renderpass2\0"u8.ToArray();

    private sealed partial class Session
    {
        internal Dictionary<nint, NativeRenderPass2Path>? RenderPass2Capabilities;
        internal bool? AnyRenderPass2;
    }

    private sealed partial class Device
    {
        internal nint CreateRenderPass2, BeginRenderPass2, NextSubpass2, EndRenderPass2;
        internal bool RenderPass2Enabled => CreateRenderPass2 != 0;
    }

    private NativeRenderPass2Path NativeRenderPass2(Session s, nint physical)
    {
        // The guest remains Vulkan 1.0: both real prerequisite extensions
        // must be available on this physical device.
        if (NativeMultiview(s, physical).Path == NativeMultiviewPath.None ||
            NativeMaintenance2(s, physical) == NativeMaintenance2Path.None) return NativeRenderPass2Path.None;
        s.RenderPass2Capabilities ??= [];
        if (s.RenderPass2Capabilities.TryGetValue(physical, out var path)) return path;
        var properties = s.PhysicalProfiles[physical].NativeProperties;
        uint api = U32(properties, 0);
        bool extension = Math.Min(api, s.NativeApi) < Version12 && HasNativeDeviceExtension(s.Instance, physical, RenderPass2Name);
        path = DirectVulkanCapabilityPolicy.RenderPass2(s.NativeApi, api, extension);
        s.RenderPass2Capabilities.Add(physical, path);
        return path;
    }

    private bool AnyRenderPass2(Session s)
    {
        if (s.AnyRenderPass2 is bool known) return known;
        if (EnsurePhysicalDevices(s) != Success) return false;
        bool available = false;
        foreach (nint device in s.PhysicalDevices!)
            if (NativeRenderPass2(s, device) != NativeRenderPass2Path.None) { available = true; break; }
        return (s.AnyRenderPass2 = available).Value;
    }

    private static bool InitializeRenderPass2(Session s, Device d, NativeRenderPass2Path path)
    {
        bool core = path == NativeRenderPass2Path.Core;
        d.CreateRenderPass2 = DeviceProc(s, d.Handle, core ? "vkCreateRenderPass2\0"u8 : "vkCreateRenderPass2KHR\0"u8);
        d.BeginRenderPass2 = DeviceProc(s, d.Handle, core ? "vkCmdBeginRenderPass2\0"u8 : "vkCmdBeginRenderPass2KHR\0"u8);
        d.NextSubpass2 = DeviceProc(s, d.Handle, core ? "vkCmdNextSubpass2\0"u8 : "vkCmdNextSubpass2KHR\0"u8);
        d.EndRenderPass2 = DeviceProc(s, d.Handle, core ? "vkCmdEndRenderPass2\0"u8 : "vkCmdEndRenderPass2KHR\0"u8);
        return d.CreateRenderPass2 != 0 && d.BeginRenderPass2 != 0 && d.NextSubpass2 != 0 && d.EndRenderPass2 != 0;
    }

    private static bool ReadAttachmentReference2(FiberTask task, ulong address, Span<byte> reference,
        uint attachment, uint layout, uint aspect)
    {
        return ReadPromotedInput(task, address, DirectVulkanStruct.AttachmentReference2, reference) &&
            U32(reference, 16) == attachment && U32(reference, 20) == layout &&
            (U32(reference, 24) == 0 || U32(reference, 24) == aspect);
    }

    private int CreateRenderPass2(Session s, Device d, FiberTask task, ulong address, ulong allocator, ulong output)
    {
        if (!d.RenderPass2Enabled) return FeatureNotPresent;
        if (allocator != 0 || d.Graphics.Count >= MaxGraphicsObjects || (d.QueueFlags & 1) == 0) return InitializationFailed;
        Span<byte> info = stackalloc byte[80];
        if (!ReadPromotedInput(task, address, DirectVulkanStruct.RenderPassCreateInfo2, info) || U32(info, 16) != 0)
            return InitializationFailed;
        uint ac = U32(info, 20), sc = U32(info, 32), dc = U32(info, 48), cc = U32(info, 64);
        if (ac == 0 || ac > d.Profile.ColorAttachments + 2 || sc is 0 or > 2 ||
            dc != sc - 1 && !(sc == 1 && dc == 1) || cc > DirectVulkanCapabilityPolicy.MultiviewMinimumViews) return InitializationFailed;
        Span<byte> attachment = stackalloc byte[(int)ac * 56], canonical = stackalloc byte[(int)ac * 36],
            subpass = stackalloc byte[(int)sc * 88], colorReferences = stackalloc byte[(int)sc * (int)DirectVulkanPhysicalProfile.ColorAttachmentCap * 32],
            inputReference = stackalloc byte[(int)DirectVulkanPhysicalProfile.InputAttachmentCap * 32], depthReference = stackalloc byte[32], resolveReference = stackalloc byte[32], resolve = stackalloc byte[32], dependency = stackalloc byte[48];
        Span<uint> masks = stackalloc uint[(int)sc], correlations = stackalloc uint[(int)cc];
        Span<int> offsets = stackalloc int[(int)dc];
        for (int i = 0; i < ac; i++)
        {
            var a = attachment.Slice(i * 56, 56);
            if (!ReadPromotedInput(task, GuestOffset(U64(info, 24), (ulong)i * 56), DirectVulkanStruct.AttachmentDescription2, a))
                return InitializationFailed;
            a.Slice(16, 36).CopyTo(canonical.Slice(i * 36, 36));
        }
        if ((U64(info, 40) & 7) != 0) return InitializationFailed;
        Read(task, U64(info, 40), subpass);
        uint colorCount = U32(subpass, 40);
        bool inputPass = sc == 2 && U32(subpass, 88 + 28) != 0;
        bool hasDepth = false, hasResolve = false;
        if (inputPass ? colorCount == 0 || colorCount > DirectVulkanPhysicalProfile.InputAttachmentCap || ac != colorCount + 1 || cc != 0 :
            !AttachmentShape(d, ac, colorCount, sc, true, out hasDepth, out hasResolve)) return InitializationFailed;
        uint[] inputMap = inputPass ? new uint[colorCount] : [];
        for (int i = 0; i < sc; i++)
        {
            var sub = subpass.Slice(i * 88, 88);
            uint subColors = inputPass && i == 1 ? 1u : colorCount;
            if (U32(sub, 0) != 1000109002 || (U64(sub, 8) != 0) != hasResolve ||
                U32(sub, 16) != 0 || U32(sub, 20) != 0 || U32(sub, 28) != (inputPass && i == 1 ? colorCount : 0u) || U32(sub, 40) != subColors ||
                U64(sub, 56) != 0 || (U64(sub, 64) != 0) != hasDepth || U32(sub, 72) != 0)
                return InitializationFailed;
            masks[i] = U32(sub, 24);
            for (uint color = 0; color < subColors; color++)
                if (!ReadAttachmentReference2(task, GuestOffset(U64(sub, 48), color * 32u),
                    colorReferences.Slice((i * (int)colorCount + (int)color) * 32, 32), inputPass && i == 1 ? colorCount : color, ColorLayout, 1))
                    return InitializationFailed;
            // Depth layout is read from the canonical attachment and then
            // verified by the shared semantic validator below.
            if (hasDepth && !ReadAttachmentReference2(task, U64(sub, 64), depthReference, colorCount, U32(canonical, (int)colorCount * 36 + 28), FormatAspect(U32(canonical, (int)colorCount * 36 + 4))))
                return InitializationFailed;
            if (hasResolve && (!ReadPromotedInput(task, U64(sub, 8), DirectVulkanStruct.SubpassDescriptionDepthStencilResolve, resolve) ||
                !(DepthOnlyFormat(U32(canonical, (int)colorCount * 36 + 4)) ?
                    d.DepthResolveCapability.SupportsDepthOnly(U32(resolve, 16), U32(resolve, 20)) :
                    d.DepthResolveCapability.Supports(U32(resolve, 16), U32(resolve, 20))) ||
                !ReadAttachmentReference2(task, U64(resolve, 24), resolveReference, colorCount + 1, DepthLayout, FormatAspect(U32(canonical, (int)colorCount * 36 + 4)))))
                return InitializationFailed;
            if (inputPass)
            {
                if (masks[i] != 0) return InitializationFailed;
                if (i == 1)
                    for (int index = 0; index < colorCount; index++)
                    {
                        var input = inputReference.Slice(index * 32, 32);
                        if (!ReadPromotedInput(task, GuestOffset(U64(sub, 32), (ulong)index * 32),
                            DirectVulkanStruct.AttachmentReference2, input)) return InitializationFailed;
                        uint source = U32(input, 16);
                        if (source >= colorCount || U32(input, 20) != ShaderReadLayout || U32(input, 24) != 1 ||
                            inputMap.AsSpan(0, index).Contains(source)) return InitializationFailed;
                        inputMap[index] = source;
                    }
            }
            InitHeader(sub, 1000109002); Put32(sub, 24, masks[i]); Put32(sub, 40, subColors);
            if (inputPass && i == 1) Put32(sub, 28, colorCount);
        }
        if (dc != 0)
        {
            if (!ReadPromotedInput(task, U64(info, 56), DirectVulkanStruct.SubpassDependency2, dependency))
                return InitializationFailed;
            offsets[0] = unchecked((int)U32(dependency, 44));
        }
        if (cc != 0) Read(task, U64(info, 72), MemoryMarshal.AsBytes(correlations));
        if (!ValidRenderPassViews(d, masks, offsets, correlations, out uint viewMask) ||
            dc != 0 && !ValidateRenderPassDependency(d, dependency.Slice(16, 28), sc, viewMask, inputPass))
            return InitializationFailed;
        int validated = inputPass
            ? ValidateInputAttachmentPass(d, canonical, ac, colorCount, sc, viewMask, out var metadata)
            : ValidateRenderPassAttachments(d, canonical, ac, colorCount, sc, viewMask, true, out metadata);
        if (validated != Success) return validated;
        for (int i = 0; i < ac; i++) canonical.Slice(i * 36, 36).CopyTo(attachment.Slice(i * 56 + 16, 36));
        InitHeader(info, 1000109004); Put32(info, 20, ac); Put32(info, 32, sc); Put32(info, 48, dc); Put32(info, 64, cc);
        fixed (byte* ptr = info, att = attachment, sub = subpass, rf = colorReferences, ir = inputReference, depth = depthReference, rr = resolveReference, res = resolve, dep = dependency)
        fixed (uint* corr = correlations)
        {
            for (int i = 0; i < sc; i++) PutPointer(subpass.Slice(i * 88, 88), 48, rf + i * (int)colorCount * 32);
            if (hasDepth) PutPointer(subpass, 64, depth);
            if (inputPass) PutPointer(subpass[88..], 32, ir);
            if (hasResolve) { PutPointer(resolve, 24, rr); PutPointer(subpass, 8, res); }
            PutPointer(info, 24, att); PutPointer(info, 40, sub);
            PutPointer(info, 56, dc == 0 ? null : dep); PutPointer(info, 72, cc == 0 ? null : corr);
            return CreateGraphicsObject(s, d, task, output, GraphicsKind.RenderPass, d.CreateRenderPass2, ptr,
                subpassCount: sc, samples: metadata.Samples, hasDepth: metadata.HasDepth,
                depthAttachmentLayout: metadata.DepthLayout, viewMask: viewMask, hasDepthResolve: hasResolve,
                colors: metadata.Colors, colorCount: inputPass ? ac : colorCount, inputAttachmentMap: inputMap, depthFormat: metadata.DepthFormat);
        }
    }

    private static int RecordRenderPass2(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (!d.RenderPass2Enabled || !CanGraphicsRecord(d, c)) return Poison(c);
        Span<byte> begin = stackalloc byte[24], end = stackalloc byte[16];
        uint contents;
        switch ((DirectVulkanOperation)f[0])
        {
            case DirectVulkanOperation.CmdBeginRenderPass2:
                if (!ReadPromotedInput(task, f[3], DirectVulkanStruct.SubpassBeginInfo, begin)) return Poison(c);
                contents = U32(begin, 16);
                return BeginRender(d, c, task, f[2], contents, true);
            case DirectVulkanOperation.CmdNextSubpass2:
                if (!ReadPromotedInput(task, f[2], DirectVulkanStruct.SubpassBeginInfo, begin) ||
                    !ReadPromotedInput(task, f[3], DirectVulkanStruct.SubpassEndInfo, end)) return Poison(c);
                contents = U32(begin, 16);
                return NextGraphicsSubpass(d, c, contents, true);
            case DirectVulkanOperation.CmdEndRenderPass2:
                if (!ReadPromotedInput(task, f[2], DirectVulkanStruct.SubpassEndInfo, end)) return Poison(c);
                return EndRender(d, c, true);
            default: return Poison(c);
        }
    }
}
#endif
