#if PODISH_NATIVE_VULKAN
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using G = Podish.Core.Graphics.PassthroughVulkanGenerated;

namespace Podish.Core.Graphics;

/// <summary>Process-local Vulkan ABI bridge. Vulkan semantics remain the ICD's responsibility.</summary>
internal sealed unsafe partial class DirectVulkanDevice : IDisposable
{
    internal const string LibraryEnvironment = KosmicKrispHost.GuestLibraryEnvironment;
    internal const string Name = "podish-vulkan-direct", GuestPath = "/run/podish-vulkan-direct";
    internal const string HalEnvironment = "PODISH_DIRECT_VULKAN_HAL";
    private const uint V10 = 1u << 22, V14 = V10 | (4u << 12);
    private const int Success = 0, Incomplete = 5, Timeout = 2, InitializationFailed = -3, FeatureNotPresent = -8;
    private const uint HalOpen = 0x100, HalClose = 0x101, ResolverCheck = 0x102;
    private const int WrapperFdOffset = 16, HalDeviceFdOffset = 144;

    private readonly object _lifecycleGate = new();
    private readonly HashSet<Session> _sessions = [];
    private readonly DirectVulkanHandleTable<Handle> _handles = new();
    private readonly Dictionary<Process, WrapperArena> _arenas = [];
    private readonly nint _library;
    private readonly delegate* unmanaged<nint, byte*, nint> _getProc;
    private readonly ILogger _logger;
    private readonly bool _halEnabled = Environment.GetEnvironmentVariable(HalEnvironment) == "1";
    private readonly bool _nativeBuffersRequested;
    private readonly bool _validation;
    private readonly string? _manifest;
    private readonly uint _ceiling, _instanceApi;
    private readonly Dictionary<string, uint> _instanceExtensions;
    private bool _disposed;
    private uint _dispatchSerial;
    private int _recordingActive, _recordingPeak, _importedAllocations, _directMaps;

