using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Memory;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using Podish.Core;

namespace Podish.Browser;

[SupportedOSPlatform("browser")]
public static partial class BrowserExports
{
    private const int IrqOutputReady = 1 << 1;
    private const int StackLogPayloadThreshold = 512;
    private const int PooledLogPayloadSize = 4096;
    private const byte ControlStopSession = 1;
    private const byte ControlSessionExited = 2;

    private static readonly Lock Sync = new();
    private static BrowserSessionState? _session;
    private static readonly (nint Address, int Size)[] HostTransports = new (nint, int)[4];

    static BrowserExports()
    {
        BrowserSchedulerHostBridge.Configure(
            BrowserSabInterop.IrqInputReady,
            BrowserSabInterop.IrqOutputDrained,
            BrowserSabInterop.IrqTimer,
            BrowserSabInterop.IrqSchedulerWake,
            BrowserSabInterop.IrqHttpRpc,
            null,
            null,
            SignalInterrupt,
            BrowserSabInterop.WaitForInterrupt,
            BrowserSabInterop.PollInterrupt,
            DispatchPendingInputEvents,
            DispatchPendingOutputEvents, BrowserSabInterop.IrqTunnel | BrowserSabInterop.IrqDerp | BrowserSabInterop.IrqControl, CreateGuestTunnelService,
            irqJitReady: BrowserSabInterop.IrqJitReady);
    }

    internal static void SignalInterrupt(int bits) => BrowserSabInterop.SignalInterrupt(bits);

    [JSExport]
    public static int ActivateSharedHostControl()
    {
        int address = BrowserSabInterop.ActivateSharedControl();
        BrowserSchedulerHostBridge.EnableNativeWaitTimeout();
        BrowserSchedulerHostBridge.ConfigureSliceRunner(BrowserSabInterop.RunSlicesAsync);
        return address;
    }

    // The JS owning Worker allocates a bounded number of transport arenas.
    // Their addresses stay valid until the entire runtime is discarded.
    [JSExport]
    public static unsafe int AllocateHostTransport(int kind, int byteLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(byteLength, 16 * 1024 * 1024);
        ArgumentOutOfRangeException.ThrowIfNegative(kind);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(kind, HostTransports.Length);
        lock (Sync)
        {
            ref var transport = ref HostTransports[kind];
            if (transport.Address == 0)
                transport = ((nint)NativeMemory.AllocZeroed((nuint)byteLength), byteLength);
            if (transport.Size != byteLength)
                throw new InvalidOperationException("Shared transport size changed.");
            return unchecked((int)transport.Address);
        }
    }

    [JSExport]
    public static int RunSchedulerSlice(int milliseconds) => KernelScheduler.RunBrowserSlice(milliseconds);

    [JSExport]
    public static string GetRuntimeInfo()
    {
        return $"Podish.Core loaded: {typeof(PodishContext).Assembly.GetName().Name}";
    }

    internal static void EmitDiagnosticLog(LogLevel level, string message)
    {
        EmitManagedLog(level, message);
    }

    [JSExport]
    public static async Task<string> StartRootfsTarShell(byte[] rootfsTarBytes, int rows = 24, int cols = 80)
    {
        if (rootfsTarBytes.Length == 0)
            return Json(false, error: "rootfs tar is empty");

        BrowserSessionState? previous;
        lock (Sync)
        {
            previous = _session;
            _session = null;
        }

        if (previous != null)
            await DisposeSessionAsync(previous);

        var workDir = Path.Combine(Environment.CurrentDirectory, ".browserwasm");
        Directory.CreateDirectory(workDir);

        var context = new PodishContext(new PodishContextOptions
        {
            WorkDir = workDir,
            LogLevel = "warn"
        });

        context.SetLogObserver(EmitManagedLog);

        try
        {
            await using var stream = new MemoryStream(rootfsTarBytes, false);
            var session = await context.StartRootfsTarAsync(stream, new PodishRunSpec
            {
                Name = "browser-shell",
                Hostname = "browser-shell",
                Rootfs = "uploaded-rootfs.tar",
                Exe = "/bin/sh",
                ExeArgs = [],
                Interactive = true,
                Tty = true,
                TerminalRows = (ushort)rows,
                TerminalCols = (ushort)cols,
                Strace = false,
                NetworkMode = NetworkMode.Private,
                Dns = TailnetDnsServers()
            }, "uploaded-rootfs.tar", "browserwasm");

            var state = new BrowserSessionState(context, session);
            state.Dispatcher.Register(BrowserSabQueueKind.Input, BrowserSabInterop.EventInputBytes, payload =>
            {
                if (payload.IsEmpty)
                    return;

                session.WriteInput(payload);
            });
            state.Dispatcher.Register(BrowserSabQueueKind.Input, BrowserSabInterop.EventResize, payload =>
            {
                if (!BrowserEventDispatcher.TryParseResize(payload, out var resizeRows, out var resizeCols))
                    return;

                session.Resize(resizeRows, resizeCols);
            });
            state.Dispatcher.Register(BrowserSabQueueKind.Input, BrowserSabInterop.EventControl, payload =>
            {
                if (payload.IsEmpty)
                    return;

                if (payload[0] == ControlStopSession)
                {
                    state.StopRequested = true;
                    session.ForceStop();
                }
            });
            state.Dispatcher.Register(BrowserSabQueueKind.Input, BrowserSabInterop.EventTailnetRequest, DispatchTailnetRequest);
            session.SetOutputHandler((_, data) =>
            {
                if (!data.IsEmpty)
                    state.EnqueueOutput(data);
            });

            lock (Sync)
            {
                _session = state;
            }

            return Json(true, containerId: session.ContainerId, imageRef: session.ImageRef);
        }
        catch (Exception ex)
        {
            context.Dispose();
            return Json(false, error: ex.ToString());
        }
    }

