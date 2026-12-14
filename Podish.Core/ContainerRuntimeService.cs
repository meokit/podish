using System.Runtime.InteropServices;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Core.VFS.TTY;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;
using Podish.Core.Networking;
using Podish.Core.Graphics;

namespace Podish.Core;

public sealed class ContainerRunRequest
{
    public const string PulseServerSocketPath = "/run/pulse/native";
    public const string PulseServerEnvVar = "PULSE_SERVER";
    public const string PulseRuntimePathEnvVar = "PULSE_RUNTIME_PATH";
    public const string WaylandDisplaySocketPath = "/run/wayland-0";
    public const string WaylandDisplayEnvVar = "WAYLAND_DISPLAY";
    public const string XdgRuntimeDirEnvVar = "XDG_RUNTIME_DIR";

    public required string RootfsPath { get; init; }
    internal BrowserCheckpointController? BrowserCheckpoint { get; init; }
    internal Func<Stream>? BrowserRestore { get; init; }
    internal Func<KernelRuntime, OverlayCheckpoint?, (SuperBlock Root, OverlayCheckpointRestore? Restored)>? BrowserCheckpointRoot { get; init; }
    public string? CheckpointFile { get; init; }
    public TimeSpan? CheckpointAfter { get; init; }
    public string? RestoreCheckpoint { get; init; }
    public Func<DeviceNumberManager, SuperBlock>? RootFileSystemFactory { get; init; }
    internal Func<KernelRuntime, SuperBlock>? RuntimeRootFileSystemFactory { get; init; }
    public string Hostname { get; init; } = string.Empty;
    public string? ContainerName { get; init; }
    public NetworkMode NetworkMode { get; init; } = NetworkMode.Host;
    public bool Tailscale { get; init; }
    public Action<string>? TailscaleAuthorization { get; init; }
    public string Exe { get; init; } = string.Empty;
    public string[] ExeArgs { get; init; } = Array.Empty<string>();
    public string? WorkingDir { get; init; }
    public string[] Volumes { get; init; } = Array.Empty<string>();
    public string? DataVolume { get; init; }
    public string DataVolumeFormat { get; init; } = "silkfs";
    public long? DataQuotaBytes { get; init; }
    public string[] TmpfsMounts { get; init; } = [];
    public ContainerFileSystemMount[] FileSystemMounts { get; init; } = [];
    public string[] GuestEnvs { get; init; } = Array.Empty<string>();
    public string[] DnsServers { get; init; } = Array.Empty<string>();
    public string? User { get; init; }
    public bool RootfsMode { get; init; }
    public bool UseTty { get; init; }
    public bool Strace { get; init; }
    public bool UseOverlay { get; init; }
    public ContainerFileSystemBackend FileSystemBackend { get; init; } = ContainerFileSystemBackend.Hostfs;
    public required string ContainerId { get; init; }
    public required string Image { get; init; }
    public required string ContainerDir { get; init; }
    public ContainerLogDriver LogDriver { get; init; } = ContainerLogDriver.JsonFile;
    public required ContainerEventStore EventStore { get; init; }
    public PodishTerminalBridge? TerminalBridge { get; init; }
    public ContainerProcessController? ProcessController { get; init; }
    public bool EnableHostConsoleInput { get; init; } = true;
    public IReadOnlyList<PublishedPortSpec> PublishedPorts { get; init; } = Array.Empty<PublishedPortSpec>();
    public bool UseEngineInit { get; init; }
    public long? MemoryQuotaBytes { get; init; }
    public int AArch64VirtualCpuCount { get; init; } = 1;
    public string[] CpuOptions { get; init; } = [];
    public string? GuestStatsExportDir { get; init; }
    public bool EnablePulseServer { get; init; }
    public bool EnableWaylandServer { get; init; }
    public int WaylandDesktopWidth { get; init; } = 1024;
    public int WaylandDesktopHeight { get; init; } = 768;
    public uint WaylandScale120 { get; init; } = 120;
    public string? WaylandCompositorLibrary { get; init; }
    public FramebufferDevice? Framebuffer { get; init; }
    public bool EnableGles { get; init; }
    public bool EnableKmsDrm { get; init; }
    public bool UseGuestKmsLibraries { get; init; }
    public bool EnableAndroidBinder { get; init; }
    public bool EnableSharedGpuBacking { get; init; }
    public KmsEglWindow? KmsWindow { get; init; }
    public VirtualConsoleInput? KmsInput { get; init; }
    public VirtualDrmScanout? CompositorScanout { get; init; }
    internal KmsEglOutput? CompositorTextures { get; init; }
    public string? AngleLibraryDirectory { get; init; }
    public string? GlesGuestLibraryDirectory { get; init; }
    public bool MountRunTmpfs { get; init; }
    public int RunTmpfsUid { get; init; }
    public int RunTmpfsGid { get; init; }
    public int RunTmpfsMode { get; init; } = 0x41FF;
    public ushort? TerminalRows { get; init; }
    public ushort? TerminalCols { get; init; }
    public Action<KernelRuntime, KernelScheduler, UTSNamespace?, int>? ConfigureVirtualDaemons { get; init; }
    internal Func<int, ICheckpointVirtualDaemon>? CheckpointWaylandFactory { get; init; }
    internal Action<KernelRuntime, KernelScheduler>? ConfigureCheckpointWaylandInput { get; init; }
    internal Action<SuperBlock>? TestSuperBlockObserver { get; init; }
}

public enum ContainerFileSystemBackend
{
    Hostfs,
    Tmpfs,
    Silkfs,
    OverlayTmpfs,
    OverlaySilkfs,
    Layerfs
}

public sealed class ContainerRuntimeService
{
    // Opt-in for the source-built mandatory-filter image: Native takes it from the
    // host environment, the Browser worker from a page query (?strictIdentityCaps=1)
    // that sets the same variable. The page-level form belongs to the visitor's own
    // guest, grants no host capability, and is not an image or APK property.
    internal static bool StrictIdentityCapabilitiesEnabled =>
        Environment.GetEnvironmentVariable("PODISH_ANDROID_STRICT_IDENTITY_CAPS") == "1";

    // The delegation is only meaningful for a guest that also enables the Android
    // service set: CredentialService.InitializeCredentials ANDs the two again
    // (`androidServices && strictIdentityCapabilities`). Keep the conjunction here
    // too so a future caller that reads the resolved property directly cannot
    // silently drop the binder constraint.
    internal static bool StrictIdentityCapabilitiesFor(bool androidBinder) =>
        androidBinder && StrictIdentityCapabilitiesEnabled;

    private readonly ILogger _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Func<IPortForwardManager> _portForwardManagerFactory;
    private IPortForwardManager? _portForwardManager;

    public ContainerRuntimeService(ILogger logger, ILoggerFactory loggerFactory)
        : this(logger, loggerFactory, () => new PortForwardManager(loggerFactory))
    {
    }

    internal ContainerRuntimeService(ILogger logger, ILoggerFactory loggerFactory,
        Func<IPortForwardManager> portForwardManagerFactory)
    {
        _logger = logger ?? NullLogger.Instance;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _portForwardManagerFactory = portForwardManagerFactory
                                     ?? throw new ArgumentNullException(nameof(portForwardManagerFactory));
    }

