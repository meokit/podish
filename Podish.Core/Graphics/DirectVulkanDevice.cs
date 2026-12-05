#if PODISH_NATIVE_VULKAN
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;

namespace Podish.Core.Graphics;

/// <summary>Restricted Direct Vulkan token and Android HAL bridge; not a conformant full ICD.</summary>
internal sealed unsafe partial class DirectVulkanDevice : IDisposable
{
    internal const string LibraryEnvironment = "PODISH_KOSMICKRISP_LIBRARY";
    internal const string Name = DirectVulkanAbi.Device;
    internal const string GuestPath = "/run/podish-vulkan-direct";
    private const int Success = 0, Incomplete = 5, InitializationFailed = -3,
        LayerNotPresent = -6, ExtensionNotPresent = -7, FeatureNotPresent = -8, IncompatibleDriver = -9;
    private const uint Version10 = 1u << 22, Version12 = Version10 | (2u << 12), Version13 = Version10 | (3u << 12);
    private const int MaxPhysicalDevices = 64, MaxQueueFamilies = 256, MaxInstances = 32, MaxDevices = 8, MaxBuffers = 64;

    private readonly nint _library;
    private readonly ILogger _logger;
    private readonly DirectVulkanShaderValidator? _shaderValidator;
    private readonly delegate* unmanaged<nint, byte*, nint> _getProc;
    private readonly delegate* unmanaged<void*, void*, nint*, int> _create;
    // The synchronous syscall owner normally serializes device calls, but
    // VFS release/teardown and SMP callers must share the same lifetime gate.
    // No native function may run after the library is unloaded.
    private readonly Lock _gate = new();
    private bool _hostSingletonGroups;
    private uint _hostInstanceVersion, _hostMinimumPhysicalVersion, _nativeSessionApi;
    private readonly HashSet<Session> _sessions = [];
    private uint _nextToken = 1;
    private int _liveInstances;
    private bool _disposed, _retainLibrary;
    private readonly HashSet<Session> _deferredCloseSessions = new(MaxInstances);