    [JSExport]
    public static async Task<string> StartSnapshotLinux(string imageJsonUrl, string exe, string argsJson, int restoreToken)
    {
        if (string.IsNullOrWhiteSpace(imageJsonUrl) || string.IsNullOrWhiteSpace(exe) || restoreToken < 0)
            return Json(false, error: "Invalid snapshot Linux launch arguments.");
        if (GetSession() != null) return Json(false, error: "A session is already active.");
        PodishContext? context = null;
        try
        {
            using var document = JsonDocument.Parse(argsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("argsJson must be an array of strings.");
            var args = document.RootElement.EnumerateArray().Select(item => item.GetString() ??
                throw new ArgumentException("argsJson must be an array of strings.")).ToArray();
            var controller = new BrowserCheckpointController();
            OverlayCheckpoint? restoring = null;
            OverlayCheckpointRestore? restored = null;
            var factory = BrowserLayerRootfs.CreateRootFileSystemFactory(imageJsonUrl,
                checkpoint: () => restoring, restored: value => restored = value, requireAarch64: true);
            context = new PodishContext(new PodishContextOptions
            { WorkDir = Path.Combine(Environment.CurrentDirectory, ".browserwasm"), LogLevel = "warn" });
            context.SetLogObserver(EmitManagedLog);
            var spec = new PodishRunSpec
            {
#if FIBER_AARCH64_SMP
                AArch64VirtualCpuCount = KernelScheduler.BrowserCpuCount,
#endif
                Name = "browser-snapshot-linux", Hostname = "browser-snapshot-linux", Rootfs = imageJsonUrl,
                Exe = exe, ExeArgs = args, NetworkMode = NetworkMode.Host,
                BrowserCheckpoint = controller,
                BrowserRestore = restoreToken == 0 ? null : () => new BrowserOpfsStagingStream(restoreToken, FileAccess.Read, leaveOpen: true),
                BrowserCheckpointRoot = (runtime, saved) =>
                {
                    restoring = saved; restored = null;
                    var root = factory(runtime);
                    return (root, restored);
                }
            };
            var session = await context.StartWithRootFileSystemAsync(spec, factory, "browserwasm", imageJsonUrl);
            var state = new BrowserSessionState(context, session) { Checkpoint = controller };
            state.Dispatcher.Register(BrowserSabQueueKind.Input, BrowserSabInterop.EventControl, payload =>
            {
                if (!payload.IsEmpty && payload[0] == ControlStopSession)
                { state.StopRequested = true; session.ForceStop(); }
            });
            lock (Sync) { _session = state; }
            return Json(true, containerId: session.ContainerId, imageRef: session.ImageRef);
        }
        catch (Exception ex) { context?.Dispose(); return Json(false, error: ex.ToString()); }
    }

    [JSExport]
    public static async Task<string> WaitSnapshotReady()
    {
        var controller = GetSession()?.Checkpoint;
        if (controller == null) return Json(false, error: "Current session does not support snapshots.");
        try { await controller.WaitReadyAsync(); return Json(true); }
        catch (Exception ex) { return Json(false, error: ex.ToString()); }
    }

    [JSExport]
    public static async Task<string> CaptureSnapshot(int token)
    {
        if (token <= 0) return Json(false, error: "Invalid snapshot staging token.");
        var controller = GetSession()?.Checkpoint;
        if (controller == null) return Json(false, error: "Current session does not support snapshots.");
        try
        {
            using var output = new BrowserOpfsStagingStream(token, FileAccess.Write, leaveOpen: true, maxLength: 512L * 1024 * 1024);
            await controller.CaptureAsync(output);
            return Json(true);
        }
        catch (Exception ex) { return Json(false, error: ex.ToString()); }
    }

    [JSExport]
    public static string FinishSnapshot(bool commit)
    {
        var controller = GetSession()?.Checkpoint;
        if (controller == null) return Json(false, error: "Current session does not support snapshots.");
        try { controller.Finish(commit); return Json(true); }
        catch (Exception ex) { return Json(false, error: ex.ToString()); }
    }

    [JSExport]
    public static Task<string> StartStoredImageShell(string imageJsonUrl, int rows = 24, int cols = 80) =>
        StartStoredImage(imageJsonUrl, rows, cols, android: false);

    [JSExport]
    public static Task<string> StartPersistentStoredImageShell(string imageJsonUrl, int volumeToken,
        double quotaBytes, int rows = 24, int cols = 80)
    {
        if (volumeToken <= 0 || !double.IsFinite(quotaBytes) || quotaBytes < 0 ||
            quotaBytes != Math.Truncate(quotaBytes) || quotaBytes > 9007199254740991d)
            return Task.FromResult(Json(false, error: "Invalid persistent volume token or quota."));
        return StartStoredImage(imageJsonUrl, rows, cols, android: false,
            volumeToken: volumeToken, volumeQuota: (long)quotaBytes);
    }

    [JSExport]
    public static string ImportPersistentDataVolumeFile(int volumeToken, int uploadToken, double quotaBytes, string name)
    {
        if (volumeToken <= 0 || uploadToken <= 0 || volumeToken == uploadToken ||
            !double.IsFinite(quotaBytes) || quotaBytes < 0 || quotaBytes != Math.Truncate(quotaBytes) ||
            quotaBytes > 9007199254740991d)
            return Json(false, error: "Invalid file import handles or quota.");
        using var storage = new BrowserOpfsVolume(volumeToken);
        using var source = new BrowserOpfsStagingStream(uploadToken, FileAccess.Read);
        try
        {
            using var memory = new MemoryRuntimeContext();
            var volume = storage.Open(new DeviceNumberManager(), memory, (long)quotaBytes);
            volume.Get();
            try { DataVolumeInbox.ImportFile(volume, name, source); }
            finally { volume.Put(); }
            return Json(true);
        }
        catch (Exception ex)
        {
            return Json(false, error: ex.Message);
        }
    }

    [JSExport]
    public static string ExportPersistentDataVolume(int volumeToken, int archiveToken, bool gzip)
    {
        if (volumeToken <= 0 || archiveToken <= 0 || volumeToken == archiveToken)
            return Json(false, error: "Invalid export handles.");
        // The worker acquires the exclusive source OPFS handle before this call.
        // The archive is written incrementally into a distinct staging handle.
        using var source = new BrowserOpfsVolume(volumeToken);
        using var destination = new BrowserOpfsStagingStream(archiveToken, FileAccess.Write);
        try
        {
            if (destination.Length != 0)
                throw new IOException("Expected an existing volume and a fresh export file.");
            using var memory = new MemoryRuntimeContext();
            var superBlock = source.Open(new DeviceNumberManager(), memory);
            superBlock.Get();
            try
            {
                var output = destination;
                if (gzip)
                {
                    using var compressor = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true);
                    DataVolumeArchive.WriteTar(superBlock, compressor);
                }
                else
                    DataVolumeArchive.WriteTar(superBlock, output);
                output.Flush();
            }
            finally
            {
                superBlock.Put();
            }
            return Json(true);
        }
        catch (Exception ex)
        {
            return Json(false, error: ex.Message);
        }
    }