    public async Task<int> RunAsync(ContainerRunRequest request)
    {
        await Task.CompletedTask;
        if (request.Tailscale && (request.CheckpointFile != null || request.CheckpointAfter != null || request.RestoreCheckpoint != null))
            throw new ContainerConfigurationException("Checkpoints do not support Tailscale networking.");
        if (request.Tailscale && (request.NetworkMode != NetworkMode.Private || OperatingSystem.IsBrowser()))
        {
            Console.Error.WriteLine("Native Tailscale requires private network mode.");
            return 125;
        }
        NativeTailnetSession? tailnet = null;
        if (request.Tailscale)
        {
            try
            {
                // Authorize before entering raw terminal mode or starting the
                // guest, so the URL never enters guest stdout/container logs.
                tailnet = NativeTailnetSession.ConnectAsync(request.TailscaleAuthorization ??
                    (url => Console.Error.WriteLine($"Authorize this temporary Podish device: {url}")))
                    .GetAwaiter().GetResult();
            }
            catch (InvalidOperationException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 125;
            }
        }
        using var tailnetOwner = tailnet;
        using var memoryContext = new MemoryRuntimeContext { UseAndroidAddressLayout = request.EnableAndroidBinder };

        var scheduler = new KernelScheduler(request.AArch64VirtualCpuCount);
        scheduler.LoggerFactory = _loggerFactory;

        TtyDiscipline? ttyDiag = null;
        KernelRuntime? runtime = null;
        IDisposable? immutableLayerProvider = null;
        IDisposable? dataVolumeLease = null;
        Stream? stdinStream = null;
        CancellationTokenSource? inputCts = null;
        Task? inputTask = null;
        PosixSignalRegistration? sigwinch = null;
        ITtyDriver? driver = null;
        EventHandler? processExitHandler = null;
        ConsoleCancelEventHandler? cancelKeyPressHandler = null;
        var rawModeEnabled = false;
        var hostInputEnabled = request.UseTty && request.EnableHostConsoleInput;
        var stdinIsConsole = hostInputEnabled && !Console.IsInputRedirected;

        using var logSink = CreateContainerLogSink(request.LogDriver, request.ContainerDir, _loggerFactory);
        var publishedPorts = request.PublishedPorts ?? Array.Empty<PublishedPortSpec>();

        // Always create a driver + discipline so all I/O routes through ITtyDriver.
        // In TTY mode this provides line discipline, echo, signals, etc.
        // In non-TTY mode it acts as a passthrough to the driver's Write().
        driver = request.TerminalBridge != null
            ? new BridgeTtyDriver(request.TerminalBridge, logSink, scheduler)
            : new ConsoleTtyDriver(logSink);
        var broadcaster = new SchedulerSignalBroadcaster(scheduler);
        ttyDiag = new TtyDiscipline(driver, broadcaster, _loggerFactory.CreateLogger<TtyDiscipline>(), scheduler);
        if (driver is ConsoleTtyDriver consoleDriver)
            consoleDriver.BindTty(ttyDiag);
        if (request.TerminalBridge != null)
            request.TerminalBridge.BindTty(ttyDiag);
        if (OperatingSystem.IsBrowser() && !request.UseTty)
            ttyDiag.CloseInput();

        if (hostInputEnabled)
        {
            var tty = ttyDiag!;
            if (OperatingSystem.IsWindows())
            {
                stdinStream = Console.OpenStandardInput();
            }
            else
            {
                stdinStream = new FileStream(new SafeFileHandle(0, false), FileAccess.Read);
            }

            if (stdinIsConsole && !OperatingSystem.IsBrowser())
            {
                var res = HostTermios.EnableRawMode(0);
                if (res != 0) Console.Error.WriteLine($"Warning: Failed to enable raw mode: {res}");
                rawModeEnabled = res == 0;

                void RawModeCleanup()
                {
                    if (!rawModeEnabled)
                        return;

                    try
                    {
                        HostTermios.DisableRawMode(0);
                    }
                    catch
                    {
                    }
                }

                // Keep a last-resort restore path for abrupt process termination.
                processExitHandler = (_, _) => RawModeCleanup();
                cancelKeyPressHandler = (_, _) =>
                {
                    RawModeCleanup();
                    // Don't cancel — let the default SIGINT handling terminate the process.
                };
                AppDomain.CurrentDomain.ProcessExit += processExitHandler;
                Console.CancelKeyPress += cancelKeyPressHandler;

                // Windows: redirect Ctrl+C as raw 0x03 input to guest
                if (OperatingSystem.IsWindows())
                {
                    Console.TreatControlCAsInput = true;
                }
            }

            inputCts = new CancellationTokenSource();
            inputTask = Task.Run(() => InputLoop(tty, stdinStream, inputCts.Token, stdinIsConsole));

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                try
                {
                    if (!Console.IsOutputRedirected)
                        tty.InitializeWindowSize((ushort)Console.WindowHeight, (ushort)Console.WindowWidth);


                    sigwinch = PosixSignalRegistration.Create(PosixSignal.SIGWINCH, context =>
                    {
                        context.Cancel = true;
                        try
                        {
                            if (!Console.IsOutputRedirected)
                                tty.Device.EnqueueResize(Console.WindowHeight, Console.WindowWidth);
                        }
                        catch
                        {
                        }
                    });
                }
                catch
                {
                }
        }

        INetworkBackend? networkBackend = null;
        ContainerNetworkContext? networkContext = null;
        IDisposable? browserTunnel = null;
        var effectiveNetworkMode = request.NetworkMode;
        var effectiveDnsServers = request.DnsServers;
        var actualExe = string.IsNullOrEmpty(request.Exe)
            ? ContainerLaunchSpecResolver.DefaultShellPath
            : request.Exe;
        var initProcessStarted = false;
        GuestCheckpointSnapshot? restoreSnapshot = null;
        GuestProcessGraphSnapshot? restoreGraphSnapshot = null;
        RestoredGuestProcessGraph? restoredGraph = null;
        VirtualDaemonRegistry? checkpointDaemons = null;
        OverlayCheckpointRestore? restoredRootOverlay = null;
        bool browserCheckpoint = request.BrowserCheckpoint != null;
        bool overlayCheckpointProfile = browserCheckpoint || !request.RootfsMode &&
            request.FileSystemBackend == ContainerFileSystemBackend.OverlayTmpfs;
        bool privateAndroidCheckpoint = overlayCheckpointProfile && request.EnableAndroidBinder &&
            request.NetworkMode == NetworkMode.Private;
        ContainerCheckpointFile.Configuration? restoredCheckpointConfig = null;
        string? checkpointHostname = null, checkpointHosts = null, checkpointResolv = null;
        bool checkpointNetworkConfigReady = false;
        CheckpointControl? checkpointControl = null;
        CheckpointMountBaseline? checkpointMountBaseline = null;
        byte[]? checkpointMountDigest = null;
        Exception? checkpointMountError = null;
        bool checkpointSaved = false;
        uint browserNetworkGeneration = 0;
        TaskCompletionSource? browserCapturePending = null;
        using var checkpointCancellation = new CancellationTokenSource();
        var startupPhase = "bootstrap";
        AngleDevice? gles = null;
#if PODISH_NATIVE_VULKAN
        DirectVulkanDevice? directVulkan = null;
#endif
        try
        {
            if (request.CheckpointFile != null || request.CheckpointAfter != null || request.RestoreCheckpoint != null)
            {
                if (OperatingSystem.IsBrowser() || OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException("Live checkpoint publication requires a native POSIX host.");
                if (request.CheckpointFile == null && request.CheckpointAfter != null ||
                    (request.CheckpointAfter < TimeSpan.Zero || request.CheckpointAfter > TimeSpan.FromMilliseconds(int.MaxValue)) ||
                    (!overlayCheckpointProfile && (!request.RootfsMode ||
                     request.FileSystemBackend != ContainerFileSystemBackend.Hostfs || request.UseOverlay)) ||
                    request.RootFileSystemFactory != null || request.RuntimeRootFileSystemFactory != null || request.UseTty ||
                    request.TerminalBridge != null || request.UseEngineInit ||
                    request.Volumes.Length != 0 || request.TmpfsMounts.Length != 0 ||
                    request.FileSystemMounts.Length != 0 || request.DataVolume != null ||
                    (request.NetworkMode != NetworkMode.Host && !privateAndroidCheckpoint) ||
                    publishedPorts.Count != 0 || request.EnablePulseServer || request.ConfigureVirtualDaemons != null ||
                    request.Framebuffer != null || request.KmsWindow != null ||
                    (request.EnableWaylandServer ? !overlayCheckpointProfile || request.CheckpointWaylandFactory == null :
                        request.CompositorScanout != null || request.CompositorTextures != null || request.EnableKmsDrm))
                    throw new ContainerConfigurationException("Live checkpoint requires direct Hostfs or OCI overlay-tmpfs, and no extra mounts, TTY, published ports or standalone KMS/Framebuffer. Wayland requires an OCI overlay checkpoint compositor. Private networking requires Android OCI overlay-tmpfs.");
            }

            if (request.RestoreCheckpoint != null || request.BrowserRestore != null)
            {
                // The display thread can enqueue its initial flip as soon as the card attaches.
                request.CompositorScanout?.SetSubmissionsPaused(true);
                using var checkpointInput = request.BrowserRestore != null ? request.BrowserRestore() : File.OpenRead(request.RestoreCheckpoint!);
                if (checkpointInput.Length > ContainerCheckpointFile.MaximumFileBytes)
                    throw new InvalidDataException("Checkpoint file exceeds the size limit.");
                restoredCheckpointConfig = ContainerCheckpointFile.VerifyHeader(checkpointInput,
                    ContainerCheckpointFile.Current(request), out bool processGraph, out bool compressed);
                using var compressedPayload = compressed ? CompressedCheckpointPayload.Open(checkpointInput,
                    ContainerCheckpointFile.MaximumFileBytes, ContainerCheckpointFile.MaximumUncompressedBytes) : null;
                Stream payload = compressedPayload ?? (Stream)checkpointInput;
                if (processGraph)
                {
                    restoreGraphSnapshot = GuestProcessGraphSnapshot.Read(payload);
                    restoreSnapshot = restoreGraphSnapshot.Processes?.FirstOrDefault(record =>
                        record?.State?.Process?.Pid == restoreGraphSnapshot.MainPid)?.State ??
                        throw new InvalidDataException("Checkpoint main process is missing.");
                }
                else restoreSnapshot = GuestCheckpointSnapshot.Read(payload);
                compressedPayload?.Complete();
                if ((restoreGraphSnapshot?.RootOverlay != null) != overlayCheckpointProfile)
                    throw new InvalidDataException("Checkpoint filesystem backend differs from the current run.");
                if ((restoreGraphSnapshot?.PrivateNetwork?.AggregateCursor != null) != privateAndroidCheckpoint)
                    throw new InvalidDataException("Checkpoint private network mode differs from the current run.");
                if (request.EnableWaylandServer ? restoreGraphSnapshot?.VirtualDaemons?.Count != 1 :
                    restoreGraphSnapshot?.VirtualDaemons is { Count: > 0 })
                    throw new InvalidDataException("Checkpoint Wayland companion does not match the current run.");
                if (restoreSnapshot.Engine == null || restoreSnapshot.Engine.Architecture is not (GuestArchitecture.I386 or GuestArchitecture.AArch64))
                    throw new InvalidDataException("Checkpoint has an unsupported guest architecture.");
                // Validate against the source topology before remapping removed CPUs during restore.
                static void ValidateSourceCpu(CheckpointTask? task, int count)
                {
                    if (task == null || task.LastVirtualCpu < 0 || task.LastVirtualCpu >= count)
                        throw new InvalidDataException("Invalid checkpoint task CPU index.");
                }
                if (restoreGraphSnapshot != null)
                {
                    if (restoreGraphSnapshot.Processes == null) throw new InvalidDataException("Missing checkpoint processes.");
                    foreach (var process in restoreGraphSnapshot.Processes)
                    {
                        ValidateSourceCpu(process?.State?.Task, restoredCheckpointConfig.VirtualCpuCount);
                        if (process?.Threads == null) throw new InvalidDataException("Missing checkpoint threads.");
                        foreach (var thread in process.Threads)
                            ValidateSourceCpu(thread?.Task, restoredCheckpointConfig.VirtualCpuCount);
                    }
                }
                else ValidateSourceCpu(restoreSnapshot.Task, restoredCheckpointConfig.VirtualCpuCount);
                if (request.EnableAndroidBinder && restoreSnapshot.Engine.Architecture != GuestArchitecture.AArch64)
                    throw new InvalidDataException("Binder checkpoint restoration requires an AArch64 guest.");
            }

            // The host's Tailscale resolver (100.100.100.100) belongs to its
            // identity, not the independently enrolled guest. Do not inherit it
            // or host search domains when choosing automatic Native DNS servers.
            if (tailnet != null && effectiveDnsServers.Length == 0)
            {
                effectiveDnsServers = SelectNativeTailnetDnsServers(GetResolvedUpstreamDnsServers(
                    [], effectiveNetworkMode, ReadHostResolvConfLines(), GetHostDnsServersFromNetworkInterfaces()),
                    request.EnableAndroidBinder);
            }

            var hasRootFileSystemFactory = request.RuntimeRootFileSystemFactory != null || request.RootFileSystemFactory != null;
            if (!hasRootFileSystemFactory && !Directory.Exists(request.RootfsPath))
            {
                Console.Error.WriteLine($"[Podish Error] RootFS path not found: {request.RootfsPath}");
                request.EventStore.Append(new ContainerEvent(DateTimeOffset.UtcNow, "container-exit",
                    request.ContainerId,
                    request.Image, 1,
                    "rootfs not found"));
                return 1;
            }

            if (request.MemoryQuotaBytes is { } quotaBytes &&
                quotaBytes < ContainerMemoryLimits.MinimumMemoryQuotaBytes)
            {
                var message =
                    $"memory quota must be at least {ContainerMemoryLimits.MinimumMemoryQuotaBytes / (1024 * 1024)}M";
                Console.Error.WriteLine($"[Podish Error] {message}");
                request.EventStore.Append(new ContainerEvent(DateTimeOffset.UtcNow, "container-exit",
                    request.ContainerId,
                    request.Image, 1,
                    message));
                return 1;
            }

            if (request.MemoryQuotaBytes.HasValue)
                memoryContext.MemoryQuotaBytes = request.MemoryQuotaBytes.Value;

            try
            {
                memoryContext.ConfigureCpu(request.CpuOptions);
            }
            catch (ArgumentException ex)
            {
                throw new ContainerConfigurationException(ex.Message);
            }
            runtime = KernelRuntime.BootstrapBare(request.Strace, ttyDiag, memoryContext, initializeVdso: false);
            runtime.Syscalls.Framebuffer = request.Framebuffer;
            scheduler.Runtime = runtime;
            runtime.EnableGuestStatsCollection = !string.IsNullOrWhiteSpace(request.GuestStatsExportDir);

            if (effectiveNetworkMode == NetworkMode.Private)
                networkBackend = new PrivateNetworkBackend(new DummySwitch(), OperatingSystem.IsBrowser()
                    ? NetworkNamespaceTransport.Tunnel : NetworkNamespaceTransport.Nat);
            else
                networkBackend = new HostNetworkBackend();

            if (effectiveNetworkMode == NetworkMode.Private)
            {
                networkContext = networkBackend.CreateContainerNetwork(new ContainerNetworkSpec
                    { ContainerId = request.ContainerId });
                if (networkContext.Namespace.Transport == NetworkNamespaceTransport.Nat)
                {
                    networkContext.Namespace.Tailnet = tailnet;
                    ConfigureAndroidPrivateEgress(networkContext.Namespace.EgressPolicy,
                        request.EnableAndroidBinder);
                    var upstreamDns = GetResolvedUpstreamDnsServers(effectiveDnsServers, effectiveNetworkMode,
                        ReadHostResolvConfLines(), GetHostDnsServersFromNetworkInterfaces());
                    ConfigurePrivateGatewayDns(networkContext.Namespace.EgressPolicy, networkContext.PrivateIpv4,
                        networkContext.Namespace.PrefixLength, upstreamDns);
                    if (publishedPorts.Count > 0)
                    {
                        _portForwardManager ??= _portForwardManagerFactory();
                        _portForwardManager.Start(networkContext, publishedPorts);
                    }
                }
                else if (publishedPorts.Count > 0)
                    throw new ContainerConfigurationException("Browser tunnel does not support host port publishing.");

                runtime.Syscalls.SetPrivateNetNamespace(networkContext.SharedNamespace);
            }

            runtime.Syscalls.NetworkMode = effectiveNetworkMode;
            ApplyGuestDns(runtime.Syscalls.GuestNetworkState, effectiveDnsServers,
                request.EnableAndroidBinder);
            if (networkContext?.Namespace.Transport == NetworkNamespaceTransport.Tunnel)
            {
                // The container owner installs the default in GuestNetworkState;
                // its mutation projects the selected default to smoltcp. No
                // host DNS/NAT or implicit fallback is involved.
                var ns = networkContext.Namespace;
                var gateway = GuestNetworkState.DeriveGateway(networkContext.PrivateIpv4, ns.PrefixLength)
                              ?? throw new InvalidOperationException("No tunnel gateway address.");
                var rc = runtime.Syscalls.GuestNetworkState.AddRoute(new NetworkRouteEntry
                {
                    Table = LinuxConstants.RT_TABLE_MAIN,
                    DestinationPrefixLength = 0,
                    Gateway = gateway,
                    OutputInterfaceIndex = 2,
                    Scope = LinuxConstants.RT_SCOPE_UNIVERSE,
                    Protocol = LinuxConstants.RTPROT_BOOT,
                    Flags = LinuxConstants.RTF_GATEWAY
                }, exclusive: true);
                if (rc != 0) throw new InvalidOperationException($"Tunnel default route failed: {rc}");
                browserTunnel = BrowserSchedulerHostBridge.AttachTunnel(ns);
            }
            var fsBackend = hasRootFileSystemFactory
                ? ContainerFileSystemBackend.Hostfs
                : request.FileSystemBackend == ContainerFileSystemBackend.Hostfs && request.UseOverlay
                    ? ContainerFileSystemBackend.OverlaySilkfs
                    : request.FileSystemBackend;
            var nativeAndroidBoot = !OperatingSystem.IsBrowser() && request.EnableAndroidBinder &&
                                    request.Exe == "/init" && request.ExeArgs.Contains("androidboot.podish=1");
            var separatedAndroid = request.EnableAndroidBinder &&
                (request.DataVolume?.EndsWith(":/data", StringComparison.Ordinal) == true ||
                 request.FileSystemMounts.Any(m => m.GuestPath == "/data"));
            // The native virtual KMS compositor creates its guest sysfs
            // hierarchy before init, unlike Browser software Wayland. On
            // immutable Android rootfs, give it an empty writable boot-only
            // /sys mount rather than trying to mutate the source image.
            var nativeGraphicsSysfs = separatedAndroid && !OperatingSystem.IsBrowser() &&
                                      (request.EnableKmsDrm || request.CompositorScanout != null);
            if (separatedAndroid && !hasRootFileSystemFactory && fsBackend != ContainerFileSystemBackend.Layerfs)
                throw new ContainerConfigurationException("Persistent Android /data requires an immutable layerfs root.");
            if (fsBackend is ContainerFileSystemBackend.OverlaySilkfs or ContainerFileSystemBackend.OverlayTmpfs)
            {
                if (!TryCreateLayerLower(runtime.DeviceNumbers, request.RootfsPath, out var layerLowerSb,
                        out var layerProvider,
                        out var layerError, memoryContext: runtime.MemoryContext, nativeAndroidBoot: nativeAndroidBoot))
                {
                    Console.Error.WriteLine($"[Podish Error] {layerError}");
                    request.EventStore.Append(new ContainerEvent(DateTimeOffset.UtcNow, "container-exit",
                        request.ContainerId, request.Image, 1,
                        layerError));
                    return 1;
                }

                immutableLayerProvider = layerProvider;
                var overlayType = FileSystemRegistry.Get("overlay")
                                  ?? throw new InvalidOperationException("overlay is not registered");
                SuperBlock overlaySb;
                string upperDirName;
                if (restoreGraphSnapshot?.RootOverlay is { } overlayState)
                {
                    var tmpfsType = FileSystemRegistry.Get("tmpfs") ?? throw new InvalidOperationException("tmpfs is not registered");
                    restoredRootOverlay = overlayState.Restore([(LayerSuperBlock)layerLowerSb!], overlayType,
                        tmpfsType, runtime.DeviceNumbers, runtime.MemoryContext);
                    request.TestSuperBlockObserver?.Invoke(restoredRootOverlay.Upper.SuperBlock);
                    overlaySb = restoredRootOverlay.SuperBlock;
                    upperDirName = "tmpfs-upper";
                }
                else
                {
                    var (upperSb, directoryName) = CreateOverlayUpper(runtime, request, fsBackend);
                    request.TestSuperBlockObserver?.Invoke(upperSb);
                    overlaySb = overlayType.CreateFileSystem(runtime.DeviceNumbers, runtime.MemoryContext).ReadSuper(overlayType, 0,
                        "root_overlay", new OverlayMountOptions { Lower = layerLowerSb!, Upper = upperSb });
                    upperDirName = directoryName;
                }
                request.TestSuperBlockObserver?.Invoke(overlaySb);
                runtime.Syscalls.MountRoot(overlaySb, new SyscallManager.RootMountOptions
                {
                    Source = "overlay",
                    FsType = "overlay",
                    Options = $"rw,relatime,lowerdir=/,upperdir=/{upperDirName},workdir=/work"
                });
                runtime.Syscalls.MountStandardDev(ttyDiag);
                runtime.Syscalls.MountStandardProc();
                runtime.Syscalls.MountStandardShm();
                runtime.Syscalls.CreateStandardTmp();
            }
            else
            {
                SuperBlock rootSb;
                string fsType;
                string source;

                if (hasRootFileSystemFactory)
                {
                    if (request.BrowserCheckpointRoot != null)
                    {
                        var root = request.BrowserCheckpointRoot(runtime, restoreGraphSnapshot?.RootOverlay);
                        rootSb = root.Root;
                        restoredRootOverlay = root.Restored;
                    }
                    else
                        rootSb = request.RuntimeRootFileSystemFactory != null
                            ? request.RuntimeRootFileSystemFactory(runtime)
                            : request.RootFileSystemFactory!(runtime.DeviceNumbers);
                    fsType = rootSb.Type?.Name ?? "tmpfs";
                    source = request.RootfsPath;
                }
                else if (fsBackend == ContainerFileSystemBackend.Layerfs)
                {
                    if (!TryCreateLayerLower(runtime.DeviceNumbers, request.RootfsPath, out var layerLowerSb,
                            out immutableLayerProvider, out var layerError, repairIndexes: false,
                            memoryContext: runtime.MemoryContext, androidBootStorage: separatedAndroid,
                            nativeGraphicsSysfs: nativeGraphicsSysfs, nativeAndroidBoot: nativeAndroidBoot))
                        throw new ContainerConfigurationException(layerError);

                    rootSb = layerLowerSb!;
                    fsType = "layerfs";
                    source = request.RootfsPath;
                }
                else if (fsBackend is ContainerFileSystemBackend.Tmpfs or ContainerFileSystemBackend.Silkfs)
                {
                    rootSb = CreateMaterializedImageRoot(runtime, request, fsBackend);
                    fsType = rootSb.Type?.Name ?? fsBackend.ToString().ToLowerInvariant();
                    source = request.RootfsPath;
                }
                else
                {
                    var hostType = FileSystemRegistry.Get("hostfs")
                                   ?? throw new InvalidOperationException("hostfs is not registered");
                    rootSb = hostType.CreateFileSystem(runtime.DeviceNumbers)
                        .ReadSuper(hostType, 0, request.RootfsPath, null);
                    fsType = "hostfs";
                    source = request.RootfsPath;
                }

                if (separatedAndroid && fsType != "layerfs")
                    throw new ContainerConfigurationException("Persistent Android /data requires an immutable layerfs root.");

                request.TestSuperBlockObserver?.Invoke(rootSb);
                runtime.Syscalls.MountRoot(rootSb, new SyscallManager.RootMountOptions
                {
                    Source = source,
                    FsType = fsType,
                    Options = fsType == "layerfs" ? "ro,relatime" : "rw,relatime"
                });
                if (fsType == "layerfs")
                {
                    _ = ContainerStorageMounts.ResolveMountTarget(runtime, "/dev");
                    _ = ContainerStorageMounts.ResolveMountTarget(runtime, "/proc");
                }
                runtime.Syscalls.MountStandardDev(ttyDiag, ensureMountPoint: fsType != "layerfs");
                runtime.Syscalls.MountStandardProc(ensureMountPoint: fsType != "layerfs");
                runtime.Syscalls.MountStandardShm();
            }

            startupPhase = "mount-storage";
            // Independent persistent stores and temporary filesystems are mounted
            // after the root but before explicit host shares or guest execution.
            // Runtime supplied SuperBlocks permit a browser storage adapter without
            // exposing host paths to the browser.
            try
            {
                var managedMounts = new List<ContainerFileSystemMount>(request.FileSystemMounts);
                managedMounts.AddRange(request.TmpfsMounts.Select(ContainerStorageMounts.Tmpfs));
                if (separatedAndroid)
                    managedMounts.AddRange(AndroidBootStorage.Mounts(runtime, nativeGraphicsSysfs));
                NativeDataVolume? nativeVolume = null;
                if (request.DataVolumeFormat != "silkfs")
                    throw new ContainerConfigurationException("Data volume format must be silkfs.");
                if (request.DataVolume != null)
                    nativeVolume = NativeDataVolume.Parse(request.DataVolume, request.ContainerDir);
                var dataQuota = ContainerStorageMounts.ResolveNativeDataQuotaBytes(nativeVolume, request.EnableAndroidBinder,
                    request.DataQuotaBytes);
                if (nativeVolume.HasValue)
                    managedMounts.Add(ContainerStorageMounts.SilkFs(nativeVolume.Value, dataQuota, request.EnableAndroidBinder));

                ContainerStorageMounts.ValidateTargets(managedMounts.Select(mount => mount.GuestPath));
                foreach (var mount in managedMounts)
                    _ = ContainerStorageMounts.ResolveMountTarget(runtime, mount.GuestPath);
                if (request.MountRunTmpfs && managedMounts.Any(mount =>
                        ContainerStorageMounts.TargetsOverlap(mount.GuestPath, "/run")))
                    throw new ContainerConfigurationException("Duplicate /run tmpfs mount.");
                if (managedMounts.Count != 0)
                    foreach (var hostVolume in request.Volumes)
                    {
                        var parts = hostVolume.Split(':');
                        if (parts.Length < 2) continue;
                        var hostMountTarget = ContainerStorageMounts.ValidateGuestPath(parts[1]);
                        if (managedMounts.Any(mount =>
                                ContainerStorageMounts.TargetsOverlap(mount.GuestPath, hostMountTarget)))
                            throw new ContainerConfigurationException("A host share must be separate from managed mounts.");
                    }

                if (nativeVolume is { } volume)
                    dataVolumeLease = ContainerStorageMounts.AcquireVolumeLease(volume.StorePath);

                foreach (var mount in managedMounts)
                    ContainerStorageMounts.Mount(runtime, mount);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or PlatformNotSupportedException)
            {
                throw new ContainerConfigurationException(ex.Message);
            }

            if (request.EnableAndroidBinder)
            {
                runtime.Syscalls.RegisterAndroidBinderDevices();
                runtime.Syscalls.RegisterAndroidDmaHeap();
                runtime.Syscalls.RegisterAndroidEntropyDevice();
                runtime.Syscalls.RegisterGuestKmsg();
            }

            foreach (var vol in request.Volumes)
            {
                var parts = vol.Split(':');
                if (parts.Length < 2)
                {
                    _logger.LogWarningDeferred("Invalid volume format: {Volume}. Expected /host/path:/guest/path[:ro]", $"{vol}");
                    continue;
                }

                var hostPath = parts[0];
                var guestPath = parts[1];
                var readOnly = parts.Length > 2 && parts[2] == "ro";

                if (!Directory.Exists(hostPath) && !File.Exists(hostPath))
                {
                    _logger.LogWarningDeferred("Host path does not exist, skipping mount: {HostPath}", $"{hostPath}");
                    continue;
                }

                var hostInfo = new DirectoryInfo(hostPath);
                if (hostInfo.LinkTarget != null)
                {
                    var resolved = hostInfo.ResolveLinkTarget(true);
                    if (resolved != null)
                        hostPath = resolved.FullName;
                }

                _logger.LogInformationDeferred("Mounting {HostPath} at {GuestPath} (ro: {ReadOnly})", $"{hostPath}{guestPath}{readOnly}");
                runtime.Syscalls.MountHostfs(hostPath, guestPath, readOnly);
            }

            if (request.MountRunTmpfs)
                runtime.Syscalls.MountStandardRun(request.RunTmpfsUid, request.RunTmpfsGid, request.RunTmpfsMode);

            if (request.CheckpointFile != null || request.BrowserCheckpoint != null || restoreSnapshot != null)
                checkpointControl = CheckpointControl.Mount(runtime.Syscalls);
            if (request.CheckpointWaylandFactory != null)
            {
                checkpointDaemons = new VirtualDaemonRegistry(runtime.Syscalls, scheduler);
                request.ConfigureCheckpointWaylandInput?.Invoke(runtime, scheduler);
            }

            startupPhase = "mount-graphics";
            bool independentBacking = OperatingSystem.IsMacOS() &&
                (request.EnableSharedGpuBacking || SharedGpuBackingDevice.Enabled);
            bool linearWayland = independentBacking && request.EnableWaylandServer &&
                                 request.EnableSharedGpuBacking && request.CompositorScanout == null &&
                                 request.CompositorTextures == null;
            if (request.EnableGles && request.EnableWaylandServer &&
                Environment.GetEnvironmentVariable(HostGlLibrary.BackendEnvironment) == "zink" && !linearWayland)
                throw new ContainerConfigurationException("Direct Host Zink Wayland requires the independent Vulkan compositor and shared GPU backing.");
            if (independentBacking)
                runtime.Syscalls.RegisterVirtualCharacterDevice(SharedGpuBackingDevice.Name, sb => new SharedGpuBackingDevice(sb));
            if (request.EnableGles || request.EnableKmsDrm || request.CompositorScanout != null)
            {
                gles = ContainerGraphics.Mount(runtime.Syscalls, scheduler, request.Framebuffer, request.KmsInput,
                    request.EnableGles, request.EnableKmsDrm, request.KmsWindow, request.CompositorScanout,
                    request.CompositorTextures, _logger, request.AngleLibraryDirectory, linearWayland: linearWayland);
            }

#if PODISH_NATIVE_VULKAN
            // Explicit KosmicKrisp opt-in. No native Vulkan driver fallback.
            if (!OperatingSystem.IsBrowser() &&
                Environment.GetEnvironmentVariable(DirectVulkanDevice.LibraryEnvironment) is { Length: > 0 } kosmicKrispLibrary)
            {
                directVulkan = new DirectVulkanDevice(kosmicKrispLibrary, _logger, nativeBufferBackingAvailable: independentBacking);
                directVulkan.Mount(runtime.Syscalls);
            }
#endif

            startupPhase = "mount-network-sysfs";
            try
            {
                ContainerNetworkDiscovery.Mount(runtime.Syscalls, effectiveNetworkMode, networkContext?.Namespace);
            }
            catch (Exception ex)
            {
                // Interface discovery is best effort: a minimal rootfs must still start.
                _logger.LogWarning(ex, "Failed to publish the /sys/class/net discovery hierarchy.");
            }

            try
            {
                _logger.LogInformation("Building hidden config tmpfs for generated network configuration.");
                var configMountHandle = new MountFile(runtime.Syscalls.CreateDetachedTmpfsMount("podish-config"));
                var configMount = configMountHandle.Mount;
                try
                {
                    checkpointHostname = restoredCheckpointConfig != null ? restoredCheckpointConfig.HostnameContent :
                        !string.IsNullOrWhiteSpace(request.Hostname) ? BuildHostnameFileContent(request.Hostname) : null;
                    checkpointHosts = restoredCheckpointConfig != null ? restoredCheckpointConfig.HostsContent :
                        !string.IsNullOrWhiteSpace(request.Hostname) ? BuildHostsFileContent(request.Hostname, request.ContainerName) : null;
                    checkpointResolv = restoredCheckpointConfig?.ResolvContent ?? BuildResolvConfContent(effectiveDnsServers, effectiveNetworkMode);
                    if (checkpointHostname != null)
                        runtime.Syscalls.WriteFileInDetachedMount(configMount!, "hostname", Encoding.UTF8.GetBytes(checkpointHostname));
                    if (checkpointHosts != null)
                        runtime.Syscalls.WriteFileInDetachedMount(configMount!, "hosts", Encoding.UTF8.GetBytes(checkpointHosts));
                    runtime.Syscalls.WriteFileInDetachedMount(configMount!, "resolv.conf", Encoding.UTF8.GetBytes(checkpointResolv));
                    _logger.LogInformation("Bind-mounting generated network config into /etc/*.");
                    if (checkpointHostname != null) runtime.Syscalls.BindMountSubtree(configMount!, "hostname", "/etc/hostname");
                    if (checkpointHosts != null) runtime.Syscalls.BindMountSubtree(configMount!, "hosts", "/etc/hosts");
                    runtime.Syscalls.BindMountSubtree(configMount!, "resolv.conf", "/etc/resolv.conf");
                    checkpointNetworkConfigReady = true;
                }
                finally
                {
                    configMountHandle.Close();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to build and bind generated container network configuration files.");
                if (restoreSnapshot != null)
                    throw new ContainerConfigurationException("Cannot recreate checkpoint network configuration mounts: " + ex.Message);
            }

            var fullArgs = new[] { actualExe }.Concat(request.ExeArgs).ToArray();

            startupPhase = "resolve-user";
            var requestedUser = string.IsNullOrWhiteSpace(request.User)
                ? request.RootfsMode
                    ? null
                    : ContainerUserResolver.TryReadImageConfigUser(request.RootfsPath)
                : request.User;
            var resolvedCredentials = ContainerUserResolver.Resolve(runtime.Syscalls, requestedUser);

            var baseEnvs = new List<string>
            {
                $"PATH={ContainerLaunchSpecResolver.DefaultPathValue}",
                $"HOME={resolvedCredentials.HomeDirectory}",
                $"USER={resolvedCredentials.UserName}"
            };
            if (request.UseTty)
                baseEnvs.Add("TERM=xterm");

            var autoEnvs = new List<string>();
            if (request.EnablePulseServer)
            {
                autoEnvs.Add(
                    $"{ContainerRunRequest.PulseServerEnvVar}=unix:{ContainerRunRequest.PulseServerSocketPath}");
                autoEnvs.Add($"{ContainerRunRequest.PulseRuntimePathEnvVar}=/run/pulse");
            }

            if (request.EnableWaylandServer)
            {
                autoEnvs.Add($"{ContainerRunRequest.WaylandDisplayEnvVar}=wayland-0");
                autoEnvs.Add($"{ContainerRunRequest.XdgRuntimeDirEnvVar}=/run");
            }

            if (request.KmsWindow != null || request.CompositorTextures != null)
                autoEnvs.Add("PODISH_KMSDRM=1");

            if (request.EnableGles || (request.EnableKmsDrm && !request.UseGuestKmsLibraries))
            {
                const string prefix = "LD_LIBRARY_PATH=";
                var previous = request.GuestEnvs.LastOrDefault(env => env.StartsWith(prefix, StringComparison.Ordinal));
                autoEnvs.Add(prefix + ContainerGraphics.GuestPath + ":" + GeneratedGlesLibraries.Aarch64GuestPath +
                             (previous?.Length > prefix.Length ? ":" + previous[prefix.Length..] : ""));
            }

            var finalEnvs = ContainerLaunchSpecResolver.MergeEnvironmentEntries(baseEnvs, request.GuestEnvs, autoEnvs);

            startupPhase = "resolve-init";
            var workingDirectory = ResolveInitialWorkingDirectory(runtime, request.WorkingDir);
            var (loc, guestPathResolved) = restoreSnapshot == null
                ? ResolveExecutablePath(runtime, actualExe, finalEnvs, request.WorkingDir)
                : (PathLocation.None, string.Empty);
            if (restoreSnapshot == null && !loc.IsValid) throw new FileNotFoundException($"Could not find executable in VFS: {actualExe}");

            var uts = new UTSNamespace
            {
                NodeName = string.IsNullOrWhiteSpace(request.Hostname) ? request.ContainerId : request.Hostname
            };

            Process? engineInitProc = null;
            if (request.UseEngineInit)
            {
                engineInitProc = ProcessFactory.CreateEngineInitProcess(runtime, scheduler, uts);
                scheduler.SetEngineInitReaperEnabled(true);
                _logger.LogInformation("Engine init reaper enabled. PID 1 is reserved by runtime.");
            }

            void PrepareCheckpointMountBaseline()
            {
                try
                {
                    checkpointMountBaseline = runtime.Syscalls.CaptureCheckpointMountBaseline();
                    checkpointMountDigest = runtime.Syscalls.GetPortableCheckpointMountDigest(checkpointMountBaseline);
                    if (restoreSnapshot != null)
                    {
                        var savedDigest = restoreGraphSnapshot == null ? restoreSnapshot.MountDigest :
                            restoreGraphSnapshot.DynamicMounts?.BaselineDigest;
                        if (savedDigest?.Length != 32 ||
                            !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(savedDigest, checkpointMountDigest))
                            throw new InvalidDataException("Checkpoint launch mounts differ from the recreated mounts.");
                    }
                }
                catch (Exception ex) when (restoreSnapshot == null)
                {
                    checkpointMountError = ex;
                }
            }

            startupPhase = "load-init";
            FiberTask mainTask;
            if (restoreSnapshot != null)
            {
                if (request.EnableGles)
                    ContainerGraphics.MountGuestLibraries(runtime.Syscalls,
                        restoreSnapshot.Engine.Architecture == GuestArchitecture.AArch64, true,
                        !request.UseGuestKmsLibraries && (request.EnableKmsDrm || request.CompositorScanout != null),
                        gles?.RequiresGeneratedGuestLibraries == true || Environment.GetEnvironmentVariable("PODISH_GENERATED_GLES") == "1",
                        request.GlesGuestLibraryDirectory);
                PrepareCheckpointMountBaseline();
                if (restoreGraphSnapshot == null)
                    mainTask = GuestCheckpoint.RestoreInto(restoreSnapshot, runtime, scheduler,
                        runtime.Syscalls.ResolveFileSnapshotPath);
                else
                {
                    restoredGraph = GuestProcessGraphCheckpoint.RestoreInto(restoreGraphSnapshot, runtime, scheduler,
                        runtime.Syscalls.ResolveFileSnapshotPath, checkpointMountBaseline, restoredRootOverlay,
                        isolatedPrivateNetwork: privateAndroidCheckpoint, allowPrivateNetworkLoss: privateAndroidCheckpoint,
                        virtualDaemons: checkpointDaemons, daemonFactory: request.CheckpointWaylandFactory == null ? null :
                            (name, socket, ownerPid) =>
                            {
                                var daemon = request.CheckpointWaylandFactory(ownerPid);
                                if (daemon.Name != name || daemon.UnixPath != socket)
                                    throw new InvalidDataException("Invalid Wayland companion identity.");
                                return daemon;
                            });
                    mainTask = restoredGraph.Tasks.Single(task => task.TID == restoreGraphSnapshot.MainPid);
                    restoredRootOverlay?.Dispose();
                    restoredRootOverlay = null;
                }
            }
            else
            {
                mainTask = ProcessFactory.CreateInitProcess(runtime, loc.Dentry!, guestPathResolved, fullArgs,
                    finalEnvs,
                    scheduler, ttyDiag, loc.Mount!, uts, engineInitProc?.TGID ?? 0, proc =>
                        Fiberish.Auth.Cred.CredentialService.InitializeCredentials(
                            proc,
                            resolvedCredentials.Uid,
                            resolvedCredentials.Gid,
                            resolvedCredentials.SupplementaryGroups,
                            androidServices: request.EnableAndroidBinder,
                            // Opt-in for the source-built mandatory-filter image, still
                            // gated on the Android service set; legacy images keep their
                            // existing credential behavior. The invariant that keeps a
                            // binder-less guest strict-free lives in CredentialService.
                            strictIdentityCapabilities:
                                StrictIdentityCapabilitiesFor(request.EnableAndroidBinder)),
                    workingDirectory);
            }
            if (request.EnableAndroidBinder)
                // The opt-in decides whether a guest can hand an isolated uid/gid to a
                // sandboxed child, so record the resolved value instead of leaving a
                // silent difference between two runs of the same image.
                _logger.LogInformation(
                    "Android identity delegation: strictIdentityCapabilities={Strict}",
                    StrictIdentityCapabilitiesFor(request.EnableAndroidBinder));
            if (restoreSnapshot == null && (request.EnableGles || (request.EnableKmsDrm && !request.UseGuestKmsLibraries)))
            {
                startupPhase = "mount-guest-graphics-libraries";
                ContainerGraphics.MountGuestLibraries(runtime.Syscalls, mainTask.CPU.IsAArch64, request.EnableGles,
                    !request.UseGuestKmsLibraries && (request.EnableKmsDrm || request.CompositorTextures != null),
                    gles?.RequiresGeneratedGuestLibraries == true || Environment.GetEnvironmentVariable("PODISH_GENERATED_GLES") == "1",
                    request.GlesGuestLibraryDirectory);
            }
            if (browserCheckpoint && !mainTask.CPU.IsAArch64)
                throw new ContainerConfigurationException("Browser checkpoints require an AArch64 guest.");
            if (checkpointControl != null && request.EnableAndroidBinder && !mainTask.CPU.IsAArch64)
                throw new ContainerConfigurationException("Binder checkpointing requires an AArch64 guest.");
            if (restoreSnapshot == null && checkpointControl != null)
                PrepareCheckpointMountBaseline();
            if (request.AArch64VirtualCpuCount > 1 && scheduler.GetVirtualCpuCount(mainTask.CPU.IsAArch64) == 1)
            {
                var feature = mainTask.CPU.IsAArch64 ? "FiberAArch64Smp" : "FiberI386Smp";
                throw new NotSupportedException($"This guest architecture requires -p:{feature}=true for more than one vCPU.");
            }
            if (request.EnablePulseServer || request.EnableWaylandServer)
                request.ConfigureVirtualDaemons?.Invoke(runtime, scheduler, uts, mainTask.Process.TGID);
            if (restoreSnapshot == null && checkpointDaemons != null)
                checkpointDaemons.Spawn(request.CheckpointWaylandFactory!(mainTask.PID), parentPid: mainTask.PID, uts: uts);
            initProcessStarted = true;
            startupPhase = "running";
            request.ProcessController?.BindRuntimeControl(() =>
            {
                scheduler.ScheduleFromAnyThread(() =>
                {
                    try
                    {
                        // Best-effort container-wide writeback before forced stop.
                        runtime.Syscalls.SyncContainerPageCache();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Force-stop writeback failed");
                    }

                    scheduler.Running = false;
                    scheduler.WakeUp();
                });
            });
            var exposedInitPid = engineInitProc?.TGID ?? mainTask.Process.TGID;
            request.ProcessController?.BindInitProcess(exposedInitPid, sig =>
            {
                if (request.UseEngineInit)
                    scheduler.QueueProcessSignal(exposedInitPid, sig);
                else
                    scheduler.QueueTaskSignal(mainTask, sig);
            });
            request.EventStore.Append(new ContainerEvent(DateTimeOffset.UtcNow, "container-start", request.ContainerId,
                request.Image));

#if PODISH_BROWSER_SYNC
            if (request.BrowserCheckpoint is { } browserController)
            {
                browserNetworkGeneration = runtime.Syscalls.GuestNetworkState.Generation;
                var baselineSysctls = runtime.MemoryContext.NetworkSysctls.CaptureCheckpoint();
                bool SameNetworkSysctls()
                {
                    var current = runtime.MemoryContext.NetworkSysctls.CaptureCheckpoint();
                    return current.Version == baselineSysctls.Version && current.FwmarkReflect == baselineSysctls.FwmarkReflect &&
                        current.TcpFwmarkAccept == baselineSysctls.TcpFwmarkAccept && current.IpForward == baselineSysctls.IpForward &&
                        current.TcpDefaultInitRwnd == baselineSysctls.TcpDefaultInitRwnd && current.PingGroupMin == baselineSysctls.PingGroupMin &&
                        current.PingGroupMax == baselineSysctls.PingGroupMax &&
                        current.Scoped.Select(x => (x.Scope, x.Interface, x.Knob, x.Value)).Order().SequenceEqual(
                            baselineSysctls.Scoped.Select(x => (x.Scope, x.Interface, x.Knob, x.Value)).Order());
                }
                bool pending = false, frozen = false;
                browserController.Register(output =>
                {
                    if (pending || frozen) throw new InvalidOperationException("A checkpoint is already in progress.");
                    if (!scheduler.Running) throw new InvalidOperationException("The guest is not running.");
                    pending = true;
                    var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    browserCapturePending = completion;
                    long firstAttempt = System.Diagnostics.Stopwatch.GetTimestamp();
                    void ScheduleAttempt() => scheduler.ScheduleAtCheckpointBoundary(() =>
                    {
                        bool retry = false;
                        try
                        {
                            if (checkpointMountError != null || checkpointMountBaseline == null || checkpointMountDigest == null)
                                throw new NotSupportedException("Cannot snapshot launch mounts: " + checkpointMountError?.Message);
                            if (!checkpointNetworkConfigReady) throw new NotSupportedException("Generated network configuration mounts were not initialized.");
                            if (runtime.Syscalls.GuestNetworkState.Generation != browserNetworkGeneration || !SameNetworkSysctls())
                                throw new NotSupportedException("The Browser checkpoint profile does not support changes to network configuration.");
                            string ResolvePath(LinuxFile file) => file.TryGetGuestPath(out var path) ? path :
                                throw new NotSupportedException("An open file has no restorable guest path.");
                            var snapshot = GuestProcessGraphCheckpoint.Capture(runtime, scheduler, ResolvePath,
                                checkpointMountBaseline);
                            var config = ContainerCheckpointFile.Current(request) with
                            { HostnameContent = checkpointHostname, HostsContent = checkpointHosts, ResolvContent = checkpointResolv };
                            scheduler.SetBrowserCheckpointPaused(true);
                            try
                            {
                                ContainerCheckpointFile.Write(output, config, snapshot.Write, processGraph: true);
                                output.Flush();
                                frozen = true;
                            }
                            catch { scheduler.SetBrowserCheckpointPaused(false); throw; }
                            completion.SetResult();
                        }
                        catch (CheckpointNotQuiescentException) when (
                            System.Diagnostics.Stopwatch.GetElapsedTime(firstAttempt) < TimeSpan.FromSeconds(2))
                        {
                            retry = true;
                            _ = Task.Delay(10, checkpointCancellation.Token).ContinueWith(timer =>
                            { if (!timer.IsCanceled && !completion.Task.IsCompleted) ScheduleAttempt(); },
                                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        }
                        catch (Exception ex) { completion.TrySetException(ex); }
                        finally { if (!retry) { pending = false; browserCapturePending = null; } }
                    });
                    ScheduleAttempt();
                    return completion.Task;
                }, commit =>
                {
                    if (!frozen) throw new InvalidOperationException("No frozen checkpoint is awaiting completion.");
                    frozen = false;
                    if (commit) { checkpointSaved = true; scheduler.Running = false; }
                    scheduler.SetBrowserCheckpointPaused(false);
                });
            }
#endif
            if (request.CheckpointFile != null)
            {
                var checkpointPath = request.CheckpointFile;
                var checkpointConfig = ContainerCheckpointFile.Current(request) with
                {
                    HostnameContent = checkpointHostname, HostsContent = checkpointHosts, ResolvContent = checkpointResolv
                };
                var cancellation = checkpointCancellation.Token;
                long firstAttempt = 0;
                int checkpointPending = 0;
                void ScheduleAttempt()
                {
                    if (cancellation.IsCancellationRequested) return;
                    scheduler.ScheduleAtCheckpointBoundary(() =>
                    {
                        if (mainTask.Exited || !scheduler.Running) return;
                        if (firstAttempt == 0) firstAttempt = System.Diagnostics.Stopwatch.GetTimestamp();
                        try
                        {
                            if (!checkpointNetworkConfigReady)
                                throw new NotSupportedException("Generated network configuration mounts were not initialized.");
                            if (checkpointMountError != null || checkpointMountBaseline == null || checkpointMountDigest == null)
                                throw new NotSupportedException("Cannot snapshot launch mounts: " + checkpointMountError?.Message);
                            string ResolveGuestPath(LinuxFile file) => file.TryGetGuestPath(out var path) ? path :
                                throw new NotSupportedException("An open file has no restorable guest path.");
                            var processes = scheduler.GetProcessesSnapshot();
                            if (!overlayCheckpointProfile && processes.Count == 1 && processes[0].Threads.Count == 1)
                            {
                                runtime.Syscalls.ValidateCheckpointMountBaseline(checkpointMountBaseline);
                                var snapshot = GuestCheckpoint.Capture(runtime, scheduler, mainTask, ResolveGuestPath);
                                snapshot.MountDigest = checkpointMountDigest;
                                ContainerCheckpointFile.Publish(checkpointPath, checkpointConfig, snapshot.Write);
                            }
                            else
                            {
                                var snapshot = GuestProcessGraphCheckpoint.Capture(runtime, scheduler,
                                    ResolveGuestPath, checkpointMountBaseline, isolatedPrivateNetwork: privateAndroidCheckpoint,
                                    allowPrivateNetworkLoss: privateAndroidCheckpoint, virtualDaemons: checkpointDaemons);
                                ContainerCheckpointFile.Publish(checkpointPath, checkpointConfig, snapshot.Write, processGraph: true);
                            }
                            checkpointSaved = true;
                            checkpointControl?.SetStatus("saved");
                            scheduler.Running = false;
                            Console.Error.WriteLine($"[Podish] Checkpoint saved: {checkpointPath}");
                        }
                        catch (CheckpointNotQuiescentException) when (
                            System.Diagnostics.Stopwatch.GetElapsedTime(firstAttempt) < TimeSpan.FromSeconds(2))
                        {
                            _ = Task.Delay(10, cancellation).ContinueWith(timer =>
                            {
                                if (!timer.IsCanceled) ScheduleAttempt();
                            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        }
                        catch (Exception ex)
                        {
                            checkpointControl?.SetStatus("failed");
                            Interlocked.Exchange(ref checkpointPending, 0);
                            Console.Error.WriteLine($"[Podish] checkpoint failed: {ex.Message}");
                        }
                    });
                }
                int RequestCheckpoint()
                {
                    if (cancellation.IsCancellationRequested || !scheduler.Running) return -(int)Errno.ENODEV;
                    if (Interlocked.CompareExchange(ref checkpointPending, 1, 0) != 0) return -(int)Errno.EBUSY;
                    firstAttempt = 0;
                    checkpointControl?.SetStatus("pending");
                    ScheduleAttempt();
                    return 0;
                }
                checkpointControl?.SetRequest(RequestCheckpoint);
                if (request.CheckpointAfter is { } checkpointDelay)
                    _ = Task.Delay(checkpointDelay, cancellation).ContinueWith(timer =>
                    {
                        if (!timer.IsCanceled) RequestCheckpoint();
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            if (restoreSnapshot != null)
                request.CompositorScanout?.SetSubmissionsPaused(false);
            request.BrowserCheckpoint?.MarkReady();
            _logger.LogDebugDeferred(
                "Starting scheduler run containerId={ContainerId} exe={Exe} args={Args} tty={UseTty} volumes={VolumeCount} logDriver={LogDriver} publishedPortCount={PublishedPortCount}",
                $"{request.ContainerId}{request.Exe}{string.Join(" ", request.ExeArgs)}{request.UseTty}{request.Volumes.Length}{request.LogDriver}{publishedPorts.Count}");
#if PODISH_BROWSER_SYNC
            if (scheduler.HasConfiguredBrowserRun)
                await scheduler.RunConfiguredBrowserAsync();
            else if (BrowserSchedulerHostBridge.IsConfigured)
                await scheduler.RunBrowserAsync();
            else
#endif
                scheduler.Run();
            _logger.LogDebugDeferred(
                "Scheduler run returned containerId={ContainerId} mainExited={MainExited}",
                $"{request.ContainerId}{mainTask.Exited}");

            checkpointCancellation.Cancel();
            request.BrowserCheckpoint?.Clear();
            memoryContext.FinishCpuRun();
            if (checkpointSaved)
            {
                request.EventStore.Append(new ContainerEvent(DateTimeOffset.UtcNow, "container-checkpoint",
                    request.ContainerId, request.Image, 75, "checkpoint saved"));
                return 75;
            }
            TryExportGuestStats(runtime, request);

            if (!mainTask.Exited)
            {
                _logger.LogErrorDeferred(
                    "KernelScheduler returned but main task has not exited. status={Status} mode={Mode} pendingSyscall={HasPendingSyscall} continuation={HasContinuation}",
                    $"{mainTask.Status}{mainTask.ExecutionMode}{mainTask.PendingSyscall != null}{mainTask.Continuation != null}");
                request.EventStore.Append(new ContainerEvent(DateTimeOffset.UtcNow, "container-exit",
                    request.ContainerId, request.Image, 1,
                    "scheduler returned before main task exited"));
                return 1;
            }

            // Do not report a successful guest stop before its data volume is durable.
            foreach (var volume in runtime.Syscalls.Mounts.Select(m => m.SB)
                         .OfType<SilkSuperBlock>().Distinct())
                volume.FlushVolume();

            request.EventStore.Append(new ContainerEvent(DateTimeOffset.UtcNow, "container-exit", request.ContainerId,
                request.Image,
                mainTask.ExitStatus));
            if (ShouldPrintHandlerProfile())
                PrintHandlerProfile(runtime.Engine);
            return mainTask.ExitStatus;
        }
        catch (OutOfMemoryException ex)
        {
            request.BrowserCheckpoint?.Fail(ex);
            var message = initProcessStarted
                ? $"ENOMEM: container ran out of memory while running '{actualExe}'."
                : $"ENOMEM: container startup failed before init process was ready (phase={startupPhase}, exe='{actualExe}').";
            _logger.LogErrorDeferred(ex,
                "Container OOM. containerId={ContainerId} initStarted={InitStarted} phase={Phase} exe={Exe}",
                $"{request.ContainerId}{initProcessStarted}{startupPhase}{actualExe}");
            Console.Error.WriteLine($"[Podish OOM] {message}");
            request.EventStore.Append(new ContainerEvent(DateTimeOffset.UtcNow, "container-exit", request.ContainerId,
                request.Image, 1, message));
            return 1;
        }
        catch (ContainerConfigurationException ex)
        {
            request.BrowserCheckpoint?.Fail(ex);
            _logger.LogWarningDeferred(ex, "Container configuration failed during startup phase {Phase}", $"{startupPhase}");
            Console.Error.WriteLine($"[Podish Config] {ex.Message}");
            request.EventStore.Append(new ContainerEvent(DateTimeOffset.UtcNow, "container-exit", request.ContainerId,
                request.Image, 125, ex.Message));
            return 125;
        }
        catch (Exception ex)
        {
            request.BrowserCheckpoint?.Fail(ex);
            _logger.LogCritical(ex, "Critical Error during container emulation");
            Console.Error.WriteLine($"[Podish] Error: {ex}");
            request.EventStore.Append(new ContainerEvent(DateTimeOffset.UtcNow, "container-exit", request.ContainerId,
                request.Image, 1,
                ex.ToString()));
            return 1;
        }
        finally
        {
            browserCapturePending?.TrySetException(new InvalidOperationException("Guest exited while checkpoint was pending."));
            request.BrowserCheckpoint?.Clear();
            request.CompositorScanout?.Detach();
            request.KmsInput?.Detach();
            _logger.LogDebugDeferred("Container teardown starting containerId={ContainerId}", $"{request.ContainerId}");
            // ConsoleTtyDriver writes and flushes headless output synchronously.
            if (OperatingSystem.IsBrowser())
            {
                await Task.Delay(50);
            }
            else if (request.UseTty || request.TerminalBridge != null || request.Framebuffer != null ||
                     request.KmsWindow != null || request.EnableWaylandServer)
            {
                Task.Delay(50).Wait();
            }

            _logger.LogTraceDeferred("Container teardown flushing stdio containerId={ContainerId}", $"{request.ContainerId}");
            Console.Out.Flush();
            Console.Error.Flush();

            if (inputCts != null)
            {
                _logger.LogTraceDeferred("Container teardown cancelling input loop containerId={ContainerId}",
                    $"{request.ContainerId}");
                inputCts.Cancel();
                if (inputTask != null)
                    try
                    {
                        _logger.LogTraceDeferred("Container teardown waiting for input loop containerId={ContainerId}",
                            $"{request.ContainerId}");
                        if (OperatingSystem.IsBrowser()) await Task.WhenAny(inputTask, Task.Delay(100));
                        else Task.WhenAny(inputTask, Task.Delay(100)).Wait();
                    }
                    catch
                    {
                    }

                inputCts.Dispose();
            }

            _logger.LogTraceDeferred("Container teardown disposing SIGWINCH registration containerId={ContainerId}",
                $"{request.ContainerId}");
            sigwinch?.Dispose();
            if (driver is IDisposable driverDisposable)
            {
                _logger.LogTraceDeferred("Container teardown disposing tty driver type={DriverType} containerId={ContainerId}",
                    $"{driver.GetType().Name}{request.ContainerId}");
                driverDisposable.Dispose();
            }

            if (restoredGraph != null)
            {
                try { restoredGraph.Dispose(); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to retire restored process graph during container teardown"); }
            }

            try
            {
                _logger.LogTraceDeferred("Container teardown closing guest syscall managers containerId={ContainerId}",
                    $"{request.ContainerId}");
                CloseProcessSyscalls(scheduler);
                runtime?.Syscalls.Close();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to close guest syscall managers during container teardown");
            }

            gles?.Dispose();
#if PODISH_NATIVE_VULKAN
            directVulkan?.Dispose();
#endif

            if (processExitHandler != null)
                AppDomain.CurrentDomain.ProcessExit -= processExitHandler;

            if (cancelKeyPressHandler != null)
                Console.CancelKeyPress -= cancelKeyPressHandler;

            if (rawModeEnabled)
            {
                _logger.LogTraceDeferred("Container teardown disabling raw mode containerId={ContainerId}",
                    $"{request.ContainerId}");
                HostTermios.DisableRawMode(0);
                rawModeEnabled = false;
                if (OperatingSystem.IsWindows())
                    Console.TreatControlCAsInput = false;
            }

            _logger.LogTraceDeferred("Container teardown disposing stdin stream containerId={ContainerId}",
                $"{request.ContainerId}");
            stdinStream?.Dispose();

            _logger.LogTraceDeferred("Container teardown unbinding controller containerId={ContainerId}", $"{request.ContainerId}");
            request.ProcessController?.Unbind();

            browserTunnel?.Dispose();
            if (networkContext != null)
            {
                var portForwardStopped = _portForwardManager?.Stop(networkContext) ?? true;
                if (portForwardStopped)
                {
                    networkBackend?.DestroyContainerNetwork(networkContext);
                    networkContext.Dispose();
                }
                else
                {
                    _logger.LogCriticalDeferred(
                        "Port forwarding loop failed to stop gracefully for container {ContainerId}. Leaking network resources to prevent memory corruption.",
                        $"{request.ContainerId}");
                }
            }

            networkBackend?.Dispose();
            _portForwardManager?.Dispose();

            if (runtime != null)
            {
                try
                {
                    runtime.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to dispose kernel runtime during container teardown");
                }
            }

            try
            {
                scheduler.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to dispose scheduler during container teardown");
            }

            restoredRootOverlay?.Dispose();
            immutableLayerProvider?.Dispose();
            dataVolumeLease?.Dispose();
            _logger.LogDebugDeferred("Container teardown finished containerId={ContainerId}", $"{request.ContainerId}");
        }
    }

    private static void CloseProcessSyscalls(KernelScheduler scheduler)
    {
        var processes = scheduler.GetProcessesSnapshot();
        // Force-stop can end the scheduler without guest exit_group. Retire
        // pending operations before releasing each shared address-space hold;
        // file-backed VMAs otherwise outlive the namespace they keep mounted.
        scheduler.ReleaseStoppedProcessMemory(processes);
        foreach (var process in processes)
            process.Syscalls?.Close();
    }

    private static (SuperBlock Upper, string UpperDirName) CreateOverlayUpper(KernelRuntime runtime,
        ContainerRunRequest request, ContainerFileSystemBackend backend)
    {
        return backend switch
        {
            ContainerFileSystemBackend.OverlaySilkfs => CreateOverlaySilkUpper(runtime, request),
            ContainerFileSystemBackend.OverlayTmpfs => CreateOverlayTmpfsUpper(runtime),
            _ => throw new InvalidOperationException($"unsupported overlay backend: {backend}")
        };
    }

    private static (SuperBlock Upper, string UpperDirName) CreateOverlaySilkUpper(KernelRuntime runtime,
        ContainerRunRequest request)
    {
        var silkUpperStore = Path.Combine(request.ContainerDir, "silk-upper");
        Directory.CreateDirectory(silkUpperStore);
        var silkType = FileSystemRegistry.Get("silkfs")
                       ?? throw new InvalidOperationException("silkfs is not registered");
        var upperSb = silkType.CreateFileSystem(runtime.DeviceNumbers, runtime.MemoryContext).ReadSuper(silkType, 0, silkUpperStore, null);
        return (upperSb, "silk-upper");
    }

    private static (SuperBlock Upper, string UpperDirName) CreateOverlayTmpfsUpper(KernelRuntime runtime)
    {
        var tmpfsType = FileSystemRegistry.Get("tmpfs")
                        ?? throw new InvalidOperationException("tmpfs is not registered");
        // The root writable upper shares the guest's tracked memory budget
        // with anonymous pages and other tmpfs mounts, rather than creating a
        // second MemoryRuntimeContext with its own default quota.
        var upperSb = tmpfsType.CreateFileSystem(runtime.DeviceNumbers, runtime.MemoryContext)
            .ReadSuper(tmpfsType, 0, "tmpfs-upper", null);
        return (upperSb, "tmpfs-upper");
    }

    private static SuperBlock CreateMaterializedImageRoot(KernelRuntime runtime, ContainerRunRequest request,
        ContainerFileSystemBackend backend)
    {
        var archiveService = new ImageArchiveService(Directory.GetCurrentDirectory());
        using var rootTar = new MemoryStream();
        archiveService.ExportImageRootToStream(request.RootfsPath, rootTar);
        rootTar.Position = 0;

        return backend switch
        {
            ContainerFileSystemBackend.Tmpfs => MaterializeRootFromTar(runtime, rootTar, "tmpfs", "image-tmpfs-root"),
            ContainerFileSystemBackend.Silkfs => MaterializeRootFromTar(runtime, rootTar, "silkfs",
                PrepareSilkRootStore(request)),
            _ => throw new InvalidOperationException($"unsupported materialized image backend: {backend}")
        };
    }

    private static SuperBlock MaterializeRootFromTar(KernelRuntime runtime, Stream tarStream, string fsTypeName,
        string sourceName)
    {
        var fsType = FileSystemRegistry.Get(fsTypeName)
                     ?? throw new InvalidOperationException($"{fsTypeName} is not registered");
        return RootfsArchiveLoader.LoadFromTar(tarStream, runtime.DeviceNumbers, fsType, sourceName,
            memoryContext: runtime.MemoryContext);
    }

    private static string PrepareSilkRootStore(ContainerRunRequest request)
    {
        var silkRootStore = Path.Combine(request.ContainerDir, "silk-root");
        Directory.CreateDirectory(silkRootStore);
        return silkRootStore;
    }

    private static PathLocation? ResolveInitialWorkingDirectory(KernelRuntime runtime, string? configuredWorkingDir)
    {
        if (string.IsNullOrWhiteSpace(configuredWorkingDir))
            return null;

        var normalized = ContainerLaunchSpecResolver.NormalizeGuestAbsolutePath(configuredWorkingDir);
        var (loc, guestPath) = runtime.Syscalls.ResolvePath(normalized, false);
        if (!loc.IsValid || loc.Dentry?.Inode == null)
            throw new ContainerConfigurationException($"working directory '{guestPath}' was not found.");
        if (loc.Dentry.Inode.Type != InodeType.Directory)
            throw new ContainerConfigurationException($"working directory '{guestPath}' is not a directory.");
        return loc;
    }

    private static (PathLocation loc, string guestPath) ResolveExecutablePath(
        KernelRuntime runtime,
        string actualExe,
        IReadOnlyList<string> finalEnvs,
        string? workingDir)
    {
        if (actualExe.Contains('/'))
            return runtime.Syscalls.ResolvePath(actualExe, true);

        var baseDirectory = string.IsNullOrWhiteSpace(workingDir)
            ? "/"
            : ContainerLaunchSpecResolver.NormalizeGuestAbsolutePath(workingDir);
        var pathValue = ContainerLaunchSpecResolver.TryGetEnvironmentValue(finalEnvs, "PATH")
                        ?? ContainerLaunchSpecResolver.DefaultPathValue;

        foreach (var pathSegment in pathValue.Split(':'))
        {
            var searchDirectory = string.IsNullOrEmpty(pathSegment)
                ? baseDirectory
                : ContainerLaunchSpecResolver.CombineGuestPath(baseDirectory, pathSegment);
            var candidate = ContainerLaunchSpecResolver.CombineGuestPath(searchDirectory, actualExe);
            var resolved = runtime.Syscalls.ResolvePath(candidate, false);
            if (resolved.loc.IsValid)
                return resolved;
        }

        return (PathLocation.None, actualExe);
    }

    private bool TryCreateLayerLower(DeviceNumberManager devNumbers, string ociStoreDir, out SuperBlock? lowerSb,
        out IDisposable? provider,
        out string error, bool repairIndexes = true, MemoryRuntimeContext? memoryContext = null,
        bool androidBootStorage = false, bool nativeGraphicsSysfs = false, bool nativeAndroidBoot = false)
    {
        lowerSb = null;
        provider = null;
        error = string.Empty;

        var imagePath = Path.Combine(ociStoreDir, "image.json");
        if (!File.Exists(imagePath))
        {
            error =
                $"overlay mode expects OCI image store, but '{ociStoreDir}' has no image.json. Pull with `podish pull IMAGE`.";
            return false;
        }

        OciStoredImage? storedImage;
        try
        {
            storedImage = JsonSerializer.Deserialize(File.ReadAllText(imagePath),
                PodishJsonContext.Default.OciStoredImage);
        }
        catch (Exception ex)
        {
            error = $"failed to parse OCI image metadata: {ex.Message}";
            return false;
        }

        if (storedImage == null || storedImage.Layers.Count == 0)
        {
            error = "OCI image metadata is empty or invalid.";
            return false;
        }

        var digestToBlobPath = new Dictionary<string, string>(StringComparer.Ordinal);
        var layerIndexes = new List<IReadOnlyList<LayerIndexEntry>>(storedImage.Layers.Count);
        var normalizedLayers = new List<OciStoredLayer>(storedImage.Layers.Count);
        var metadataChanged = !string.Equals(storedImage.StoreDirectory, OciStorePath.RelativeStoreDirectory,
            StringComparison.Ordinal);
        foreach (var layer in storedImage.Layers)
        {
            string blobPath;
            string indexPath;
            try
            {
                blobPath = OciStorePath.Resolve(ociStoreDir, layer.BlobPath);
                indexPath = OciStorePath.Resolve(ociStoreDir, layer.IndexPath);
            }
            catch (Exception ex)
            {
                error =
                    $"invalid layer stored path for digest {layer.Digest}: blob='{layer.BlobPath}', index='{layer.IndexPath}', store='{ociStoreDir}', error='{ex.Message}'";
                return false;
            }

            if (!File.Exists(blobPath))
            {
                error = $"missing layer blob file: stored='{layer.BlobPath}', resolved='{blobPath}'";
                return false;
            }

            if (!File.Exists(indexPath) && repairIndexes)
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(indexPath) ?? ociStoreDir);
                    using var tarStream = File.OpenRead(blobPath);
                    var rebuilt = OciLayerIndexBuilder.BuildFromTar(tarStream, layer.Digest);
                    var persistedEntries = rebuilt.Entries.Values
                        .Select(e => e with { InlineData = null })
                        .ToList();
                    File.WriteAllText(indexPath,
                        JsonSerializer.Serialize(persistedEntries,
                            PodishJsonContext.Default.ListLayerIndexEntry));
                    _logger.LogWarningDeferred(
                        "Rebuilt missing layer index '{IndexPath}' from blob '{BlobPath}' for digest {Digest}",
                        $"{indexPath}{blobPath}{layer.Digest}");
                    metadataChanged = true;
                }
                catch (Exception ex)
                {
                    error = $"missing layer index file: {layer.IndexPath}; rebuild failed: {ex.Message}";
                    return false;
                }

            if (!File.Exists(indexPath))
            {
                error = $"missing layer index file: stored='{layer.IndexPath}', resolved='{indexPath}'";
                return false;
            }

            try
            {
                var entries =
                    JsonSerializer.Deserialize(File.ReadAllText(indexPath),
                        PodishJsonContext.Default.ListLayerIndexEntry);
                if (entries == null)
                {
                    error = $"invalid layer index JSON: {indexPath}";
                    return false;
                }

                layerIndexes.Add(entries);
            }
            catch (Exception ex)
            {
                error = $"failed to parse layer index '{indexPath}': {ex.Message}";
                return false;
            }

            digestToBlobPath[layer.Digest] = blobPath;
            var storedBlobPath = OciStorePath.ToStoredPath(ociStoreDir, blobPath);
            var storedIndexPath = OciStorePath.ToStoredPath(ociStoreDir, indexPath);
            if (!string.Equals(layer.BlobPath, storedBlobPath, StringComparison.Ordinal) ||
                !string.Equals(layer.IndexPath, storedIndexPath, StringComparison.Ordinal))
                metadataChanged = true;
            normalizedLayers.Add(layer with { BlobPath = storedBlobPath, IndexPath = storedIndexPath });
        }

        if (metadataChanged && repairIndexes)
            try
            {
                var repaired = storedImage with
                {
                    StoreDirectory = OciStorePath.RelativeStoreDirectory, Layers = normalizedLayers
                };
                File.WriteAllText(imagePath,
                    JsonSerializer.Serialize(repaired, PodishJsonContext.Default.OciStoredImage));
            }
            catch (Exception ex)
            {
                _logger.LogWarningDeferred(ex, "Failed to persist repaired OCI image metadata at {ImagePath}", $"{imagePath}");
            }

        var merged = OciLayerIndexMerger.Merge(layerIndexes);
        if (androidBootStorage)
            AndroidBootStorage.PrepareIndex(merged, nativeGraphicsSysfs);
        var layerType = FileSystemRegistry.Get("layerfs");
        if (layerType == null)
        {
            error = "layerfs is not registered";
            return false;
        }

        var content = new TarBlobLayerContentProvider(digestToBlobPath);
        provider = content;
        if (nativeAndroidBoot)
        {
            try
            {
                // ActiveServices scales its 20 s foreground service watchdog by
                // this property. SystemUI can exceed that budget during emulated boot.
                AndroidBootProperties.ConfigureNativeFeatures(merged);
                AndroidBootProperties.ApplyTimeoutMultiplier(merged, content, 4, preserveHigher: true);
            }
            catch
            {
                content.Dispose();
                throw;
            }
        }
        var layerFileSystem = memoryContext != null
            ? layerType.CreateFileSystem(devNumbers, memoryContext)
            : layerType.CreateFileSystem(devNumbers);
        lowerSb = layerFileSystem.ReadSuper(layerType, 0, "layer-lower",
            new LayerMountOptions { Index = merged, ContentProvider = (ILayerContentProvider)provider });
        return true;
    }


    /// <summary>Public resolver used only when no reachable upstream DNS server can be discovered.</summary>
    private const string FallbackDnsServer = "8.8.8.8";

    internal static string[] SelectNativeTailnetDnsServers(IEnumerable<string> candidates, bool android)
    {
        var servers = candidates.Where(candidate => IPAddress.TryParse(candidate, out var ip) &&
            ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
            !NativeTailnetSession.IsTailnetAddress(ip)).Distinct().Take(android ? 3 : int.MaxValue).ToArray();
        return servers.Length == 0 ? [FallbackDnsServer] : servers;
    }

    private string BuildResolvConfContent(string[] dnsServers, NetworkMode mode)
    {
        return BuildResolvConfContent(dnsServers, ReadHostResolvConfLines(), GetHostDnsServersFromNetworkInterfaces(),
            mode);
    }

    internal string BuildResolvConfContent(string[] dnsServers, IEnumerable<string> hostResolvConfLines,
        IEnumerable<string> interfaceDnsServers)
        => BuildResolvConfContent(dnsServers, hostResolvConfLines, interfaceDnsServers, NetworkMode.Host);

    internal string BuildResolvConfContent(string[] dnsServers, IEnumerable<string> hostResolvConfLines,
        IEnumerable<string> interfaceDnsServers, NetworkMode mode)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Generated by Podish");

        if (dnsServers.Length > 0)
        {
            foreach (var dns in dnsServers)
                sb.AppendLine($"nameserver {dns}");
        }
        else
        {
            var passthroughLines = new List<string>();
            var resolvConfNameservers = ParseHostResolvConf(hostResolvConfLines, passthroughLines);
            var hostDnsServers = GetHostDnsServers(interfaceDnsServers, resolvConfNameservers, mode);

            foreach (var hostDnsServer in hostDnsServers)
                sb.AppendLine($"nameserver {hostDnsServer}");

            foreach (var line in passthroughLines)
                sb.AppendLine(line);

            if (hostDnsServers.Count == 0)
            {
                _logger.LogWarning("Falling back to public DNS because host DNS servers could not be resolved.");
                sb.AppendLine($"nameserver {FallbackDnsServer}");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    ///     Resolves the upstream DNS servers a guest can actually reach. Track C and Android's
    ///     ConnectivityService/dnsproxyd query this so they agree with the generated
    ///     <c>/etc/resolv.conf</c> instead of re-deriving host stub resolvers on their own.
    /// </summary>
    internal string[] GetResolvedUpstreamDnsServers(string[] dnsServers, NetworkMode mode,
        IEnumerable<string> hostResolvConfLines, IEnumerable<string> interfaceDnsServers)
    {
        if (dnsServers.Length > 0)
            return [.. dnsServers];

        var passthroughLines = new List<string>();
        var resolvConfNameservers = ParseHostResolvConf(hostResolvConfLines, passthroughLines);
        var hostDnsServers = GetHostDnsServers(interfaceDnsServers, resolvConfNameservers, mode);
        return hostDnsServers.Count == 0 ? [FallbackDnsServer] : [.. hostDnsServers];
    }

    /// <summary>
    ///     Enables the Android internet-group requirement on a private NAT namespace.
    /// </summary>
    /// <remarks>
    ///     Native private networking is the path where a guest socket is carried by a host
    ///     socket, so without this check a guest process that lacks AID_INET still reaches
    ///     host egress. Android declares network access through that group; plain Linux
    ///     containers keep the compatibility default (off). This is written here, next to
    ///     the namespace that evaluates it, so a future Android entry point cannot create a
    ///     private NAT namespace without the same guard.
    /// </remarks>
    /// <summary>
    ///     Publishes resolver addresses to the guest network state where the guest
    ///     consumes them from link properties (Android). Plain Linux containers keep
    ///     their existing resolv.conf path, which has no three-server limit.
    /// </summary>
    /// <exception cref="ContainerConfigurationException">
    ///     An Android profile requests more than the three link-property slots.
    /// </exception>
    internal static void ApplyGuestDns(GuestNetworkState state, string[] servers, bool androidContainer)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(servers);
        if (!androidContainer || servers.Length == 0)
            return;
        // Android link properties carry at most three DNS servers; refusing here is
        // clearer than the state throwing after the container has been assembled.
        if (servers.Length > 3)
            throw new ContainerConfigurationException(
                $"Android link properties support at most three DNS servers; {servers.Length} were requested. " +
                "Remove or merge the extra servers in the device profile.");
        state.SetDnsServers(servers);
    }

    internal static void ConfigureAndroidPrivateEgress(PrivateEgressPolicy policy, bool androidContainer)
    {
        if (androidContainer) policy.RequireInternetGroup = true;
    }

    internal static void ConfigurePrivateGatewayDns(PrivateEgressPolicy policy, IPAddress privateIpv4,
        byte prefixLength, IEnumerable<string> upstreamServers)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(privateIpv4);
        ArgumentNullException.ThrowIfNull(upstreamServers);

        var gatewayIp = GuestNetworkState.DeriveGateway(privateIpv4, prefixLength);
        if (gatewayIp == null) return;

        IPAddress? upstreamIpv4 = null;
        foreach (var candidate in upstreamServers)
        {
            if (IPAddress.TryParse(candidate, out var parsed) &&
                parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                upstreamIpv4 = parsed;
                break;
            }
        }

        upstreamIpv4 ??= IPAddress.Parse(FallbackDnsServer);
        policy.GatewayDnsForwarder = new IPEndPoint(gatewayIp, 53);
        policy.GatewayDnsHostEndpoint = new IPEndPoint(upstreamIpv4, 53);
    }

    private IEnumerable<string> ReadHostResolvConfLines()
    {
        var hostResolvConf = "/etc/resolv.conf";

        if (!File.Exists(hostResolvConf))
            return [];

        try
        {
            return File.ReadLines(hostResolvConf).ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read host /etc/resolv.conf");
            return [];
        }
    }

    private static List<string> ParseHostResolvConf(IEnumerable<string> lines, List<string> passthroughLines)
    {
        var nameservers = new List<string>();
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("nameserver ", StringComparison.OrdinalIgnoreCase))
            {
                var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1)
                    nameservers.Add(parts[1]);
                continue;
            }

            passthroughLines.Add(line);
        }

        return nameservers;
    }

    private List<string> GetHostDnsServers(IEnumerable<string> interfaceDnsServers,
        IEnumerable<string> resolvConfNameservers, NetworkMode mode)
    {
        var servers = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var address in GetApplePlatformDnsServers())
            AddDnsServer(servers, seen, address, mode);

        foreach (var address in interfaceDnsServers)
            AddDnsServer(servers, seen, address, mode);

        foreach (var address in resolvConfNameservers)
            AddDnsServer(servers, seen, address, mode);

        return servers;
    }

    private IEnumerable<string> GetApplePlatformDnsServers()
    {
        if (!OperatingSystem.IsIOS())
            return [];

        try
        {
            return AppleResolverNative.GetDnsServers();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query iOS resolver DNS servers from libresolv.");
            return [];
        }
    }

    private IEnumerable<string> GetHostDnsServersFromNetworkInterfaces()
    {
        if (OperatingSystem.IsBrowser())
            yield break;

        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to enumerate host network interfaces for DNS discovery.");
            yield break;
        }

        foreach (var networkInterface in interfaces)
        {
            if (networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                networkInterface.OperationalStatus != OperationalStatus.Up)
                continue;

            IPInterfaceProperties properties;
            try
            {
                properties = networkInterface.GetIPProperties();
            }
            catch (Exception ex)
            {
                _logger.LogDebugDeferred(ex, "Failed to inspect network interface {Name} for DNS discovery.",
                    $"{networkInterface.Name}");
                continue;
            }

            foreach (var dnsAddress in properties.DnsAddresses)
                if (TryNormalizeDnsServer(dnsAddress, NetworkMode.Host, out var normalized))
                    yield return normalized;
        }
    }

    private static void AddDnsServer(ICollection<string> servers, ISet<string> seen, string candidate,
        NetworkMode mode)
    {
        if (!TryNormalizeDnsServer(candidate, mode, out var normalized) || !seen.Add(normalized))
            return;

        servers.Add(normalized);
    }

    private static bool TryNormalizeDnsServer(string candidate, NetworkMode mode, out string normalized)
    {
        normalized = string.Empty;
        if (!IPAddress.TryParse(candidate, out var address))
            return false;

        return TryNormalizeDnsServer(address, mode, out normalized);
    }

    private static bool TryNormalizeDnsServer(IPAddress address, NetworkMode mode, out string normalized)
    {
        normalized = string.Empty;

        if (IPAddress.IsLoopback(address) ||
            address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.None) ||
            address.Equals(IPAddress.IPv6Any) ||
            address.IsIPv6LinkLocal ||
            address.IsIPv6Multicast ||
            address.IsIPv6SiteLocal)
            return false;

        // A private guest owns only its own loopback, so an IPv4-mapped host stub resolver
        // (::ffff:127.0.0.53) is exactly as unreachable as a plain 127.0.0.0/8 stub and would
        // silently send DNS queries to the guest's own loopback. Host mode keeps the legacy
        // behaviour because the host stub resolver really is reachable there.
        if (mode == NetworkMode.Private && address.IsIPv4MappedToIPv6 &&
            IPAddress.IsLoopback(address.MapToIPv4()))
            return false;

        normalized = address.ToString();
        return true;
    }

    private static string BuildHostnameFileContent(string hostname)
    {
        return hostname.Trim() + "\n";
    }

    private static string BuildHostsFileContent(string hostname, string? containerName)
    {
        var primary = hostname.Trim();
        var aliases = new List<string> { primary };
        if (!string.IsNullOrWhiteSpace(containerName))
        {
            var alias = containerName.Trim();
            if (!string.Equals(alias, primary, StringComparison.Ordinal))
                aliases.Add(alias);
        }

        var sb = new StringBuilder();
        sb.AppendLine("127.0.0.1 localhost");
        sb.Append("127.0.1.1 ");
        sb.AppendLine(string.Join(" ", aliases));
        sb.AppendLine("::1 localhost ip6-localhost ip6-loopback");
        return sb.ToString();
    }

    private static async Task InputLoop(TtyDiscipline tty, Stream stdin, CancellationToken token, bool stdinIsConsole)
    {
        var buffer = new byte[256];
        try
        {
            if (OperatingSystem.IsWindows() && stdinIsConsole)
            {
                while (!token.IsCancellationRequested)
                {
                    var read = stdin.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                        break;

                    tty.Input(buffer.AsSpan(0, read).ToArray());
                }

                return;
            }

            while (!token.IsCancellationRequested)
            {
                var read = await stdin.ReadAsync(buffer, token);
                if (read == 0)
                {
                    // A redirected stdin closing is a persistent EOF, not just a single Ctrl-D keypress.
                    tty.CloseInput();
                    break;
                }

                tty.Input(buffer.AsSpan(0, read).ToArray());
            }
        }
        catch
        {
        }
    }

    private IContainerLogSink CreateContainerLogSink(ContainerLogDriver driver, string containerDir,
        ILoggerFactory loggerFactory)
    {
        return driver switch
        {
            ContainerLogDriver.JsonFile => new JsonFileContainerLogSink(Path.Combine(containerDir, "ctr.log"),
                loggerFactory.CreateLogger<JsonFileContainerLogSink>()),
            ContainerLogDriver.None => new NoneContainerLogSink(),
            _ => new NoneContainerLogSink()
        };
    }

    private static bool ShouldPrintHandlerProfile()
    {
        var value = Environment.GetEnvironmentVariable("PODISH_HANDLER_PROFILE");
        return !string.IsNullOrWhiteSpace(value) && value != "0";
    }

    private static void PrintHandlerProfile(Engine engine)
    {
        var stats = engine.GetHandlerProfileStats()
            .Where(static x => x.ExecCount != 0)
            .OrderByDescending(static x => x.ExecCount)
            .ToArray();
        var imageBase = engine.GetNativeImageBase();

        Console.Error.WriteLine("[Podish.HandlerProfile.Begin]");
        Console.Error.WriteLine($"base\t0x{imageBase.ToInt64():x}");
        foreach (var stat in stats)
            Console.Error.WriteLine($"{stat.ExecCount}\t0x{stat.Handler.ToInt64():x}");
        Console.Error.WriteLine("[Podish.HandlerProfile.End]");
    }

    private void TryExportGuestStats(KernelRuntime runtime, ContainerRunRequest request)
    {
        var engine = runtime.Engine;
        if (string.IsNullOrWhiteSpace(request.GuestStatsExportDir))
            return;

        try
        {
            var exportDir = Path.GetFullPath(request.GuestStatsExportDir);
            Directory.CreateDirectory(exportDir);
            using (var sequenceStream = File.Create(Path.Combine(exportDir, "sequence_profile.json")))
                runtime.DumpSequenceProfile(sequenceStream);

            var blocksPath = Path.Combine(exportDir, "blocks.bin");
            var skipBlocksDump = Environment.GetEnvironmentVariable("PODISH_SKIP_BLOCKS_EXPORT") is
                                     { Length: > 0 } value &&
                                 value != "0";
            if (!skipBlocksDump)
            {
                using var fs = File.Create(blocksPath);
                runtime.DumpAllBlocks(fs);
            }

            var nativeStats = engine.DumpStats();
            var blockStats = engine.GetBlockStats();
            var handlerProfile = engine.GetHandlerProfileStats()
                .Where(static x => x.ExecCount != 0)
                .OrderByDescending(static x => x.ExecCount)
                .Select(static x => new GuestStatsHandlerProfileEntry(
                    $"0x{x.Handler.ToInt64():x}",
                    x.ExecCount))
                .ToArray();

            var summary = new GuestStatsSummary(
                1,
                DateTimeOffset.UtcNow,
                request.ContainerId,
                request.Image,
                $"0x{engine.GetNativeImageBase().ToInt64():x}",
                nativeStats,
                GuestStatsBlockStats.FromSnapshot(blockStats),
                handlerProfile,
                new GuestStatsFiles("blocks.bin"));
#if FIBER_AARCH64_SMP
            var preparations = runtime.MemoryContext.BackingPagePool.GetDemandZeroPreparationStats();
            var fileFaults = runtime.MemoryContext.GetParallelFileFaultStats();
            summary = summary with
            {
                DemandZeroPreparations = new GuestStatsDemandZero(preparations.Prepared, preparations.Committed,
                    preparations.Discarded),
                ParallelDemandZeroFaults = runtime.MemoryContext.BackingPagePool.GetParallelDemandZeroFaults(),
                SharedParallelDemandZeroFaults = runtime.MemoryContext.BackingPagePool.GetSharedParallelDemandZeroFaults(),
                ParallelFileReadFaults = fileFaults.Reads,
                ParallelFileExecuteFaults = fileFaults.Fetches,
                SharedParallelFileReadFaults = fileFaults.SharedReads,
                SharedParallelFileExecuteFaults = fileFaults.SharedFetches
            };
#endif

            var summaryPath = Path.Combine(exportDir, "summary.json");
            using (var stream = File.Create(summaryPath))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                JsonSerializer.Serialize(writer, summary, PodishJsonContext.Default.GuestStatsSummary);
            }

            _logger.LogInformationDeferred("Exported guest stats for container {ContainerId} to {ExportDir}",
                $"{request.ContainerId}{exportDir}");
        }
        catch (Exception ex)
        {
            _logger.LogWarningDeferred(ex, "Failed to export guest stats for container {ContainerId}",
                $"{request.ContainerId}");
        }
    }

