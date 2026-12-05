#if PODISH_NATIVE_VULKAN
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    internal const string HalEnvironment = "PODISH_DIRECT_VULKAN_HAL";
    private const int HalArenaBytes = 256 * 1024, MaxHalArenas = 64;
    private enum SessionMode : byte { None, Token, HalControl, HalTemporary, HalInstance }
    private readonly Dictionary<Process, GuestArena> _halArenas = [];
    private readonly bool _halEnabled = Environment.GetEnvironmentVariable(HalEnvironment) == "1";

    // A guest-owned, private DONTFORK arena. Slots are never reused for the
    // lifetime of this guest address space, including after descriptor close.
    // This prevents a stale wrapper address from aliasing a new object if
    // a descriptor number is recycled. No host-native memory is mapped here.
    private sealed class GuestArena(Process owner, VMAManager memory, VmArea area)
    {
        internal readonly Process Owner = owner;
        internal readonly VMAManager Memory = memory;
        internal readonly VmArea Area = area;
        internal readonly ulong Start = area.Start, Length = area.Length;
        private ulong _next;
        private bool SameArea => !Owner.MemoryReleased && ReferenceEquals(Owner.Mem, Memory) &&
            ReferenceEquals(Memory.FindVmArea(Start), Area) && Area.Start == Start && Area.Length == Length && !Area.IsFileBacked;
        internal bool Valid => SameArea && Area.DontFork && Area.Perms == (Protection.Read | Protection.Write) &&
            (Area.Flags & (MapFlags.Private | MapFlags.Anonymous | MapFlags.Shared)) == (MapFlags.Private | MapFlags.Anonymous);
        internal bool Retired => Owner.MemoryReleased || !ReferenceEquals(Owner.Mem, Memory);

        internal ulong Allocate(FiberTask task, int size)
        {
            if (!ReferenceEquals(task.Process, Owner) || !Valid) throw new GuestTransferException(Errno.EFAULT);
            ulong aligned = ((ulong)size + 31) & ~31UL;
            if (!Contains(Length, _next, aligned)) throw new OutOfMemoryException("Vulkan guest wrapper arena is full.");
            ulong address = Start + _next;
            _next += aligned; // never reuse even on failed output writes
            return address;
        }

        internal void Release()
        {
            if (!SameArea) return;
            var thread = Owner.Threads.FirstOrDefault(thread => !thread.Exited);
            if (thread != null) Memory.UnmapDeviceStaging(thread.CPU, Area, Start, Length);
        }
    }

    private GuestArena ArenaFor(FiberTask task)
    {
        var owner = task.Process;
        if (_halArenas.TryGetValue(owner, out var arena))
        {
            if (!arena.Retired)
            {
                if (!arena.Valid) throw new GuestTransferException(Errno.EFAULT);
                return arena;
            }
            _halArenas.Remove(owner); // old exec address space is gone
        }
        // Retire exited/exec-replaced address spaces before charging a new
        // arena. A modified but still-live VMA is never replaced.
        foreach (var pair in _halArenas.ToArray())
            if (pair.Value.Retired) _halArenas.Remove(pair.Key);
        if (_halArenas.Count >= MaxHalArenas) throw new OutOfMemoryException();
        var memory = owner.Mem;
        var area = memory.MapDeviceStaging(task.CPU, HalArenaBytes, "Vulkan guest dispatch wrappers");
        try
        {
            arena = new GuestArena(owner, memory, area);
            _halArenas.Add(owner, arena);
            return arena;
        }
        catch
        {
            memory.UnmapDeviceStaging(task.CPU, area, area.Start, area.Length);
            throw;
        }
    }

    private void CloseHalArenas()
    {
        foreach (var arena in _halArenas.Values) arena.Release();
        _halArenas.Clear();
    }

    private readonly record struct GuestWrapper(DirectVulkanDispatchKind Kind, ulong Token);

    private static bool LiveDispatchable(Session s, DirectVulkanDispatchKind kind, ulong token)
    {
        if (s.Instance == 0 || token == 0) return false;
        switch (kind)
        {
            case DirectVulkanDispatchKind.Instance: return token == s.Token;
            case DirectVulkanDispatchKind.PhysicalDevice: return s.PhysicalTokens?.Contains(token) == true;
            case DirectVulkanDispatchKind.Device: return s.Devices.ContainsKey(token);
            case DirectVulkanDispatchKind.Queue:
            case DirectVulkanDispatchKind.CommandBuffer:
                foreach (var device in s.Devices.Values)
                    if (kind == DirectVulkanDispatchKind.Queue ? device.QueueToken == token : device.Commands.ContainsKey(token))
                        return true;
                return false;
            default: return false;
        }
    }

    // Authoritative host map, not the guest-writable loader word, token or
    // routing fd. Stale slots remain bounded by the monotonic arena quota;
    // live object membership is checked on every resolution, including after
    // device/pool destruction, fd release or failed creation rollback.
    private static bool ResolveDispatchable(Session s, FiberTask task, DirectVulkanDispatchKind kind, ulong input, out ulong token)
    {
        token = input;
        if (s.Mode != SessionMode.HalInstance) return s.Mode == SessionMode.Token;
        if (s.Arena?.Valid != true || !ReferenceEquals(s.Owner, task.Process) ||
            !s.Wrappers.TryGetValue(input, out var wrapper) || wrapper.Kind != kind ||
            !LiveDispatchable(s, kind, wrapper.Token)) return false;
        token = wrapper.Token;
        return true;
    }

    private static ulong DispatchableOutput(Session s, FiberTask task, DirectVulkanDispatchKind kind, ulong token)
    {
        if (s.Mode != SessionMode.HalInstance) return token;
        if (s.Arena?.Valid != true || !ReferenceEquals(s.Owner, task.Process) || !LiveDispatchable(s, kind, token))
            throw new GuestTransferException(Errno.EFAULT);
        if (s.WrapperAddresses.TryGetValue(token, out ulong existing)) return existing;
        ulong address = s.Arena.Allocate(task, 32);
        Span<byte> record = stackalloc byte[32]; record.Clear();
        Put64(record, 0, 0x01cdc0de); // HWVULKAN_DISPATCH_MAGIC, loader owns first word afterwards
        Put64(record, 8, token);     // diagnostic identity only, never trusted
        Put32(record, DirectVulkanAbi.WrapperFdOffset, (uint)s.Token); // guest routing fd only
        Write(task, address, record);
        s.Wrappers.Add(address, new GuestWrapper(kind, token));
        try { s.WrapperAddresses.Add(token, address); }
        catch { s.Wrappers.Remove(address); throw; }
        return address;
    }

    private static void WriteDispatchable(Session s, FiberTask task, ulong output, DirectVulkanDispatchKind kind, ulong token) =>
        WriteToken(task, output, DispatchableOutput(s, task, kind, token));

    private int DispatchHal(Session s, FiberTask task, Span<ulong> f, bool allowPending, out IPendingVulkanIoctl? pending)
    {
        pending = null;
        if (!_halEnabled || s.Mode == SessionMode.Token) return -(int)Errno.ENOTTY;
        switch (f[0])
        {
            case DirectVulkanAbi.HalOpen:
            {
                if (s.Mode != SessionMode.None || f[1] == 0) return -(int)Errno.EINVAL;
                Span<byte> id = stackalloc byte[4]; Read(task, f[2], id);
                if (!id.SequenceEqual("vk0\0"u8)) return -(int)Errno.EINVAL;
                WriteToken(task, f[3], 0);
                var arena = ArenaFor(task);
                int bytes = DirectVulkanAbi.HalDeviceSize + 8;
                ulong address = arena.Allocate(task, bytes);
                Span<byte> device = stackalloc byte[bytes]; device.Clear();
                Put32(device, 0, 0x48574454); // HARDWARE_DEVICE_TAG (HWDT)
                Put32(device, 4, 0x00010000); // HWVULKAN_DEVICE_API_VERSION_0_1
                Put32(device, DirectVulkanAbi.HalFdOffset, (uint)f[7]);
                // Guest veneer supplies module and guest ELF function pointers.
                Write(task, address, device);
                WriteToken(task, f[3], address);
                s.Arena = arena; s.HalDeviceAddress = address; s.Mode = SessionMode.HalControl;
                return Success;
            }
            case DirectVulkanAbi.HalClose:
                if (s.Mode != SessionMode.HalControl || s.Arena?.Valid != true || f[1] != s.HalDeviceAddress)
                    return -(int)Errno.EINVAL;
                CloseLocked(s);
                return Success;
            case DirectVulkanAbi.ResolverCheck:
            {
                var resolverKind = f[3] == 1 ? DirectVulkanDispatchKind.Device : DirectVulkanDispatchKind.Instance;
                if (!ResolveDispatchable(s, task, resolverKind, f[1], out ulong resolverToken))
                    return InitializationFailed;
                f[1] = resolverToken;
                return ResolvePromoted(s, f);
            }
            case (ulong)DirectVulkanOperation.EnumerateInstanceExtensionProperties:
            case (ulong)DirectVulkanOperation.EnumerateInstanceLayerProperties:
            case (ulong)DirectVulkanOperation.EnumerateInstanceVersion:
                if (s.Mode is not (SessionMode.None or SessionMode.HalTemporary)) return InitializationFailed;
                s.Mode = SessionMode.HalTemporary;
                return Dispatch(s, task, f);
            case (ulong)DirectVulkanOperation.CreateInstance:
                if (s.Mode != SessionMode.None) return InitializationFailed;
                s.Arena = ArenaFor(task);
                s.Mode = SessionMode.HalInstance;
                return Dispatch(s, task, f);
            default:
                var kind = DirectVulkanAbi.HalDispatchKind(f[0]);
                if (kind == DirectVulkanDispatchKind.None || s.Mode != SessionMode.HalInstance ||
                    !ResolveDispatchable(s, task, kind, f[1], out ulong token)) return InitializationFailed;
                // Only the host snapshot is rewritten; guest frame still
                // contains a guest address, never the native object address.
                f[1] = token;
                if (TryPrepareDeferredWait(s, task, f, allowPending, out int deferredResult, out pending)) return deferredResult;
                if (allowPending && f[0] == (ulong)DirectVulkanOperation.AcquireImageANDROID &&
                    s.Devices.TryGetValue(token, out var acquiredDevice))
                {
                    if (acquiredDevice.ExtensionQueueBusy) return FeatureNotPresent;
                    int result = Track(acquiredDevice, PrepareNativeAcquire(s, token, acquiredDevice, task, f, true, out var acquire));
                    pending = acquire;
                    return result;
                }
                if (allowPending && f[0] == (ulong)DirectVulkanOperation.WaitSemaphores &&
                    s.Devices.TryGetValue(token, out var waitingDevice))
                {
                    int result = Track(waitingDevice, PrepareTimelineWait(s, token, waitingDevice, task, f, true, out var wait));
                    pending = wait;
                    return result;
                }
                return Dispatch(s, task, f);
        }
    }
}
#endif
