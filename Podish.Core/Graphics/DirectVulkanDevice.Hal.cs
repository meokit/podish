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
        internal bool Valid => SameArea && Area.DontFork;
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
        // Bounded even if many guest processes open the HAL.
        if (_halArenas.Count >= MaxHalArenas)
        {
            foreach (var pair in _halArenas.ToArray())
                if (pair.Value.Retired) _halArenas.Remove(pair.Key);
            if (_halArenas.Count >= MaxHalArenas) throw new OutOfMemoryException();
        }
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

    private int DispatchHal(Session s, FiberTask task, Span<ulong> f)
    {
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
            case (ulong)DirectVulkanOperation.EnumerateInstanceExtensionProperties:
            case (ulong)DirectVulkanOperation.EnumerateInstanceLayerProperties:
            case (ulong)DirectVulkanOperation.EnumerateInstanceVersion:
                if (s.Mode is not (SessionMode.None or SessionMode.HalTemporary)) return InitializationFailed;
                s.Mode = SessionMode.HalTemporary;
                return Dispatch(s, task, f);
            default:
                // Wrapper-aware Vulkan object dispatch is the next slice;
                // never return a token to a HAL caller as a dispatch pointer.
                return FeatureNotPresent;
        }
    }
}
#endif