    private sealed class TarBlobLayerContentProvider : ILayerContentProvider, IDisposable
    {
        private readonly Dictionary<string, string> _digestToBlobPath;
        private readonly Lock _lock = new();
        private readonly Dictionary<string, FileStream> _streams = new(StringComparer.Ordinal);

        public TarBlobLayerContentProvider(Dictionary<string, string> digestToBlobPath)
        {
            _digestToBlobPath = digestToBlobPath;
        }

        public void Dispose()
        {
            lock (_lock)
            {
                foreach (var s in _streams.Values)
                    s.Dispose();
                _streams.Clear();
            }
        }

        public bool TryRead(LayerIndexEntry entry, long offset, Span<byte> buffer, out int bytesRead)
        {
            bytesRead = 0;
            if (entry.Type != InodeType.File) return true;

            var hasBlobBacking = entry.DataOffset >= 0 && !string.IsNullOrWhiteSpace(entry.BlobDigest);
            if (!hasBlobBacking && entry.InlineData != null)
            {
                if (offset >= entry.InlineData.Length) return true;
                var remaining = entry.InlineData.Length - (int)offset;
                var toCopy = Math.Min(buffer.Length, remaining);
                entry.InlineData.AsSpan((int)offset, toCopy).CopyTo(buffer);
                bytesRead = toCopy;
                return true;
            }

            if (entry.DataOffset < 0 || string.IsNullOrWhiteSpace(entry.BlobDigest))
                return false;
            if (!_digestToBlobPath.TryGetValue(entry.BlobDigest, out var blobPath))
                return false;
            if (offset < 0) return false;
            if ((ulong)offset >= entry.Size) return true;

            var remainingInEntry = (long)entry.Size - offset;
            if (remainingInEntry <= 0) return true;
            var maxReadable = (int)Math.Min(buffer.Length, remainingInEntry);
            if (maxReadable <= 0) return true;

            lock (_lock)
            {
                if (!_streams.TryGetValue(entry.BlobDigest, out var stream))
                {
                    stream = new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    _streams[entry.BlobDigest] = stream;
                }

                var start = entry.DataOffset + offset;
                if (start < 0 || start >= stream.Length)
                    return false;

                stream.Seek(start, SeekOrigin.Begin);
                while (bytesRead < maxReadable)
                {
                    var n = stream.Read(buffer[bytesRead..maxReadable]);
                    if (n <= 0)
                        return false;
                    bytesRead += n;
                }

                return true;
            }
        }
    }

