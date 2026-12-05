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
    private const int InvalidExternalHandle = -1000072003;
    private const uint AllCommandsStage = 0x10000, MemoryWriteAccess = 0x10000;
    private static ReadOnlySpan<byte> AndroidNativeBufferName => "VK_ANDROID_native_buffer\0"u8;
    private static ReadOnlySpan<byte> ExternalMemoryHostName => "VK_EXT_external_memory_host\0"u8;

    private sealed class ImportedImage(SharedGpuPrimeLease lease, ulong memory, ulong linearImage = 0, ulong renderMemory = 0, ulong renderSize = 0, ulong copyPool = 0, nint copyCommand = 0)
    {
        internal readonly SharedGpuPrimeLease Lease = lease;
        internal readonly ulong Memory = memory;
        internal readonly ulong LinearImage = linearImage, RenderMemory = renderMemory, RenderSize = renderSize, CopyPool = copyPool;
        internal readonly nint CopyCommand = copyCommand;
        internal bool RenderTarget => LinearImage != 0;
        internal bool Acquired;
        internal PendingAcquire? PendingAcquire;
        internal SharedGpuEpochs.WriteEpoch? WriteEpoch;
        internal ulong Epoch;
    }

    private sealed partial class Device
    {
        internal ulong NativeBufferAlignment;
        internal nint GetHostPointerProperties, NativeImageFormatQuery;
    }

    private bool NativeBufferMode(Session s) => _nativeBuffersRequested && s.Mode == SessionMode.HalInstance;

    private ulong NativeBufferCapability(Session s, nint physical)
    {
        if (!NativeBufferMode(s)) return 0;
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
        nint query = Proc(s.Instance, "vkGetPhysicalDeviceImageFormatProperties2\0"u8);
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
        if (!IsPowerOfTwo(alignment) || alignment > (ulong)Environment.SystemPageSize || alignment > MaxAllocationBytes ||
            U32(props, 16) < Version11 || !NativeBufferFormat(query, physical, TransferDestination | TransferSource))
            return 0;
        return alignment;
    }

    private static bool NativeBufferFormat(nint query, nint physical, uint usage, uint width = 1, uint height = 1)
    {
        if (query == 0 || (usage & TransferDestination) == 0 || (usage & ~(TransferSource | TransferDestination)) != 0)
            return false;
        Span<byte> external = stackalloc byte[24], info = stackalloc byte[40],
            externalProps = stackalloc byte[32], props = stackalloc byte[48];
        InitHeader(external, 1000071000); Put32(external, 16, ForeignHostMemory);
        InitHeader(info, 1000059004); Put32(info, 16, Rgba8); Put32(info, 20, Image2D);
        Put32(info, 24, 1); Put32(info, 28, usage); // LINEAR
        InitHeader(externalProps, 1000071001); InitHeader(props, 1000059003);
        fixed (byte* ex = external, i = info, outEx = externalProps, p = props)
        {
            PutPointer(info, 8, ex); PutPointer(props, 8, outEx);
            if (((delegate* unmanaged<nint, void*, void*, int>)query)(physical, i, p) != Success) return false;
        }
        // Importable, not dedicated-only; handle type compatible.
        return (U32(externalProps, 16) & 5u) == 4u && (U32(externalProps, 24) & ForeignHostMemory) != 0 &&
            U32(props, 16) >= width && U32(props, 20) >= height && (U32(props, 36) & 1) != 0;
    }

    private int EnumerateNativeBufferExtension(Session s, FiberTask task, nint physical, ulong countAddress, ulong output)
    {
        uint supported = NativeBufferCapability(s, physical) == 0 ? 0u : 1u;
        if (output == 0) { WriteCount(task, countAddress, supported); return Success; }
        uint capacity = ReadCount(task, countAddress);
        if (supported != 0 && capacity != 0)
        {
            Span<byte> property = stackalloc byte[260]; property.Clear();
            AndroidNativeBufferName.CopyTo(property);
            // v7: CreateImage native-handle import, usage2, acquire/release.
            // v8 deferred BindImageMemory2/shared-image support is absent.
            Put32(property, 256, 7);
            Write(task, output, property);
            WriteCount(task, countAddress, 1);
            return Success;
        }
        WriteCount(task, countAddress, 0);
        return supported == 0 ? Success : Incomplete;
    }

    private ulong RequestedNativeBufferAlignment(Session s, FiberTask task, nint physical, uint count, ulong names)
    {
        if (count != 1 || !NativeBufferMode(s)) return 0;
        Span<byte> address = stackalloc byte[8], name = stackalloc byte[AndroidNativeBufferName.Length];
        Read(task, names, address); Read(task, U64(address, 0), name);
        return name.SequenceEqual(AndroidNativeBufferName) ? NativeBufferCapability(s, physical) : 0;
    }

    private static bool NativeSwapchainUsage(Device d, uint usage, uint width = 1, uint height = 1)
    {
        if ((usage & ColorAttachment) == 0)
            return NativeBufferFormat(d.NativeImageFormatQuery, d.Physical, usage, width, height);
        if ((d.QueueFlags & 1) == 0 || (usage & ~(ColorAttachment | TransferSource | TransferDestination)) != 0)
            return false;
        Span<byte> properties = stackalloc byte[32];
        return NativeBufferFormat(d.NativeImageFormatQuery, d.Physical, TransferSource | TransferDestination, width, height) &&
            ImageFormat(d.ImageFormatQuery, d.Physical, usage | TransferSource, 0, properties) == Success &&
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
            width is 0 or > MaxImageSide || height is 0 or > MaxImageSide || U32(b, 36) != 1 ||
            U32(b, 40) != 1 || U32(b, 44) != 1 || U32(b, 48) != 1 || U32(b, 52) > 1 ||
            U32(b, 60) != 0 || U32(b, 64) != 0 || U32(b, 80) != Undefined) return FormatNotSupported;
        bool render = (usage & ColorAttachment) != 0;
        if (!NativeSwapchainUsage(d, usage, width, height) || render && U32(b, 52) != 0) return FormatNotSupported;
        uint linearUsage = render ? TransferSource | TransferDestination : usage;
        Span<byte> anb = stackalloc byte[render ? 56 : 40], handle = stackalloc byte[48];
        Read(task, U64(b, 8), anb);
        if (U32(anb, 0) != NativeBufferType || (U32(anb, 32) & 0x4000u) != 0) return InitializationFailed;
        if (render)
        {
            // The real Android allocator/mapper may preserve read-only
            // CPU consumer usage (AHardwareBuffer/AImageReader). Validate
            // the exact Android gralloc0 -> gralloc1 conversion. CPU
            // writes, protected and unknown usages remain unsupported;
            // this grants no CPU relay or externally writable preservation.
            uint legacy = U32(anb, 32), cpuRead = legacy & 3u;
            if ((legacy & ~0x303u) != 0 || (legacy & 0x200u) == 0 || cpuRead == 1)
                return FeatureNotPresent;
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
        uint stride = U32(handle, 36), format = U32(handle, 28), size = U32(handle, 44);
        int fd = unchecked((int)U32(handle, 12));
        // Exact PGR1 gralloc native_handle_t, not a guessed generic fd.
        if (U32(handle, 0) != 12 || U32(handle, 4) != 1 || U32(handle, 8) != 8 || U32(handle, 16) != 0x50475231 ||
            U32(handle, 20) != width || U32(handle, 24) != height || format is not (1 or 2) || U32(anb, 28) != format ||
            stride < width * 4 || stride % 4 != 0 || U32(handle, 32) != stride / 4 || U32(anb, 24) != stride / 4 ||
            U32(handle, 40) != 0 || size == 0 || size > MaxAllocationBytes ||
            (ulong)stride * (height - 1) + width * 4 > size || size > MaxDeviceMemoryBytes - d.MemoryBytes ||
            size > MaxContainerMemoryBytes - _liveMemoryBytes) return InvalidExternalHandle;
        WriteToken(task, output, 0);
        ulong token = Token((uint)s.Token);
        var file = task.Process.Syscalls.PinFD(fd, task);
        if (file == null) return InvalidExternalHandle;
        SharedGpuPrimeLease? lease;
        try { lease = SharedGpuPrime.AcquireDirect(file, size, d.NativeBufferAlignment); }
        finally { file.Close(); }
        if (lease == null) return InvalidExternalHandle;
        ulong native = 0, memory = 0, optimal = 0, optimalMemory = 0, optimalSize = 0, copyPool = 0;
        nint copyCommand = 0;
        bool saved = false;
        try
        {
            Span<byte> external = stackalloc byte[24];
            InitHeader(external, 1000072001); Put32(external, 16, ForeignHostMemory);
            InitHeader(b, 14); Put32(b, 20, Image2D); Put32(b, 24, Rgba8);
            Put32(b, 28, width); Put32(b, 32, height); Put32(b, 36, 1);
            Put32(b, 40, 1); Put32(b, 44, 1); Put32(b, 48, 1); Put32(b, 52, 1); Put32(b, 56, linearUsage);
            int rc;
            fixed (byte* ptr = b, ext = external)
            {
                PutPointer(b, 8, ext);
                rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)d.CreateImage)(d.Handle, ptr, null, &native);
            }
            if (rc != Success || native == 0) return rc == Success ? InitializationFailed : rc;
            MemoryRequirements req = default;
            ((delegate* unmanaged<nint, ulong, MemoryRequirements*, void>)d.ImageRequirements)(d.Handle, native, &req);
            Span<byte> sub = stackalloc byte[12], layout = stackalloc byte[40]; sub.Clear(); layout.Clear(); Put32(sub, 0, 1);
            fixed (byte* sr = sub, ly = layout)
                ((delegate* unmanaged<nint, ulong, void*, void*, void>)d.ImageSubresourceLayout)(d.Handle, native, sr, ly);
            // Require exact native layout, not just compatible dimensions.
            if (req.Size == 0 || req.Size > size || !IsPowerOfTwo(req.Alignment) || U64(layout, 0) != 0 || U64(layout, 16) != stride ||
                U64(layout, 8) > size || U64(layout, 8) < (ulong)stride * (height - 1) + width * 4) return InvalidExternalHandle;
            Span<byte> props = stackalloc byte[24]; InitHeader(props, 1000178001);
            fixed (byte* p = props)
                rc = ((delegate* unmanaged<nint, uint, nint, void*, int>)d.GetHostPointerProperties)
                    (d.Handle, ForeignHostMemory, lease.Pointer, p);
            if (rc != Success) return rc;
            uint allowed = U32(props, 16) & req.TypeBits;
            uint type = 0;
            while (type < d.MemoryTypes.Length && ((allowed & (1u << (int)type)) == 0 ||
                (d.MemoryTypes[type].Flags & (HostVisible | HostCoherent)) != (HostVisible | HostCoherent) ||
                (d.MemoryTypes[type].Flags & ~0xfu) != 0)) type++;
            if (type == d.MemoryTypes.Length) return InvalidExternalHandle;
            Span<byte> import = stackalloc byte[32], allocation = stackalloc byte[32];
            InitHeader(import, 1000178000); Put32(import, 16, ForeignHostMemory); Put64(import, 24, (ulong)lease.Pointer);
            InitHeader(allocation, 5); Put64(allocation, 16, size); Put32(allocation, 24, type);
            fixed (byte* i = import, a = allocation)
            {
                PutPointer(allocation, 8, i);
                rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)d.AllocateMemory)(d.Handle, a, null, &memory);
            }
            if (rc != Success || memory == 0) return rc == Success ? InitializationFailed : rc;
            rc = ((delegate* unmanaged<nint, ulong, ulong, ulong, int>)d.BindImage)(d.Handle, native, memory, 0);
            if (rc != Success) return rc;
            req.TypeBits &= allowed; // image is already bound
            if (render)
            {
                InitHeader(b, 14); Put32(b, 20, Image2D); Put32(b, 24, Rgba8);
                Put32(b, 28, width); Put32(b, 32, height); Put32(b, 36, 1);
                Put32(b, 40, 1); Put32(b, 44, 1); Put32(b, 48, 1); Put32(b, 56, usage | TransferSource);
                fixed (byte* p = b)
                    rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)d.CreateImage)(d.Handle, p, null, &optimal);
                if (rc != Success || optimal == 0) return rc == Success ? InitializationFailed : rc;
                req = default;
                ((delegate* unmanaged<nint, ulong, MemoryRequirements*, void>)d.ImageRequirements)(d.Handle, optimal, &req);
                optimalSize = req.Size;
                if (optimalSize == 0 || optimalSize > MaxAllocationBytes || !IsPowerOfTwo(req.Alignment) ||
                    optimalSize > MaxDeviceMemoryBytes - d.MemoryBytes - size ||
                    optimalSize > MaxContainerMemoryBytes - _liveMemoryBytes - size) return OutOfDeviceMemory;
                type = 0;
                while (type < d.MemoryTypes.Length && ((req.TypeBits & (1u << (int)type)) == 0 ||
                    (d.MemoryTypes[type].Flags & 1) == 0 || (d.MemoryTypes[type].Flags & ~0xfu) != 0)) type++;
                if (type == d.MemoryTypes.Length) return FeatureNotPresent;
                InitHeader(allocation, 5); Put64(allocation, 16, optimalSize); Put32(allocation, 24, type);
                fixed (byte* p = allocation)
                    rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)d.AllocateMemory)(d.Handle, p, null, &optimalMemory);
                if (rc != Success || optimalMemory == 0) return rc == Success ? InitializationFailed : rc;
                rc = ((delegate* unmanaged<nint, ulong, ulong, ulong, int>)d.BindImage)(d.Handle, optimal, optimalMemory, 0);
                if (rc != Success) return rc;
                rc = RecordNativeReleaseCopy(d, optimal, native, width, height, out copyPool, out copyCommand);
                if (rc != Success) return rc;
                req.TypeBits = 1u << (int)type;
            }
            d.Images.Add(token, new Image(render ? optimal : native, width, height, usage, render ? 0u : 1u, req, 1, Rgba8)
            {
                Imported = new ImportedImage(lease, memory, render ? native : 0, optimalMemory, optimalSize, copyPool, copyCommand)
            });
            WriteToken(task, output, token);
            d.MemoryBytes += size + optimalSize; _liveMemoryBytes += size + optimalSize;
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
                if (native != 0) ((delegate* unmanaged<nint, ulong, void*, void>)d.DestroyImage)(d.Handle, native, null);
                if (memory != 0) ((delegate* unmanaged<nint, ulong, void*, void>)d.FreeMemory)(d.Handle, memory, null);
                lease.Dispose();
            }
        }
    }

    // Reusable, private command buffer. The consumer only reads the PGR1
    // allocation; the optimal render image is preserved across acquisitions.
    // Full-frame copy discards the old linear contents; no CPU relay.
    private static int RecordNativeReleaseCopy(Device d, ulong optimal, ulong linear, uint width, uint height,
        out ulong pool, out nint command)
    {
        pool = 0; command = 0;
        var poolInfo = new CommandPoolInfo { SType = 39, Family = d.QueueFamily };
        ulong p = 0;
        int rc = ((delegate* unmanaged<nint, CommandPoolInfo*, void*, ulong*, int>)d.CreatePool)(d.Handle, &poolInfo, null, &p);
        pool = p;
        if (rc != Success || p == 0) return rc == Success ? InitializationFailed : rc;
        var allocate = new CommandAllocateInfo { SType = 40, Pool = p, Count = 1 };
        nint c = 0;
        rc = ((delegate* unmanaged<nint, CommandAllocateInfo*, nint*, int>)d.AllocateCommands)(d.Handle, &allocate, &c);
        if (rc != Success || c == 0) return rc == Success ? InitializationFailed : rc;
        var begin = new CommandBeginInfo { SType = 42 };
        rc = ((delegate* unmanaged<nint, CommandBeginInfo*, int>)d.BeginCommand)(c, &begin);
        if (rc != Success) return rc;
        NativeCopyBarrier(d, c, optimal, ColorLayout, TransferSrcLayout, AllCommandsStage, TransferStage, MemoryWriteAccess, TransferReadAccess);
        NativeCopyBarrier(d, c, linear, Undefined, TransferDstLayout, TopStage, TransferStage, 0, TransferWriteAccess);
        Span<byte> region = stackalloc byte[68]; region.Clear();
        Put32(region, 0, 1); Put32(region, 12, 1); Put32(region, 28, 1); Put32(region, 40, 1);
        Put32(region, 56, width); Put32(region, 60, height); Put32(region, 64, 1);
        fixed (byte* r = region)
            ((delegate* unmanaged<nint, ulong, uint, ulong, uint, uint, void*, void>)d.CopyImageRegion)
                (c, optimal, TransferSrcLayout, linear, TransferDstLayout, 1, r);
        NativeCopyBarrier(d, c, linear, TransferDstLayout, 1, TransferStage, HostStage, TransferWriteAccess, HostReadAccess);
        NativeCopyBarrier(d, c, optimal, TransferSrcLayout, ColorLayout, TransferStage, ColorStage, TransferReadAccess, ColorWrite | 0x80u);
        rc = ((delegate* unmanaged<nint, int>)d.EndCommand)(c);
        if (rc == Success) command = c;
        return rc;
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
        return CompleteNativeAcquire(d, imported!, f[4], signal, fence, write!);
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

    private static int CompleteNativeAcquire(Device d, ImportedImage imported, ulong semaphoreToken, ulong signal, ulong fence, SharedGpuEpochs.WriteEpoch write)
    {
        if (!write.TryBegin()) { write.Dispose(); return InitializationFailed; }
        imported.WriteEpoch = write;
        var submit = new SubmitInfo { SType = 4, SignalCount = signal == 0 ? 0u : 1u, SignalSemaphores = &signal };
        int rc = CompleteNativeBufferSubmit(d, &submit, fence);
        if (rc != Success)
        {
            // No buffer commands were submitted by acquire itself. If the
            // device is still pending, destruction must first establish retirement.
            if (!d.Pending) { write.Dispose(); imported.WriteEpoch = null; }
            return rc;
        }
        if (semaphoreToken != 0) d.SyncObjects[semaphoreToken].Signaled = true;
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
        if (imported.RenderTarget)
        {
            bool toPresent = next == PresentLayout;
            uint other = toPresent ? old : next;
            if (!LayoutAccess(other, out uint stage, out uint access, out uint usage) || other == Undefined ||
                (image.Usage & usage) != usage ||
                (toPresent ? (uint)f[2] != stage || (uint)f[3] != 0x2000 || U32(b, 16) != access || U32(b, 20) != 0 :
                    (uint)f[2] != TopStage || (uint)f[3] != stage || U32(b, 16) != 0 || U32(b, 20) != access)) return Poison(c);
            var renderUse = UseImage(c, image, token, old);
            if (renderUse == null || toPresent && !renderUse.Defined) return Poison(c);
            NativeCopyBarrier(d, c.Handle, image.Handle, toPresent ? other : ColorLayout, toPresent ? ColorLayout : other,
                toPresent ? stage : ColorStage, toPresent ? ColorStage : stage,
                toPresent ? access : ColorWrite, toPresent ? ColorWrite : access);
            renderUse.Layout = next; c.ImageOperations++;
            return Success;
        }
        bool release = old == TransferDstLayout && next == PresentLayout;
        bool acquire = old == PresentLayout && next == TransferDstLayout;
        if (!release && !acquire) return Poison(c);
        if (release ? (uint)f[2] != TransferStage || (uint)f[3] != 0x2000 || U32(b, 16) != TransferWriteAccess || U32(b, 20) != 0
                    : (uint)f[2] != 1 || (uint)f[3] != TransferStage || U32(b, 16) != 0 || U32(b, 20) != TransferWriteAccess)
            return Poison(c);
        var use = UseImage(c, image, token, old);
        if (use == null || release && !use.Defined) return Poison(c);
        // PRESENT_SRC_KHR is guest-only: the host has no WSI swapchain.
        // Native GENERAL + transfer/host memory dependency on shared pages.
        InitHeader(b, 45);
        Put32(b, 16, release ? TransferWriteAccess : HostReadAccess);
        Put32(b, 20, release ? HostReadAccess : TransferWriteAccess);
        Put32(b, 24, release ? TransferDstLayout : 1u);
        Put32(b, 28, release ? 1u : TransferDstLayout);
        Put32(b, 32, IgnoredFamily); Put32(b, 36, IgnoredFamily);
        Put64(b, 40, image.Handle); ColorRange(b[48..]);
        fixed (byte* ptr = b)
            ((delegate* unmanaged<nint, uint, uint, uint, uint, void*, uint, void*, uint, void*, void>)d.Barrier)
                (c.Handle, release ? TransferStage : HostStage, release ? HostStage : TransferStage, 0, 0, null, 0, null, 1, ptr);
        use.Layout = next; c.ImageOperations++;
        return Success;
    }
}
#endif