    [JSExport]
    public static Task<string> StartAndroidDesktop(string imageJsonUrl, int rows, int cols) =>
        StartStoredImage(imageJsonUrl, rows, cols, android: true);

    [JSExport]
    public static Task<string> StartAndroidDesktopWithAngleWebGpuProbe(string imageJsonUrl, int rows, int cols) =>
        StartStoredImage(imageJsonUrl, rows, cols, android: true, angleWebGpuProbe: true);

    [JSExport]
    public static Task<string> StartAndroidDesktopWithWebGpu(string imageJsonUrl, int rows, int cols) =>
        StartStoredImage(imageJsonUrl, rows, cols, android: true, hardwareDisplay: true);

    /// <summary>
    ///     Whether this build exports the qualification probes and the tailnet data plane.
    /// </summary>
    [JSExport]
    public static bool QualificationToolsEnabled()
    {
#if PODISH_QUALIFICATION
        return true;
#else
        return false;
#endif
    }

    [JSExport]
    public static bool BrowserTailnetEnabled() => true;

    /// <summary>
    ///     Runtime display attribution: a connected Wayland client and a presented frame
    ///     are separate facts, so "the compositor socket was never connected" is reported
    ///     differently from "the HWC library is missing" (the latter fails before start).
    /// </summary>
    [JSExport]
    public static string GetDisplayDiagnostics()
    {
        // Hand-written so the trimmed browser build does not need the reflection
        // serializer for three integers and a constant string.
        return "{\"waylandClients\":" + BrowserAndroidDesktop.AcceptedClients.ToString(
                   System.Globalization.CultureInfo.InvariantCulture) +
               ",\"frames\":" + BrowserAndroidDesktop.PresentedFrames.ToString(
                   System.Globalization.CultureInfo.InvariantCulture) +
               ",\"waylandSocket\":\"" + ContainerRunRequest.WaylandDisplaySocketPath + "\"}";
    }