    private sealed class ConsoleTtyDriver : ITtyDriver
    {
        private readonly IContainerLogSink _containerLogSink;
        private readonly Stream _stderr = Console.OpenStandardError();
        private readonly Stream _stdout = Console.OpenStandardOutput();
        private TtyDiscipline? _tty;

        public ConsoleTtyDriver(IContainerLogSink containerLogSink)
        {
            _containerLogSink = containerLogSink;
        }

        public int Write(TtyEndpointKind kind, ReadOnlySpan<byte> buffer)
        {
            var stream = kind == TtyEndpointKind.Stderr ? _stderr : _stdout;
            stream.Write(buffer);
            stream.Flush();
            _containerLogSink.Write(kind, buffer);
            return buffer.Length;
        }

        public void Flush()
        {
            _stdout.Flush();
            _stderr.Flush();
        }

        public bool CanWrite => true;

        public bool RegisterWriteWait(Action callback, KernelScheduler scheduler)
        {
            _ = scheduler;
            return false;
        }

        public void BindTty(TtyDiscipline tty)
        {
            _tty = tty;
        }
    }

    private sealed class BridgeTtyDriver : ITtyDriver, IDisposable
    {
        private const int OutputQueueCapacityBytes = 64 * 1024;
        private readonly PodishTerminalBridge _bridge;
        private readonly IContainerLogSink _containerLogSink;
        private readonly Lock _lock = new();
        private readonly AsyncWaitQueue _writeReady;
        private bool _disposed;
        private int _queuedBytes;

