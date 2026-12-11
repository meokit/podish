#if PODISH_NATIVE_VULKAN
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using G = Podish.Core.Graphics.PassthroughVulkanGenerated;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const uint HostVisible = 2, HostCoherent = 4, HostAllocation = 0x80;
    private sealed class Allocation(ulong size, uint type, nint backing, ulong backingSize, LinuxFile? file)
    {
        internal readonly ulong Size = size;
        internal readonly uint Type = type;
        internal readonly nint Backing = backing;
        internal readonly ulong BackingSize = backingSize;
        internal readonly LinuxFile? File = file;
        internal MappedRange? Mapping;
    }
    private sealed record MappedRange(Process Owner, VMAManager Memory, VmArea Area, ulong Guest,
        nint Host, ulong Offset, ulong Length, bool Direct)
    {
        internal bool Valid => !Owner.MemoryReleased && ReferenceEquals(Memory, Owner.Mem) &&
            ReferenceEquals(Memory.FindVmArea(Area.Start), Area);
        internal void Detach(FiberTask task)
        {
            if (Valid && ReferenceEquals(task.Process, Owner))
                Memory.UnmapDeviceStaging(task.CPU, Area, Area.Start, Area.Length);
        }
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "mmap")]
    private static extern nint MmapHost(nint address, nuint length, int protection, int flags, int fd, long offset);
    private static ulong RoundUp(ulong size, ulong align) => checked((size + align - 1) & ~(align - 1));
    private static uint MemoryFlags(Handle d, uint type)
    {
        byte[] properties = d.MemoryProperties!;
        if (type >= BitConverter.ToUInt32(properties, 0) || type >= 32) throw new VkFailure(FeatureNotPresent);
        return BitConverter.ToUInt32(properties, 4 + (int)type * 8);
    }

    private bool ExternalBufferImportable(nint instance, nint physical, uint handleType, uint flags, uint usage)
    {
        nint function = Proc(instance, "vkGetPhysicalDeviceExternalBufferProperties");
        if (function == 0) function = Proc(instance, "vkGetPhysicalDeviceExternalBufferPropertiesKHR");
        if (function == 0) return false;
        byte* input = stackalloc byte[32]; byte* output = stackalloc byte[32];
        new Span<byte>(input, 32).Clear(); new Span<byte>(output, 32).Clear();
        *(uint*)input = 1000071002; *(uint*)(input + 16) = flags;
        *(uint*)(input + 20) = usage; *(uint*)(input + 24) = handleType;
        *(uint*)output = 1000071003;
        ((delegate* unmanaged<nint, void*, void*, void>)function)(physical, input, output);
        return (*(uint*)(output + 16) & 5) == 4 && (*(uint*)(output + 24) & handleType) != 0;
    }

    // HOST_VISIBLE alone does not make a native allocation importable:
    // optimal images cannot use host-pointer imports on KosmicKrisp. Expose
    // a guest-only alias of each importable memory type, and return its bit
    // only from resources carrying the corresponding native external ABI.
    private void PrepareExternalResource(CallContext c, G.Aggregate layout, nint ci)
    {
        Handle d = c.Device!;
        if (d.ImportTypes.Count == 0) return;
        bool buffer = layout.Name == "VkBufferCreateInfo";
        uint features, compatible;
        if (buffer)
        {
            // Mesa 26.2.7 on Apple M5 reports dual-purpose transfer-only
            // host imports as supported, but reuse after buffer copy and
            // tight image readback corrupts texels. Keep this combination
            // on ordinary native allocation/staging; no command scanning.
            if (*(uint*)(ci + 32) == 3) return;
            if (!ExternalBufferImportable(c.Session.Instance!.Native, d.Parent!.Native, HostAllocation,
                *(uint*)(ci + 16), *(uint*)(ci + 32))) return;
            features = 4; compatible = HostAllocation;
        }
        else
        {
            if (*(uint*)(ci + 52) != 1) return; // optimal images cannot import host allocations
            nint function = Proc(c.Session.Instance!.Native, "vkGetPhysicalDeviceImageFormatProperties2");
            if (function == 0) function = Proc(c.Session.Instance.Native, "vkGetPhysicalDeviceImageFormatProperties2KHR");
            if (function == 0) return;
            byte* input = stackalloc byte[40]; byte* ext = stackalloc byte[24]; byte* output = stackalloc byte[48]; byte* props = stackalloc byte[32];
            new Span<byte>(input, 40).Clear(); new Span<byte>(ext, 24).Clear();
            new Span<byte>(output, 48).Clear(); new Span<byte>(props, 32).Clear();
            *(uint*)input = 1000059004; *(nint*)(input + 8) = (nint)ext; *(uint*)ext = 1000071000; *(uint*)(ext + 16) = HostAllocation;
            *(uint*)(input + 16) = *(uint*)(ci + 24); *(uint*)(input + 20) = *(uint*)(ci + 20);
            *(uint*)(input + 24) = *(uint*)(ci + 52); *(uint*)(input + 28) = *(uint*)(ci + 56);
            *(uint*)(input + 32) = *(uint*)(ci + 16);
            *(uint*)output = 1000059003; *(nint*)(output + 8) = (nint)props; *(uint*)props = 1000071001;
            if (((delegate* unmanaged<nint, void*, void*, int>)function)(d.Parent!.Native, input, output) != 0) return;
            features = *(uint*)(props + 16); compatible = *(uint*)(props + 24);
        }
        if ((features & 5) != 4 || (compatible & HostAllocation) == 0) return;
        nint create = Header(c, 24, buffer ? 1000072000u : 1000072001u);
        *(uint*)(create + 16) = HostAllocation; *(nint*)(create + 8) = *(nint*)(ci + 8); *(nint*)(ci + 8) = create;
        c.ImportableResource = true;
    }

    private ulong AllocateMemory(CallContext c, ReadOnlySpan<ulong> a)
    {
        Handle d = c.Device!;
        nint ci = c.Allocate(32, 8);
        G.MarshalIn(c, G.Layout("VkMemoryAllocateInfo"), a[1], ci);
        ulong size = *(ulong*)(ci + 16);
        uint guestType = *(uint*)(ci + 24);
        bool wantImport = d.ImportTypes.TryGetValue(guestType, out uint type);
        if (!wantImport) type = guestType;
        *(uint*)(ci + 24) = type;
        if (size == 0) return Result(-2);
        uint flags = MemoryFlags(d, type);
        ulong padded = 0, native = 0;
        nint backing = 0;
        LinuxFile? file = null;
        Handle? savedHandle = null;
        var alloc = (delegate* unmanaged<nint, void*, void*, ulong*, int>)RequireProc(d, "vkAllocateMemory");
        int rc = -2;
        bool dedicated = false;
        for (nint chain = *(nint*)(ci + 8); chain != 0; chain = *(nint*)(chain + 8))
            if (*(uint*)chain == 1000127001 && (*(ulong*)(chain + 16) != 0 || *(ulong*)(chain + 24) != 0))
                dedicated = true;
        // An import uses an independent anonymous shared mapping, never a
        // driver heap pointer or a guest-supplied host address.
        if (wantImport && d.HostImport && (flags & HostVisible) != 0 && size <= (ulong)nint.MaxValue)
        {
            padded = RoundUp(size, (ulong)Environment.SystemPageSize);
            if (padded <= (ulong)nint.MaxValue && (!dedicated || padded == size))
            {
                backing = MmapHost(0, (nuint)padded, 3, 0x1001, -1, 0);
                if (backing == -1) backing = 0;
                if (backing != 0)
                {
                    byte* properties = stackalloc byte[24]; new Span<byte>(properties, 24).Clear(); *(uint*)properties = 1000178001;
                    nint get = DeviceProc(d, "vkGetMemoryHostPointerPropertiesEXT");
                    if (get != 0 && ((delegate* unmanaged<nint, uint, nint, void*, int>)get)(d.Native, HostAllocation, backing, properties) == 0 &&
                        (*(uint*)(properties + 16) & (1u << (int)type)) != 0)
                    {
                        byte* import = stackalloc byte[32]; new Span<byte>(import, 32).Clear();
                        *(uint*)import = 1000178000; *(uint*)(import + 16) = HostAllocation; *(nint*)(import + 24) = backing;
                        nint next = *(nint*)(ci + 8); *(nint*)(import + 8) = next;
                        *(nint*)(ci + 8) = (nint)import; *(ulong*)(ci + 16) = padded;
                        rc = alloc(d.Native, (void*)ci, null, &native);
                        *(nint*)(ci + 8) = next; *(ulong*)(ci + 16) = size;
                    }
                    if (rc != 0)
                    {
                        SharedGpuMappedInode.Unmap(backing, (nuint)padded); backing = 0;
                    }
                }
            }
        }
        if (backing == 0)
        {
            // The guest chose the interchangeable imported type. If that
            // type promised coherent visibility, never silently substitute
            // a staging allocation which cannot honor that guarantee.
            // The ordinary noncoherent type remains in the requirements.
            if (wantImport && (flags & HostCoherent) != 0) return Result(rc);
            native = 0; rc = alloc(d.Native, (void*)ci, null, &native); padded = 0;
        }
        if (rc != 0) return Result(rc);
        try
        {
            if (backing != 0)
            {
                var syscalls = c.Task.Process.Syscalls;
                var sb = (TmpfsSuperBlock)syscalls.MemfdSuperBlock;
                var inode = new SharedGpuMappedInode(sb, sb.AllocateInodeNumber(), padded, backing);
                file = new LinuxFile(new Dentry("anon_inode:[vulkan-memory]", inode, null, sb), FileFlags.O_RDWR, syscalls.AnonMount);
            }
            var h = savedHandle = Register(c.Session, c.Task, "VkDeviceMemory", (nint)native, d, d);
            h.Data = new Allocation(size, type, backing, padded, file);
            if (backing != 0) Interlocked.Increment(ref _importedAllocations);
            Write64(c.Task, a[3], h.Id);
            return 0;
        }
        catch
        {
            if (savedHandle != null) Retire(savedHandle);
            ((delegate* unmanaged<nint, ulong, void*, void>)RequireProc(d, "vkFreeMemory"))(d.Native, native, null);
            if (file != null) file.Close();
            else if (backing != 0) SharedGpuMappedInode.Unmap(backing, (nuint)padded);
            throw;
        }
    }

    private static Allocation AllocationOf(Handle h) => h.Data as Allocation ?? throw new VkFailure(InitializationFailed);

    private ulong MapMemory(CallContext c, ReadOnlySpan<ulong> a)
    {
        Handle d = c.Device!;
        ulong id, offset, size, output;
        uint flags;
        if (c.Command.Canonical == "vkMapMemory2")
        {
            if (Read64(c.Task, a[1] + 8) != 0) return Result(FeatureNotPresent);
            flags = Read32(c.Task, a[1] + 16); id = Read64(c.Task, a[1] + 24);
            offset = Read64(c.Task, a[1] + 32); size = Read64(c.Task, a[1] + 40); output = a[2];
        }
        else { id = a[1]; offset = a[2]; size = a[3]; flags = (uint)a[4]; output = a[5]; }
        if (flags != 0) return Result(FeatureNotPresent);
        var handle = c.Pin(id, "VkDeviceMemory", d);
        var allocation = AllocationOf(handle);
        lock (allocation)
        {
            if (allocation.Mapping != null || offset > allocation.Size) return Result(-5);
            ulong length = size == ulong.MaxValue ? allocation.Size - offset : size;
            if (length == 0 || length > allocation.Size - offset || length > (ulong)nint.MaxValue)
                return Result(-5);
            nint pointer = 0;
            int rc = ((delegate* unmanaged<nint, ulong, ulong, ulong, uint, nint*, int>)RequireProc(d, "vkMapMemory"))
                (d.Native, (ulong)handle.Native, offset, size, flags, &pointer);
            if (rc != 0) return Result(rc);
            VmArea? area = null;
            LinuxFile? mmapFile = null;
            var memory = c.Task.Process.Mem;
            try
            {
                if (pointer == 0) throw new VkFailure(-5);
                ulong guest;
                if (allocation.File != null)
                {
                    ulong pageOffset = offset & ~4095ul;
                    ulong delta = offset - pageOffset;
                    ulong mapSize = RoundUp(checked(length + delta), 4096);
                    if (mapSize > allocation.BackingSize - pageOffset) throw new VkFailure(-5);
                    // The allocation owns its open file; each guest VMA owns a separate mapping hold.
                    mmapFile = new LinuxFile(allocation.File.LivePath, allocation.File.Flags,
                        LinuxFile.ReferenceKind.MmapHold, allocation.File.OpenedInode);
                    using (ProcessAddressSpaceSync.EnterAddressSpaceScope(c.Task.CPU))
                    {
                        ulong alignment = Math.Max(4096ul, d.MapAlignment);
                        ulong gap = memory.FindFreeRegion(checked(mapSize + alignment), memory.GetTaskSize(c.Task.CPU));
                        if (gap == 0) throw new OutOfMemoryException();
                        ulong hint = checked(gap + (unchecked(pageOffset - gap) & (alignment - 1)));
                        ulong address = memory.Mmap(hint, mapSize, Protection.Read | Protection.Write,
                            MapFlags.Shared | MapFlags.FixedNoReplace,
                            mmapFile, checked((long)pageOffset), "Vulkan imported host memory", c.Task.CPU);
                        mmapFile = null; // ownership transferred to VMA
                        area = memory.FindVmArea(address)!; area.DontFork = true;
                        guest = address + delta;
                    }
                    if (((guest - offset) & (d.MapAlignment - 1)) != 0) throw new VkFailure(-5);
                }
                else
                {
                    // Staging is only synchronized at explicit map/flush/
                    // invalidate/unmap. No resource or command scanning.
                    ulong align = d.MapAlignment;
                    area = memory.MapDeviceStaging(c.Task.CPU, checked(length + align - 1), "Vulkan staging allocation");
                    guest = area.Start + ((offset - area.Start) & (align - 1));
                }
                var mapping = new MappedRange(c.Task.Process, memory, area, guest, pointer, offset, length, allocation.File != null);
                if (!mapping.Direct) CopyMapping(c.Task, mapping, offset, length, false);
                else Interlocked.Increment(ref _directMaps);
                Write64(c.Task, output, guest);
                allocation.Mapping = mapping;
                return 0;
            }
            catch
            {
                mmapFile?.Close();
                if (area != null) memory.UnmapDeviceStaging(c.Task.CPU, area, area.Start, area.Length);
                ((delegate* unmanaged<nint, ulong, void>)RequireProc(d, "vkUnmapMemory"))(d.Native, (ulong)handle.Native);
                throw;
            }
        }
    }

    private ulong UnmapMemory(CallContext c, ReadOnlySpan<ulong> a)
    {
        ulong id = a[1];
        if (c.Command.Canonical == "vkUnmapMemory2")
        {
            if (Read64(c.Task, a[1] + 8) != 0 || Read32(c.Task, a[1] + 16) != 0) return Result(FeatureNotPresent);
            id = Read64(c.Task, a[1] + 24);
        }
        var h = c.Pin(id, "VkDeviceMemory", c.Device);
        UnmapAllocation(h, c.Task, true);
        return 0;
    }

    private void UnmapAllocation(Handle h, FiberTask? task, bool copy)
    {
        var allocation = AllocationOf(h);
        lock (allocation)
        {
            if (allocation.Mapping is not { } mapping) return;
            if (copy && task != null && !mapping.Direct && mapping.Valid)
                CopyMapping(task, mapping, mapping.Offset, mapping.Length, true);
            if (task != null) mapping.Detach(task);
            ((delegate* unmanaged<nint, ulong, void>)RequireProc(h.Device!, "vkUnmapMemory"))(h.Device!.Native, (ulong)h.Native);
            allocation.Mapping = null;
        }
    }

    private ulong FreeMemory(CallContext c, ReadOnlySpan<ulong> a)
    {
        if (a[1] == 0) return 0;
        var h = c.Pin(a[1], "VkDeviceMemory", c.Device);
        c.PrepareRetirement();
        UnmapAllocation(h, c.Task, false);
        ((delegate* unmanaged<nint, ulong, void*, void>)RequireProc(c.Device!, "vkFreeMemory"))
            (c.Device!.Native, (ulong)h.Native, null);
        AllocationOf(h).File?.Close();
        Retire(h);
        return 0;
    }

    private static void CopyMapping(FiberTask task, MappedRange mapping, ulong offset, ulong size, bool toHost)
    {
        if (!mapping.Valid || offset < mapping.Offset || offset - mapping.Offset > mapping.Length ||
            size > mapping.Length - (offset - mapping.Offset)) throw new VkFailure(-5);
        ulong delta = offset - mapping.Offset;
        while (size > 0)
        {
            int count = (int)Math.Min(size, 1024ul * 1024);
            var data = new Span<byte>((void*)(mapping.Host + checked((nint)delta)), count);
            ulong guest = checked(mapping.Guest + delta);
            if (toHost) Read(task, guest, data); else Write(task, guest, data);
            delta += (uint)count; size -= (uint)count;
        }
    }

    private ulong SyncMemory(CallContext c, ReadOnlySpan<ulong> a)
    {
        bool flush = c.Command.Canonical == "vkFlushMappedMemoryRanges";
        uint count = checked((uint)a[1]);
        if (count > 65536) throw new OutOfMemoryException();
        void Transfer(ulong baseAddress)
        {
            Span<byte> fields = stackalloc byte[24];
            for (uint i = 0; i < count; i++)
            {
                ulong p = checked(baseAddress + i * 40ul);
                Read(c.Task, checked(p + 16), fields);
                var h = c.Pin(BinaryPrimitives.ReadUInt64LittleEndian(fields), "VkDeviceMemory", c.Device);
                var allocation = AllocationOf(h);
                lock (allocation)
                {
                    if (allocation.Mapping is not { } m) throw new VkFailure(-5);
                    ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(fields[8..]);
                    ulong size = BinaryPrimitives.ReadUInt64LittleEndian(fields[16..]);
                    if (offset > allocation.Size) throw new VkFailure(-5);
                    if (size == ulong.MaxValue) size = allocation.Size - offset;
                    if (!m.Direct) CopyMapping(c.Task, m, offset, size, flush);
                }
            }
        }
        if (flush) Transfer(a[2]);
        ulong rc = c.Auto(a);
        if (!flush && rc == 0) Transfer(a[2]);
        return rc;
    }
}
#endif
