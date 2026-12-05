#if PODISH_NATIVE_VULKAN
using System.Buffers;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const int OutOfHostMemory = -1, OutOfDeviceMemory = -2, MemoryMapFailed = -5;
    private const uint HostVisible = 2, HostCoherent = 4, LazyMemory = 0x10;
    private readonly DirectVulkanMemoryBudget _memoryBudget = new();

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct MemoryRequirements
    {
        [FieldOffset(0)] public ulong Size;
        [FieldOffset(8)] public ulong Alignment;
        [FieldOffset(16)] public uint TypeBits;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct MemoryAllocateInfo
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(8)] public void* Next;
        [FieldOffset(16)] public ulong Size;
        [FieldOffset(24)] public uint TypeIndex;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct MappedMemoryRange
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(16)] public ulong Memory;
        [FieldOffset(24)] public ulong Offset;
        [FieldOffset(32)] public ulong Size;
    }

    private sealed class Buffer(ulong handle, ulong size, uint usage, MemoryRequirements requirements, DedicatedRequirements dedicated = default)
    {
        internal readonly ulong Handle = handle, Size = size;
        internal readonly uint Usage = usage;
        internal readonly MemoryRequirements Requirements = requirements;
        internal readonly DedicatedRequirements Dedicated = dedicated;
        internal ulong MemoryToken, MemoryOffset;
    }


    private sealed class Allocation(ulong handle, ulong size, uint type, uint flags, DirectVulkanMemoryBudget.DeviceAccount.Charge charge, ulong dedicatedToken = 0)
    {
        internal readonly ulong Handle = handle, Size = size, DedicatedToken = dedicatedToken;
        internal readonly uint Type = type, Flags = flags;
        internal readonly DirectVulkanMemoryBudget.DeviceAccount.Charge Charge = charge;
        internal Mapping? Map;
        internal HashSet<ulong>? BoundBuffers;
        internal ulong BoundImage;
        internal bool HasBindings => BoundImage != 0 || BoundBuffers is { Count: > 0 };
        internal bool ImageOnly;
        internal bool Lazy => (Flags & LazyMemory) != 0;
        internal bool Coherent => (Flags & HostCoherent) != 0;
    }

    // The only native address here is the pointer returned by vkMapMemory
    // for this exact host allocation/range. The guest never sees that address.
    // Its staging VMA has independent, emulator-owned backing and is DONTFORK.
    private sealed record Mapping(Process Process, VMAManager Memory, VmArea Area,
        ulong AreaStart, ulong AreaLength, ulong GuestAddress, nint HostAddress, ulong Offset, ulong Length)
    {
        private bool SameArea => !Process.MemoryReleased && ReferenceEquals(Process.Mem, Memory) &&
            ReferenceEquals(Memory.FindVmArea(AreaStart), Area) && Area.Start == AreaStart && Area.Length == AreaLength &&
            !Area.IsFileBacked;
        internal bool Valid => SameArea && Area.DontFork;

        internal void Release()
        {
            if (!SameArea) return;
            var thread = Process.Threads.FirstOrDefault(thread => !thread.Exited);
            if (thread != null) Memory.UnmapDeviceStaging(thread.CPU, Area, AreaStart, AreaLength);
        }
    }

    private sealed partial class Device
    {
        internal nint AllocateMemory, FreeMemory, BindMemory, MapMemory, UnmapMemory, FlushRanges, InvalidateRanges, GetMemoryCommitment;
        internal nint GetQueue, GetQueue2, QueueWaitIdle, DeviceWaitIdle;
        internal nint Queue;
        internal ulong QueueToken;
        internal uint QueueFamily, QueueFlags;
        internal ulong MapAlignment, AtomSize;
        internal DirectVulkanMemoryBudget.DeviceAccount MemoryBudget = null!;
        internal ReadOnlySpan<DirectVulkanPhysicalProfile.MemoryType> MemoryTypes => Profile.MemoryTypes;
        internal readonly Dictionary<ulong, Allocation> Allocations = [];
        // Resource token -> exact dedicated allocation token. Avoid scanning
        // all live memory whenever an ordinary resource is created.
        internal readonly Dictionary<ulong, ulong> DedicatedAllocations = [];
        internal bool Lost, Pending;
    }

    private static bool IsPowerOfTwo(ulong value) => value != 0 && (value & (value - 1)) == 0;
    private static bool Contains(ulong size, ulong offset, ulong length) =>
        offset <= size && length <= size - offset;
    private static bool Overlap(ulong a, ulong al, ulong b, ulong bl) =>
        al != 0 && bl != 0 && (a < b ? b - a < al : a - b < bl);
    private static bool RangeLength(ulong allocationSize, ulong offset, ulong requested, out ulong length)
    {
        length = 0;
        if (offset >= allocationSize) return false;
        length = requested == ulong.MaxValue ? allocationSize - offset : requested;
        return length != 0 && Contains(allocationSize, offset, length);
    }

    private bool InitializeMemoryAndQueue(Session s, Device d, nint physical, uint family, uint queueFlags)
    {
        d.AllocateMemory = DeviceProc(s, d.Handle, "vkAllocateMemory\0"u8);
        d.FreeMemory = DeviceProc(s, d.Handle, "vkFreeMemory\0"u8);
        d.BindMemory = DeviceProc(s, d.Handle, "vkBindBufferMemory\0"u8);
        d.MapMemory = DeviceProc(s, d.Handle, "vkMapMemory\0"u8);
        d.UnmapMemory = DeviceProc(s, d.Handle, "vkUnmapMemory\0"u8);
        d.FlushRanges = DeviceProc(s, d.Handle, "vkFlushMappedMemoryRanges\0"u8);
        d.InvalidateRanges = DeviceProc(s, d.Handle, "vkInvalidateMappedMemoryRanges\0"u8);
        d.GetMemoryCommitment = DeviceProc(s, d.Handle, "vkGetDeviceMemoryCommitment\0"u8);
        d.GetQueue = DeviceProc(s, d.Handle, "vkGetDeviceQueue\0"u8);
        d.GetQueue2 = DeviceProc(s, d.Handle, "vkGetDeviceQueue2\0"u8);
        d.QueueWaitIdle = DeviceProc(s, d.Handle, "vkQueueWaitIdle\0"u8);
        d.DeviceWaitIdle = DeviceProc(s, d.Handle, "vkDeviceWaitIdle\0"u8);
        if (d.GetMemoryCommitment == 0 || d.AllocateMemory == 0 || d.FreeMemory == 0 || d.BindMemory == 0 || d.MapMemory == 0 ||
            d.UnmapMemory == 0 || d.FlushRanges == 0 || d.InvalidateRanges == 0 ||
            d.GetQueue == 0 || d.GetQueue2 == 0 || d.QueueWaitIdle == 0 || d.DeviceWaitIdle == 0) return false;

        // These fixed offsets are Vulkan LP64 layouts, checked by the native
        // and guest ABI probes. Never pass a guest VkPhysicalDevice pointer.
        var properties = d.Profile.NativeProperties;
        d.MapAlignment = U64(properties, 600);
        d.MaxDispatchX = U32(properties, 516); d.MaxDispatchY = U32(properties, 520); d.MaxDispatchZ = U32(properties, 524);
        d.TexelAlignment = U64(properties, 608);
        d.MaxTexelElements = d.Profile.TexelElements;
        d.UniformAlignment = U64(properties, 616);
        d.StorageAlignment = U64(properties, 624);
        d.MaxUniformRange = d.Profile.UniformRange;
        d.MaxStorageRange = d.Profile.StorageRange;
        d.AtomSize = U64(properties, 792);
        if (!IsPowerOfTwo(d.MapAlignment) || d.MapAlignment > 1024 * 1024 ||
            !IsPowerOfTwo(d.AtomSize) || d.AtomSize > d.Profile.AllocationBytes) return false;

        d.QueueFamily = family;
        d.QueueFlags = queueFlags & ~8u;
        nint queue = 0;
        ((delegate* unmanaged<nint, uint, uint, nint*, void>)d.GetQueue)(d.Handle, family, 0, &queue);
        // The native core floor is 1.1. Validate actual Queue2 identity
        // against the legacy queue on every created device. No synthetic
        // queue or cross-family/protected queue exists in this profile.
        Span<byte> info = stackalloc byte[32]; InitHeader(info, 1000145003); Put32(info, 20, family);
        if (!DirectVulkanCapabilityPolicy.Queue2Request(info, family)) return false;
        nint queue2 = 0;
        fixed (byte* p = info)
            ((delegate* unmanaged<nint, void*, nint*, void>)d.GetQueue2)(d.Handle, p, &queue2);
        if (queue == 0 || queue2 != queue) return false;
        d.Queue = queue2;
        d.QueueToken = Token((uint)s.Token);
        return true;
    }

    private int DispatchMemory(Session s, Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        var op = (DirectVulkanOperation)f[0];
        switch (op)
        {
            case DirectVulkanOperation.AllocateMemory:
                return d.Lost ? -4 : Allocate(s, d, task, f[2], f[3], f[4]);
            case DirectVulkanOperation.GetDeviceMemoryCommitment:
                return d.Lost ? DeviceLost : MemoryCommitment(d, task, f[2], f[3]);
            case DirectVulkanOperation.FreeMemory:
                return Free(d, f[2], f[3]);
            case DirectVulkanOperation.BindBufferMemory:
                return d.Lost ? -4 : Bind(d, f[2], f[3], f[4]);
            case DirectVulkanOperation.MapMemory:
                return d.Lost ? -4 : Map(d, task, f[2], f[3], f[4], (uint)f[5], f[6]);
            case DirectVulkanOperation.UnmapMemory:
                return Unmap(d, task, f[2]);
            case DirectVulkanOperation.FlushMappedMemoryRanges:
            case DirectVulkanOperation.InvalidateMappedMemoryRanges:
                return d.Lost ? -4 : MappedRanges(d, task, (uint)f[2], f[3],
                    op == DirectVulkanOperation.FlushMappedMemoryRanges);
            case DirectVulkanOperation.GetDeviceQueue:
            {
                // Both guest queue retrieval ABIs share the queue2
                // validation and authoritative dispatch wrapper. Core 1.1
                // spelling is gated until guest version promotion.
                Span<byte> info = stackalloc byte[32]; InitHeader(info, 1000145003);
                Put32(info, 20, (uint)f[2]); Put32(info, 24, (uint)f[3]);
                return ResolveQueue2(s, d, task, info, f[4]);
            }
            case DirectVulkanOperation.DeviceWaitIdle:
                return WaitDevice(d);
            default:
                return DispatchPools(s, d, task, f);
        }
    }

    private static int ResolveQueue2(Session s, Device d, FiberTask task, ReadOnlySpan<byte> info, ulong output)
    {
        if (!DirectVulkanCapabilityPolicy.Queue2Request(info, d.QueueFamily) || d.Queue == 0) return InitializationFailed;
        WriteDispatchable(s, task, output, DirectVulkanDispatchKind.Queue, d.QueueToken);
        return Success;
    }

    // VkGetDeviceMemoryCommitment is defined only for LAZILY_ALLOCATED
    // memory. The void ABI discards error status; invalid calls must leave
    // guest output untouched and never reach the native driver.
    private static int MemoryCommitment(Device d, FiberTask task, ulong token, ulong output)
    {
        if (!d.Allocations.TryGetValue(token, out var memory) || !memory.Lazy) return InitializationFailed;
        ulong committed = ulong.MaxValue;
        ((delegate* unmanaged<nint, ulong, ulong*, void>)d.GetMemoryCommitment)(d.Handle, memory.Handle, &committed);
        if (committed > memory.Size) return InitializationFailed;
        WriteToken(task, output, committed);
        return Success;
    }

    private static bool SupportedMemoryType(uint flags) => (flags & ~0xfu) == 0 || flags == (1 | LazyMemory);

    private static void WriteToken(FiberTask task, ulong address, ulong token) =>
        Write(task, address, MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(in token)));

    private int Allocate(Session s, Device d, FiberTask task, ulong info, ulong allocator, ulong output)
    {
        if (allocator != 0) return InitializationFailed;
        Span<byte> bytes = stackalloc byte[32];
        Read(task, info, bytes);
        ulong size = U64(bytes, 16);
        uint type = U32(bytes, 24);
        if (U32(bytes, 0) != 5 || size == 0 || type >= d.MemoryTypes.Length)
            return InitializationFailed;
        var properties = d.MemoryTypes[(int)type];
        // Lazy DEVICE_LOCAL memory is a genuine Vulkan allocation type,
        // bound only to validated transient color attachments (never mapped).
        // Protected, device-coherent or unknown extension flags stay excluded.
        if (!SupportedMemoryType(properties.Flags)) return FeatureNotPresent;
        if (size > d.Profile.AllocationBytes || size > properties.HeapSize)
            return OutOfDeviceMemory;

        Span<byte> dedicated = stackalloc byte[32], group = stackalloc byte[24];
        if (!ReadAllocationChain(d, task, U64(bytes, 8), size, type, dedicated, group,
            out ulong dedicatedToken, out bool imageOnly, out bool hasGroup)) return InitializationFailed;
        WriteToken(task, output, 0);
        ulong token = Token((uint)s.Token);
        var ci = new MemoryAllocateInfo { SType = 5, Size = size, TypeIndex = type };
        int budget = ReserveMemory(d, type, size, DirectVulkanMemoryBudget.Kind.Guest, out var charge);
        if (budget != Success) return budget;
        ulong handle = 0;
        bool saved = false, nativeAllocated = false;
        try
        {
            int rc;
            fixed (byte* node = dedicated, g = group)
            {
                if (hasGroup) ci.Next = g;
                if (dedicatedToken != 0) { PutPointer(dedicated, 8, ci.Next); ci.Next = node; }
                rc = ((delegate* unmanaged<nint, MemoryAllocateInfo*, void*, ulong*, int>)d.AllocateMemory)
                    (d.Handle, &ci, null, &handle);
            }
            if (rc != Success) return rc;
            if (handle == 0) return InitializationFailed;
            nativeAllocated = true;
            d.Allocations.Add(token, new Allocation(handle, size, type, properties.Flags, charge, dedicatedToken) { ImageOnly = imageOnly });
            if (dedicatedToken != 0) d.DedicatedAllocations.Add(dedicatedToken, token);
            WriteToken(task, output, token);
            saved = true;
            return Success;
        }
        finally
        {
            if (!saved)
            {
                d.Allocations.Remove(token);
                RemoveDedicatedAllocation(d, dedicatedToken, token);
                if (nativeAllocated)
                    ((delegate* unmanaged<nint, ulong, void*, void>)d.FreeMemory)(d.Handle, handle, null);
                charge.Dispose();
            }
        }
    }

    private static int ReserveMemory(Device d, uint type, ulong size, DirectVulkanMemoryBudget.Kind kind,
        out DirectVulkanMemoryBudget.DeviceAccount.Charge charge) =>
        d.MemoryBudget.TryReserve(type, size, kind, out charge) switch
        {
            DirectVulkanMemoryBudget.Result.Success => Success,
            DirectVulkanMemoryBudget.Result.ObjectQuota => -10, // VK_ERROR_TOO_MANY_OBJECTS
            _ => OutOfDeviceMemory
        };

    private static bool ValidateBufferBinding(Device d, ulong bufferToken, ulong memoryToken, ulong offset,
        out Buffer buffer, out Allocation memory)
    {
        memory = null!;
        if (!d.Buffers.TryGetValue(bufferToken, out buffer!) || buffer.MemoryToken != 0 || PendingMemory(d, memoryToken) ||
            !d.Allocations.TryGetValue(memoryToken, out memory!) || memory.ImageOnly) return false;
        if (!DedicatedBinding(memory, bufferToken, offset, buffer.Dedicated)) return false;
        var requirements = buffer.Requirements;
        if ((requirements.TypeBits & (1u << (int)memory.Type)) == 0 ||
            (offset & (requirements.Alignment - 1)) != 0 || !Contains(memory.Size, offset, requirements.Size))
            return false;
        if (memory.BoundBuffers is { } bound)
            foreach (ulong otherToken in bound)
            {
                // Evaluate only buffers sharing this allocation; other
                // allocations and their bindings are irrelevant.
                var other = d.Buffers[otherToken];
                if (Overlap(offset, requirements.Size, other.MemoryOffset, other.Requirements.Size))
                    return false;
            }
        return true;
    }

    private int Bind(Device d, ulong bufferToken, ulong memoryToken, ulong offset)
    {
        if (!ValidateBufferBinding(d, bufferToken, memoryToken, offset, out var buffer, out var memory))
            return InitializationFailed;
        ReserveBufferBindings(memory, 1);
        int rc = ((delegate* unmanaged<nint, ulong, ulong, ulong, int>)d.BindMemory)
            (d.Handle, buffer.Handle, memory.Handle, offset);
        if (rc == Success) CommitBufferBinding(buffer, bufferToken, memory, memoryToken, offset);
        return rc;
    }

    private int Free(Device d, ulong token, ulong allocator)
    {
        if (allocator != 0) return InitializationFailed;
        if (token == 0) return Success;
        if (PendingMemory(d, token) || !d.Allocations.TryGetValue(token, out var memory)) return InitializationFailed;
        // Restrict explicit free to allocations with no still-bound buffer.
        if (memory.HasBindings) return InitializationFailed;
        ReleaseAllocation(d, token, memory);
        return Success;
    }

    private static void ReleaseMap(Device d, Allocation memory)
    {
        if (memory.Map is not { } mapping) return;
        memory.Map = null;
        ((delegate* unmanaged<nint, ulong, void>)d.UnmapMemory)(d.Handle, memory.Handle);
        mapping.Release();
    }

    private void ReleaseAllocation(Device d, ulong token, Allocation memory)
    {
        if (!d.Allocations.Remove(token)) return;
        RemoveDedicatedAllocation(d, memory.DedicatedToken, token);
        try { ReleaseMap(d, memory); }
        finally
        {
            ((delegate* unmanaged<nint, ulong, void*, void>)d.FreeMemory)(d.Handle, memory.Handle, null);
            memory.Charge.Dispose();
        }
    }

    private void CloseMemories(Device d)
    {
        // Dictionary.Remove preserves active enumerators on .NET Core.
        // Traverse each entry once, remove before destruction, and avoid
        // allocating a snapshot during teardown under memory pressure.
        foreach (var pair in d.Allocations)
            ReleaseAllocation(d, pair.Key, pair.Value);
    }

    private static void RemoveDedicatedAllocation(Device d, ulong resource, ulong allocation)
    {
        if (resource != 0 && d.DedicatedAllocations.TryGetValue(resource, out ulong actual) && actual == allocation)
            d.DedicatedAllocations.Remove(resource);
    }

    private static void ReserveBufferBindings(Allocation memory, int additional)
    {
        memory.BoundBuffers ??= [];
        memory.BoundBuffers.EnsureCapacity(checked(memory.BoundBuffers.Count + additional));
    }

    private static void CommitBufferBinding(Buffer buffer, ulong token, Allocation memory, ulong memoryToken, ulong offset)
    {
        memory.BoundBuffers!.Add(token); // capacity reserved before the native bind
        buffer.MemoryToken = memoryToken;
        buffer.MemoryOffset = offset;
    }

    private static void DetachBufferBinding(Device d, ulong token, Buffer buffer)
    {
        if (buffer.MemoryToken != 0 && d.Allocations.TryGetValue(buffer.MemoryToken, out var memory))
            memory.BoundBuffers?.Remove(token);
    }

    private int Map(Device d, FiberTask task, ulong token, ulong offset, ulong requested, uint flags, ulong output)
    {
        if (flags != 0 || PendingMemory(d, token) || !d.Allocations.TryGetValue(token, out var memory) ||
            memory.ImageOnly || memory.Map != null || (memory.Flags & HostVisible) == 0 ||
            !RangeLength(memory.Size, offset, requested, out ulong length)) return MemoryMapFailed;

        WriteToken(task, output, 0);
        nint host = 0;
        int rc = ((delegate* unmanaged<nint, ulong, ulong, ulong, uint, nint*, int>)d.MapMemory)
            (d.Handle, memory.Handle, offset, length, 0, &host);
        if (rc != Success) return rc;
        if (host == 0)
        {
            ((delegate* unmanaged<nint, ulong, void>)d.UnmapMemory)(d.Handle, memory.Handle);
            return MemoryMapFailed;
        }
        Mapping? staging = null;
        VmArea? stagingArea = null;
        var addressSpace = task.Process.Mem;
        bool installed = false;
        try
        {
            ulong mask = d.MapAlignment - 1;
            ulong padding = (offset & mask) + mask;
            if (length > ulong.MaxValue - padding) return MemoryMapFailed;
            VmArea area;
            try { area = stagingArea = addressSpace.MapDeviceStaging(task.CPU, length + padding, "Vulkan mapped memory staging"); }
            catch (OutOfMemoryException) { return OutOfHostMemory; }
            if (area.Start > ulong.MaxValue - mask) return MemoryMapFailed;
            ulong aligned = (area.Start + mask) & ~mask;
            if (aligned > ulong.MaxValue - (offset & mask)) return MemoryMapFailed;
            ulong guest = aligned + (offset & mask);
            staging = new Mapping(task.Process, addressSpace, area, area.Start, area.Length, guest, host, offset, length);
            if (!Contains(area.Length, guest - area.Start, length)) return MemoryMapFailed;

            // Initialize only the mapped allocation interval. The rest of the
            // guest page(s) is anonymous zeroed staging, not adjacent driver memory.
            Download(task, staging, offset, length);
            WriteToken(task, output, guest);
            memory.Map = staging;
            installed = true;
            return Success;
        }
        finally
        {
            if (!installed)
            {
                ((delegate* unmanaged<nint, ulong, void>)d.UnmapMemory)(d.Handle, memory.Handle);
                if (staging != null) staging.Release();
                else if (stagingArea != null)
                    addressSpace.UnmapDeviceStaging(task.CPU, stagingArea, stagingArea.Start, stagingArea.Length);
            }
        }
    }

    private static DirectVulkanStagingRange CheckMapping(FiberTask task, Mapping mapping, ulong offset, ulong length,
        bool write = false)
    {
        if (!ReferenceEquals(mapping.Process, task.Process) || !mapping.Valid ||
            (mapping.Area.Perms & (write ? Protection.Write : Protection.Read)) == 0 ||
            (mapping.Area.Flags & (MapFlags.Private | MapFlags.Anonymous)) != (MapFlags.Private | MapFlags.Anonymous) ||
            !DirectVulkanStagingRange.TryResolve(mapping.Offset, mapping.Length, mapping.GuestAddress,
                mapping.AreaStart, mapping.AreaLength, (ulong)(nuint)mapping.HostAddress, offset, length, out var range) ||
            !task.CPU.IsUserRange(range.GuestAddress, range.Length))
            throw new GuestTransferException(Errno.EFAULT);
        return range;
    }

    private static DirectVulkanStagingRange PrepareMapping(FiberTask task, Mapping mapping, ulong offset, ulong length, bool write)
    {
        var range = CheckMapping(task, mapping, offset, length, write);
        if (!task.CPU.PrepareUserIoRange(range.GuestAddress, range.Length, write))
            throw new GuestTransferException(Errno.EFAULT);
        return range;
    }

    private static void Upload(FiberTask task, Mapping mapping, ulong offset, ulong length)
    {
        // Preflight the whole range before the first native mutation. The
        // scheduler owns mapping metadata during this synchronous operation;
        // each chunk separately rechecks VMA identity and snapshots guest
        // bytes before touching the exact validated native mapped interval.
        PrepareMapping(task, mapping, offset, length, false);
        if (length == 0) return;
        byte[] rental = ArrayPool<byte>.Shared.Rent(DirectVulkanStagingRange.NextChunk(length));
        try
        {
            ulong remaining = length;
            while (remaining != 0)
            {
                int count = DirectVulkanStagingRange.NextChunk(remaining);
                var range = CheckMapping(task, mapping, offset, (uint)count);
                var bytes = rental.AsSpan(0, count);
                Read(task, range.GuestAddress, bytes);
                CheckMapping(task, mapping, offset, (uint)count);
                bytes.CopyTo(new Span<byte>((byte*)mapping.HostAddress + (nint)range.NativeOffset, count));
                offset += (uint)count; remaining -= (uint)count;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(rental, clearArray: true); }
    }

    private static void Download(FiberTask task, Mapping mapping, ulong offset, ulong length)
    {
        // Materialize and permission-check all destination pages before
        // writing any data; never use a guest-supplied native address.
        PrepareMapping(task, mapping, offset, length, true);
        while (length != 0)
        {
            int count = DirectVulkanStagingRange.NextChunk(length);
            var range = CheckMapping(task, mapping, offset, (uint)count, write: true);
            Write(task, range.GuestAddress,
                new ReadOnlySpan<byte>((byte*)mapping.HostAddress + (nint)range.NativeOffset, count));
            offset += (uint)count; length -= (uint)count;
        }
    }

    private static int Unmap(Device d, FiberTask task, ulong token)
    {
        if (PendingMemory(d, token) || !d.Allocations.TryGetValue(token, out var memory) || memory.Map is not { } mapping)
            return InitializationFailed;
        try
        {
            // Vulkan noncoherent unmap does NOT implicitly flush. Coherent
            // writes must survive unmap; submit handles mapped coherent ranges.
            if (memory.Coherent && !d.Lost) Upload(task, mapping, mapping.Offset, mapping.Length);
        }
        finally { ReleaseMap(d, memory); }
        return Success;
    }

    private static int MappedRanges(Device d, FiberTask task, uint count, ulong info, bool flush)
    {
        if (count != 1) return InitializationFailed;
        Span<byte> bytes = stackalloc byte[40];
        Read(task, info, bytes);
        ulong token = U64(bytes, 16), offset = U64(bytes, 24), requested = U64(bytes, 32);
        if (U32(bytes, 0) != 6 || U64(bytes, 8) != 0 ||
            PendingMemory(d, token) || !d.Allocations.TryGetValue(token, out var memory) || memory.Map is not { } mapping ||
            !RangeLength(memory.Size, offset, requested, out ulong length) ||
            (offset & (d.AtomSize - 1)) != 0 ||
            ((length & (d.AtomSize - 1)) != 0 && length != memory.Size - offset) ||
            offset < mapping.Offset || !Contains(mapping.Length, offset - mapping.Offset, length))
            return InitializationFailed;
        PrepareMapping(task, mapping, offset, length, !flush && !memory.Coherent);
        var range = new MappedMemoryRange { SType = 6, Memory = memory.Handle, Offset = offset, Size = length };
        if (flush) Upload(task, mapping, offset, length);
        nint proc = flush ? d.FlushRanges : d.InvalidateRanges;
        int rc = ((delegate* unmanaged<nint, uint, MappedMemoryRange*, int>)proc)(d.Handle, 1, &range);
        // Coherent destination intervals are already refreshed at synchronous
        // submission completion. Invalidate must not overwrite newer CPU
        // writes in staging (coherent invalidate is otherwise a no-op).
        if (rc == Success && !flush && !memory.Coherent) Download(task, mapping, offset, length);
        return rc;
    }

    private static int Track(Device d, int rc)
    {
        if (rc == -4) MarkDeviceLost(d);
        return rc;
    }

    private static int CompleteWait(Device d, int rc)
    {
        if (rc is Success or DeviceLost) d.Pending = false;
        return Track(d, rc);
    }

    private static int WaitQueue(Device d) =>
        CompleteWait(d, ((delegate* unmanaged<nint, int>)d.QueueWaitIdle)(d.Queue));

    private static int WaitDevice(Device d) =>
        CompleteWait(d, ((delegate* unmanaged<nint, int>)d.DeviceWaitIdle)(d.Handle));
}
#endif
