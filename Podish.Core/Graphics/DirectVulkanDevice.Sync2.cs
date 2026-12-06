#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private static readonly byte[] Synchronization2Name = "VK_KHR_synchronization2\0"u8.ToArray();
    private bool _hostAnySync2;

    private sealed partial class Session
    {
        internal Dictionary<nint, NativeSync2Path>? Sync2Capabilities;
    }

    private sealed partial class Device
    {
        internal nint Barrier2, SetEvent2, ResetEvent2, WaitEvents2, WriteTimestamp2, QueueSubmit2;
        internal bool Sync2Enabled => QueueSubmit2 != 0;
    }

    private NativeSync2Path QueryNativeSync2(nint instance, uint instanceApi, nint physical, uint physicalApi)
    {
        nint features = Proc(instance, "vkGetPhysicalDeviceFeatures2\0"u8);
        if (features == 0) return NativeSync2Path.None;
        bool extension = Math.Min(instanceApi, physicalApi) < Version13 &&
            HasNativeDeviceExtension(instance, physical, Synchronization2Name);
        if (Math.Min(instanceApi, physicalApi) < Version13 && !extension) return NativeSync2Path.None;
        Span<byte> root = stackalloc byte[240], node = stackalloc byte[32];
        InitHeader(root, 1000059000); InitHeader(node, 1000314007);
        fixed (byte* r = root, n = node)
        {
            PutPointer(root, 8, n);
            ((delegate* unmanaged<nint, void*, void>)features)(physical, r);
        }
        return DirectVulkanCapabilityPolicy.Sync2(instanceApi, physicalApi, extension, U32(node, 16) == 1);
    }

    private NativeSync2Path NativeSync2(Session s, nint physical)
    {
        s.Sync2Capabilities ??= [];
        if (s.Sync2Capabilities.TryGetValue(physical, out var path)) return path;
        var properties = s.PhysicalProfiles[physical].NativeProperties;
        path = QueryNativeSync2(s.Instance, s.NativeApi, physical, U32(properties, 0));
        s.Sync2Capabilities.Add(physical, path);
        return path;
    }

    private bool HasNativeDeviceExtension(nint instance, nint physical, ReadOnlySpan<byte> name) =>
        TryNativeDeviceExtension(instance, physical, name, out bool found) && found;

    private bool TryNativeDeviceExtension(nint instance, nint physical, ReadOnlySpan<byte> name, out bool found)
    {
        found = false;
        var enumerate = (delegate* unmanaged<nint, byte*, uint*, void*, int>)Proc(instance, "vkEnumerateDeviceExtensionProperties\0"u8);
        uint count = 0;
        if (enumerate == null || enumerate(physical, null, &count, null) != Success || count is 0 or > 512)
            return false;
        byte[] list = new byte[count * 260];
        uint capacity = count;
        fixed (byte* p = list)
            if (enumerate(physical, null, &count, p) != Success || count > capacity) return false;
        for (int i = 0; i < count; i++)
            if (list.AsSpan(i * 260, name.Length).SequenceEqual(name)) { found = true; break; }
        return true;
    }

    private int FeaturesPromoted(Session s, FiberTask task, nint physical, ulong output)
    {
        if (!ReadPromotedOutput(task, output, DirectVulkanStruct.PhysicalDeviceFeatures2, out ulong next))
            return InitializationFailed;
        Span<ulong> nodes = stackalloc ulong[5];
        Span<DirectVulkanStruct> types = stackalloc DirectVulkanStruct[5];
        Span<byte> header = stackalloc byte[16], flag = stackalloc byte[16];
        int count = 0;
        while (next != 0)
        {
            if (count == nodes.Length || next == output || (next & 7) != 0) return InitializationFailed;
            Read(task, next, header);
            var type = (DirectVulkanStruct)U32(header, 0);
            if (type is not (DirectVulkanStruct.PhysicalDeviceSynchronization2Features or DirectVulkanStruct.PhysicalDeviceTimelineSemaphoreFeatures or DirectVulkanStruct.PhysicalDeviceMultiviewFeatures or DirectVulkanStruct.PhysicalDeviceDynamicRenderingFeatures or DirectVulkanStruct.PhysicalDevice16BitStorageFeatures) ||
                !ReadPromotedOutput(task, next, type, out ulong following)) return InitializationFailed;
            for (int i = 0; i < count; i++)
                if (types[i] == type || nodes[i] == next) return InitializationFailed;
            nodes[count] = next; types[count++] = type; next = following;
        }
        for (int i = 0; i < count; i++)
        {
            bool supported = types[i] switch
            {
                DirectVulkanStruct.PhysicalDeviceSynchronization2Features => NativeSync2(s, physical) != NativeSync2Path.None,
                DirectVulkanStruct.PhysicalDeviceTimelineSemaphoreFeatures => NativeTimeline(s, physical).Path != NativeTimelinePath.None,
                DirectVulkanStruct.PhysicalDeviceDynamicRenderingFeatures => NativeDynamicRendering(s, physical) != NativeDynamicRenderingPath.None,
                DirectVulkanStruct.PhysicalDevice16BitStorageFeatures => NativeStorage16(s, physical),
                _ => NativeMultiview(s, physical).Path != NativeMultiviewPath.None
            };
            flag.Clear(); Put32(flag, 0, supported ? 1u : 0u);
            Write(task, GuestOffset(nodes[i], 16), flag[..(types[i] == DirectVulkanStruct.PhysicalDevice16BitStorageFeatures ? 16 : types[i] == DirectVulkanStruct.PhysicalDeviceMultiviewFeatures ? 12 : 4)]);
        }
        Span<byte> features = stackalloc byte[220]; GuestBaseFeatures(s, physical, features);
        Write(task, GuestOffset(output, 16), features);
        return Success;
    }

    private bool ReadGuestFeatureRequest(Session s, FiberTask task, nint physical, GuestExtension enabled,
        ulong baseFeatures, ulong chain, out bool sync2, out bool timeline, out bool multiview,
        out bool dynamicRendering, out bool explicitGroup, out DirectVulkanBaseFeatures requestedBase, out bool storage16)
    {
        sync2 = timeline = multiview = dynamicRendering = explicitGroup = storage16 = false;
        requestedBase = default;
        if (baseFeatures != 0)
        {
            Span<byte> baseBytes = stackalloc byte[220];
            Read(task, baseFeatures, baseBytes);
            if (!ReadBaseFeatureRequest(s, physical, baseBytes, out requestedBase)) return false;
        }
        Span<byte> header = stackalloc byte[16], root = stackalloc byte[240], node = stackalloc byte[32];
        GuestExtension seen = GuestExtension.None;
        bool rootSeen = false, groupSeen = false;
        for (int i = 0; chain != 0; i++)
        {
            if (i == 7 || (chain & 7) != 0) return false;
            Read(task, chain, header);
            var type = (DirectVulkanStruct)U32(header, 0);
            if (type == DirectVulkanStruct.PhysicalDeviceFeatures2)
            {
                if (rootSeen || baseFeatures != 0 || (s.InstanceExtensions & GuestExtension.Properties2) == 0) return false;
                Read(task, chain, root);
                if (U32(root, 0) != (uint)type || !ReadBaseFeatureRequest(s, physical, root.Slice(16, 220), out requestedBase)) return false;
                rootSeen = true; chain = U64(root, 8); continue;
            }
            if (type == DirectVulkanStruct.DeviceGroupDeviceCreateInfo)
            {
                if (groupSeen || (s.InstanceExtensions & GuestExtension.DeviceGroupCreation) == 0) return false;
                Read(task, chain, node);
                if (U32(node, 0) != (uint)type || !ReadGroupDeviceRequest(s, task, physical, node, out explicitGroup)) return false;
                groupSeen = true; chain = U64(node, 8); continue;
            }
            if ((s.InstanceExtensions & GuestExtension.Properties2) == 0) return false;
            int size = DirectVulkanAbi.StructureSize(type);
            if (size is not (24 or 32)) return false;
            Read(task, chain, node[..size]);
            if (U32(node, 0) != (uint)type) return false;
            var bit = type switch
            {
                DirectVulkanStruct.PhysicalDeviceSynchronization2Features => GuestExtension.Synchronization2,
                DirectVulkanStruct.PhysicalDeviceTimelineSemaphoreFeatures => GuestExtension.TimelineSemaphore,
                DirectVulkanStruct.PhysicalDeviceMultiviewFeatures => GuestExtension.Multiview,
                DirectVulkanStruct.PhysicalDeviceDynamicRenderingFeatures => GuestExtension.DynamicRendering,
                DirectVulkanStruct.PhysicalDevice16BitStorageFeatures => GuestExtension.Storage16,
                _ => GuestExtension.None
            };
            if (bit == GuestExtension.None || (enabled & bit) == 0 || (seen & bit) != 0 || U32(node, 16) > 1)
                return false;
            seen |= bit;
            if (bit == GuestExtension.Synchronization2) sync2 = U32(node, 16) != 0;
            else if (bit == GuestExtension.TimelineSemaphore) timeline = U32(node, 16) != 0;
            else if (bit == GuestExtension.DynamicRendering) dynamicRendering = U32(node, 16) != 0;
            else if (bit == GuestExtension.Storage16)
            {
                if (U32(node, 20) != 0 || U32(node, 24) != 0 || U32(node, 28) != 0) return false;
                storage16 = U32(node, 16) != 0;
            }
            else
            {
                if (U32(node, 20) != 0 || U32(node, 24) != 0) return false;
                multiview = U32(node, 16) != 0;
            }
            chain = U64(node, 8);
        }
        return true;
    }

    private static bool InitializeSync2(Session s, Device d, NativeSync2Path path)
    {
        bool core = path == NativeSync2Path.Core;
        d.Barrier2 = DeviceProc(s, d.Handle, core ? "vkCmdPipelineBarrier2\0"u8 : "vkCmdPipelineBarrier2KHR\0"u8);
        d.SetEvent2 = DeviceProc(s, d.Handle, core ? "vkCmdSetEvent2\0"u8 : "vkCmdSetEvent2KHR\0"u8);
        d.ResetEvent2 = DeviceProc(s, d.Handle, core ? "vkCmdResetEvent2\0"u8 : "vkCmdResetEvent2KHR\0"u8);
        d.WaitEvents2 = DeviceProc(s, d.Handle, core ? "vkCmdWaitEvents2\0"u8 : "vkCmdWaitEvents2KHR\0"u8);
        d.WriteTimestamp2 = DeviceProc(s, d.Handle, core ? "vkCmdWriteTimestamp2\0"u8 : "vkCmdWriteTimestamp2KHR\0"u8);
        d.QueueSubmit2 = DeviceProc(s, d.Handle, core ? "vkQueueSubmit2\0"u8 : "vkQueueSubmit2KHR\0"u8);
        return d.Barrier2 != 0 && d.SetEvent2 != 0 && d.ResetEvent2 != 0 &&
            d.WaitEvents2 != 0 && d.WriteTimestamp2 != 0 && d.QueueSubmit2 != 0;
    }

    private const ulong CopyStage2 = 0x100000000UL, ResolveStage2 = 0x200000000UL,
        BlitStage2 = 0x400000000UL, ClearStage2 = 0x800000000UL;
    private const ulong TransferStages2 = TransferStage | CopyStage2 | ResolveStage2 | BlitStage2 | ClearStage2;
    private const ulong AllCommands2 = 0x10000;

    private static int ReadSemaphoreSubmit2(Device d, FiberTask task, ulong address, uint count,
        Span<byte> native, Span<ulong> tokens, Span<ulong> values, bool wait)
    {
        if (count > MaxSyncBatch) return InitializationFailed;
        for (int i = 0; i < count; i++)
        {
            var b = native.Slice(i * 48, 48);
            if (!ReadPromotedInput(task, GuestOffset(address, (ulong)i * 48), DirectVulkanStruct.SemaphoreSubmitInfo, b))
                return InitializationFailed;
            ulong token = U64(b, 16), stage = U64(b, 32);
            if (tokens[..i].Contains(token) || U32(b, 40) != 0 || stage == 0 ||
                (stage & ~(TopStage | TransferStages2 | AllCommands2 | 0x2000UL)) != 0 ||
                ((stage & (BlitStage2 | ResolveStage2)) != 0 && (d.QueueFlags & 1) == 0))
                return InitializationFailed;
            ulong value = U64(b, 24);
            int valid = ValidateSubmitSemaphore(d, token, value, true, wait, out ulong handle);
            if (valid != Success) return valid;
            if (d.SyncObjects[token].Kind == SyncKind.Semaphore) value = 0;
            tokens[i] = token; values[i] = value;
            Put64(b, 16, handle); Put64(b, 24, value);
        }
        return Success;
    }

    private int Submit2(Session s, Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (!d.Sync2Enabled || (uint)f[2] != 1 || !SupportsTransfer(d)) return FeatureNotPresent;
        int result = SubmitFence(d, f[4], out ulong nativeFence);
        if (result != Success) return result;
        Span<byte> info = stackalloc byte[64], commandInfo = stackalloc byte[32],
            waits = stackalloc byte[MaxSyncBatch * 48], signals = stackalloc byte[MaxSyncBatch * 48];
        Span<ulong> waitTokens = stackalloc ulong[MaxSyncBatch], signalTokens = stackalloc ulong[MaxSyncBatch];
        Span<ulong> waitValues = stackalloc ulong[MaxSyncBatch], signalValues = stackalloc ulong[MaxSyncBatch];
        if (!ReadPromotedInput(task, f[3], DirectVulkanStruct.SubmitInfo2, info) ||
            U32(info, 16) != 0 || U32(info, 32) > 1) return InitializationFailed;
        uint wc = U32(info, 20), sc = U32(info, 48);
        int valid = ReadSemaphoreSubmit2(d, task, U64(info, 24), wc, waits, waitTokens, waitValues, true);
        if (valid != Success) return valid;
        valid = ReadSemaphoreSubmit2(d, task, U64(info, 56), sc, signals, signalTokens, signalValues, false);
        if (valid != Success) return valid;
        CommandBuffer? command = null;
        if (U32(info, 32) != 0)
        {
            if (!ReadPromotedInput(task, U64(info, 40), DirectVulkanStruct.CommandBufferSubmitInfo, commandInfo) ||
                U32(commandInfo, 24) > 1 ||
                !ResolveDispatchable(s, task, DirectVulkanDispatchKind.CommandBuffer, U64(commandInfo, 16), out ulong token) ||
                !d.Commands.TryGetValue(token, out command)) return InitializationFailed;
            Put64(commandInfo, 16, (ulong)command.Handle);
        }
        if (!ValidateSubmitOverlap(d, waitTokens[..(int)wc], signalTokens[..(int)sc],
            waitValues[..(int)wc], signalValues[..(int)sc])) return InitializationFailed;
        int futureResult = FutureWait(d, waitTokens[..(int)wc], waitValues[..(int)wc], out bool future);
        if (futureResult != Success) return futureResult;
        bool readyGraphics = !future && CanDeferReadyGraphics(d, command, f[4], (int)wc, (int)sc);
        if (future || d.ExtensionQueueBusy || readyGraphics)
        {
            Span<ulong> ws = stackalloc ulong[(int)wc], ss = stackalloc ulong[(int)sc];
            for (int i = 0; i < wc; i++) ws[i] = U64(waits, i * 48 + 32);
            for (int i = 0; i < sc; i++) ss[i] = U64(signals, i * 48 + 32);
            return AdmitDeferred(d, command, f[4], waitTokens[..(int)wc], waitValues[..(int)wc], ws,
                signalTokens[..(int)sc], signalValues[..(int)sc], ss, true, readyGraphics: readyGraphics);
        }
        fixed (byte* p = info, cmd = commandInfo, w = waits, sig = signals)
        {
            PutPointer(info, 24, wc == 0 ? null : w);
            PutPointer(info, 40, command == null ? null : cmd);
            PutPointer(info, 56, sc == 0 ? null : sig);
            return SubmitCommand(d, task, command, nativeFence, waitTokens[..(int)wc], signalTokens[..(int)sc], p, true);
        }
    }
}
#endif
