#if PODISH_NATIVE_VULKAN
using Fiberish.Core;
using Microsoft.Extensions.Logging;
using G = Podish.Core.Graphics.PassthroughVulkanGenerated;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const uint NativeBufferSType = 1000010000, SwapchainBufferSType = 1000010001,
        PresentLayout = 1000001002, ForeignHostMemory = 0x100;
    private const int InvalidExternalHandle = -1000072003;
    private sealed class NativeImage(SharedGpuPrimeLease lease)
    {
        internal readonly SharedGpuPrimeLease Lease = lease;
        internal ulong Buffer, ImportedMemory, ImageMemory, Pool, UnretiredFence;
        internal nint ReleaseCopy, AcquireCopy;
        internal SharedGpuEpochs.WriteEpoch? Epoch;
        internal volatile bool Acquiring, Releasing, EverPublished, RetirementUncertain;
    }
    private static nint Header(CallContext c, int size, uint stype)
    {
        nint p = c.Allocate(size, 8); *(uint*)p = stype; return p;
    }

    private ulong GrallocUsage(CallContext c, ReadOnlySpan<ulong> a)
    {
        if (c.Device?.NativeBuffers != true) return Result(-7);
        uint format = (uint)a[1], usage = (uint)a[2];
        if (format is not (37 or 43 or 44 or 50)) return Result(-11);
        byte* props = stackalloc byte[32]; new Span<byte>(props, 32).Clear();
        nint get = Proc(c.Session.Instance!.Native, "vkGetPhysicalDeviceImageFormatProperties");
        int rc = ((delegate* unmanaged<nint, uint, uint, uint, uint, uint, void*, int>)get)
            (c.Device.Parent!.Native, format, 1, 0, usage | 3, 0, props);
        if (rc != 0) return Result(rc);
        uint consumer = (usage & 5) != 0 ? 0x100u : 0u;
        if (c.Command.Canonical == "vkGetSwapchainGrallocUsage2ANDROID")
        {
            if (a[3] != 0) return Result(FeatureNotPresent);
            Write64(c.Task, a[4], consumer); Write64(c.Task, a[5], 0x200);
        }
        else Write32(c.Task, a[3], consumer | 0x200);
        return 0;
    }

    private ulong CreateImage(CallContext c, ReadOnlySpan<ulong> a)
    {
        ulong info = a[1], next = Read64(c.Task, info + 8), native = 0;
        var seen = new HashSet<ulong>();
        while (next != 0)
        {
            if (seen.Count == 64 || !seen.Add(next)) return Result(InitializationFailed);
            uint type = Read32(c.Task, next);
            if (type == NativeBufferSType) native = next;
            next = Read64(c.Task, next + 8);
        }
        if (native == 0) return c.Auto(a);
        if (c.Device?.NativeBuffers != true) return Result(-7);
        Span<byte> handle = stackalloc byte[Pgr1Layout.NativeHandleSize];
        Read(c.Task, Read64(c.Task, native + 16), handle);
        if (!Pgr1Layout.TryParse(handle, out var metadata) ||
            metadata.Width != Read32(c.Task, info + 28) || metadata.Height != Read32(c.Task, info + 32) ||
            metadata.PixelStride != Read32(c.Task, native + 24) ||
            Pgr1Layout.NormalizeFormat(Read32(c.Task, native + 28)) != metadata.Format ||
            !(metadata.Format == Pgr1Layout.Bgra8888 ? Read32(c.Task, info + 24) is 44 or 50 : Read32(c.Task, info + 24) is 37 or 43) ||
            Read32(c.Task, info + 20) != 1 || Read32(c.Task, info + 36) != 1 ||
            Read32(c.Task, info + 40) != 1 || Read32(c.Task, info + 44) != 1 ||
            Read32(c.Task, info + 48) != 1 || Read32(c.Task, info + 52) != 0)
            return Result(InvalidExternalHandle);
        Handle d = c.Device!;
        var lease = Pgr1Layout.AcquireDirect(c.Task, metadata, d.ImportAlignment);
        if (lease == null) return Result(InvalidExternalHandle);
        var data = new NativeImage(lease);
        ulong image = 0;
        bool saved = false; Handle? savedHandle = null;
        try
        {
            var createBuffer = (delegate* unmanaged<nint, void*, void*, ulong*, int>)RequireProc(d, "vkCreateBuffer");
            nint ext = Header(c, 24, 1000072000); *(uint*)(ext + 16) = ForeignHostMemory;
            nint bufferInfo = Header(c, 56, 12);
            *(nint*)(bufferInfo + 8) = ext; *(ulong*)(bufferInfo + 24) = metadata.Size; *(uint*)(bufferInfo + 32) = 3;
            ulong buffer = 0;
            int rc = createBuffer(d.Native, (void*)bufferInfo, null, &buffer);
            if (rc != 0) return Result(rc);
            data.Buffer = buffer;
            nint req = c.Allocate(24, 8);
            ((delegate* unmanaged<nint, ulong, void*, void>)RequireProc(d, "vkGetBufferMemoryRequirements"))(d.Native, buffer, (void*)req);
            if (*(ulong*)req > metadata.Size) return Result(InvalidExternalHandle);
            nint host = Header(c, 24, 1000178001);
            rc = ((delegate* unmanaged<nint, uint, nint, void*, int>)RequireProc(d, "vkGetMemoryHostPointerPropertiesEXT"))
                (d.Native, ForeignHostMemory, lease.Pointer, (void*)host);
            if (rc != 0) return Result(rc);
            uint type = ChooseMemoryType(d, *(uint*)(host + 16) & *(uint*)(req + 16), HostVisible | HostCoherent);
            nint import = Header(c, 32, 1000178000); *(uint*)(import + 16) = ForeignHostMemory; *(nint*)(import + 24) = lease.Pointer;
            nint allocation = Header(c, 32, 5); *(nint*)(allocation + 8) = import;
            *(ulong*)(allocation + 16) = metadata.Size; *(uint*)(allocation + 24) = type;
            var alloc = (delegate* unmanaged<nint, void*, void*, ulong*, int>)RequireProc(d, "vkAllocateMemory");
            ulong imported = 0;
            rc = alloc(d.Native, (void*)allocation, null, &imported);
            if (rc != 0) return Result(rc);
            data.ImportedMemory = imported;
            rc = ((delegate* unmanaged<nint, ulong, ulong, ulong, int>)RequireProc(d, "vkBindBufferMemory"))(d.Native, buffer, imported, 0);
            if (rc != 0) return Result(rc);

            c.SkipAndroidChain = true;
            nint ci = c.Allocate(88, 8);
            G.MarshalIn(c, G.Layout("VkImageCreateInfo"), info, ci);
            *(uint*)(ci + 56) |= 3; // internal transfer copy
            rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)RequireProc(d, "vkCreateImage"))(d.Native, (void*)ci, null, &image);
            if (rc != 0) return Result(rc);
            ((delegate* unmanaged<nint, ulong, void*, void>)RequireProc(d, "vkGetImageMemoryRequirements"))(d.Native, image, (void*)req);
            type = ChooseMemoryType(d, *(uint*)(req + 16), 1);
            *(nint*)(allocation + 8) = 0; *(ulong*)(allocation + 16) = *(ulong*)req; *(uint*)(allocation + 24) = type;
            ulong imageMemory = 0;
            rc = alloc(d.Native, (void*)allocation, null, &imageMemory);
            if (rc != 0) return Result(rc);
            data.ImageMemory = imageMemory;
            rc = ((delegate* unmanaged<nint, ulong, ulong, ulong, int>)RequireProc(d, "vkBindImageMemory"))(d.Native, image, imageMemory, 0);
            if (rc != 0) return Result(rc);
            rc = RecordCopies(c, data, image, metadata);
            if (rc != 0) return Result(rc);
            var h = savedHandle = Register(c.Session, c.Task, "VkImage", (nint)image, d, d);
            h.Data = data;
            Write64(c.Task, a[3], h.Id); saved = true;
            return 0;
        }
        finally { if (!saved) { if (savedHandle != null) Retire(savedHandle); DestroyNativeResources(d, (nint)image, data); } }
    }

    private static uint ChooseMemoryType(Handle d, uint bits, uint flags)
    {
        uint count = BitConverter.ToUInt32(d.MemoryProperties!, 0);
        for (uint i = 0; i < count && i < 32; i++)
            if ((bits & (1u << (int)i)) != 0 && (MemoryFlags(d, i) & flags) == flags) return i;
        throw new VkFailure(FeatureNotPresent);
    }

    private int RecordCopies(CallContext c, NativeImage data, ulong image, Pgr1Metadata metadata)
    {
        Handle d = c.Device!;
        nint poolInfo = Header(c, 24, 39); *(uint*)(poolInfo + 20) = d.QueueFamily;
        ulong pool = 0;
        int rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)RequireProc(d, "vkCreateCommandPool"))(d.Native, (void*)poolInfo, null, &pool);
        if (rc != 0) return rc;
        data.Pool = pool;
        nint allocate = Header(c, 32, 40); *(ulong*)(allocate + 16) = pool; *(uint*)(allocate + 28) = 2;
        nint* commands = stackalloc nint[2];
        rc = ((delegate* unmanaged<nint, void*, nint*, int>)RequireProc(d, "vkAllocateCommandBuffers"))(d.Native, (void*)allocate, commands);
        if (rc != 0) return rc;
        data.ReleaseCopy = commands[0]; data.AcquireCopy = commands[1];
        nint begin = Header(c, 32, 42);
        nint region = c.Allocate(56, 8);
        *(uint*)(region + 8) = metadata.PixelStride; *(uint*)(region + 16) = 1; *(uint*)(region + 28) = 1;
        *(uint*)(region + 44) = metadata.Width; *(uint*)(region + 48) = metadata.Height; *(uint*)(region + 52) = 1;
        var start = (delegate* unmanaged<nint, void*, int>)RequireProc(d, "vkBeginCommandBuffer");
        var end = (delegate* unmanaged<nint, int>)RequireProc(d, "vkEndCommandBuffer");
        rc = start(commands[0], (void*)begin); if (rc != 0) return rc;
        ImageBarrier(d, commands[0], image, 1, 6, 0x10000, 0x1000, 0x10000, 0x800);
        ((delegate* unmanaged<nint, ulong, uint, ulong, uint, void*, void>)RequireProc(d, "vkCmdCopyImageToBuffer"))
            (commands[0], image, 6, data.Buffer, 1, (void*)region);
        BufferBarrier(d, commands[0], data.Buffer, 0x1000, 0x4000, 0x1000, 0x2000);
        ImageBarrier(d, commands[0], image, 6, 1, 0x1000, 0x10000, 0x800, 0x10000);
        rc = end(commands[0]); if (rc != 0) return rc;
        rc = start(commands[1], (void*)begin); if (rc != 0) return rc;
        BufferBarrier(d, commands[1], data.Buffer, 0x4000, 0x1000, 0x4000, 0x800);
        ImageBarrier(d, commands[1], image, 0, 7, 1, 0x1000, 0, 0x1000);
        ((delegate* unmanaged<nint, ulong, ulong, uint, uint, void*, void>)RequireProc(d, "vkCmdCopyBufferToImage"))
            (commands[1], data.Buffer, image, 7, 1, (void*)region);
        ImageBarrier(d, commands[1], image, 7, 1, 0x1000, 0x10000, 0x1000, 0x10000);
        return end(commands[1]);
    }

    private void ImageBarrier(Handle d, nint cmd, ulong image, uint old, uint next, uint src, uint dst, uint sa, uint da)
    {
        byte* b = stackalloc byte[72]; new Span<byte>(b, 72).Clear();
        *(uint*)b = 45; *(uint*)(b + 16) = sa; *(uint*)(b + 20) = da;
        *(uint*)(b + 24) = old; *(uint*)(b + 28) = next;
        *(uint*)(b + 32) = *(uint*)(b + 36) = uint.MaxValue; *(ulong*)(b + 40) = image;
        *(uint*)(b + 48) = *(uint*)(b + 56) = *(uint*)(b + 64) = 1;
        ((delegate* unmanaged<nint, uint, uint, uint, uint, void*, uint, void*, uint, void*, void>)RequireProc(d, "vkCmdPipelineBarrier"))
            (cmd, src, dst, 0, 0, null, 0, null, 1, b);
    }
    private void BufferBarrier(Handle d, nint cmd, ulong buffer, uint src, uint dst, uint sa, uint da)
    {
        byte* b = stackalloc byte[56]; new Span<byte>(b, 56).Clear();
        *(uint*)b = 44; *(uint*)(b + 16) = sa; *(uint*)(b + 20) = da;
        *(uint*)(b + 24) = *(uint*)(b + 28) = uint.MaxValue; *(ulong*)(b + 32) = buffer; *(ulong*)(b + 48) = ulong.MaxValue;
        ((delegate* unmanaged<nint, uint, uint, uint, uint, void*, uint, void*, uint, void*, void>)RequireProc(d, "vkCmdPipelineBarrier"))
            (cmd, src, dst, 0, 0, null, 1, b, 0, null);
    }

    private int NativeSubmit(Handle d, nint queue, nint command, ulong[] waits, ulong signal, ulong fence)
    {
        uint* stages = stackalloc uint[waits.Length];
        for (int i = 0; i < waits.Length; i++) stages[i] = 0x10000;
        byte* submit = stackalloc byte[72]; new Span<byte>(submit, 72).Clear();
        *(uint*)submit = 4; *(uint*)(submit + 16) = (uint)waits.Length;
        *(nint*)(submit + 32) = (nint)stages;
        *(uint*)(submit + 40) = command == 0 ? 0u : 1u; *(nint*)(submit + 48) = (nint)(&command);
        *(uint*)(submit + 56) = signal == 0 ? 0u : 1u; *(nint*)(submit + 64) = (nint)(&signal);
        fixed (ulong* sems = waits)
        {
            *(nint*)(submit + 24) = (nint)sems;
            lock (d.QueueLocks.GetOrAdd(queue, _ => new object()))
                return ((delegate* unmanaged<nint, uint, void*, ulong, int>)RequireProc(d, "vkQueueSubmit"))(queue, 1, submit, fence);
        }
    }

    private ulong AcquireNativeImage(CallContext c, ReadOnlySpan<ulong> a, out PendingWait? pending)
    {
        pending = null;
        Handle d = c.Device!;
        if (!d.NativeBuffers) return Result(-7);
        var h = c.Pin(a[1], "VkImage", d);
        if (h.Data is not NativeImage image) return Result(InvalidExternalHandle);
        ulong sem = a[3] == 0 ? 0 : (ulong)c.Pin(a[3], "VkSemaphore", d).Native;
        ulong fence = a[4] == 0 ? 0 : (ulong)c.Pin(a[4], "VkFence", d).Native;
        VirtualGpuFence? external = null;
        int fd = unchecked((int)a[2]);
        if (fd != -1)
        {
            var file = c.Task.Process.Syscalls.PinFD(fd, c.Task);
            if (file == null) return Result(InvalidExternalHandle);
            try
            {
                external = VirtualGpuSyncFile.GetFence(file);
                if (!c.Task.Process.Syscalls.TryFreeMatchingFD(fd, file, c.Task) || external == null || external.Failed) return Result(InvalidExternalHandle);
            }
            finally { file.Close(); }
        }
        lock (image)
        {
            if (image.RetirementUncertain || image.Acquiring || image.Epoch != null && !image.Releasing) return Result(InitializationFailed);
            image.Acquiring = true;
        }
        var scheduler = c.Task.CommonKernel;
        int Work(CancellationToken cancel)
        {
            SharedGpuEpochs.WriteEpoch? epoch = null;
            try
            {
                // Preserve the common backing's bounded dependency and
                // consumer-retirement waits. No owner/queue gate is held.
                long deadline = Environment.TickCount64 + 10_000;
                while (external is { Signaled: false } || image.Releasing)
                {
                    if (external?.Failed == true) return InvalidExternalHandle;
                    if (Environment.TickCount64 >= deadline || cancel.WaitHandle.WaitOne(2)) return InitializationFailed;
                }
                if (external?.Failed == true) return InvalidExternalHandle;
                if (image.RetirementUncertain || cancel.IsCancellationRequested) return InitializationFailed;
                epoch = image.Lease.ReserveWrite(scheduler);
                if (epoch == null) return InitializationFailed;
                deadline = Environment.TickCount64 + 10_000;
                while (!epoch.Ready.Signaled)
                    if (Environment.TickCount64 >= deadline || cancel.WaitHandle.WaitOne(2)) return InitializationFailed;
                if (cancel.IsCancellationRequested || !epoch.TryBegin()) return InitializationFailed;
                nint command = !image.EverPublished && epoch.PriorPublished != 0 ? image.AcquireCopy : 0;
                int rc = NativeSubmit(d, d.FirstQueue, command, [], sem, fence);
                if (rc != 0) return rc;
                lock (image) { image.Epoch = epoch; epoch = null; }
                return 0;
            }
            finally { epoch?.Dispose(); lock (image) image.Acquiring = false; }
        }
        pending = StartWait(c, Work);
        return 0;
    }

    private ulong ReleaseNativeImage(CallContext c, ReadOnlySpan<ulong> a)
    {
        Handle d = c.Device!;
        var h = c.Pin(a[3], "VkImage", d);
        if (h.Data is not NativeImage image) return Result(InvalidExternalHandle);
        uint count = checked((uint)a[1]); if (count > 4096) throw new OutOfMemoryException();
        var waits = new ulong[count];
        for (uint i = 0; i < count; i++) waits[i] = (ulong)c.Pin(Read64(c.Task, checked(a[2] + i * 8ul)), "VkSemaphore", d).Native;
        SharedGpuEpochs.WriteEpoch epoch;
        lock (image)
        {
            if (image.Epoch == null || image.Releasing || image.RetirementUncertain) return Result(InitializationFailed);
            epoch = image.Epoch; image.Releasing = true;
        }
        ulong fence = 0; bool submitted = false;
        Action? hold = null;
        var completion = new GpuSubmissionCompletion(c.Task.CommonKernel, epoch);
        int fd = VirtualGpuSyncFile.CreateFenceFd(c.Task, completion.Fence);
        if (fd < 0) { lock (image) image.Releasing = false; return Result(-1); }
        try
        {
            nint ci = Header(c, 24, 8);
            int rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)RequireProc(d, "vkCreateFence"))(d.Native, (void*)ci, null, &fence);
            if (rc != 0) return Result(rc);
            // Pin native objects before submission; the release worker owns
            // these references independently of guest FD lifetime.
            hold = Hold(c);
            rc = NativeSubmit(d, c.Root!.Native, image.ReleaseCopy, waits, 0, fence);
            if (rc != 0) return Result(rc);
            ulong nativeFence = fence; fence = 0; submitted = true;
            bool advertised = false;
            try { completion.Advertise(); advertised = true; }
            catch (Exception ex) { _logger.LogError(ex, "Vulkan native buffer publication ownership failure"); }
            void RetireRelease()
            {
                int result = InitializationFailed;
                bool retired = false;
                try
                {
                    ulong f = nativeFence;
                    result = ((delegate* unmanaged<nint, uint, ulong*, uint, ulong, int>)RequireProc(d, "vkWaitForFences"))
                        (d.Native, 1, &f, 1, ulong.MaxValue);
                    // A completed fence or verified device loss proves native
                    // retirement. Other wait errors do not permit unmapping.
                    retired = result is 0 or -4;
                    if (retired)
                        ((delegate* unmanaged<nint, ulong, void*, void>)RequireProc(d, "vkDestroyFence"))(d.Native, f, null);
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Vulkan native buffer release wait failed"); }
                try
                {
                    bool success = advertised && result == 0 && retired;
                    completion.Complete(success, retired);
                    if (success) image.EverPublished = true;
                }
                catch (Exception ex) { _logger.LogError(ex, "Vulkan native buffer publication failed"); }
                finally
                {
                    lock (image)
                    {
                        if (retired) image.Epoch = null;
                        else
                        {
                            image.RetirementUncertain = true;
                            image.UnretiredFence = nativeFence;
                        }
                        image.Releasing = false;
                    }
                    if (!retired)
                        _logger.LogWarning("Vulkan native buffer copy not proven retired; retaining backing until device idle");
                    hold!();
                }
            }
            try
            {
                _ = Task.Factory.StartNew(RetireRelease, CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            catch { RetireRelease(); }
            Write32(c.Task, a[4], (uint)fd); fd = -1;
            return 0;
        }
        finally
        {
            if (fence != 0)
            {
                ((delegate* unmanaged<nint, ulong, void*, void>)RequireProc(d, "vkDestroyFence"))(d.Native, fence, null);
                lock (image) image.Releasing = false;
            }
            if (!submitted)
            {
                lock (image) image.Releasing = false;
                hold?.Invoke();
            }
            if (fd >= 0) c.Task.Process.Syscalls.TryFreeFD(fd, c.Task);
        }
    }

    private ulong DestroyNativeImage(CallContext c, ReadOnlySpan<ulong> a)
    {
        var h = c.Pin(a[1], "VkImage", c.Device);
        var image = (NativeImage)h.Data!;
        if (image.RetirementUncertain) return Result(InitializationFailed);
        c.PrepareRetirement();
        DestroyNativeResources(c.Device!, h.Native, image);
        Retire(h);
        return 0;
    }

    private void DestroyNativeResources(Handle d, nint image, NativeImage data)
    {
        void Destroy(string name, ulong handle)
        {
            if (handle != 0) ((delegate* unmanaged<nint, ulong, void*, void>)RequireProc(d, name))(d.Native, handle, null);
        }
        // Uncertain release fences reach this path only after CleanupSession
        // has proved device idle (or device lost), not via explicit destroy.
        Destroy("vkDestroyFence", data.UnretiredFence);
        Destroy("vkDestroyCommandPool", data.Pool);
        Destroy("vkDestroyImage", (ulong)image);
        Destroy("vkFreeMemory", data.ImageMemory);
        Destroy("vkDestroyBuffer", data.Buffer);
        Destroy("vkFreeMemory", data.ImportedMemory);
        data.Epoch?.Dispose(); data.Lease.Dispose();
    }
}
#endif