    internal DirectVulkanDevice(string path, ILogger logger, bool nativeBufferBackingAvailable = false)
    {
        _logger = logger;
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsIOS()) || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new PlatformNotSupportedException("Vulkan passthrough requires Apple ARM64 KosmicKrisp.");
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Absolute ICD path required.");
        _nativeBuffersRequested = nativeBufferBackingAvailable && OperatingSystem.IsMacOS() &&
            Environment.GetEnvironmentVariable("PODISH_DIRECT_VULKAN_NATIVE_BUFFER") == "1";
        _ceiling = Environment.GetEnvironmentVariable("PODISH_KOSMICKRISP_API_CEILING") switch
        {
            null or "" or "1.4" => V14 | 0xfffu,
            "1.1" => V10 | (1u << 12) | 0xfffu,
            "1.2" => V10 | (2u << 12) | 0xfffu,
            "1.3" => V10 | (3u << 12) | 0xfffu,
            _ => throw new ArgumentException("Invalid Vulkan API ceiling")
        };
        _validation = Environment.GetEnvironmentVariable("PODISH_VULKAN_VALIDATION") == "1";
        uint icdVersion = V10;
        nint probeLibrary = KosmicKrispHost.Open(path, LibraryEnvironment, out var resolver);
        try
        {
            var get = (delegate* unmanaged<nint, byte*, nint>)resolver;
            fixed (byte* text = "vkEnumerateInstanceVersion\0"u8)
            {
                var version = (delegate* unmanaged<uint*, int>)get(0, text);
                if (version != null) version(&icdVersion);
            }
        }
        finally { NativeLibrary.Free(probeLibrary); }
        if (_validation)
        {
            string loader = Environment.GetEnvironmentVariable("PODISH_VULKAN_LOADER_LIBRARY") ??
                (File.Exists("/opt/homebrew/lib/libvulkan.1.dylib") ? "/opt/homebrew/lib/libvulkan.1.dylib" : "/usr/local/lib/libvulkan.1.dylib");
            _manifest = Path.Combine(Path.GetTempPath(), $"podish-vulkan-{Guid.NewGuid():N}.json");
            File.WriteAllText(_manifest, System.Text.Json.JsonSerializer.Serialize(new
            {
                file_format_version = "1.0.0", ICD = new { library_path = path, api_version = VersionText(icdVersion) }
            }));
            SetNativeEnvironment("VK_DRIVER_FILES", _manifest);
            SetNativeEnvironment("VK_ICD_FILENAMES", _manifest);
            SetNativeEnvironment("VK_ADD_LAYER_PATH",
                Environment.GetEnvironmentVariable("PODISH_VULKAN_LAYER_PATH") ?? "/usr/local/share/vulkan/explicit_layer.d");
            _library = NativeLibrary.Load(loader);
        }
        else _library = NativeLibrary.Load(path);
        try
        {
            _getProc = (delegate* unmanaged<nint, byte*, nint>)NativeLibrary.GetExport(_library,
                _validation ? "vkGetInstanceProcAddr" : "vk_icdGetInstanceProcAddr");
            uint version = V10;
            nint versionProc = Proc(0, "vkEnumerateInstanceVersion");
            if (versionProc != 0) ((delegate* unmanaged<uint*, int>)versionProc)(&version);
            _instanceApi = CapApi(Math.Min(version, icdVersion), _ceiling);
            _instanceExtensions = FilterExtensions(EnumerateHostExtensions(0, 0), "instance", _instanceApi);
            ValidateDriver();
            logger.LogInformation("Initialized KosmicKrisp Vulkan passthrough, instance API {Api}, validation {Validation}", VersionText(_instanceApi), _validation);
        }
        catch
        {
            NativeLibrary.Free(_library);
            if (_manifest != null) File.Delete(_manifest);
            throw;
        }
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "setenv")]
    private static extern int SetEnv([MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int overwrite);
    private static void SetNativeEnvironment(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value);
        if (SetEnv(name, value, 1) != 0) throw new InvalidOperationException("Could not set " + name);
    }

    internal static uint CapApi(uint native, uint ceiling) =>
        (native & ~0xfffu) > (ceiling & ~0xfffu) ? ceiling & ~0xfffu : native;
    private static string VersionText(uint version) => $"{version >> 22}.{(version >> 12) & 1023}.{version & 4095}";
    private nint Proc(nint instance, string name)
    {
        Span<byte> b = stackalloc byte[Encoding.UTF8.GetByteCount(name) + 1];
        Encoding.UTF8.GetBytes(name, b); b[^1] = 0;
        fixed (byte* p = b) return _getProc(instance, p);
    }
    private nint DeviceProc(Handle device, string name)
    {
        nint get = device.DeviceProc;
        Span<byte> b = stackalloc byte[Encoding.UTF8.GetByteCount(name) + 1];
        Encoding.UTF8.GetBytes(name, b); b[^1] = 0;
        fixed (byte* p = b) return ((delegate* unmanaged<nint, byte*, nint>)get)(device.Native, p);
    }
    private nint RequireProc(Handle device, string name)
    {
        nint p = DeviceProc(device, name);
        return p != 0 ? p : throw new VkFailure(FeatureNotPresent);
    }

    internal void Mount(SyscallManager syscalls)
    {
        using var tmpfs = new MountFile(syscalls.CreateDetachedTmpfsMount(Name));
        foreach (string soname in _halEnabled ? new[] { "libvulkan-podish.so", "vulkan.podish-direct.so" } : new[] { "libvulkan-podish.so" })
        {
            using var stream = typeof(DirectVulkanDevice).Assembly.GetManifestResourceStream("Podish.Graphics." + soname)
                ?? throw new InvalidOperationException("Generated Vulkan resource missing.");
            using var image = new MemoryStream(); stream.CopyTo(image);
            syscalls.WriteFileInDetachedMount(tmpfs.Mount!, soname, image.ToArray());
        }
        syscalls.BindMountSubtree(tmpfs.Mount!, "", GuestPath, readOnly: true);
        syscalls.RegisterVirtualCharacterDevice(Name, sb => new DeviceInode(sb, this));
    }

    private sealed class DeviceInode : Inode, IAsyncIoctl, IFilePrivateSnapshot
    {
        private readonly DirectVulkanDevice _owner;
        internal DeviceInode(SuperBlock sb, DirectVulkanDevice owner)
        {
            _owner = owner; SuperBlock = sb; Type = InodeType.CharDev; Ino = 0x5056; Mode = 0x1b6; Rdev = 0xf002;
            SetInitialLinkCount(1, "Vulkan passthrough");
        }
        public override void Open(LinuxFile file)
        {
            base.Open(file);
            var s = new Session(); file.PrivateData = s;
            lock (_owner._lifecycleGate) if (!_owner._disposed) _owner._sessions.Add(s);
        }
        public override void Release(LinuxFile file)
        {
            if (file.PrivateData is Session s) _owner.Close(s);
            base.Release(file);
        }
        public string SnapshotKind => "podish.vulkan.v1";

        public byte[] CaptureFilePrivateSnapshot(LinuxFile file)
        {
            lock (_owner._lifecycleGate)
            {
                if (file.PrivateData is not Session session || !_owner._sessions.Contains(session) || session.Active != 0)
                    throw new InvalidOperationException("Vulkan snapshot requires a quiescent file session.");
                byte[] record = new byte[13];
                GraphicsFileSnapshot.Record(2).CopyTo(record, 0);
                BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(5), _owner._dispatchSerial);
                BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(9), _owner._handles.SnapshotGenerationCeiling());
                return record;
            }
        }
        public void RestoreFilePrivateSnapshot(LinuxFile file, ReadOnlySpan<byte> record)
        {
            if (record.Length != 13) throw new InvalidDataException("Invalid Vulkan snapshot record.");
            GraphicsFileSnapshot.Validate(record[..5], 2);
            uint dispatchSerial = BinaryPrimitives.ReadUInt32LittleEndian(record[5..]);
            uint generationCeiling = BinaryPrimitives.ReadUInt32LittleEndian(record[9..]);
            lock (_owner._lifecycleGate)
            {
                if (file.PrivateData is not Session session || !_owner._sessions.Contains(session) ||
                    session.Owner != null || session.Active != 0 || session.Objects.Count != 0)
                    throw new InvalidOperationException("Vulkan restore requires a fresh file session.");
                _owner._dispatchSerial = Math.Max(_owner._dispatchSerial, dispatchSerial);
                _owner._handles.AdvancePastGeneration(generationCeiling);
                session.Lost = true;
            }
        }
        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong address) =>
            file.PrivateData is Session s ? _owner.Invoke(s, file, task, request, address, false, out _) : -(int)Errno.ENOTTY;
        ValueTask<int> IAsyncIoctl.IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong address)
        {
            if (file.PrivateData is not Session s) return ValueTask.FromResult(-(int)Errno.ENOTTY);
            int rc = _owner.Invoke(s, file, task, request, address, true, out var pending);
            return pending == null ? ValueTask.FromResult(rc) : pending.FinishAsync(task, address);
        }
    }

    private sealed class Session
    {
        internal Process? Owner;
        internal bool Hal, ModeSet, Control, Closing, CleanupStarted, Quarantined, Lost;
        internal int LossLogged;
        internal Task? CleanupTask;
        internal uint Fd, Api;
        internal ulong HalDevice;
        internal int Active;
        internal Handle? Instance;
        internal WrapperArena? Arena;
        internal readonly HashSet<Handle> Objects = [];
        internal readonly Dictionary<ulong, Handle> Dispatch = [];
        internal readonly Dictionary<(string, nint, Handle?), Handle> Stable = [];
        internal readonly HashSet<string> Extensions = new(StringComparer.Ordinal);
        internal readonly CancellationTokenSource Cancel = new();
        internal HashSet<string>? ResolverExtensions;
        internal ulong DebugMessenger;
        internal GCHandle ValidationCookie;
    }

    private sealed class Handle(Session session, string kind, nint native, Handle? device, Handle? parent)
    {
        internal readonly Session Session = session;
        internal readonly string Kind = kind;
        internal readonly nint Native = native;
        internal Handle? Device = device;
        internal readonly Handle? Parent = parent;
        internal ulong Id;
        internal int Pins;
        internal bool Retired, Destroying;
        internal uint Api;
        internal nint DeviceProc, FirstQueue;
        internal uint QueueFamily;
        internal byte[]? MemoryProperties, GuestMemoryProperties;
        internal Dictionary<uint, uint> ImportTypes = [];
        internal bool ImportableResource;
        internal ulong ImportAlignment, MapAlignment;
        internal bool HostImport, NativeBuffers;
        internal Dictionary<string, uint>? AvailableExtensions;
        internal readonly HashSet<string> Extensions = new(StringComparer.Ordinal);
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<nint, object> QueueLocks = new();
        internal object? Data;
    }

    private sealed class WrapperArena(Process owner)
    {
        internal readonly VMAManager Memory = owner.Mem;
        private readonly List<(VmArea Area, ulong Used)> _segments = [];
        private readonly Stack<ulong> _commands = [];
        internal ulong Allocate(FiberTask task, int bytes, bool command)
        {
            if (!ReferenceEquals(owner, task.Process) || !ReferenceEquals(owner.Mem, Memory) || owner.MemoryReleased)
                throw new GuestTransferException(Errno.EFAULT);
            if (command)
                while (_commands.TryPop(out ulong free))
                    if (Valid(free)) return free;
            ulong aligned = ((ulong)bytes + 31) & ~31ul;
            if (_segments.Count == 0 || _segments[^1].Used + aligned > _segments[^1].Area.Length)
                _segments.Add((Memory.MapDeviceGuestMetadata(task.CPU, Math.Max(256ul * 1024, aligned), "Vulkan dispatch wrappers"), 0));
            var s = _segments[^1];
            ulong address = s.Area.Start + s.Used;
            if (!Valid(address)) throw new GuestTransferException(Errno.EFAULT);
            _segments[^1] = (s.Area, s.Used + aligned);
            return address;
        }
        internal bool Valid(ulong address) =>
            !owner.MemoryReleased && ReferenceEquals(owner.Mem, Memory) &&
            _segments.Any(s => address >= s.Area.Start && address < s.Area.Start + s.Area.Length &&
                ReferenceEquals(Memory.FindVmArea(address), s.Area) && s.Area.DontFork && !s.Area.IsFileBacked &&
                s.Area.Perms == (Protection.Read | Protection.Write) &&
                (s.Area.Flags & (MapFlags.Private | MapFlags.Anonymous | MapFlags.Shared)) == (MapFlags.Private | MapFlags.Anonymous));
        internal void Recycle(ulong address) { if (Valid(address)) _commands.Push(address); }
    }

    private Handle Register(Session s, FiberTask task, string kind, nint native, Handle? device, Handle? parent)
    {
        if (native == 0) throw new VkFailure(InitializationFailed);
        bool dispatch = kind is "VkInstance" or "VkPhysicalDevice" or "VkDevice" or "VkQueue" or "VkCommandBuffer";
        bool stable = kind is "VkPhysicalDevice" or "VkQueue";
        lock (_lifecycleGate)
        {
            if (stable && s.Stable.TryGetValue((kind, native, device), out var old)) return old;
            var h = new Handle(s, kind, native, device, parent);
            if (kind == "VkDevice") h.Device = h;
            if (dispatch)
            {
                if (s.Hal)
                {
                    ulong guest = s.Arena!.Allocate(task, 32, kind == "VkCommandBuffer");
                    Span<byte> record = stackalloc byte[32]; record.Clear();
                    BinaryPrimitives.WriteUInt64LittleEndian(record, 0x01cdc0de);
                    BinaryPrimitives.WriteUInt32LittleEndian(record[WrapperFdOffset..], s.Fd);
                    Write(task, guest, record); h.Id = guest;
                }
                else
                {
                    if (_dispatchSerial == uint.MaxValue) throw new OutOfMemoryException();
                    h.Id = ((ulong)++_dispatchSerial << 32) | s.Fd;
                }
                s.Dispatch.Add(h.Id, h);
                if (stable) s.Stable.Add((kind, native, device), h);
            }
            else h.Id = _handles.Add(h);
            s.Objects.Add(h);
            return h;
        }
    }

    private Handle Lookup(Session s, ulong id, string kind, Handle? device = null)
    {
        lock (_lifecycleGate)
        {
            Handle? h = G.TypeShapes.TryGetValue(kind, out var t) && t.Dispatchable
                ? s.Dispatch.GetValueOrDefault(id) : _handles.Find(id);
            if (h == null || h.Retired || h.Destroying || h.Session != s || h.Kind != kind ||
                device != null && h.Device != device ||
                (s.Hal && t?.Dispatchable == true && s.Arena?.Valid(id) != true))
                throw new VkFailure(InitializationFailed);
            return h;
        }
    }

    private void Retire(Handle h)
    {
        lock (_lifecycleGate)
        {
            if (h.Retired) return;
            h.Retired = true;
            var s = h.Session; s.Objects.Remove(h);
            if (s.Dispatch.Remove(h.Id))
            {
                s.Stable.Remove((h.Kind, h.Native, h.Device));
                if (s.Hal && h.Kind == "VkCommandBuffer") s.Arena!.Recycle(h.Id);
            }
            else _handles.Remove(h.Id, h);
        }
    }

    private static void Read(FiberTask task, ulong address, Span<byte> bytes)
    {
        if (address == 0 || address > ulong.MaxValue - (ulong)bytes.Length || !task.CPU.CopyFromUser(address, bytes))
            throw new GuestTransferException(Errno.EFAULT);
    }
    private static void Write(FiberTask task, ulong address, ReadOnlySpan<byte> bytes)
    {
        if (address == 0 || address > ulong.MaxValue - (ulong)bytes.Length || !task.CPU.CopyToUser(address, bytes))
            throw new GuestTransferException(Errno.EFAULT);
    }
    private static ulong Read64(FiberTask task, ulong address)
    {
        Span<byte> b = stackalloc byte[8]; Read(task, address, b); return BinaryPrimitives.ReadUInt64LittleEndian(b);
    }
    private static uint Read32(FiberTask task, ulong address)
    {
        Span<byte> b = stackalloc byte[4]; Read(task, address, b); return BinaryPrimitives.ReadUInt32LittleEndian(b);
    }
    private static void Write64(FiberTask task, ulong address, ulong value)
    {
        Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, value); Write(task, address, b);
    }
    private static void Write32(FiberTask task, ulong address, uint value)
    {
        Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, value); Write(task, address, b);
    }
    private sealed class VkFailure(int code) : Exception { internal readonly int Code = code; }

    private int Invoke(Session s, LinuxFile file, FiberTask task, uint request, ulong address, bool async, out PendingWait? pending)
    {
        pending = null;
        uint low = request & 0xc000ffff;
        bool hal = low == 0xc0005057;
        int words = (int)((request >> 16) & 0x3fff) / 8;
        if (!task.CPU.IsAArch64 || low != 0xc0005056 && !hal || words is < 8 or > 62 ||
            request != G.RequestFor(words, hal) || hal && !_halEnabled) return -(int)Errno.ENOTTY;
        lock (_lifecycleGate)
        {
            if (_disposed || s.Closing || !_sessions.Contains(s)) return -(int)Errno.ENODEV;
            s.Owner ??= task.Process;
            if (!ReferenceEquals(s.Owner, task.Process) || s.ModeSet && s.Hal != hal) return -(int)Errno.EPERM;
            s.ModeSet = true; s.Hal = hal; s.Active++;
        }
        try
        {
            Span<ulong> frame = stackalloc ulong[words]; Read(task, address, MemoryMarshal.AsBytes(frame));
            if (frame[7] > int.MaxValue || !ReferenceEquals(task.Process.Syscalls.GetFD((int)frame[7], task), file))
                return -(int)Errno.EBADF;
            s.Fd = (uint)frame[7];
            if (s.Lost)
            {
                // No handle lookup, native call, or asynchronous wait is safe after restore.
                // Only VkResult calls may return VK_ERROR_DEVICE_LOST. Void commands
                // (including destruction) and scalar/pointer queries return zero.
                if (!TryResolveLostCall(frame[0], words, hal, out ulong lostResult))
                    return -(int)Errno.EINVAL;
                Write64(task, address, lostResult);
                if (lostResult == unchecked((ulong)-4L) && Interlocked.CompareExchange(ref s.LossLogged, 1, 0) == 0)
                    _logger.LogInformation("Restored graphics session reported VK_ERROR_DEVICE_LOST: PID {Pid}, TID {Tid}, operation {Operation}",
                        task.PID, task.TID, G.Commands[(G.Operation)frame[0]].Name);
                return 0;
            }
            ulong result;
            try
            {
                if (frame[0] == HalOpen && hal && words == 8) result = (ulong)OpenHal(s, task, frame);
                else if (frame[0] == HalClose && hal && words == 8) result = (ulong)(s.Control && s.HalDevice == frame[1] ? 0 : InitializationFailed);
                else if (frame[0] == ResolverCheck && words == 8) result = Resolver(s, frame) ? 0ul : unchecked((ulong)(long)InitializationFailed);
                else
                {
                    if (frame[0] > uint.MaxValue || !G.Commands.TryGetValue((G.Operation)frame[0], out var command) || command.FrameWords != words)
                        return -(int)Errno.EINVAL;
                    if (s.Control) throw new VkFailure(InitializationFailed);
                    Span<ulong> args = stackalloc ulong[command.Parameters.Length];
                    G.DecodeArguments(command, frame, args);
                    if (async && task.CommonKernel.AArch64VirtualCpuCount > 1 && RecordingCommand(command))
                    {
                        // The SMP scheduler owns guest copy/pin operations.
                        // Only the immutable native snapshot crosses to a
                        // recording worker; no worker accesses a FiberTask MMU.
                        var context = new CallContext(this, s, task, command, null, 0);
                        try { pending = StartRecording(context, args); result = 0; }
                        catch { context.Dispose(); throw; }
                    }
                    else
                    {
                        Span<byte> scratch = stackalloc byte[4096];
                        fixed (byte* stack = scratch)
                        using (var context = new CallContext(this, s, task, command, stack, scratch.Length))
                        {
                            if (async && TryBeginWait(context, args, out pending, out result)) { }
                            else result = DispatchCommand(context, args);
                        }
                    }
                }
            }
            catch (VkFailure ex) { result = unchecked((ulong)(long)ex.Code); }
            catch (OutOfMemoryException) { result = unchecked((ulong)-1L); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or OverflowException or InvalidOperationException)
            {
                _logger.LogDebug("Vulkan ABI rejected {Operation}: {Message}", frame[0], ex.Message);
                result = unchecked((ulong)(long)InitializationFailed);
            }
            if (pending == null) Write64(task, address, result);
            return 0;
        }
        catch (GuestTransferException ex) { return -(int)ex.Errno; }
        finally { EndCall(s); }
    }

    // The same frame validation and result selection used by the ioctl path,
    // without loading an ICD or allocating guest/native handles.
    internal static bool TryResolveLostCall(ulong op, int words, bool hal, out ulong result)
    {
        if (op == HalClose && hal && words == 8) result = 0;
        else if ((op == HalOpen && hal || op == ResolverCheck) && words == 8)
            result = unchecked((ulong)(long)InitializationFailed);
        else if (op <= uint.MaxValue && G.Commands.TryGetValue((G.Operation)op, out var command) && command.FrameWords == words)
            result = command.ReturnType == "VkResult" ? unchecked((ulong)-4L) : 0;
        else { result = 0; return false; }
        return true;
    }

    private int OpenHal(Session s, FiberTask task, ReadOnlySpan<ulong> frame)
    {
        if (s.Control || s.Instance != null || frame[1] == 0) return -(int)Errno.EINVAL;
        Span<byte> id = stackalloc byte[4]; Read(task, frame[2], id);
        if (!id.SequenceEqual("vk0\0"u8)) return -(int)Errno.EINVAL;
        EnsureArena(s, task);
        ulong address = s.Arena!.Allocate(task, 152, false);
        Span<byte> data = stackalloc byte[152]; data.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0x48574454);
        BinaryPrimitives.WriteUInt32LittleEndian(data[4..], 0x00010000);
        BinaryPrimitives.WriteUInt32LittleEndian(data[HalDeviceFdOffset..], s.Fd);
        Write(task, address, data); Write64(task, frame[3], address);
        s.Control = true; s.HalDevice = address; return 0;
    }

    private void EnsureArena(Session s, FiberTask task)
    {
        if (!s.Hal) return;
        lock (_lifecycleGate)
        {
            if (!_arenas.TryGetValue(task.Process, out var arena) || !ReferenceEquals(arena.Memory, task.Process.Mem))
                _arenas[task.Process] = arena = new WrapperArena(task.Process);
            s.Arena = arena;
        }
    }

    private void EndCall(Session s)
    {
        lock (_lifecycleGate)
        {
            s.Active--;
            ScheduleCleanup(s);
        }
    }
    private void Close(Session s)
    {
        lock (_lifecycleGate)
        {
            if (s.Closing) return;
            s.Closing = true; s.Cancel.Cancel(); ScheduleCleanup(s);
        }
    }
    private void ScheduleCleanup(Session s)
    {
        if (!s.Closing || s.Active != 0 || s.CleanupStarted) return;
        s.CleanupStarted = true;
        if (s.Objects.Count == 0) { FreeValidationCookie(s); _sessions.Remove(s); return; }
        s.CleanupTask = Task.Run(() => CleanupSession(s));
    }
    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var s in _sessions.ToArray()) Close(s);
        }
        // At process teardown allow native work a bounded retirement window.
        // Do not unload the ICD or release imported pages on timeout.
        long deadline = Environment.TickCount64 + 6000;
        while (Environment.TickCount64 < deadline)
        {
            lock (_lifecycleGate) { if (_sessions.All(s => s.Quarantined)) break; }
            Thread.Sleep(5);
        }
        lock (_lifecycleGate)
        {
            if (_sessions.Count == 0) NativeLibrary.Free(_library);
            else _logger.LogWarning("Vulkan teardown quarantined {Sessions} active sessions", _sessions.Count);
        }
        if (_importedAllocations != 0) _logger.LogInformation("Vulkan shared host imports {Imports}, direct guest mappings {Mappings}", _importedAllocations, _directMaps);
        if (_recordingPeak != 0) _logger.LogInformation("Vulkan SMP native recording peak concurrency {Peak}", _recordingPeak);
        if (_manifest != null) File.Delete(_manifest);
    }
}
#endif