    internal DirectVulkanDevice(string path, ILogger logger, bool nativeBufferBackingAvailable = false)
    {
        _logger = logger;
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsIOS()) ||
            RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new PlatformNotSupportedException("Direct Vulkan requires KosmicKrisp on an Apple ARM64 host.");
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("PODISH_KOSMICKRISP_LIBRARY must be an absolute host path.", nameof(path));
        _nativeBuffersRequested = nativeBufferBackingAvailable && OperatingSystem.IsMacOS() &&
            Environment.GetEnvironmentVariable("PODISH_DIRECT_VULKAN_NATIVE_BUFFER") == "1";
        _library = NativeLibrary.Load(path);
        try
        {
            // Bind directly to the packaged ICD, never the system Vulkan loader.
            _getProc = (delegate* unmanaged<nint, byte*, nint>)NativeLibrary.GetExport(_library, "vk_icdGetInstanceProcAddr");
            _create = (delegate* unmanaged<void*, void*, nint*, int>)Proc(0, "vkCreateInstance\0"u8);
            if (_create == null) throw new EntryPointNotFoundException("Host Vulkan vkCreateInstance");
            ValidateKosmicKrisp();
            logger.LogInformation("Initialized KosmicKrisp direct Vulkan driver (native negotiated API {Major}.{Minor})",
                _nativeSessionApi >> 22, (_nativeSessionApi >> 12) & 0x3ff);
            _shaderValidator = DirectVulkanShaderValidator.TryLoad(
                Environment.GetEnvironmentVariable(DirectVulkanShaderValidator.LibraryEnvironment), logger);
        }
        catch
        {
            NativeLibrary.Free(_library);
            throw;
        }
    }

    // Driver identity is queried once, before exposing any guest device. A name,
    // filename or an ICD resolver alone does not identify the native backend.
    // The driver chosen by the administrator is trusted, not guest code.
    private void ValidateKosmicKrisp()
    {
        var version = (delegate* unmanaged<uint*, int>)Proc(0, "vkEnumerateInstanceVersion\0"u8);
        uint hostVersion = Version10;
        if (version == null || version(&hostVersion) != Success || hostVersion < Version12)
            throw new InvalidOperationException("KosmicKrisp must provide the Vulkan 1.2 identity query.");
        _hostInstanceVersion = hostVersion;
        // Trusted host-only diagnostic cap; never raise the native API or
        // fabricate extension support. Useful for exercising actual KHR
        // negotiation on a newer KosmicKrisp ICD.
        uint ceiling = Environment.GetEnvironmentVariable("PODISH_KOSMICKRISP_API_CEILING") switch
        {
            null or "" or "1.3" => Version13,
            "1.2" => Version12,
            "1.1" => Version11,
            _ => throw new ArgumentException("PODISH_KOSMICKRISP_API_CEILING must be 1.1, 1.2 or 1.3.")
        };
        _nativeSessionApi = Math.Min(hostVersion, ceiling);
        _hostMinimumPhysicalVersion = uint.MaxValue;
        const uint kosmicKrispDriverId = 28; // VK_DRIVER_ID_MESA_KOSMICKRISP, pinned Vulkan-Headers
        var application = new ApplicationInfo { SType = 0, ApiVersion = _nativeSessionApi };
        var info = new InstanceInfo { SType = 1, Application = &application };
        nint instance = 0;
        if (_create(&info, null, &instance) != Success || instance == 0)
            throw new InvalidOperationException("Could not initialize the KosmicKrisp Vulkan 1.2 identity probe.");
        var destroy = (delegate* unmanaged<nint, void*, void>)Proc(instance, "vkDestroyInstance\0"u8);
        if (destroy == null) throw new EntryPointNotFoundException("KosmicKrisp vkDestroyInstance");
        try
        {
            var enumerate = (delegate* unmanaged<nint, uint*, nint*, int>)Proc(instance, "vkEnumeratePhysicalDevices\0"u8);
            var properties = (delegate* unmanaged<nint, void*, void>)Proc(instance, "vkGetPhysicalDeviceProperties2\0"u8);
            if (enumerate == null || properties == null)
                throw new EntryPointNotFoundException("KosmicKrisp physical device identity queries");
            uint count = 0;
            if (enumerate(instance, &count, null) != Success || count is 0 or > MaxPhysicalDevices)
                throw new InvalidOperationException("KosmicKrisp reported no usable physical devices.");
            Span<nint> physical = stackalloc nint[(int)count];
            fixed (nint* devices = physical)
                if (enumerate(instance, &count, devices) != Success || count != physical.Length)
                    throw new InvalidOperationException("KosmicKrisp physical device enumeration failed.");

            _hostExternalCapabilities = NativeExternalCapabilities(instance);
            _hostSingletonGroups = QuerySingletonGroups(instance, Proc(instance, "vkEnumeratePhysicalDeviceGroups\0"u8), physical, out _);
            // LP64 VkPhysicalDeviceProperties2 and VkPhysicalDeviceDriverProperties
            // sizes are 840 and 536 respectively (checked against pinned headers).
            Span<byte> props = stackalloc byte[840];
            Span<byte> driver = stackalloc byte[536];
            foreach (nint device in physical)
            {
                if (_hostExternalCapabilities != GuestExtension.None && !NativeExternalIdentity(instance, device))
                    _hostExternalCapabilities = GuestExtension.None;
                InitHeader(props, 1000059001);
                InitHeader(driver, 1000196000);
                fixed (byte* p = props, d = driver)
                {
                    PutPointer(props, 8, d);
                    properties(device, p);
                }
                _hostMinimumPhysicalVersion = Math.Min(_hostMinimumPhysicalVersion, U32(props, 16));
                if (U32(driver, 16) != kosmicKrispDriverId)
                    throw new InvalidOperationException("Unsupported native Vulkan driver: only KosmicKrisp is supported.");
                _hostAnyMaintenance1 |= QueryNativeMaintenance1(instance, application.ApiVersion, device, U32(props, 16)) != NativeMaintenance1Path.None;
                _hostAnySync2 |= QueryNativeSync2(instance, application.ApiVersion, device, U32(props, 16)) != NativeSync2Path.None;
                _hostAnyTimeline |= QueryNativeTimeline(instance, application.ApiVersion, device, U32(props, 16)).Path != NativeTimelinePath.None;
            }
        }
        finally { destroy(instance, null); }
    }

    internal void Mount(SyscallManager syscalls)
    {
        using var tmpfs = new MountFile(syscalls.CreateDetachedTmpfsMount(Name));
        void AddResource(string soname)
        {
            using var stream = typeof(DirectVulkanDevice).Assembly.GetManifestResourceStream("Podish.Graphics." + soname)
                ?? throw new InvalidOperationException("Generated Vulkan guest resource is missing.");
            using var image = new MemoryStream();
            stream.CopyTo(image);
            syscalls.WriteFileInDetachedMount(tmpfs.Mount!, soname, image.ToArray());
        }
        AddResource(DirectVulkanAbi.Soname);
        if (_halEnabled) AddResource(DirectVulkanAbi.HalSoname);
        syscalls.BindMountSubtree(tmpfs.Mount!, "", GuestPath, readOnly: true);
        syscalls.RegisterVirtualCharacterDevice(Name, sb => new DeviceInode(sb, this));
    }

    private sealed class DeviceInode : Inode, IAsyncIoctl
    {
        private readonly DirectVulkanDevice _device;

        internal DeviceInode(SuperBlock sb, DirectVulkanDevice device)
        {
            _device = device;
            SuperBlock = sb;
            Type = InodeType.CharDev;
            Ino = 0x5056;
            Mode = 0x1b6;
            Rdev = 0xf002; // Distinct from GLES (240:0) and shared GPU (240:3).
            SetInitialLinkCount(1, "Vulkan discovery bridge");
        }

        public override void Open(LinuxFile file)
        {
            base.Open(file);
            var session = new Session();
            file.PrivateData = session;
            _device.Open(session);
        }

        public override void Release(LinuxFile file)
        {
            if (file.PrivateData is Session session)
                _device.Close(session);
            base.Release(file);
        }

        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong address) =>
            DirectVulkanAbi.RequestWords(request) != 0 && file.PrivateData is Session session
                ? _device.Invoke(session, file, task, request, address)
                : -(int)Errno.ENOTTY;

        ValueTask<int> IAsyncIoctl.IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong address) =>
            DirectVulkanAbi.RequestWords(request) != 0 && file.PrivateData is Session session
                ? _device.InvokeIoctlAsync(session, file, task, request, address)
                : ValueTask.FromResult(-(int)Errno.ENOTTY);
    }

    private sealed partial class Session
    {
        internal Process? Owner;
        internal SessionMode Mode;
        internal GuestArena? Arena;
        internal ulong HalDeviceAddress;
        internal readonly Dictionary<ulong, GuestWrapper> Wrappers = [];
        internal readonly Dictionary<ulong, ulong> WrapperAddresses = [];
        internal ulong Token;
        internal nint Instance;
        internal nint Destroy, Enumerate, Properties, Features, Memory, Queues, FormatProperties, ImageFormatProperties;
        internal nint[]? PhysicalDevices;
        internal Dictionary<nint, ulong>? NativeBufferCapabilities;
        internal ulong[]? PhysicalTokens;
        internal nint CreateDevice, GetDeviceProc, Properties2;
        internal uint NativeApi;
        // Future core promotion must explicitly update this negotiated
        // guest API after the mandatory coverage matrix is satisfied.
        internal readonly uint GuestApi = Version10;
        internal GuestExtension InstanceExtensions;
        internal readonly Dictionary<ulong, Device> Devices = [];
    }

    private sealed partial class Device(nint handle, nint destroy)
    {
        internal readonly nint Handle = handle;
        internal readonly nint Destroy = destroy;
        internal nint CreateBuffer, DestroyBuffer, BufferRequirements;
        internal GuestExtension Extensions;
        internal nint BindBuffer2, BindImage2;
        internal bool BindStateUnknown;
        internal readonly Dictionary<ulong, Buffer> Buffers = [];
    }

    private bool CloseDevice(Device device)
    {
        CancelNativeAcquires(device);
        CancelTimelineWaits(device, InitializationFailed);
        CancelDeferredWaits(device, InitializationFailed);
        if (device.ExtensionQueueBusy || device.DeferredUnknown) return false;
        StopRetirementTimer(device);
        // A wait failure other than DEVICE_LOST does not prove completion.
        // Never destroy a command pool or free memory that may still be in use.
        if (device.Pending)
        {
            WaitDevice(device);
            if (device.Pending) return false;
        }
        // All successful submissions complete before leaving the lifetime gate.
        // Command pools own the native command buffers: destroy before resources.
        CloseCommandPools(device);
        CloseSyncObjects(device);
        CloseDescriptorPools(device);
        CloseDescriptorTemplates(device);
        CloseGraphics(device);
        CloseDescriptorLayouts(device);
        CloseImages(device);
        foreach (var buffer in device.Buffers.Values)
            ((delegate* unmanaged<nint, ulong, void*, void>)device.DestroyBuffer)(device.Handle, buffer.Handle, null);
        device.Buffers.Clear();
        CloseMemories(device);
        ((delegate* unmanaged<nint, void*, void>)device.Destroy)(device.Handle, null);
        return true;
    }

    private void Open(Session session)
    {
        lock (_gate)
        {
            if (!_disposed) _sessions.Add(session);
        }
    }

    private void Close(Session session)
    {
        lock (_gate) CloseLocked(session);
    }

    private void CloseLocked(Session session)
    {
        if (!_sessions.Remove(session) || session.Instance == 0) return;
        Span<ulong> deviceTokens = stackalloc ulong[MaxDevices];
        int count = 0;
        foreach (ulong token in session.Devices.Keys) deviceTokens[count++] = token;
        foreach (ulong token in deviceTokens[..count])
        {
            var device = session.Devices[token];
            device.DeferredClosing = true;
            CancelNativeAcquires(device);
            CancelTimelineWaits(device, InitializationFailed);
            CancelDeferredWaits(device, InitializationFailed);
            CancelUnsubmitted(device);
            // Query the native fence at owner close. If it has already
            // completed, retire synchronously without any native wait.
            if (device.ExtensionQueueBusy && !device.DeferredUnknown) PumpDeferred(device);
            if (device.ExtensionQueueBusy && !device.DeferredUnknown)
            {
                // No future dependency was forwarded. Poll actual native
                // retirement without waiting while holding the owner gate.
                // Unrelated mappings may now coexist with pending buffer
                // work. Detach guest VMAs on the closing thread; the timer
                // must only touch native-owned resources during teardown.
                foreach (var allocation in device.Allocations.Values)
                {
                    // ReleaseMap clears the association before touching
                    // native/VMA state. A failed guest VMA detach cannot
                    // strand or hand its mapping to the retirement thread.
                    try { ReleaseMap(device, allocation); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Direct Vulkan closing unrelated staging mapping"); }
                }
                device.DeferredCloseSession = session;
                device.DeferredCloseToken = token;
                _deferredCloseSessions.Add(session);
                // PumpDeferred has just observed the actual native fence
                // as VK_NOT_READY under this same lifetime gate.
                _logger.LogInformation("Direct Vulkan owner closed with native fence NOT_READY; retirement deferred (device {DeviceToken})", token);
                ScheduleRetirement(device);
                continue;
            }
            if (CloseDevice(device)) session.Devices.Remove(token);
            else Quarantine(device);
        }
        if (session.Devices.Count == 0) CloseInstance(session);
    }

    private void Quarantine(Device device)
    {
        _retainLibrary = true;
        foreach (var allocation in device.Allocations.Values) allocation.Map?.Release();
    }

    private void CloseInstance(Session session)
    {
        if (session.Destroy != 0)
            ((delegate* unmanaged<nint, void*, void>)session.Destroy)(session.Instance, null);
        session.Instance = 0;
        _liveInstances--;
    }

    private void FinishDeferredClose(Session session, ulong token, Device device)
    {
        if (CloseDevice(device))
        {
            session.Devices.Remove(token);
            _logger.LogInformation("Direct Vulkan deferred native device retired and destroyed (device {DeviceToken})", token);
        }
        else Quarantine(device);
        if (session.Devices.Values.Any(d => d.DeferredCloseSession != null)) return;
        _deferredCloseSessions.Remove(session);
        if (session.Devices.Count == 0) CloseInstance(session);
        if (_disposed && !_retainLibrary && _deferredCloseSessions.Count == 0)
            NativeLibrary.Free(_library);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var session in _sessions.ToArray()) CloseLocked(session);
            CloseHalArenas();
            _shaderValidator?.Dispose();
            if (!_retainLibrary && _deferredCloseSessions.Count == 0) NativeLibrary.Free(_library);
        }
    }

    private static void Read(FiberTask task, ulong address, Span<byte> bytes)
    {
        if (address == 0 || address > ulong.MaxValue - (ulong)bytes.Length ||
            !task.CPU.CopyFromUser(address, bytes))
            throw new GuestTransferException(Errno.EFAULT);
    }

    private static void Write(FiberTask task, ulong address, ReadOnlySpan<byte> bytes)
    {
        if (address == 0 || address > ulong.MaxValue - (ulong)bytes.Length ||
            !task.CPU.CopyToUser(address, bytes))
            throw new GuestTransferException(Errno.EFAULT);
    }

    private static uint ReadCount(FiberTask task, ulong address)
    {
        Span<byte> bytes = stackalloc byte[4];
        Read(task, address, bytes);
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    private static void WriteCount(FiberTask task, ulong address, uint count)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, count);
        Write(task, address, bytes);
    }

    private int Invoke(Session session, LinuxFile file, FiberTask task, uint request, ulong address)
    {
        lock (_gate) return InvokeLocked(session, file, task, request, address, false, out _);
    }

    private ValueTask<int> InvokeIoctlAsync(Session session, LinuxFile file, FiberTask task, uint request, ulong address)
    {
        IPendingVulkanIoctl? pending;
        int result;
        lock (_gate) result = InvokeLocked(session, file, task, request, address, true, out pending);
        return pending == null ? ValueTask.FromResult(result) : pending.FinishAsync(task, address);
    }

    private int InvokeLocked(Session session, LinuxFile file, FiberTask task, uint request, ulong address,
        bool allowPending, out IPendingVulkanIoctl? pending)
    {
        pending = null;
        if (_disposed || !_sessions.Contains(session)) return -(int)Errno.ENODEV;
        if (!task.CPU.IsAArch64) return -(int)Errno.ENOTTY;
        session.Owner ??= task.Process;
        if (!ReferenceEquals(session.Owner, task.Process)) return -(int)Errno.EPERM;
        bool hal = request is DirectVulkanAbi.HalRequest or DirectVulkanAbi.HalExtendedRequest or DirectVulkanAbi.HalLongRequest;
        if (hal && !_halEnabled) return -(int)Errno.ENOTTY;
        int words = DirectVulkanAbi.RequestWords(request);
        if (words == 0) return -(int)Errno.ENOTTY;
        Span<ulong> frame = stackalloc ulong[words];
        try
        {
            Read(task, address, MemoryMarshal.AsBytes(frame));
            if (words != DirectVulkanAbi.ExpectedFrameWords(frame[0]))
                return -(int)Errno.EINVAL;
            if (frame[7] > int.MaxValue) return -(int)Errno.EINVAL;
            if (hal && !ReferenceEquals(task.Process.Syscalls.GetFD((int)frame[7], task), file))
                return -(int)Errno.EBADF;
            if (!hal)
            {
                if (session.Mode is not (SessionMode.None or SessionMode.Token)) return -(int)Errno.ENOTTY;
                session.Mode = SessionMode.Token;
            }
            int result;
            try
            {
                if (hal) result = DispatchHal(session, task, frame, allowPending, out pending);
                else if (TryPrepareDeferredWait(session, task, frame, allowPending, out result, out pending)) { }
                else if (allowPending && frame[0] == (ulong)DirectVulkanOperation.WaitSemaphores &&
                    session.Devices.TryGetValue(frame[1], out var device))
                {
                    result = Track(device, PrepareTimelineWait(session, frame[1], device, task, frame, true, out var wait));
                    pending = wait;
                }
                else result = Dispatch(session, task, frame);
            }
            catch (OutOfMemoryException)
            {
                result = hal && frame[0] == DirectVulkanAbi.HalOpen ? -(int)Errno.ENOMEM : OutOfHostMemory;
            }
            if (pending != null) return 0; // No reply is written until the scheduler resumes this exact request.
            frame[0] = unchecked((ulong)(long)result);
            Write(task, address, MemoryMarshal.AsBytes(frame[..1]));
            return 0;
        }
        catch (GuestTransferException ex)
        {
            return -(int)ex.Errno;
        }
    }

    private int Dispatch(Session s, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (f[0] == DirectVulkanAbi.ResolverCheck)
            return ResolvePromoted(s, f);
        switch ((DirectVulkanOperation)f[0])
        {
            case DirectVulkanOperation.CreateInstance: return Create(s, task, f[1], f[2], f[3], (uint)f[7]);
            case DirectVulkanOperation.DestroyInstance:
                if (s.Instance == 0 || f[1] != s.Token || f[2] != 0 || s.Devices.Count != 0) return InitializationFailed;
                CloseLocked(s);
                return Success;
            case DirectVulkanOperation.EnumeratePhysicalDeviceGroups:
                if (s.Instance == 0 || f[1] != s.Token || (s.InstanceExtensions & GuestExtension.DeviceGroupCreation) == 0)
                    return ExtensionNotPresent;
                return EnumerateGroups(s, task, f[2], f[3]);
            case DirectVulkanOperation.EnumeratePhysicalDevices:
                if (s.Instance == 0 || f[1] != s.Token) return InitializationFailed;
                return Enumerate(s, task, f[2], f[3]);
            case DirectVulkanOperation.EnumerateInstanceExtensionProperties:
                if (f[1] != 0) return LayerNotPresent;
                return EnumerateExtensions(task, AvailableInstanceExtensions, f[2], f[3]);
            case DirectVulkanOperation.EnumerateInstanceLayerProperties:
                WriteCount(task, f[1], 0);
                return Success;
            case DirectVulkanOperation.EnumerateInstanceVersion:
                WriteCount(task, f[1], Version10);
                return Success;
        }

        if (s.Devices.TryGetValue(f[1], out var device))
        {
            if (device.ExtensionQueueBusy && !AsyncDeviceOperationAllowed(f[0])) return FeatureNotPresent;
            if (device.BindStateUnknown && f[0] != (ulong)DirectVulkanOperation.DestroyDevice &&
                f[0] != (ulong)DirectVulkanOperation.DeviceWaitIdle) return DeviceLost;
            if (device.Pending && f[0] != (ulong)DirectVulkanOperation.DestroyDevice &&
                f[0] != (ulong)DirectVulkanOperation.DeviceWaitIdle &&
                f[0] != (ulong)DirectVulkanOperation.AcquireImageANDROID) return DeviceLost;
            if (DirectVulkanAbi.RequiredExtension(f[0]) != 0)
                return Track(device, DispatchPromotedDevice(s, device, task, f));
            switch ((DirectVulkanOperation)f[0])
            {
                case DirectVulkanOperation.DestroyDevice:
                    if (f[2] != 0 || device.ExtensionQueueBusy) return InitializationFailed;
                    if (!CloseDevice(device)) return DeviceLost;
                    s.Devices.Remove(f[1]);
                    return Success;
                case DirectVulkanOperation.GetSwapchainGrallocUsageANDROID:
                    return GrallocUsage(device, task, f, false);
                case DirectVulkanOperation.GetSwapchainGrallocUsage2ANDROID:
                    return GrallocUsage(device, task, f, true);
                case DirectVulkanOperation.AcquireImageANDROID:
                    return Track(device, AcquireNativeBuffer(device, task, f));
                case DirectVulkanOperation.CreateBuffer:
                    return device.Lost ? -4 : Track(device, CreateBuffer(s, device, task, f[2], f[3], f[4]));
                case DirectVulkanOperation.DestroyBuffer:
                    if (f[3] != 0) return InitializationFailed;
                    if (f[2] == 0) return Success;
                    if (PendingBuffer(device, f[2]) || ReferencedByGraphics(device, f[2]) || ReferencedByDescriptors(device, f[2]) || !device.Buffers.Remove(f[2], out var buffer)) return InitializationFailed;
                    InvalidateBufferCommands(device, f[2]);
                    ((delegate* unmanaged<nint, ulong, void*, void>)device.DestroyBuffer)(device.Handle, buffer.Handle, null);
                    return Success;
                case DirectVulkanOperation.GetBufferMemoryRequirements:
                    if (!device.Buffers.TryGetValue(f[2], out var resource)) return InitializationFailed;
                    var requirements = resource.Requirements;
                    Span<byte> wire = stackalloc byte[24];
                    wire.Clear();
                    BinaryPrimitives.WriteUInt64LittleEndian(wire, requirements.Size);
                    BinaryPrimitives.WriteUInt64LittleEndian(wire[8..], requirements.Alignment);
                    BinaryPrimitives.WriteUInt32LittleEndian(wire[16..], requirements.TypeBits);
                    Write(task, f[3], wire);
                    return Success;
                default:
                    return Track(device, (DirectVulkanOperation)f[0] is >= DirectVulkanOperation.CreateDescriptorSetLayout
                        and <= DirectVulkanOperation.UpdateDescriptorSets
                        ? DispatchDescriptors(s, device, task, f) : DispatchMemory(s, device, task, f));
            }
        }

        foreach (var candidate in s.Devices.Values)
        {
            if (candidate.QueueToken == f[1])
                return candidate.ExtensionQueueBusy && !AsyncQueueOperationAllowed(f[0]) ? FeatureNotPresent : candidate.BindStateUnknown ? DeviceLost : Track(candidate, DispatchQueue(s, candidate, task, f));
            if (candidate.Commands.TryGetValue(f[1], out var command))
                return candidate.ExtensionQueueBusy && !AsyncCommandOperationAllowed(f[0]) ? RejectDeferredCommand(command) : candidate.BindStateUnknown ? DeviceLost : Track(candidate, DispatchCommand(s, candidate, command, task, f));
        }

        // Resolve opaque tokens only within the session that owns them.
        if (s.Instance == 0 || s.PhysicalTokens == null) return InitializationFailed;
        int index = Array.IndexOf(s.PhysicalTokens, f[1]);
        if (index < 0) return InitializationFailed;
        var physical = s.PhysicalDevices![index];
        if (DirectVulkanAbi.RequiredExtension(f[0]) != 0)
            return DispatchPromotedPhysical(s, task, physical, f);
        switch ((DirectVulkanOperation)f[0])
        {
            case DirectVulkanOperation.GetPhysicalDeviceProperties: Query(task, s.Properties, physical, f[2], 824); return Success;
            case DirectVulkanOperation.GetPhysicalDeviceFeatures:
                Span<byte> features = stackalloc byte[220];
                GuestBaseFeatures(s, physical, features);
                Write(task, f[2], features);
                return Success;
            case DirectVulkanOperation.GetPhysicalDeviceFormatProperties:
                return FormatProperties(s, task, physical, (uint)f[2], f[3]);
            case DirectVulkanOperation.GetPhysicalDeviceImageFormatProperties:
                return QueryImageFormat(s, task, physical, f);
            case DirectVulkanOperation.GetPhysicalDeviceMemoryProperties: Query(task, s.Memory, physical, f[2], 520); return Success;
            case DirectVulkanOperation.GetPhysicalDeviceQueueFamilyProperties: return Queues(s, task, physical, f[2], f[3]);
            case DirectVulkanOperation.CreateDevice:
                return CreateLogicalDevice(s, task, physical, f[2], f[3], f[4]);
            case DirectVulkanOperation.GetPhysicalDeviceSparseImageFormatProperties:
                // Sparse binding/residency are never advertised by this
                // bridge; every format query has an empty property list.
                WriteCount(task, f[8], 0);
                return Success;
            case DirectVulkanOperation.EnumerateDeviceLayerProperties:
                // The bridge has no driver layers.
                WriteCount(task, f[2], 0);
                return Success;
            case DirectVulkanOperation.EnumerateDeviceExtensionProperties:
                if (f[2] != 0) return LayerNotPresent;
                return EnumerateExtensions(task, AvailableDeviceExtensions(s, physical), f[3], f[4]);
            default: return InitializationFailed;
        }
    }

    private ulong Token(uint fd)
    {
        if (_nextToken == 0) throw new GuestTransferException(Errno.E2BIG);
        return ((ulong)_nextToken++ << 32) | fd;
    }

    private nint Proc(nint instance, ReadOnlySpan<byte> name)
    {
        fixed (byte* pointer = name) return _getProc(instance, pointer);
    }

    private static nint DeviceProc(Session s, nint device, ReadOnlySpan<byte> name)
    {
        fixed (byte* pointer = name)
            return ((delegate* unmanaged<nint, byte*, nint>)s.GetDeviceProc)(device, pointer);
    }

    // Vulkan LP64 layouts, deliberately reconstructed rather than passing any
    // guest pointers (including pNext, strings or allocator callbacks) to the driver.
    [StructLayout(LayoutKind.Explicit, Size = 48)]
    private struct ApplicationInfo
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(44)] public uint ApiVersion;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct InstanceInfo
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(24)] public ApplicationInfo* Application;
    }

    private int Create(Session s, FiberTask task, ulong info, ulong allocator, ulong output, uint fd)
    {
        if (s.Instance != 0 || !_sessions.Contains(s) || allocator != 0 || _liveInstances >= MaxInstances) return InitializationFailed;
        Span<byte> bytes = stackalloc byte[64];
        Read(task, info, bytes);
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 1 ||
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]) != 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]) != 0)
            return InitializationFailed;
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[32..]) != 0) return LayerNotPresent;
        if (!TryExtensions(task, U32(bytes, 48), U64(bytes, 56), AvailableInstanceExtensions, out var enabled))
            return ExtensionNotPresent;
        if ((enabled & ExternalCapabilityMask) != 0 && (enabled & GuestExtension.Properties2) == 0) return ExtensionNotPresent;
        var app = BinaryPrimitives.ReadUInt64LittleEndian(bytes[24..]);
        if (app != 0)
        {
            Read(task, app, bytes[..48]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0 ||
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]) != 0)
                return InitializationFailed;
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes[44..]);
            if ((version & ~0xfffu) > Version10) return IncompatibleDriver;
        }

        // Ensure output is writable before creating the host object.
        Span<byte> emptyHandle = stackalloc byte[8];
        emptyHandle.Clear();
        Write(task, output, emptyHandle);
        ulong token = Token(fd);
        // Guest remains a restricted core 1.0 profile. The trusted native
        // session may use promoted core operations up to its actual API.
        var application = new ApplicationInfo { SType = 0, ApiVersion = _nativeSessionApi };
        var createInfo = new InstanceInfo { SType = 1, Application = &application };
        nint instance = 0;
        int rc = _create(&createInfo, null, &instance);
        if (rc != Success) return rc;
        if (instance == 0) return InitializationFailed;
        s.Instance = instance;
        _liveInstances++;
        // Destruction must remain available even on partial initialization.
        s.Destroy = Proc(instance, "vkDestroyInstance\0"u8);
        s.Enumerate = Proc(instance, "vkEnumeratePhysicalDevices\0"u8);
        s.Properties = Proc(instance, "vkGetPhysicalDeviceProperties\0"u8);
        s.Properties2 = Proc(instance, "vkGetPhysicalDeviceProperties2\0"u8);
        s.Features = Proc(instance, "vkGetPhysicalDeviceFeatures\0"u8);
        s.Memory = Proc(instance, "vkGetPhysicalDeviceMemoryProperties\0"u8);
        s.Queues = Proc(instance, "vkGetPhysicalDeviceQueueFamilyProperties\0"u8);
        s.FormatProperties = Proc(instance, "vkGetPhysicalDeviceFormatProperties\0"u8);
        s.ImageFormatProperties = Proc(instance, "vkGetPhysicalDeviceImageFormatProperties\0"u8);
        s.CreateDevice = Proc(instance, "vkCreateDevice\0"u8);
        s.GetDeviceProc = Proc(instance, "vkGetDeviceProcAddr\0"u8);
        if (s.Destroy == 0 || s.Enumerate == 0 || s.Properties == 0 || s.Properties2 == 0 || s.Features == 0 || s.Memory == 0 || s.Queues == 0 || s.CreateDevice == 0 || s.GetDeviceProc == 0)
        {
            CloseLocked(s);
            return InitializationFailed;
        }
        s.Token = token;
        s.InstanceExtensions = enabled;
        if ((enabled & GuestExtension.DeviceGroupCreation) != 0)
            s.EnumerateGroups = Proc(instance, "vkEnumeratePhysicalDeviceGroups\0"u8);
        s.NativeApi = application.ApiVersion;
        if ((enabled & ExternalCapabilityMask) != 0 && !InitializeExternalQueries(s))
        { CloseLocked(s); return InitializationFailed; }
        if ((enabled & GuestExtension.DeviceGroupCreation) != 0 && !EnsureSingletonGroups(s))
        {
            CloseLocked(s); return InitializationFailed;
        }
        try { WriteDispatchable(s, task, output, DirectVulkanDispatchKind.Instance, token); }
        catch { CloseLocked(s); throw; }
        return Success;
    }

    private int EnsurePhysicalDevices(Session s)
    {
        if (s.PhysicalDevices == null)
        {
            var enumerate = (delegate* unmanaged<nint, uint*, nint*, int>)s.Enumerate;
            uint count = 0;
            int rc = enumerate(s.Instance, &count, null);
            if (rc != Success) return rc;
            if (count > MaxPhysicalDevices) return InitializationFailed;
            var physical = new nint[count];
            fixed (nint* pointer = physical)
            {
                rc = enumerate(s.Instance, &count, pointer);
                if (rc != Success) return rc;
            }
            if (count > physical.Length) return InitializationFailed;
            Array.Resize(ref physical, (int)count);
            var tokens = new ulong[count];
            for (int i = 0; i < tokens.Length; i++) tokens[i] = Token((uint)s.Token);
            s.PhysicalTokens = tokens;
            s.PhysicalDevices = physical;
        }
        return Success;
    }

    private int Enumerate(Session s, FiberTask task, ulong countAddress, ulong output)
    {
        int result = EnsurePhysicalDevices(s);
        if (result != Success) return result;
        var available = (uint)s.PhysicalTokens!.Length;
        if (output == 0)
        {
            WriteCount(task, countAddress, available);
            return Success;
        }
        uint written = Math.Min(ReadCount(task, countAddress), available);
        if (written != 0)
        {
            if (s.Mode == SessionMode.HalInstance)
            {
                Span<ulong> wrappers = stackalloc ulong[(int)written];
                for (int i = 0; i < wrappers.Length; i++)
                    wrappers[i] = DispatchableOutput(s, task, DirectVulkanDispatchKind.PhysicalDevice, s.PhysicalTokens[i]);
                Write(task, output, MemoryMarshal.AsBytes(wrappers));
            }
            else Write(task, output, MemoryMarshal.AsBytes(s.PhysicalTokens.AsSpan(0, (int)written)));
        }
        WriteCount(task, countAddress, written);
        return written < available ? Incomplete : Success;
    }

    private static void Query(FiberTask task, nint proc, nint physical, ulong output, int size)
    {
        Span<byte> bytes = stackalloc byte[size];
        bytes.Clear();
        fixed (byte* pointer = bytes)
            ((delegate* unmanaged<nint, void*, void>)proc)(physical, pointer);
        if (size == 824)
        {
            Put32(bytes, 0, Version10);
            // Expose the smaller native/implemented bounds for the reviewed
            // LP64 limits. Alignment and native resource requirements stay
            // native. This is still not a conformant core feature/limit set.
            ClampProperty(bytes, 300, MaxImageSide); // maxImageDimension2D
            ClampProperty(bytes, 312, MaxImageArrayLayers); // maxImageArrayLayers
            ClampProperty(bytes, 328, MaxPushBytes);
            ClampProperty(bytes, 332, MaxAllocations);
            ClampProperty(bytes, 360, 1); // maxBoundDescriptorSets
            ClampProperty(bytes, 572, 1); // maxViewports
            ClampProperty(bytes, 576, MaxImageSide); // maxViewportDimensions[0]
            ClampProperty(bytes, 580, MaxImageSide); // maxViewportDimensions[1]
            ClampProperty(bytes, 660, MaxImageSide); // maxFramebufferWidth
            ClampProperty(bytes, 664, MaxImageSide); // maxFramebufferHeight
            ClampProperty(bytes, 668, 1); // maxFramebufferLayers
            ClampProperty(bytes, 688, 1); // maxColorAttachments
        }
        Write(task, output, bytes);
    }

    private static void ClampProperty(Span<byte> bytes, int offset, uint limit) =>
        Put32(bytes, offset, Math.Min(U32(bytes, offset), limit));

    private static int Queues(Session s, FiberTask task, nint physical, ulong countAddress, ulong output)
    {
        var query = (delegate* unmanaged<nint, uint*, void*, void>)s.Queues;
        uint count = 0;
        query(physical, &count, null);
        if (count > MaxQueueFamilies) return InitializationFailed;
        if (output != 0)
        {
            count = Math.Min(count, ReadCount(task, countAddress));
            Span<byte> bytes = stackalloc byte[(int)count * 24];
            bytes.Clear();
            uint capacity = count;
            if (count != 0)
            {
                fixed (byte* pointer = bytes) query(physical, &count, pointer);
                if (count > capacity) return InitializationFailed;
                // sparseBinding disabled: never advertise a sparse queue bit.
                for (int i = 0; i < count; i++)
                {
                    Put32(bytes, i * 24, U32(bytes, i * 24) & ~8u);
                    Put32(bytes, i * 24 + 4, Math.Min(U32(bytes, i * 24 + 4), 1u));
                }
                Write(task, output, bytes[..((int)count * 24)]);
            }
        }
        WriteCount(task, countAddress, count);
        return Success;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct QueueCreateInfo
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(20)] public uint Family;
        [FieldOffset(24)] public uint Count;
        [FieldOffset(32)] public float* Priorities;
    }

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct DeviceCreateInfo
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(8)] public void* Next;
        [FieldOffset(20)] public uint QueueCount;
        [FieldOffset(24)] public QueueCreateInfo* Queues;
        [FieldOffset(48)] public uint ExtensionCount;
        [FieldOffset(56)] public byte** Extensions;
        [FieldOffset(64)] public void* Features;
    }

    [StructLayout(LayoutKind.Explicit, Size = 56)]
    private struct BufferCreateInfo
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(24)] public ulong Size;
        [FieldOffset(32)] public uint Usage;
    }

    private static uint U32(ReadOnlySpan<byte> b, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(b[offset..]);
    private static ulong U64(ReadOnlySpan<byte> b, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(b[offset..]);

    private int CreateLogicalDevice(Session s, FiberTask task, nint physical, ulong info, ulong allocator, ulong output)
    {
        if (allocator != 0 || s.Devices.Count >= MaxDevices) return InitializationFailed;
        Span<byte> bytes = stackalloc byte[72];
        Read(task, info, bytes);
        if (U32(bytes, 0) != 3 || U32(bytes, 16) != 0 ||
            U32(bytes, 20) != 1)
            return InitializationFailed;
        if (U32(bytes, 32) != 0) return LayerNotPresent;
        uint extensionCount = U32(bytes, 48);
        if (!TryExtensions(task, extensionCount, U64(bytes, 56), AvailableDeviceExtensions(s, physical), out var enabled))
            return ExtensionNotPresent;
        if ((enabled & GuestExtension.RenderPass2) != 0 && !DirectVulkanCapabilityPolicy.RenderPass2Dependencies(enabled))
            return ExtensionNotPresent;
        if ((enabled & GuestExtension.DepthStencilResolve) != 0 && (enabled & GuestExtension.RenderPass2) == 0) return ExtensionNotPresent;
        if ((enabled & GuestExtension.DynamicRendering) != 0 && (enabled & GuestExtension.DepthStencilResolve) == 0) return ExtensionNotPresent;
        if ((enabled & GuestExtension.Storage16) != 0 && (enabled & GuestExtension.StorageBufferStorageClass) == 0)
            return ExtensionNotPresent;
        if ((enabled & GuestExtension.DedicatedAllocation) != 0 && (enabled & GuestExtension.Requirements2) == 0) return ExtensionNotPresent;
        var depthResolveCapability = (enabled & GuestExtension.DepthStencilResolve) != 0 ? NativeDepthResolve(s, physical) : default;
        var renderPass2Path = (enabled & GuestExtension.RenderPass2) != 0 ? NativeRenderPass2(s, physical) : NativeRenderPass2Path.None;
        var maintenance2Path = (enabled & GuestExtension.Maintenance2) != 0 ? NativeMaintenance2(s, physical) : NativeMaintenance2Path.None;
        var maintenance1Path = (enabled & GuestExtension.Maintenance1) != 0 ? NativeMaintenance1(s, physical) : NativeMaintenance1Path.None;
        ulong nativeBufferAlignment = (enabled & GuestExtension.NativeBuffer) != 0 ? NativeBufferCapability(s, physical) : 0;
        if (!ReadGuestFeatureRequest(s, task, physical, enabled, U64(bytes, 64), U64(bytes, 8), out bool sync2, out bool timeline, out bool multiview, out bool dynamicRendering, out bool explicitGroup, out bool robust, out bool storage16))
            return FeatureNotPresent;
        var dynamicPath = (enabled & GuestExtension.DynamicRendering) != 0 ? NativeDynamicRendering(s, physical) : NativeDynamicRenderingPath.None;
        if (dynamicRendering && dynamicPath == NativeDynamicRenderingPath.None) return FeatureNotPresent;
        NativeSync2Path sync2Path = sync2 ? NativeSync2(s, physical) : NativeSync2Path.None;
        if (sync2 && sync2Path == NativeSync2Path.None) return FeatureNotPresent;
        var multiviewCapability = (enabled & GuestExtension.Multiview) != 0 ? NativeMultiview(s, physical) : default;
        if (multiview && multiviewCapability.Path == NativeMultiviewPath.None) return FeatureNotPresent;
        var timelineCapability = timeline ? NativeTimeline(s, physical) : default;
        if (timeline && timelineCapability.Path == NativeTimelinePath.None) return FeatureNotPresent;
        ulong queueAddress = U64(bytes, 24);
        Read(task, queueAddress, bytes[..40]);
        if (U32(bytes, 0) != 2 || U64(bytes, 8) != 0 || U32(bytes, 16) != 0 || U32(bytes, 24) != 1)
            return InitializationFailed;
        uint family = U32(bytes, 20);
        float priority = BitConverter.UInt32BitsToSingle(ReadCount(task, U64(bytes, 32)));
        if (!float.IsFinite(priority) || priority < 0 || priority > 1) return InitializationFailed;

        // Only a known, existing queue family can reach the host driver.
        var query = (delegate* unmanaged<nint, uint*, void*, void>)s.Queues;
        uint count = 0;
        query(physical, &count, null);
        if (count > MaxQueueFamilies || family >= count) return InitializationFailed;
        Span<byte> queues = stackalloc byte[(int)count * 24];
        queues.Clear();
        uint capacity = count;
        fixed (byte* pointer = queues) query(physical, &count, pointer);
        if (count > capacity || family >= count || U32(queues, (int)family * 24 + 4) == 0)
            return InitializationFailed;

        bytes[..8].Clear();
        Write(task, output, bytes[..8]);
        ulong token = Token((uint)s.Token);
        var queue = new QueueCreateInfo { SType = 2, Family = family, Count = 1, Priorities = &priority };
        var ci = new DeviceCreateInfo { SType = 3, QueueCount = 1, Queues = &queue };
        nint handle = 0;
        int rc;
        Span<byte> nativeFeature = stackalloc byte[24], nativeTimeline = stackalloc byte[24], nativeMultiview = stackalloc byte[32], nativeDynamic = stackalloc byte[24], nativeGroup = stackalloc byte[32], nativeStorage16 = stackalloc byte[32], nativeDrawParameters = stackalloc byte[24];
        Span<byte> nativeBase = stackalloc byte[220];
        nativeBase.Clear(); Put32(nativeBase, 0, robust ? 1u : 0u);
        InitHeader(nativeFeature, (uint)DirectVulkanStruct.PhysicalDeviceSynchronization2Features);
        Put32(nativeFeature, 16, sync2 ? 1u : 0u);
        InitHeader(nativeTimeline, (uint)DirectVulkanStruct.PhysicalDeviceTimelineSemaphoreFeatures);
        Put32(nativeTimeline, 16, timeline ? 1u : 0u);
        InitHeader(nativeMultiview, (uint)DirectVulkanStruct.PhysicalDeviceMultiviewFeatures);
        Put32(nativeMultiview, 16, multiview ? 1u : 0u);
        InitHeader(nativeGroup, 1000070001); Put32(nativeGroup, 16, 1);
        bool drawParameters = (enabled & GuestExtension.ShaderDrawParameters) != 0;
        InitHeader(nativeDrawParameters, 1000063000); Put32(nativeDrawParameters, 16, drawParameters ? 1u : 0u);
        InitHeader(nativeStorage16, 1000083000); Put32(nativeStorage16, 16, storage16 ? 1u : 0u);
        InitHeader(nativeDynamic, 1000044003); Put32(nativeDynamic, 16, dynamicRendering ? 1u : 0u);
        fixed (byte* extension = ExternalMemoryHostName, syncExt = Synchronization2Name, timelineExt = TimelineSemaphoreName, maintenance1Ext = Maintenance1Name, maintenance2Ext = Maintenance2Name, multiviewExt = MultiviewName, renderPass2Ext = RenderPass2Name, depthResolveExt = DepthResolveName, dynamicExt = DynamicRenderingName,
            feature = nativeFeature, timelineFeature = nativeTimeline, multiviewFeature = nativeMultiview, dynamicFeature = nativeDynamic, group = nativeGroup, baseFeature = nativeBase, storageFeature = nativeStorage16, drawParametersFeature = nativeDrawParameters)
        {
            if (robust) ci.Features = baseFeature;
            byte** nativeExtensions = stackalloc byte*[9];
            if (dynamicPath == NativeDynamicRenderingPath.Khr) nativeExtensions[ci.ExtensionCount++] = dynamicExt;
            if (depthResolveCapability.Path == NativeDepthResolvePath.Khr) nativeExtensions[ci.ExtensionCount++] = depthResolveExt;
            if (renderPass2Path == NativeRenderPass2Path.Khr) nativeExtensions[ci.ExtensionCount++] = renderPass2Ext;
            if (multiviewCapability.Path == NativeMultiviewPath.Khr) nativeExtensions[ci.ExtensionCount++] = multiviewExt;
            if (maintenance2Path == NativeMaintenance2Path.Khr) nativeExtensions[ci.ExtensionCount++] = maintenance2Ext;
            if (maintenance1Path == NativeMaintenance1Path.Khr) nativeExtensions[ci.ExtensionCount++] = maintenance1Ext;
            if (nativeBufferAlignment != 0) nativeExtensions[ci.ExtensionCount++] = extension;
            if (sync2Path == NativeSync2Path.Khr) nativeExtensions[ci.ExtensionCount++] = syncExt;
            if (timelineCapability.Path == NativeTimelinePath.Khr) nativeExtensions[ci.ExtensionCount++] = timelineExt;
            if (ci.ExtensionCount != 0) ci.Extensions = nativeExtensions;
            if (sync2) ci.Next = feature;
            if (storage16) { PutPointer(nativeStorage16, 8, ci.Next); ci.Next = storageFeature; }
            if (drawParameters) { PutPointer(nativeDrawParameters, 8, ci.Next); ci.Next = drawParametersFeature; }
            if (timeline) { PutPointer(nativeTimeline, 8, ci.Next); ci.Next = timelineFeature; }
            if (explicitGroup)
            {
                PutPointer(nativeGroup, 24, &physical);
                PutPointer(nativeGroup, 8, ci.Next); ci.Next = group;
            }
            if (dynamicRendering) { PutPointer(nativeDynamic, 8, ci.Next); ci.Next = dynamicFeature; }
            if (multiview) { PutPointer(nativeMultiview, 8, ci.Next); ci.Next = multiviewFeature; }
            rc = ((delegate* unmanaged<nint, void*, void*, nint*, int>)s.CreateDevice)(physical, &ci, null, &handle);
        }
        if (rc != Success) return rc;
        if (handle == 0) return InitializationFailed;
        // The Vulkan loader/driver exports destruction even if a device-specific
        // symbol cannot be resolved.
        var destroy = DeviceProc(s, handle, "vkDestroyDevice\0"u8);
        if (destroy == 0) destroy = Proc(s.Instance, "vkDestroyDevice\0"u8);
        if (destroy == 0) return InitializationFailed;
        Device device;
        try { device = new Device(handle, destroy) { Extensions = enabled, RobustBufferAccess = robust, Storage16 = storage16,
            ShaderTarget = DirectVulkanCapabilityPolicy.ShaderEnvironment(s.GuestApi, s.NativeApi, _hostMinimumPhysicalVersion), DepthResolveCapability = depthResolveCapability, MultiviewCapability = multiview ? multiviewCapability : default }; }
        catch
        {
            ((delegate* unmanaged<nint, void*, void>)destroy)(handle, null);
            throw;
        }
        bool initialized;
        try
        {
            device.CreateBuffer = DeviceProc(s, handle, "vkCreateBuffer\0"u8);
            device.DestroyBuffer = DeviceProc(s, handle, "vkDestroyBuffer\0"u8);
            device.BufferRequirements = DeviceProc(s, handle, "vkGetBufferMemoryRequirements\0"u8);
            initialized = device.CreateBuffer != 0 && device.DestroyBuffer != 0 && device.BufferRequirements != 0 &&
                InitializeMemoryAndQueue(s, device, physical, family, U32(queues, (int)family * 24)) && InitializeDedicatedAllocation(s, device) &&
                InitializeCommands(s, device) && InitializeSync(s, device, U32(queues, (int)family * 24 + 8)) && InitializeImages(s, device, physical) && InitializeGraphics(s, device) && InitializeCache(s, device) && InitializeDescriptors(s, device) && InitializeVertex(s, device) && InitializeDynamic(s, device) && InitializeCompute(s, device) && InitializeIndirect(s, device) && InitializePush(s, device);
            if (initialized && device.ShaderTarget == ShaderTarget.Vulkan11)
                device.SubgroupBasic = NativeSubgroup(s, physical).BasicCompute;
            if (initialized && (enabled & GuestExtension.BindMemory2) != 0)
            {
                device.BindBuffer2 = DeviceProc(s, handle, "vkBindBufferMemory2\0"u8);
                device.BindImage2 = DeviceProc(s, handle, "vkBindImageMemory2\0"u8);
                initialized = device.BindBuffer2 != 0 && device.BindImage2 != 0;
            }
            if (initialized && (enabled & GuestExtension.DeviceGroup) != 0) initialized = InitializeDeviceGroup(s, device);
            if (initialized && (enabled & GuestExtension.DescriptorUpdateTemplate) != 0)
                initialized = InitializeDescriptorTemplates(s, device);
            if (initialized && (enabled & GuestExtension.Maintenance3) != 0)
            {
                device.GetDescriptorLayoutSupport = DeviceProc(s, handle, "vkGetDescriptorSetLayoutSupport\0"u8);
                initialized = device.GetDescriptorLayoutSupport != 0;
            }
            if (initialized && dynamicRendering) initialized = InitializeDynamicRendering(s, device, dynamicPath);
            if (initialized && renderPass2Path != NativeRenderPass2Path.None) initialized = InitializeRenderPass2(s, device, renderPass2Path);
            if (initialized && maintenance1Path != NativeMaintenance1Path.None) initialized = InitializeMaintenance1(s, device, maintenance1Path);
            if (initialized && sync2) initialized = InitializeSync2(s, device, sync2Path);
            if (initialized && timeline) initialized = InitializeTimeline(s, device, timelineCapability);
            if (initialized && nativeBufferAlignment != 0)
            {
                device.GetHostPointerProperties = DeviceProc(s, handle, "vkGetMemoryHostPointerPropertiesEXT\0"u8);
                initialized = device.GetHostPointerProperties != 0;
                device.NativeBufferAlignment = nativeBufferAlignment;
            }
        }
        catch { CloseDevice(device); throw; }
        if (!initialized)
        {
            CloseDevice(device);
            return InitializationFailed;
        }
        try
        {
            s.Devices.Add(token, device);
            WriteDispatchable(s, task, output, DirectVulkanDispatchKind.Device, token);
        }
        catch { s.Devices.Remove(token); CloseDevice(device); throw; }
        return Success;
    }

    private int CreateBuffer(Session s, Device device, FiberTask task, ulong info, ulong allocator, ulong output)
    {
        if (allocator != 0 || device.Buffers.Count >= MaxBuffers) return InitializationFailed;
        Span<byte> bytes = stackalloc byte[56];
        Read(task, info, bytes);
        ulong size = U64(bytes, 24);
        uint usage = U32(bytes, 32);
        // Vulkan 1.0 core usage only; exclusive sharing, no sparse/external
        // memory or other extensions. Limit resource size in this prototype.
        if (U32(bytes, 0) != 12 || U64(bytes, 8) != 0 || U32(bytes, 16) != 0 ||
            size == 0 || size > 16 * 1024 * 1024 || usage == 0 || (usage & ~0x1ffu) != 0 ||
            U32(bytes, 36) != 0 || U32(bytes, 40) != 0)
            return InitializationFailed;
        bytes[..8].Clear();
        Write(task, output, bytes[..8]);
        ulong token = Token((uint)s.Token);
        var ci = new BufferCreateInfo { SType = 12, Size = size, Usage = usage };
        ulong buffer = 0;
        int rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)device.CreateBuffer)(device.Handle, &ci, null, &buffer);
        if (rc != Success) return rc;
        if (buffer == 0) return InitializationFailed;
        if (!QueryDedicatedRequirements(device, buffer, false, out var requirements, out var dedicated) ||
            dedicated.Required && (device.Extensions & GuestExtension.DedicatedAllocation) == 0)
        {
            ((delegate* unmanaged<nint, ulong, void*, void>)device.DestroyBuffer)(device.Handle, buffer, null);
            return FeatureNotPresent;
        }
        // Keep the driver's original memory type indices while masking out
        // types this bridge cannot allocate. This does not alter native bind ABI.
        uint supportedTypes = 0;
        for (int i = 0; i < device.MemoryTypes.Length; i++)
            if ((device.MemoryTypes[i].Flags & ~0xfu) == 0)
                supportedTypes |= 1u << i;
        requirements.TypeBits &= supportedTypes;
        if (requirements.Size < size || !IsPowerOfTwo(requirements.Alignment) || requirements.TypeBits == 0)
        {
            ((delegate* unmanaged<nint, ulong, void*, void>)device.DestroyBuffer)(device.Handle, buffer, null);
            return InitializationFailed;
        }
        try
        {
            device.Buffers.Add(token, new Buffer(buffer, size, usage, requirements, dedicated));
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, token);
            Write(task, output, bytes[..8]);
        }
        catch
        {
            device.Buffers.Remove(token);
            ((delegate* unmanaged<nint, ulong, void*, void>)device.DestroyBuffer)(device.Handle, buffer, null);
            throw;
        }
        return Success;
    }
}
#endif
