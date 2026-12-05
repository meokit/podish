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
        bool extension = false;
        if (Math.Min(instanceApi, physicalApi) < Version13)
        {
            var enumerate = (delegate* unmanaged<nint, byte*, uint*, void*, int>)Proc(instance, "vkEnumerateDeviceExtensionProperties\0"u8);
            uint count = 0;
            if (enumerate == null || enumerate(physical, null, &count, null) != Success || count is 0 or > 512)
                return NativeSync2Path.None;
            byte[] list = new byte[count * 260];
            uint capacity = count;
            fixed (byte* p = list)
                if (enumerate(physical, null, &count, p) != Success || count > capacity) return NativeSync2Path.None;
            for (int i = 0; i < count; i++)
                if (list.AsSpan(i * 260, Synchronization2Name.Length).SequenceEqual(Synchronization2Name))
                { extension = true; break; }
            if (!extension) return NativeSync2Path.None;
        }
        Span<byte> root = stackalloc byte[240], node = stackalloc byte[24];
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
        Span<byte> properties = stackalloc byte[824]; properties.Clear();
        fixed (byte* p = properties) ((delegate* unmanaged<nint, void*, void>)s.Properties)(physical, p);
        path = QueryNativeSync2(s.Instance, s.NativeApi, physical, U32(properties, 0));
        s.Sync2Capabilities.Add(physical, path);
        return path;
    }

    private int FeaturesPromoted(Session s, FiberTask task, nint physical, ulong output)
    {
        if (!ReadPromotedOutput(task, output, DirectVulkanStruct.PhysicalDeviceFeatures2, out ulong next))
            return InitializationFailed;
        if (next != 0)
        {
            if (!PlainPromotedOutput(task, next, DirectVulkanStruct.PhysicalDeviceSynchronization2Features))
                return InitializationFailed;
            Span<byte> flag = stackalloc byte[4];
            Put32(flag, 0, NativeSync2(s, physical) == NativeSync2Path.None ? 0u : 1u);
            Write(task, GuestOffset(next, 16), flag);
        }
        Span<byte> features = stackalloc byte[220]; features.Clear();
        Write(task, GuestOffset(output, 16), features);
        return Success;
    }

    private static bool ReadGuestFeatureRequest(Session s, FiberTask task, GuestExtension enabled,
        ulong baseFeatures, ulong chain, out bool sync2)
    {
        sync2 = false;
        if (baseFeatures != 0)
        {
            Span<byte> baseBytes = stackalloc byte[220];
            Read(task, baseFeatures, baseBytes);
            if (baseBytes.IndexOfAnyExcept((byte)0) >= 0) return false;
        }
        if (chain == 0) return true;
        if ((s.InstanceExtensions & GuestExtension.Properties2) == 0) return false;
        Span<byte> header = stackalloc byte[16], root = stackalloc byte[240], node = stackalloc byte[24];
        Read(task, chain, header);
        if (U32(header, 0) == (uint)DirectVulkanStruct.PhysicalDeviceFeatures2)
        {
            if (baseFeatures != 0 || !ReadPromotedOutput(task, chain, DirectVulkanStruct.PhysicalDeviceFeatures2, out ulong next))
                return false;
            Read(task, chain, root);
            if (U32(root, 0) != (uint)DirectVulkanStruct.PhysicalDeviceFeatures2 || U64(root, 8) != next ||
                root.Slice(16, 220).IndexOfAnyExcept((byte)0) >= 0) return false;
            chain = next;
        }
        if (chain == 0) return true;
        if ((enabled & GuestExtension.Synchronization2) == 0 ||
            !ReadPromotedInput(task, chain, DirectVulkanStruct.PhysicalDeviceSynchronization2Features, node) ||
            U32(node, 16) > 1) return false;
        sync2 = U32(node, 16) != 0;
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

    private static bool ReadSemaphoreSubmit2(Device d, FiberTask task, ulong address, uint count,
        Span<byte> native, Span<ulong> tokens, bool wait)
    {
        if (count > MaxSyncBatch) return false;
        for (int i = 0; i < count; i++)
        {
            var b = native.Slice(i * 48, 48);
            if (!ReadPromotedInput(task, GuestOffset(address, (ulong)i * 48), DirectVulkanStruct.SemaphoreSubmitInfo, b))
                return false;
            ulong token = U64(b, 16), stage = U64(b, 32);
            if (!TrySync(d, token, SyncKind.Semaphore, out var semaphore) ||
                tokens[..i].Contains(token) || semaphore.Signaled != wait ||
                U64(b, 24) != 0 || U32(b, 40) != 0 || stage == 0 ||
                (stage & ~(TopStage | TransferStages2 | AllCommands2 | 0x2000UL)) != 0 ||
                ((stage & (BlitStage2 | ResolveStage2)) != 0 && (d.QueueFlags & 1) == 0))
                return false;
            tokens[i] = token;
            Put64(b, 16, semaphore.Handle);
        }
        return true;
    }

    private static int Submit2(Session s, Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (!d.Sync2Enabled || (uint)f[2] != 1 || !SupportsTransfer(d)) return FeatureNotPresent;
        int result = SubmitFence(d, f[4], out ulong nativeFence);
        if (result != Success) return result;
        Span<byte> info = stackalloc byte[64], commandInfo = stackalloc byte[32],
            waits = stackalloc byte[MaxSyncBatch * 48], signals = stackalloc byte[MaxSyncBatch * 48];
        Span<ulong> waitTokens = stackalloc ulong[MaxSyncBatch], signalTokens = stackalloc ulong[MaxSyncBatch];
        if (!ReadPromotedInput(task, f[3], DirectVulkanStruct.SubmitInfo2, info) ||
            U32(info, 16) != 0 || U32(info, 32) != 1) return InitializationFailed;
        uint wc = U32(info, 20), sc = U32(info, 48);
        if (!ReadSemaphoreSubmit2(d, task, U64(info, 24), wc, waits, waitTokens, true) ||
            !ReadSemaphoreSubmit2(d, task, U64(info, 56), sc, signals, signalTokens, false) ||
            !ReadPromotedInput(task, U64(info, 40), DirectVulkanStruct.CommandBufferSubmitInfo, commandInfo) ||
            U32(commandInfo, 24) > 1 ||
            !ResolveDispatchable(s, task, DirectVulkanDispatchKind.CommandBuffer, U64(commandInfo, 16), out ulong token) ||
            !d.Commands.TryGetValue(token, out var command))
            return InitializationFailed;
        foreach (ulong signal in signalTokens[..(int)sc])
            if (waitTokens[..(int)wc].Contains(signal)) return InitializationFailed;
        Put64(commandInfo, 16, (ulong)command.Handle);
        fixed (byte* p = info, cmd = commandInfo, w = waits, sig = signals)
        {
            PutPointer(info, 24, wc == 0 ? null : w);
            PutPointer(info, 40, cmd);
            PutPointer(info, 56, sc == 0 ? null : sig);
            return SubmitCommand(d, task, command, nativeFence, waitTokens[..(int)wc], signalTokens[..(int)sc], p, true);
        }
    }
}
#endif