    [JSExport]
    public static Task<string> StartAndroidDevice(string imageJsonUrl, string configJson, int rows, int cols) =>
        StartAndroidDeviceCore(imageJsonUrl, configJson, 0, rows, cols);

    [JSExport]
    public static bool HasBundledAndroidWebGpuHal() => BrowserAngleGles.HasBundledHal;

    [JSExport]
    public static Task<string> StartAndroidDeviceWithWebGpu(string imageJsonUrl, string configJson, int rows, int cols) =>
        StartAndroidDeviceCore(imageJsonUrl, configJson, 0, rows, cols, hardwareDisplay: true);

    [JSExport]
    public static Task<string> StartPersistentAndroidDevice(string imageJsonUrl, string configJson,
        int volumeToken, int rows, int cols) =>
        StartAndroidDeviceCore(imageJsonUrl, configJson, volumeToken, rows, cols);

    [JSExport]
    public static Task<string> StartPersistentAndroidDeviceWithWebGpu(string imageJsonUrl, string configJson,
        int volumeToken, int rows, int cols) =>
        StartAndroidDeviceCore(imageJsonUrl, configJson, volumeToken, rows, cols, hardwareDisplay: true);

    private static Task<string> StartAndroidDeviceCore(string imageJsonUrl, string configJson,
        int volumeToken, int rows, int cols, bool hardwareDisplay = false)
    {
        try
        {
            var config = AndroidDeviceConfig.Parse(configJson);
            var uri = new Uri(imageJsonUrl, UriKind.Absolute);
            if (uri.Scheme is not ("http" or "https") || uri.AbsolutePath != config.ImagePath ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
                return Task.FromResult(Json(false, error: "Image URL does not match the device profile."));
            if ((config.DataVolumeId != null) != (volumeToken > 0) || volumeToken < 0)
                return Task.FromResult(Json(false, error: "Persistent profile requires a leased OPFS data volume."));
            return StartStoredImage(imageJsonUrl, rows, cols, android: true, config: config,
                hardwareDisplay: hardwareDisplay, volumeToken: volumeToken, volumeQuota: config.DataQuotaBytes);
        }
        catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return Task.FromResult(Json(false, error: ex.Message));
        }
    }