        public BridgeTtyDriver(PodishTerminalBridge bridge, IContainerLogSink containerLogSink,
            KernelScheduler scheduler)
        {
            _bridge = bridge;
            _containerLogSink = containerLogSink;
            _writeReady = new AsyncWaitQueue(scheduler);
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _disposed = true;
            }
        }

        public int Write(TtyEndpointKind kind, ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length == 0)
                return 0;

            ReadOnlySpan<byte> payload;
            lock (_lock)
            {
                if (_disposed)
                    return -(int)Errno.EIO;

                var space = OutputQueueCapacityBytes - _queuedBytes;
                if (space <= 0)
                {
                    _writeReady.Reset();
                    return -(int)Errno.EAGAIN;
                }

                var written = Math.Min(space, buffer.Length);
                payload = buffer[..written];
                _queuedBytes += written;
            }

            // On Wasm (single-threaded), emit synchronously on scheduler thread.
            // On native, same: the pump is the caller, so no background thread needed.
            _containerLogSink.Write(kind, payload);
            _bridge.EmitOutput(kind, payload);

            lock (_lock)
            {
                _queuedBytes -= payload.Length;
                if (_queuedBytes < OutputQueueCapacityBytes)
                    _writeReady.Signal();
            }

            return payload.Length;
        }

        public void Flush()
        {
        }

        public bool CanWrite
        {
            get
            {
                lock (_lock)
                {
                    return _queuedBytes < OutputQueueCapacityBytes;
                }
            }
        }

        public bool RegisterWriteWait(Action callback, KernelScheduler scheduler)
        {
            if (CanWrite)
                return false;
            _writeReady.Register(callback, scheduler);
            return true;
        }
    }

    private sealed class SchedulerSignalBroadcaster : ISignalBroadcaster
    {
        private readonly KernelScheduler _scheduler;

        public SchedulerSignalBroadcaster(KernelScheduler scheduler)
        {
            _scheduler = scheduler;
        }

        public void SignalProcessGroup(FiberTask? task, int pgid, int signal)
        {
            _scheduler.SignalProcessGroupFromAnyThread(pgid, signal);
        }

        public void SignalForegroundTask(FiberTask? task, int signal)
        {
            if (task != null)
                _scheduler.SignalTaskFromAnyThread(task, signal);
        }
    }
}
