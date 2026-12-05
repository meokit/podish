#if PODISH_NATIVE_VULKAN
using System.Runtime.InteropServices;
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    // Experimental transfer and optimal color attachment Android native buffer profile. It does not
    // enable the host's WSI or pass an Android handle/guest pointer to it.
    private readonly bool _nativeBuffersRequested;
    private const uint PresentLayout = 1000001002, NativeBufferType = 1000010000,
        ForeignHostMemory = 0x100, Version11 = Version10 | (1u << 12);
    // Ordinary texture/framebuffer extent promotion does not implicitly
    // expand Android PGR1 imports or the shared allocator contract.
    private const uint NativeBufferSideCap = 1024;
    private const int InvalidExternalHandle = -1000072003;
    private const uint AllCommandsStage = 0x10000, MemoryWriteAccess = 0x10000;
    private static ReadOnlySpan<byte> AndroidNativeBufferName => "VK_ANDROID_native_buffer\0"u8;
    private static ReadOnlySpan<byte> ExternalMemoryHostName => "VK_EXT_external_memory_host\0"u8;

    private sealed class ImportedImage(SharedGpuPrimeLease lease, ulong memory, ulong buffer, ulong renderMemory,
        DirectVulkanMemoryBudget.DeviceAccount.Charge importCharge, DirectVulkanMemoryBudget.DeviceAccount.Charge renderCharge,
        ulong copyPool, nint releaseCopy, nint acquireCopy, bool renderTarget)
    {
        internal readonly SharedGpuPrimeLease Lease = lease;
        internal readonly ulong Memory = memory;
        internal readonly ulong Buffer = buffer, RenderMemory = renderMemory, CopyPool = copyPool;
        internal readonly DirectVulkanMemoryBudget.DeviceAccount.Charge ImportCharge = importCharge, RenderCharge = renderCharge;
        internal readonly nint CopyCommand = releaseCopy, AcquireCopy = acquireCopy;
        internal readonly bool RenderTarget = renderTarget;
        internal bool EverReleased;
        internal bool Acquired;
        internal PendingAcquire? PendingAcquire;
        internal SharedGpuEpochs.WriteEpoch? WriteEpoch;
        internal ulong Epoch;
    }

    private sealed partial class Device
    {
        internal ulong NativeBufferAlignment;
        internal nint GetHostPointerProperties;
    }

    private bool NativeBufferMode(Session s) => _nativeBuffersRequested && s.Mode == SessionMode.HalInstance;

    private ulong NativeBufferCapability(Session s, nint physical)
    {
        if (!NativeBufferMode(s)) return 0;
        var profile = s.PhysicalProfiles[physical];
        // A PGR1 native image owns two independent VkDeviceMemory objects.
        if (profile.NativeAllocationCount - profile.AllocationCount < 2) return 0;
        s.NativeBufferCapabilities ??= [];
        if (s.NativeBufferCapabilities.TryGetValue(physical, out ulong known)) return known;
        ulong alignment = QueryNativeBufferCapability(s, physical);
        s.NativeBufferCapabilities.Add(physical, alignment);
        return alignment;
    }

    private ulong QueryNativeBufferCapability(Session s, nint physical)
    {
        nint enumerate = Proc(s.Instance, "vkEnumerateDeviceExtensionProperties\0"u8);
        nint properties = Proc(s.Instance, "vkGetPhysicalDeviceProperties2\0"u8);
        nint query = Proc(s.Instance, "vkGetPhysicalDeviceExternalBufferProperties\0"u8);
        if (enumerate == 0 || properties == 0 || query == 0) return 0;
        uint count = 0;
        var extProc = (delegate* unmanaged<nint, byte*, uint*, void*, int>)enumerate;
        if (extProc(physical, null, &count, null) != Success || count is 0 or > 512) return 0;
        byte[] extensions = new byte[(int)count * 260];
        uint capacity = count;
        fixed (byte* p = extensions)
            if (extProc(physical, null, &count, p) != Success || count > capacity) return 0;
        bool found = false;
        for (int i = 0; i < count; i++)
            if (extensions.AsSpan(i * 260, ExternalMemoryHostName.Length).SequenceEqual(ExternalMemoryHostName))
                { found = true; break; }
        if (!found) return 0;
        Span<byte> host = stackalloc byte[24], props = stackalloc byte[840];
        InitHeader(host, 1000178002); InitHeader(props, 1000059001);
        fixed (byte* h = host, p = props)
        {
            PutPointer(props, 8, h);
            ((delegate* unmanaged<nint, void*, void>)properties)(physical, p);
        }
        ulong alignment = U64(host, 16);
        if (!IsPowerOfTwo(alignment) || alignment > (ulong)Environment.SystemPageSize || alignment > s.PhysicalProfiles[physical].AllocationBytes ||
            U32(props, 16) < Version11 || !NativeExternalBuffer(query, physical))
            return 0;
        return alignment;
    }

    private static bool NativeExternalBuffer(nint query, nint physical)
    {
        Span<byte> info = stackalloc byte[32], props = stackalloc byte[32];
        InitHeader(info, 1000071002); Put32(info, 20, TransferSource | TransferDestination);
        Put32(info, 24, ForeignHostMemory); InitHeader(props, 1000071003);
        fixed (byte* i = info, p = props)
            ((delegate* unmanaged<nint, void*, void*, void>)query)(physical, i, p);
        // Importable, not dedicated-only, actual handle type compatible.
        return (U32(props, 16) & 5u) == 4u && (U32(props, 24) & ForeignHostMemory) != 0;
    }

    private static bool NativeSwapchainUsage(Device d, uint usage, uint width = 1, uint height = 1)
    {
        if ((usage & ~(ColorAttachment | TransferSource | TransferDestination)) != 0 ||
            (usage & (ColorAttachment | TransferDestination)) == 0 ||
            (usage & ColorAttachment) != 0 && (d.QueueFlags & 1) == 0) return false;
        Span<byte> properties = stackalloc byte[32];
        return ImageFormat(d.Profile, d.ImageFormatQuery, d.Physical, usage | TransferSource | TransferDestination, 0, properties) == Success &&
            U32(properties, 0) >= width && U32(properties, 4) >= height;
    }

    private static int GrallocUsage(Device d, FiberTask task, ReadOnlySpan<ulong> f, bool usage2)
    {
        if (d.NativeBufferAlignment == 0) return FeatureNotPresent;
        if (d.Lost) return DeviceLost;
        if ((uint)f[2] != Rgba8 || usage2 && (uint)f[4] != 0 || !NativeSwapchainUsage(d, (uint)f[3]))
            return FormatNotSupported;
        // Android gralloc0 HW_RENDER/HW_TEXTURE map to the corresponding
        // GPU_RENDER_TARGET/GPU_TEXTURE gralloc1 usage bits.
        uint consumer = ((uint)f[3] & TransferSource) != 0 ? 0x100u : 0u;
        if (usage2) { WriteToken(task, f[5], consumer); WriteToken(task, f[6], 0x200); }
        else WriteCount(task, f[4], consumer | 0x200);
        return Success;
    }

    private int CreateNativeBufferImage(Session s, Device d, FiberTask task, Span<byte> b, ulong output)
    {
        if (d.NativeBufferAlignment == 0 || !NativeBufferMode(s)) return ExtensionNotPresent;
        uint width = U32(b, 28), height = U32(b, 32), usage = U32(b, 56);
        if (U32(b, 0) != 14 || U32(b, 16) != 0 || U32(b, 20) != Image2D || U32(b, 24) != Rgba8 ||
            width == 0 || width > Math.Min(d.Profile.ImageSide, NativeBufferSideCap) || height == 0 || height > Math.Min(d.Profile.ImageSide, NativeBufferSideCap) || U32(b, 36) != 1 ||
            U32(b, 40) != 1 || U32(b, 44) != 1 || U32(b, 48) != 1 || U32(b, 52) != 0 ||
            U32(b, 60) != 0 || U32(b, 64) != 0 || U32(b, 80) != Undefined) return FormatNotSupported;
        bool render = (usage & ColorAttachment) != 0;
        if (!NativeSwapchainUsage(d, usage, width, height)) return FormatNotSupported;
        Span<byte> anb = stackalloc byte[render ? 56 : 40], handle = stackalloc byte[Pgr1Layout.NativeHandleSize];
        Read(task, U64(b, 8), anb);
        if (U32(anb, 0) != NativeBufferType) return InitializationFailed;
        uint legacy = U32(anb, 32), cpuRead = legacy & 3u;
        if ((legacy & ~0x303u) != 0 || (legacy & 0x200u) == 0 || cpuRead == 1)
            return FeatureNotPresent;
        if (render)
        {
            // The real Android allocator/mapper may preserve read-only
            // CPU consumer usage (AHardwareBuffer/AImageReader). Validate
            // the exact Android gralloc0 -> gralloc1 conversion. CPU
            // writes, protected and unknown usages remain unsupported;
            // this grants no CPU relay or externally writable preservation.
            ulong convertedRead = cpuRead == 3 ? 6u : cpuRead;
            if (U64(anb, 40) != ((legacy & 0x100u) | convertedRead) ||
                U64(anb, 48) != ((legacy & 0x200u) | convertedRead))
                return FeatureNotPresent;
        }
        // Android 13 stock CreateSwapchainKHR always appends this struct,
        // even for ordinary (not shared/persistent) swapchain images.
        if (U64(anb, 8) != 0)
        {
            Span<byte> swap = stackalloc byte[24]; Read(task, U64(anb, 8), swap);
            if (!Header(swap, NativeBufferType + 1) || U32(swap, 16) != 0) return FeatureNotPresent;
        }
        Read(task, U64(anb, 16), handle);
        // Shared metadata parser enforces the same layout for Vulkan
        // and GL. Backend-specific format/render capability remains here.
        if (!Pgr1Layout.TryParse(handle, out var metadata) ||
            metadata.Width != width || metadata.Height != height ||
            metadata.Format is not (Pgr1Layout.Rgba8888 or Pgr1Layout.Rgbx8888) ||
            Pgr1Layout.NormalizeFormat(U32(anb, 28)) != metadata.Format ||
            U32(anb, 24) != metadata.PixelStride || metadata.Size > d.Profile.AllocationBytes) return InvalidExternalHandle;
        uint size = metadata.Size, stride = metadata.Pitch;
        WriteToken(task, output, 0);
        ulong token = Token((uint)s.Token);
        var lease = Pgr1Layout.AcquireDirect(task, metadata, d.NativeBufferAlignment);
        if (lease == null) return InvalidExternalHandle;
        ulong buffer = 0, memory = 0, optimal = 0, optimalMemory = 0, optimalSize = 0, copyPool = 0;
        nint releaseCopy = 0, acquireCopy = 0;
        DirectVulkanMemoryBudget.DeviceAccount.Charge? importCharge = null, renderCharge = null;
        bool saved = false;
        try
        {
            Span<byte> external = stackalloc byte[24], bufferInfo = stackalloc byte[56];
            InitHeader(external, 1000072000); Put32(external, 16, ForeignHostMemory);
            InitHeader(bufferInfo, 12); Put64(bufferInfo, 24, size);
            Put32(bufferInfo, 32, TransferSource | TransferDestination);
            int rc;
            fixed (byte* ptr = bufferInfo, ext = external)
            {
                PutPointer(bufferInfo, 8, ext);
                rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)d.CreateBuffer)(d.Handle, ptr, null, &buffer);
            }
            if (rc != Success || buffer == 0) return rc == Success ? InitializationFailed : rc;
            MemoryRequirements req = default;
            ((delegate* unmanaged<nint, ulong, MemoryRequirements*, void>)d.BufferRequirements)(d.Handle, buffer, &req);
            if (req.Size == 0 || req.Size > size || !IsPowerOfTwo(req.Alignment)) return InvalidExternalHandle;
            Span<byte> props = stackalloc byte[24]; InitHeader(props, 1000178001);
            fixed (byte* p = props)
                rc = ((delegate* unmanaged<nint, uint, nint, void*, int>)d.GetHostPointerProperties)
                    (d.Handle, ForeignHostMemory, lease.Pointer, p);
            if (rc != Success) return rc;
            uint allowed = U32(props, 16) & req.TypeBits;
            uint type = 0;
            while (type < d.MemoryTypes.Length && ((allowed & (1u << (int)type)) == 0 ||
                (d.MemoryTypes[(int)type].Flags & (HostVisible | HostCoherent)) != (HostVisible | HostCoherent) ||
                (d.MemoryTypes[(int)type].Flags & ~0xfu) != 0)) type++;
            if (type == d.MemoryTypes.Length || size > d.MemoryTypes[(int)type].HeapSize) return InvalidExternalHandle;
            Span<byte> import = stackalloc byte[32], allocation = stackalloc byte[32];
            InitHeader(import, 1000178000); Put32(import, 16, ForeignHostMemory); Put64(import, 24, (ulong)lease.Pointer);
            InitHeader(allocation, 5); Put64(allocation, 16, size); Put32(allocation, 24, type);
            rc = ReserveMemory(d, type, size, DirectVulkanMemoryBudget.Kind.ImportedBacking, out importCharge);
            if (rc != Success) return rc;
            fixed (byte* i = import, a = allocation)
            {
                PutPointer(allocation, 8, i);
                rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)d.AllocateMemory)(d.Handle, a, null, &memory);
            }
            if (rc != Success) { memory = 0; return rc; }
            if (memory == 0) return InitializationFailed;
            rc = ((delegate* unmanaged<nint, ulong, ulong, ulong, int>)d.BindMemory)(d.Handle, buffer, memory, 0);
            if (rc != Success) return rc;

            // All PGR1 images are private optimal VkImage objects. Only the
            // VkBuffer aliases the shared allocation; no linear image
            // layout/format from the driver enters the PGR1 ABI.
            InitHeader(b, 14); Put32(b, 20, Image2D); Put32(b, 24, Rgba8);
            Put32(b, 28, width); Put32(b, 32, height); Put32(b, 36, 1);
            Put32(b, 40, 1); Put32(b, 44, 1); Put32(b, 48, 1);
            Put32(b, 56, usage | TransferSource | TransferDestination);
            fixed (byte* p = b)
                rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)d.CreateImage)(d.Handle, p, null, &optimal);
            if (rc != Success || optimal == 0) return rc == Success ? InitializationFailed : rc;
            req = default;
            ((delegate* unmanaged<nint, ulong, MemoryRequirements*, void>)d.ImageRequirements)(d.Handle, optimal, &req);
            optimalSize = req.Size;
            if (optimalSize == 0 || optimalSize > d.Profile.AllocationBytes || !IsPowerOfTwo(req.Alignment)) return OutOfDeviceMemory;
            type = 0;
            while (type < d.MemoryTypes.Length && ((req.TypeBits & (1u << (int)type)) == 0 ||
                (d.MemoryTypes[(int)type].Flags & 1) == 0 || (d.MemoryTypes[(int)type].Flags & ~0xfu) != 0)) type++;
            if (type == d.MemoryTypes.Length || optimalSize > d.MemoryTypes[(int)type].HeapSize) return FeatureNotPresent;
            InitHeader(allocation, 5); Put64(allocation, 16, optimalSize); Put32(allocation, 24, type);
            rc = ReserveMemory(d, type, optimalSize, DirectVulkanMemoryBudget.Kind.OptimalBacking, out renderCharge);
            if (rc != Success) return rc;
            fixed (byte* p = allocation)
                rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)d.AllocateMemory)(d.Handle, p, null, &optimalMemory);
            if (rc != Success) { optimalMemory = 0; return rc; }
            if (optimalMemory == 0) return InitializationFailed;
            rc = ((delegate* unmanaged<nint, ulong, ulong, ulong, int>)d.BindImage)(d.Handle, optimal, optimalMemory, 0);
            if (rc != Success) return rc;
            rc = RecordNativeCopies(d, optimal, buffer, width, height, stride, render, out copyPool, out releaseCopy, out acquireCopy);
            if (rc != Success) return rc;
            req.TypeBits = 1u << (int)type;
            d.Images.Add(token, new Image(optimal, width, height, usage, 0, req, 1, Rgba8)
            {
                Imported = new ImportedImage(lease, memory, buffer, optimalMemory, importCharge, renderCharge,
                    copyPool, releaseCopy, acquireCopy, render)
            });
            WriteToken(task, output, token);
            saved = true;
            return Success;
        }
        finally
        {
            if (!saved)
            {
                d.Images.Remove(token);
                if (copyPool != 0) ((delegate* unmanaged<nint, ulong, void*, void>)d.DestroyPool)(d.Handle, copyPool, null);
                if (optimal != 0) ((delegate* unmanaged<nint, ulong, void*, void>)d.DestroyImage)(d.Handle, optimal, null);
                if (optimalMemory != 0) ((delegate* unmanaged<nint, ulong, void*, void>)d.FreeMemory)(d.Handle, optimalMemory, null);
                if (buffer != 0) ((delegate* unmanaged<nint, ulong, void*, void>)d.DestroyBuffer)(d.Handle, buffer, null);
                if (memory != 0) ((delegate* unmanaged<nint, ulong, void*, void>)d.FreeMemory)(d.Handle, memory, null);
                renderCharge?.Dispose();
                importCharge?.Dispose();
                lease.Dispose();
            }
        }
    }

    // Private recorded GPU copies: release always writes PGR1 rows; first
    // acquisition of a previously published backing preserves contents by
    // importing pixels into the optimal image. Same-import reacquire needs
    // no reverse copy: exclusive producer lease retains that optimal image.
    private static int RecordNativeCopies(Device d, ulong optimal, ulong buffer, uint width, uint height,
        uint pitch, bool render, out ulong pool, out nint release, out nint acquire)
    {
        pool = 0; release = acquire = 0;
        var poolInfo = new CommandPoolInfo { SType = 39, Family = d.QueueFamily };
        ulong p = 0;
        int rc = ((delegate* unmanaged<nint, CommandPoolInfo*, void*, ulong*, int>)d.CreatePool)(d.Handle, &poolInfo, null, &p);
        pool = p;
        if (rc != Success || p == 0) return rc == Success ? InitializationFailed : rc;
        var allocate = new CommandAllocateInfo { SType = 40, Pool = p, Count = 2 };
        nint* commands = stackalloc nint[2];
        rc = ((delegate* unmanaged<nint, CommandAllocateInfo*, nint*, int>)d.AllocateCommands)(d.Handle, &allocate, commands);
        if (rc != Success || commands[0] == 0 || commands[1] == 0) return rc == Success ? InitializationFailed : rc;
        var begin = new CommandBeginInfo { SType = 42 };
        uint present = render ? ColorLayout : TransferDstLayout;
        uint presentStage = render ? ColorStage : TransferStage;
        uint presentAccess = render ? ColorWrite | 0x80u : TransferWriteAccess;
        Span<byte> region = stackalloc byte[56]; region.Clear();
        Put32(region, 8, pitch / 4); Put32(region, 16, 1); Put32(region, 28, 1);
        Put32(region, 44, width); Put32(region, 48, height); Put32(region, 52, 1);
        nint c = commands[0];
        rc = ((delegate* unmanaged<nint, CommandBeginInfo*, int>)d.BeginCommand)(c, &begin);
        if (rc != Success) return rc;
        NativeCopyBarrier(d, c, optimal, present, TransferSrcLayout, AllCommandsStage, TransferStage, MemoryWriteAccess, TransferReadAccess);
        fixed (byte* r = region)
            ((delegate* unmanaged<nint, ulong, uint, ulong, uint, void*, void>)d.CopyImageToBuffer)
                (c, optimal, TransferSrcLayout, buffer, 1, r);
        NativeBackingBarrier(d, c, buffer, TransferStage, HostStage, TransferWriteAccess, HostReadAccess);
        NativeCopyBarrier(d, c, optimal, TransferSrcLayout, present, TransferStage, presentStage, TransferReadAccess, presentAccess);
        rc = ((delegate* unmanaged<nint, int>)d.EndCommand)(c);
        if (rc != Success) return rc;
        release = c;

        c = commands[1];
        rc = ((delegate* unmanaged<nint, CommandBeginInfo*, int>)d.BeginCommand)(c, &begin);
        if (rc != Success) return rc;
        NativeBackingBarrier(d, c, buffer, HostStage, TransferStage, 0x4000u, TransferReadAccess);
        NativeCopyBarrier(d, c, optimal, Undefined, TransferDstLayout, TopStage, TransferStage, 0, TransferWriteAccess);
        fixed (byte* r = region)
            ((delegate* unmanaged<nint, ulong, ulong, uint, uint, void*, void>)d.CopyBufferToImage)
                (c, buffer, optimal, TransferDstLayout, 1, r);
        NativeCopyBarrier(d, c, optimal, TransferDstLayout, present, TransferStage, presentStage, TransferWriteAccess, presentAccess);
        rc = ((delegate* unmanaged<nint, int>)d.EndCommand)(c);
        if (rc == Success) acquire = c;
        return rc;
    }

    private static void NativeBackingBarrier(Device d, nint command, ulong buffer,
        uint sourceStage, uint destinationStage, uint sourceAccess, uint destinationAccess)
    {
        Span<byte> b = stackalloc byte[56];
        InitHeader(b, 44); Put32(b, 16, sourceAccess); Put32(b, 20, destinationAccess);
        Put32(b, 24, IgnoredFamily); Put32(b, 28, IgnoredFamily); Put64(b, 32, buffer);
        Put64(b, 48, ulong.MaxValue);
        fixed (byte* p = b)
            ((delegate* unmanaged<nint, uint, uint, uint, uint, void*, uint, void*, uint, void*, void>)d.Barrier)
                (command, sourceStage, destinationStage, 0, 0, null, 1, p, 0, null);
    }

    private static void NativeCopyBarrier(Device d, nint command, ulong image, uint old, uint next,
        uint sourceStage, uint destinationStage, uint sourceAccess, uint destinationAccess)
    {
        Span<byte> b = stackalloc byte[72];
        InitHeader(b, 45); Put32(b, 16, sourceAccess); Put32(b, 20, destinationAccess);
        Put32(b, 24, old); Put32(b, 28, next);
        Put32(b, 32, IgnoredFamily); Put32(b, 36, IgnoredFamily);
        Put64(b, 40, image); ColorRange(b[48..]);
        fixed (byte* ptr = b)
            ((delegate* unmanaged<nint, uint, uint, uint, uint, void*, uint, void*, uint, void*, void>)d.Barrier)
                (command, sourceStage, destinationStage, 0, 0, null, 0, null, 1, ptr);
    }

    private static int CompleteNativeBufferSubmit(Device d, SubmitInfo* submit, ulong fence)
    {
        int rc = ((delegate* unmanaged<nint, uint, SubmitInfo*, ulong, int>)d.QueueSubmit)(d.Queue, 1, submit, fence);
        if (rc != Success) return rc;
        d.Pending = true;
        rc = WaitQueue(d);
        if (d.Pending) rc = WaitDevice(d);
        if (rc != Success) MarkDeviceLost(d);
        return rc;
    }

    private int AcquireNativeBuffer(Device d, FiberTask task, ReadOnlySpan<ulong> f) =>
        PrepareNativeAcquire(null, 0, d, task, f, false, out _);

    private int PrepareNativeAcquire(Session? session, ulong deviceToken, Device d, FiberTask task,
        ReadOnlySpan<ulong> f, bool allowPending, out PendingAcquire? pending)
    {
        pending = null;
        if (d.NativeBufferAlignment == 0) return FeatureNotPresent;
        VirtualGpuFence? ready = null;
        int fd = unchecked((int)f[3]);
        if (fd != -1)
        {
            var syscalls = task.Process.Syscalls;
            var file = syscalls.PinFD(fd, task);
            if (file == null) return InvalidExternalHandle;
            try
            {
                ready = VirtualGpuSyncFile.GetFence(file);
                if (!syscalls.TryFreeMatchingFD(fd, file, task) || ready == null) return InvalidExternalHandle;
            }
            finally { file.Close(); }
        }
        int rc = ValidateNativeAcquire(d, f[2], f[4], f[5], out var imported, out ulong signal, out ulong fence);
        if (rc != Success) return rc;
        // A pending genuine HWC retire fence can refer to a commit which
        // has not reached the Wayland server yet. Do not close publication
        // admission until that guest dependency signals. The device-level
        // pending reservation still prevents duplicate image/fence use.
        SharedGpuEpochs.WriteEpoch? write = null;
        if (ready is not { Signaled: false })
        {
            write = imported!.Lease.ReserveWrite(task.CommonKernel);
            if (write == null) return InitializationFailed;
            ready = write.Ready;
        }
        if (ready is { Signaled: false })
        {
            if (!allowPending || session == null) { write?.Dispose(); return FeatureNotPresent; }
            pending = new PendingAcquire(this, task.CommonKernel, session, deviceToken, d, f[2], imported!,
                f[4], f[5], ready, write);
            imported!.PendingAcquire = pending;
            return Success;
        }
        return CompleteNativeAcquire(d, d.Images[f[2]], imported!, f[4], signal, fence, write!);
    }

    private static int ValidateNativeAcquire(Device d, ulong imageToken, ulong semaphoreToken, ulong fenceToken,
        out ImportedImage? imported, out ulong signal, out ulong fence)
    {
        imported = null; signal = fence = 0;
        if (d.Lost || d.Pending) return DeviceLost;
        if (!d.Images.TryGetValue(imageToken, out var image) ||
            image.Imported is not { Acquired: false, PendingAcquire: null } found)
            return InitializationFailed;
        foreach (var other in d.Images.Values)
            if (other.Imported?.PendingAcquire is { } reservation &&
                (semaphoreToken != 0 && reservation.SemaphoreToken == semaphoreToken ||
                 fenceToken != 0 && reservation.FenceToken == fenceToken))
                return InitializationFailed;
        if (semaphoreToken != 0)
        {
            if (!TrySync(d, semaphoreToken, SyncKind.Semaphore, out var sem) || sem.Signaled) return InitializationFailed;
            signal = sem.Handle;
        }
        if (fenceToken != 0)
        {
            if (!TrySync(d, fenceToken, SyncKind.Fence, out var obj) ||
                ((delegate* unmanaged<nint, ulong, int>)d.GetFenceStatus)(d.Handle, obj.Handle) != NotReady)
                return InitializationFailed;
            fence = obj.Handle;
        }
        imported = found;
        return Success;
    }

    private static int CompleteNativeAcquire(Device d, Image image, ImportedImage imported, ulong semaphoreToken, ulong signal, ulong fence, SharedGpuEpochs.WriteEpoch write)
    {
        if (!write.TryBegin()) { write.Dispose(); return InitializationFailed; }
        imported.WriteEpoch = write;
        bool preserve = !imported.EverReleased && image.Layout == Undefined && write.PriorPublished != 0;
        nint command = imported.AcquireCopy;
        var submit = new SubmitInfo { SType = 4, SignalCount = signal == 0 ? 0u : 1u, SignalSemaphores = &signal,
            Count = preserve ? 1u : 0u, Commands = preserve ? &command : null };
        int rc = CompleteNativeBufferSubmit(d, &submit, fence);
        if (rc != Success)
        {
            // No buffer commands were submitted by acquire itself. If the
            // device is still pending, destruction must first establish retirement.
            if (!d.Pending) { write.Dispose(); imported.WriteEpoch = null; }
            return rc;
        }
        if (semaphoreToken != 0) d.SyncObjects[semaphoreToken].Signaled = true;
        if (preserve) { image.Layout = PresentLayout; image.Defined = true; }
        imported.Acquired = true; imported.Epoch++;
        return Success;
    }

    private static int ReleaseNativeBuffer(Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (d.NativeBufferAlignment == 0) return FeatureNotPresent;
        if (d.Lost || d.Pending) return DeviceLost;
        if (!d.Images.TryGetValue(f[4], out var image) || image.Imported is not { Acquired: true, WriteEpoch: not null } imported ||
            image.Layout != PresentLayout || !image.Defined) return InitializationFailed;
        uint count = (uint)f[2];
        Span<ulong> tokens = stackalloc ulong[MaxSyncBatch], handles = stackalloc ulong[MaxSyncBatch];
        uint* stages = stackalloc uint[MaxSyncBatch];
        if (!TranslateSyncArray(d, task, f[3], count, SyncKind.Semaphore, tokens, handles)) return InitializationFailed;
        for (int i = 0; i < count; i++)
        {
            if (!d.SyncObjects[tokens[i]].Signaled) return InitializationFailed;
            stages[i] = AllCommandsStage;
        }
        WriteCount(task, f[5], uint.MaxValue);
        int rc;
        fixed (ulong* waits = handles)
        {
            nint command = imported.CopyCommand;
            var submit = new SubmitInfo { SType = 4, WaitCount = count, WaitSemaphores = waits, WaitStages = stages,
                Count = command == 0 ? 0u : 1u, Commands = &command };
            rc = CompleteNativeBufferSubmit(d, &submit, 0);
        }
        if (rc != Success) return rc;
        foreach (ulong token in tokens[..(int)count]) d.SyncObjects[token].Signaled = false;
        imported.WriteEpoch.Publish();
        imported.EverReleased = true;
        imported.WriteEpoch = null;
        imported.Acquired = false;
        // Actual native queue completion precedes this already-signaled
        // emulator sync-file; HWC/Wayland may transfer it with SCM_RIGHTS.
        int fd = VirtualGpuSyncFile.CreateFenceFd(task, null);
        if (fd < 0) return Success; // -1 is a valid release fence after completed GPU work
        try { WriteCount(task, f[5], (uint)fd); }
        catch { task.Process.Syscalls.TryFreeFD(fd, task); throw; }
        return Success;
    }

    private static int NativePresentBarrier(Device d, CommandBuffer c, Image image, ulong token,
        Span<byte> b, ReadOnlySpan<ulong> f)
    {
        uint old = U32(b, 24), next = U32(b, 28);
        if (image.Imported is not { Acquired: true } imported || !WholeColorRange(b[48..]) ||
            !Header(b, 45) || U32(b, 32) != IgnoredFamily || U32(b, 36) != IgnoredFamily)
            return Poison(c);
        bool toPresent = next == PresentLayout;
        uint other = toPresent ? old : next;
        if (!LayoutAccess(other, out uint stage, out uint access, out uint usage) || other == Undefined ||
            (image.Usage & usage) != usage ||
            (toPresent ? (uint)f[2] != stage || (uint)f[3] != 0x2000 || U32(b, 16) != access || U32(b, 20) != 0 :
                (uint)f[2] != TopStage || (uint)f[3] != stage || U32(b, 16) != 0 || U32(b, 20) != access))
            return Poison(c);
        var use = UseImage(d, c, image, token, old);
        if (use == null || toPresent && !use.Defined) return Poison(c);
        // Guest PRESENT is represented by the stable layout of our own
        // optimal image: color attachment or transfer destination.
        uint present = imported.RenderTarget ? ColorLayout : TransferDstLayout;
        uint presentStage = imported.RenderTarget ? ColorStage : TransferStage;
        uint presentAccess = imported.RenderTarget ? ColorWrite : TransferWriteAccess;
        NativeCopyBarrier(d, c.Handle, image.Handle, toPresent ? other : present, toPresent ? present : other,
            toPresent ? stage : presentStage, toPresent ? presentStage : stage,
            toPresent ? access : presentAccess, toPresent ? presentAccess : access);
        use.Layout = next; c.ImageOperations++;
        return Success;
    }
}
#endif