    private static async Task<string> StartStoredImage(string imageJsonUrl, int rows, int cols, bool android,
        bool angleWebGpuProbe = false, bool hardwareDisplay = false, AndroidDeviceConfig? config = null,
        int volumeToken = 0, long volumeQuota = 0)
    {
        if (string.IsNullOrWhiteSpace(imageJsonUrl))
            return Json(false, error: "imageJsonUrl is required");

        BrowserSessionState? previous;
        lock (Sync)
        {
            previous = _session;
            _session = null;
        }

        if (previous != null)
            await DisposeSessionAsync(previous);

        var workDir = Path.Combine(Environment.CurrentDirectory, ".browserwasm");
        Directory.CreateDirectory(workDir);

        var context = new PodishContext(new PodishContextOptions
        {
            WorkDir = workDir,
            LogLevel = android && Environment.GetEnvironmentVariable("PODISH_FUSE_PROFILE") == "1" ? "info" : "warn"
        });

        context.SetLogObserver(EmitManagedLog);

        var displayClock = android ? new VirtualDisplayClock() : null;
        var touchscreen = android ? new VirtualConsoleInput() : null;
        var dataVolume = volumeToken != 0 ? new BrowserOpfsVolume(volumeToken) : null;
        try
        {
            var device = android ? config ?? AndroidDeviceConfig.Default : null;
            var dataMount = dataVolume == null ? null : new ContainerFileSystemMount("/data", "browser-data",
                runtime => dataVolume.Open(runtime.DeviceNumbers, runtime.MemoryContext, volumeQuota));
            var spec = device is not null
                ? device.CreateBrowserSpec(imageJsonUrl, (ushort)rows, (ushort)cols, (runtime, scheduler, uts, ownerPid) =>
                {
                    displayClock!.Register(runtime.Syscalls, scheduler);
                    BrowserAngleGles.MountAndroidComposer(runtime.Syscalls);
                    touchscreen!.RegisterTouchscreen(runtime.Syscalls, scheduler);
                    touchscreen.RegisterAndroidNavigation(runtime.Syscalls, scheduler);
                    if (!hardwareDisplay)
                        BrowserAndroidDesktop.Register(runtime, scheduler, uts, ownerPid, device.Width, device.Height);
                    var transport = hardwareDisplay ? new BrowserAngleSyncTransport(scheduler) : null;
                    if (angleWebGpuProbe || hardwareDisplay)
                        BrowserAngleWebGpuProbe.Register(runtime, hardwareDisplay, transport);
                    if (transport != null)
                        BrowserAngleGles.Register(runtime, transport);
                }, hardwareDisplay, dataMount, TailnetDnsServers())
                : new PodishRunSpec
                {
                    Name = "browser-layer-shell",
#if FIBER_AARCH64_SMP
                    AArch64VirtualCpuCount = KernelScheduler.BrowserCpuCount,
                    CpuOptions = ["JitMode=region"],
#endif
                    Hostname = "browser-layer-shell",
                    Rootfs = imageJsonUrl,
                    Exe = "/bin/sh",
                    Interactive = true,
                    Tty = true,
                    TerminalRows = (ushort)rows,
                    TerminalCols = (ushort)cols,
                    NetworkMode = NetworkMode.Private,
                    Dns = TailnetDnsServers(),
                    TmpfsMounts = volumeToken == 0 ? [] : ["/tmp", "/run"],
                    FileSystemMounts = dataMount == null ? [] : [dataMount]
                };
            var session = await context.StartWithRootFileSystemAsync(spec,
                BrowserLayerRootfs.CreateRootFileSystemFactory(imageJsonUrl, readOnlyRoot: volumeToken != 0,
                    androidBootStorage: android && volumeToken != 0,
                    androidHwTimeoutMultiplier: device?.BrowserHwTimeoutMultiplier,
                    requireSoftwareHwc: android && !hardwareDisplay,
                    hostNavigation: device?.BrowserHostNavigation == true),
                "browserwasm",
                imageJsonUrl);

            var state = new BrowserSessionState(context, session, dataVolume) { DisplayClock = displayClock };
            state.Dispatcher.Register(BrowserSabQueueKind.Input, BrowserSabInterop.EventInputBytes, payload =>
            {
                if (payload.IsEmpty)
                    return;

                session.WriteInput(payload);
            });
            state.Dispatcher.Register(BrowserSabQueueKind.Input, BrowserSabInterop.EventResize, payload =>
            {
                if (!BrowserEventDispatcher.TryParseResize(payload, out var resizeRows, out var resizeCols))
                    return;

                session.Resize(resizeRows, resizeCols);
            });
            state.Dispatcher.Register(BrowserSabQueueKind.Input, BrowserSabInterop.EventControl, payload =>
            {
                if (payload.IsEmpty)
                    return;

                if (payload[0] == ControlStopSession)
                {
                    state.StopRequested = true;
                    session.ForceStop();
                }
            });
            state.Dispatcher.Register(BrowserSabQueueKind.Input, BrowserSabInterop.EventTailnetRequest, DispatchTailnetRequest);
            session.SetOutputHandler((_, data) =>
            {
                if (!data.IsEmpty)
                    state.EnqueueOutput(data);
            });

            if (touchscreen != null)
            {
                state.Dispatcher.Register(BrowserSabQueueKind.Input, BrowserSabInterop.EventNavigation, payload =>
                {
                    if (payload.Length == 2)
                        touchscreen.PublishAndroidNavigation(BinaryPrimitives.ReadUInt16LittleEndian(payload));
                });
                state.Dispatcher.Register(BrowserSabQueueKind.Input, BrowserSabInterop.EventTouch, payload =>
                {
                    if (payload.Length != 5 || payload[4] > 1)
                        return;
                    int x = BinaryPrimitives.ReadUInt16LittleEndian(payload);
                    int y = BinaryPrimitives.ReadUInt16LittleEndian(payload[2..]);
                    touchscreen.PublishTouch(x, y, device!.Width, device.Height, payload[4] != 0);
                });
            }

            lock (Sync)
            {
                _session = state;
            }

            return Json(true, containerId: session.ContainerId, imageRef: session.ImageRef);
        }
        catch (Exception ex)
        {
            try { context.Dispose(); }
            finally { dataVolume?.Dispose(); }
            return Json(false, error: ex.ToString());
        }
    }

    internal static int DispatchPendingInputEvents(int maxPackets = 64)
    {
        var session = GetSession();
        if (session == null)
            return 0;

        if (session.DisplayClock is { } clock)
        {
            int ageUs = BrowserSabInterop.TakeDisplayAge();
            if (ageUs >= 0) clock.Publish(MonotonicClock.Nanoseconds - ageUs * 1000L);
        }
        return session.Dispatcher.DispatchQueue(BrowserSabQueueKind.Input, maxPackets);
    }

    internal static int DispatchPendingOutputEvents(int maxPackets = 64)
    {
        var session = GetSession();
        if (session == null)
            return 0;

        return session.FlushPendingOutput(maxPackets);
    }

    /// <summary>
    ///     Hands over a terminal packet that the output ring could not accept.
    /// </summary>
    /// <returns>
    ///     Empty when the ring delivered it (or nothing is pending); otherwise a JSON
    ///     object with the guest exit code and the storage close result.
    /// </returns>
    [JSExport]
    public static string TakePendingTerminal() => TakePendingTerminalJson() ?? "";

    private static string? TakePendingTerminalJson()
    {
        var payload = GetSession()?.Terminal.TakePending();
        if (payload is null) return null;
        var (code, status, message) = PodishExitNotice.Parse(payload);
        return "{\"code\":" + code + ",\"storageStatus\":" + status +
               ",\"storageMessage\":\"" + EscapeJson(message) + "\"}";
    }

#if PODISH_QUALIFICATION
    /// <summary>
    ///     Qualification-only: forces the terminal packet onto the explicit
    ///     handover path, as if the output ring had stayed full.
    /// </summary>
    [JSExport]
    public static bool SetForcePendingTerminalForTest(bool force)
    {
        var session = GetSession();
        if (session == null) return false;
        session.ForcePendingTerminal = force;
        return true;
    }

    /// <summary>Qualification-only: delays the storage close to test the page's wait bound.</summary>
    [JSExport]
    public static bool SetCloseDelayForTest(int milliseconds)
    {
        var session = GetSession();
        if (session == null) return false;
        session.CloseDelayMsForTest = Math.Clamp(milliseconds, 0, 60_000);
        return true;
    }
#endif

    [JSExport]
    public static async Task RunCurrentSession()
    {
        var session = GetSession();
        if (session == null)
            return;

        await session.RunUntilExitAsync();
        // Post any stranded terminal packet before this method returns: the page
        // may terminate the worker as soon as the run call completes.
        var pending = TakePendingTerminalJson();
        if (pending != null)
            BrowserSabInterop.PublishTerminal(pending);
    }

    internal static async Task<string> StopSession()
    {
        BrowserSessionState? session;
        lock (Sync)
        {
            session = _session;
            _session = null;
        }

        if (session == null)
            return Json(true, message: "no active session");

        await DisposeSessionAsync(session);
        return Json(true);
    }

    private static BrowserSessionState? GetSession()
    {
        lock (Sync)
        {
            return _session;
        }
    }

    private static async Task DisposeSessionAsync(BrowserSessionState session)
    {
        try
        {
            session.Checkpoint?.AbortIfFrozen();
            session.Session.ForceStop();
            await session.Session.WaitAsync();
        }
        catch
        {
        }
        finally
        {
            try { session.Context.Dispose(); }
            finally { session.DataVolume?.Dispose(); }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }


    private static string Json(
        bool? ok = null,
        bool? hasSession = null,
        bool? running = null,
        int? exitCode = null,
        string? error = null,
        string? message = null,
        string? containerId = null,
        string? imageRef = null)
    {
        var sb = new StringBuilder();
        sb.Append('{');
        var first = true;

        AppendBool("ok", ok);
        AppendBool("hasSession", hasSession);
        AppendBool("running", running);
        AppendInt("exitCode", exitCode);
        AppendString("error", error);
        AppendString("message", message);
        AppendString("containerId", containerId);
        AppendString("imageRef", imageRef);

        sb.Append('}');
        return sb.ToString();

        void AppendSeparator()
        {
            if (first)
            {
                first = false;
                return;
            }

            sb.Append(',');
        }

        void AppendBool(string name, bool? value)
        {
            if (!value.HasValue)
                return;

            AppendSeparator();
            sb.Append('"').Append(name).Append("\":").Append(value.Value ? "true" : "false");
        }

        void AppendInt(string name, int? value)
        {
            if (!value.HasValue)
                return;

            AppendSeparator();
            sb.Append('"').Append(name).Append("\":").Append(value.Value);
        }

        void AppendString(string name, string? value)
        {
            if (value == null)
                return;

            AppendSeparator();
            sb.Append('"').Append(name).Append("\":\"").Append(EscapeJson(value)).Append('"');
        }
    }

    private static void EmitManagedLog(LogLevel level, string message)
    {
        if (string.IsNullOrEmpty(message))
            return;

        var levelByte = level switch
        {
            LogLevel.Trace => (byte)0,
            LogLevel.Debug => (byte)1,
            LogLevel.Information => (byte)2,
            LogLevel.Warning => (byte)3,
            LogLevel.Error => (byte)4,
            LogLevel.Critical => (byte)5,
            _ => (byte)2
        };
        var messageSpan = message.AsSpan();
        var totalPayloadLength = 1 + Encoding.UTF8.GetByteCount(messageSpan);
        var poolSize = PooledLogPayloadSize;
        byte[]? rented = null;
        nint unmanaged = 0;

        try
        {
            unsafe
            {
                var buffer = totalPayloadLength <= StackLogPayloadThreshold
                    ? stackalloc byte[StackLogPayloadThreshold]
                    : totalPayloadLength <= poolSize
                        ? (rented = ArrayPool<byte>.Shared.Rent(poolSize)).AsSpan(0, poolSize)
                        : new Span<byte>((void*)(unmanaged = Marshal.AllocHGlobal(BrowserSabInterop.LogChunkSize)),
                            BrowserSabInterop.LogChunkSize);

                if (totalPayloadLength <= buffer.Length)
                {
                    buffer[0] = levelByte;
                    var written = Encoding.UTF8.GetBytes(messageSpan, buffer[1..]);
                    BrowserSabInterop.WriteLogPacketFromMemory(
                        BrowserSabInterop.EventLogMessage,
                        (nint)Unsafe.AsPointer(ref buffer[0]),
                        1 + written,
                        BrowserSabInterop.LogFlagBegin | BrowserSabInterop.LogFlagEnd);
                    return;
                }

                buffer[0] = levelByte;
                BrowserSabInterop.WriteLogPacketFromMemory(
                    BrowserSabInterop.EventLogMessage,
                    (nint)Unsafe.AsPointer(ref buffer[0]),
                    1,
                    BrowserSabInterop.LogFlagBegin);

                var encoder = Encoding.UTF8.GetEncoder();
                var remaining = messageSpan;
                while (!remaining.IsEmpty)
                {
                    encoder.Convert(
                        remaining,
                        buffer,
                        false,
                        out var charsUsed,
                        out var bytesUsed,
                        out _);

                    remaining = remaining[charsUsed..];
                    var isFinal = remaining.IsEmpty;
                    BrowserSabInterop.WriteLogPacketFromMemory(
                        BrowserSabInterop.EventLogMessage,
                        (nint)Unsafe.AsPointer(ref buffer[0]),
                        bytesUsed,
                        isFinal ? BrowserSabInterop.LogFlagEnd : 0);
                }
            }
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
            if (unmanaged != 0)
                Marshal.FreeHGlobal(unmanaged);
        }
    }

    private static string EscapeJson(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
            switch (ch)
            {
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    if (char.IsControl(ch))
                        sb.Append("\\u").Append(((int)ch).ToString("x4"));
                    else
                        sb.Append(ch);
                    break;
            }

        return sb.ToString();
    }

    private sealed class BrowserSessionState(PodishContext context, PodishContainerSession session,
        BrowserOpfsVolume? dataVolume = null)
    {
        private readonly Lock _outputLock = new();
        private readonly Queue<(int EventType, byte[] Payload)> _pendingOutputPackets = [];

        public BrowserCheckpointController? Checkpoint { get; init; }
        public PodishContext Context { get; } = context;
        public VirtualDisplayClock? DisplayClock { get; init; }
        public BrowserOpfsVolume? DataVolume { get; } = dataVolume;
        public PodishContainerSession Session { get; } = session;
        public TerminalOutbox Terminal { get; } = new();
        public bool ForcePendingTerminal { get; set; }
        public bool StopRequested { get; set; }
        public int CloseDelayMsForTest { get; set; }
        public BrowserEventDispatcher Dispatcher { get; } = new();
        public int? ExitCode { get; private set; }
        public bool RunStarted { get; private set; }

        public void EnqueueOutput(ReadOnlySpan<byte> payload, int eventType = BrowserSabInterop.EventOutputBytes)
        {
            if (Dispatcher.Emit(BrowserSabQueueKind.Output, eventType, payload) > 0)
            {
                SignalInterrupt(IrqOutputReady);
                return;
            }

            lock (_outputLock)
            {
                _pendingOutputPackets.Enqueue((eventType, payload.ToArray()));
            }
        }

        public int FlushPendingOutput(int maxPackets)
        {
            if (maxPackets <= 0)
                return 0;

            var flushed = 0;
            while (flushed < maxPackets)
            {
                (int EventType, byte[] Payload) packet;
                lock (_outputLock)
                {
                    if (_pendingOutputPackets.Count == 0)
                        break;
                    packet = _pendingOutputPackets.Peek();
                }

                if (Dispatcher.Emit(BrowserSabQueueKind.Output, packet.EventType, packet.Payload) <= 0)
                    break;

                lock (_outputLock)
                {
                    if (_pendingOutputPackets.Count > 0 && ReferenceEquals(_pendingOutputPackets.Peek().Payload, packet.Payload))
                        _pendingOutputPackets.Dequeue();
                }

                flushed++;
            }

            if (flushed > 0)
                SignalInterrupt(IrqOutputReady);

            return flushed;
        }

        public async Task RunUntilExitAsync()
        {
            if (RunStarted)
            {
                ExitCode = await Session.WaitAsync();
                return;
            }

            RunStarted = true;
            try
            {
                ExitCode = await Session.WaitAsync();
            }
            catch
            {
                ExitCode = -1;
            }

            if (CloseDelayMsForTest > 0)
                await Task.Delay(CloseDelayMsForTest);
            // Release the volume before the terminal packet: the page treats that packet
            // as "the guest is gone" and would otherwise announce retention while the
            // flush/close is still running (or has failed). Also releases the OPFS lease
            // if kernel startup failed before mounting /data.
            var storage = PodishExitNotice.CloseVolume(DataVolume, message =>
                EmitDiagnosticLog(LogLevel.Error, message));
            EmitExitPacket(ExitCode ?? -1, storage.Status, storage.Message);
        }

        private const int TerminalDeliveryTimeoutMs = 5000;

        private void EmitExitPacket(int exitCode, byte storageStatus, string message)
        {
            var payload = PodishExitNotice.Build(ControlSessionExited, exitCode, storageStatus, message);
            // Stop and forced-test paths must not wait on the ring at all: the page
            // may terminate the worker while that wait is still running.
            if (StopRequested || ForcePendingTerminal)
            {
                Terminal.Stash(payload);
                EmitDiagnosticLog(LogLevel.Warning,
                    "[exit] terminal packet held for the explicit take path " +
                    (StopRequested ? "(stop requested)" : "(forced)"));
                return;
            }
            // The session has ended, so a packet left in the pending queue has no
            // guaranteed retry. Drain what can be drained and wait for ring space.
            var delivered = TerminalDelivery.Deliver(
                () =>
                {
                    FlushPendingOutput(64);
                    return Dispatcher.Emit(BrowserSabQueueKind.Output, BrowserSabInterop.EventControl,
                        payload) > 0;
                },
                () => BrowserSabInterop.WaitForInterrupt(BrowserSabInterop.IrqOutputDrained, 100),
                () => Environment.TickCount64,
                TerminalDeliveryTimeoutMs);
            if (delivered)
            {
                Terminal.MarkDelivered();
                return;
            }

            // The ring stayed full for the whole retry window. Keep the packet for
            // the explicit take path instead of the session-private queue, whose
            // later drain is not guaranteed once RunUntilExitAsync returns.
            Terminal.Stash(payload);
            EmitDiagnosticLog(LogLevel.Warning,
                "[exit] terminal packet held for the explicit take path after a full ring");
        }
    }
}
