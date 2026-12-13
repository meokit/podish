using System.Collections.Concurrent;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Text.Json;
using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Diagnostics;
using Fiberish.Memory;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Podish.Cli.Display;
using Podish.Cli.Pulse;
using Podish.Cli.Wayland;
using Podish.Core;
using Podish.Display;
using Podish.Wayland;
using LinuxSignal = Fiberish.Native.Signal;

namespace Podish.Cli;

internal class Program
{
    private const string CpuOption = "--cpu-opt";

    private static ILogger Logger = null!;
    private static ILoggerFactory ProgramLoggerFactory = NullLoggerFactory.Instance;

    private static readonly BlockingCollection<Action> MainThreadWork = new();
    private static int _mainThreadId;

    private static int Main(string[] args)
    {
        // SDL video needs the original application thread even when image loading resumes on a worker.
        _mainThreadId = Environment.CurrentManagedThreadId;
        var command = InvokeCommandAsync(args);
        _ = command.ContinueWith(_ => MainThreadWork.CompleteAdding(), TaskScheduler.Default);
        foreach (var work in MainThreadWork.GetConsumingEnumerable())
            work();
        return command.GetAwaiter().GetResult();
    }

    private static Task<int> RunContainerOnDisplayThread(bool needsDisplayThread, Func<int> run)
    {
        if (!needsDisplayThread || Environment.CurrentManagedThreadId == _mainThreadId)
            return Task.FromResult(run());

        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        MainThreadWork.Add(() =>
        {
            try
            {
                completion.SetResult(run());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        });
        return completion.Task;
    }

    private static async Task<int> InvokeCommandAsync(string[] args)
    {
        var rootCommand = new RootCommand("Run Linux containers and manage Podish images");

        // Global Options
        var logLevelOption = new Option<string>(
            new[] { "--log-level", "-l" },
            () => "warn",
            "Log messages above specified level: trace, debug, info, warn, error, fatal, panic");
        var logFileOption = new Option<string?>(
            new[] { "--log-file" },
            () => null,
            "Path to a file where Podish.Cli engine logs will be written");

        var rootOption = new Option<string?>(["--root", "--prefix"],
            "Storage root (default: PODISH_PREFIX, then $HOME/.podish)") { ArgumentHelpName = "directory" };
        rootOption.AddValidator(result =>
        {
            if (string.IsNullOrWhiteSpace(result.GetValueOrDefault<string>()))
                result.ErrorMessage = "--root requires a non-empty directory.";
        });
        CliStorage GetStorage(ParseResult result) => new(result.GetValueForOption(rootOption));
        rootCommand.AddGlobalOption(rootOption);
        rootCommand.AddGlobalOption(logLevelOption);
        rootCommand.AddGlobalOption(logFileOption);

        // --- Run Command ---
        var runCommand = new Command("run", "Run a command in a new container");

        var volumeOption = new Option<string[]>(
            new[] { "--volume", "-v" },
            "Bind mount a volume (e.g. /host/path:/guest/path)")
        {
            AllowMultipleArgumentsPerToken = false
        };
        var interactiveOption = new Option<bool>(
            new[] { "--interactive", "-i" },
            "Keep STDIN open even if not attached");
        var ttyOption = new Option<bool>(
            new[] { "--tty", "-t" },
            "Allocate a pseudo-TTY");
        var straceOption = new Option<bool>(
            new[] { "--strace", "-s" },
            "Enable syscall tracing (strace-like logs)");
        var initOption = new Option<bool>(
            new[] { "--init" },
            "Run with an engine-managed PID 1 reaper (podman --init compatible)");
        var rootfsOption = new Option<string?>(
            new[] { "--rootfs" },
            "Use a local root filesystem directory")
        {
            ArgumentHelpName = "directory",
            Arity = ArgumentArity.ZeroOrOne
        };
        var runPlatformOption = new Option<string?>("--platform", "Select the image platform (linux/386 or linux/arm64)");
        var fsBackendOption = new Option<string?>(
            new[] { "--fs-backend" },
            "Filesystem backend for image mode (layerfs|tmpfs|silkfs|overlay-tmpfs|overlay-silkfs)");
        var dataVolumeOption = new Option<string?>("--data-volume",
            "Mount a separate writable data store (absolute host directory:guest directory)");
        var dataVolumeFormatOption = new Option<string>("--data-volume-format", () => "silkfs",
            "Storage format: silkfs (default)");
        var dataQuotaOption = new Option<long?>("--data-quota-bytes",
            "Logical data-volume file-size quota (bytes; Android /data defaults to 4 GiB; 0 selects legacy unlimited Android /data; adjustable at next launch)");
        var tmpfsMountOption = new Option<string[]>("--tmpfs", "Mount tmpfs on an existing guest directory")
        {
            AllowMultipleArgumentsPerToken = false
        };
        var memoryOption = new Option<string?>(
            new[] { "--memory", "-m" },
            "Set container memory limit (e.g. 64M, 1G; minimum 32M)");
        var virtualCpusOption = new Option<int>("--vcpus", () => 1,
            "Number of guest virtual CPUs (requires SMP support for the guest architecture for more than one)");
        var cpuOptions = new Option<string[]>(CpuOption,
            "Pass Name=Value to libfibercpu. Repeat for each setting.")
        {
            ArgumentHelpName = "Name=Value",
            AllowMultipleArgumentsPerToken = false
        };

        var envOption = new Option<string[]>(
            new[] { "--env", "-e" },
            "Set environment variables (e.g. -e KEY=VALUE)")
        {
            AllowMultipleArgumentsPerToken = false
        };
        var userOption = new Option<string?>(
            new[] { "--user", "-u" },
            "Run the container process as USER[:GROUP] or UID[:GID]");
        var dnsOption = new Option<string[]>(
            new[] { "--dns" },
            "Set custom DNS servers")
        {
            AllowMultipleArgumentsPerToken = false
        };
        var containerLogDriverOption = new Option<string>(
            new[] { "--log-driver" },
            () => "json-file",
            "Container log driver (json-file|none)");
        var containerNameOption = new Option<string?>(
            new[] { "--name" },
            "Assign a name to the container");
        var autoRemoveOption = new Option<bool>(
            new[] { "--rm" },
            "Automatically remove the container when it exits");
        var hostnameOption = new Option<string?>(
            new[] { "--hostname" },
            "Set the container hostname (defaults to --name, then short container id)");
        var networkOption = new Option<string>(
            new[] { "--network" },
            () => "host",
            "Network mode (host|private)");
        var tailscaleOption = new Option<bool>("--tailscale",
            "Join a Tailnet as a temporary independent node (private mode, experimental).");
        var publishOption = new Option<string[]>(
            new[] { "--publish", "-p" },
            "Publish a container's port(s) to the host (e.g. hostPort:containerPort)")
        {
            AllowMultipleArgumentsPerToken = false
        };
        var guestStatsExportDirOption = new Option<string?>(
            new[] { "--guest-stats-dir" },
            () => null,
            "Export guest stats before teardown into this directory");
        var pulseServerOption = new Option<bool>(
            new[] { "--pulse-server" },
            "Enable a virtual PulseAudio server inside the guest at /run/pulse/native");
        var waylandServerOption = new Option<bool>(
            new[] { "--wayland-server" },
            "Enable the built-in Wayland compositor on Podish virtual DRM at /run/wayland-0");
        var waylandDesktopSizeOption = new Option<string>(
            new[] { "--wayland-desktop-size" },
            () => "1024x768",
            "Virtual Wayland desktop size as WIDTHxHEIGHT");
        var waylandThemeOption = new Option<string?>(
            "--wayland-theme",
            "Wayland window decoration theme name, theme directory, or Openbox/Labwc themerc file");
        var fbdevOption = new Option<bool>(
            "--fbdev",
            "Expose /dev/fb0 and display the guest framebuffer in an SDL window");
        var glesOption = new Option<bool>("--gles", "Expose host EGL and OpenGL ES up to 3.0 to the guest (ANGLE by default)");
        var kmsDrmOption = new Option<bool>("--kmsdrm", "Expose virtual DRM and the guest libgbm. Combine with --gles for guest GPU output");
        var kmsDrmDevicesOption = new Option<bool>("--kmsdrm-devices-only", "Expose virtual DRM without mounting guest libgbm");
        var compositorLibraryOption = new Option<string?>("--compositor", "Path to the host GPU compositor library");
        var androidBinderOption = new Option<bool>("--android-binder", "Expose Android Binder devices inside the guest");
        var fbdevSizeOption = new Option<string>(
            "--fbdev-size",
            () => "640x480",
            "Guest framebuffer size as WIDTHxHEIGHT");
        var checkpointFileOption = new Option<string?>("--checkpoint-file", "Enable /sys/podish/checkpoint to atomically save and stop the guest at this file");
        var checkpointAfterOption = new Option<double?>("--checkpoint-after", "Elapsed seconds before requesting a checkpoint");
        var restoreCheckpointOption = new Option<string?>("--restore-checkpoint", "Restore a previously saved guest checkpoint");
        var runImageArgument = new Argument<string?>("image",
            "Image to run, followed by optional guest command and arguments")
        {
            Arity = ArgumentArity.ZeroOrOne
        };
        string[] guestArgs = [];

        runCommand.AddOption(volumeOption);
        runCommand.AddOption(interactiveOption);
        runCommand.AddOption(ttyOption);
        runCommand.AddOption(straceOption);
        runCommand.AddOption(initOption);
        runCommand.AddOption(rootfsOption);
        runCommand.AddOption(runPlatformOption);
        runCommand.AddOption(fsBackendOption);
        runCommand.AddOption(dataVolumeOption);
        runCommand.AddOption(dataVolumeFormatOption);
        runCommand.AddOption(dataQuotaOption);
        runCommand.AddOption(tmpfsMountOption);
        runCommand.AddOption(memoryOption);
        runCommand.AddOption(virtualCpusOption);
        runCommand.AddOption(cpuOptions);
        runCommand.AddOption(envOption);
        runCommand.AddOption(userOption);
        runCommand.AddOption(dnsOption);
        runCommand.AddOption(containerLogDriverOption);
        runCommand.AddOption(containerNameOption);
        runCommand.AddOption(autoRemoveOption);
        runCommand.AddOption(hostnameOption);
        runCommand.AddOption(networkOption);
        runCommand.AddOption(tailscaleOption);
        runCommand.AddOption(publishOption);
        runCommand.AddOption(guestStatsExportDirOption);
        runCommand.AddOption(pulseServerOption);
        runCommand.AddOption(waylandServerOption);
        runCommand.AddOption(waylandDesktopSizeOption);
        runCommand.AddOption(waylandThemeOption);
        runCommand.AddOption(fbdevOption);
        runCommand.AddOption(glesOption);
        runCommand.AddOption(kmsDrmOption);
        runCommand.AddOption(kmsDrmDevicesOption);
        runCommand.AddOption(androidBinderOption);
        runCommand.AddOption(compositorLibraryOption);
        runCommand.AddOption(fbdevSizeOption);
        runCommand.AddOption(checkpointFileOption);
        runCommand.AddOption(checkpointAfterOption);
        runCommand.AddOption(restoreCheckpointOption);
        runCommand.AddArgument(runImageArgument);

        runCommand.SetHandler(async context =>
        {
            var volumes = context.ParseResult.GetValueForOption(volumeOption) ?? Array.Empty<string>();
            var interactive = context.ParseResult.GetValueForOption(interactiveOption);
            var tty = context.ParseResult.GetValueForOption(ttyOption);
            var strace = context.ParseResult.GetValueForOption(straceOption);
            var useInit = context.ParseResult.GetValueForOption(initOption);
            var rootfs = context.ParseResult.GetValueForOption(rootfsOption);
            var fsBackendRaw = context.ParseResult.GetValueForOption(fsBackendOption);
            var memoryRaw = context.ParseResult.GetValueForOption(memoryOption);
            var guestEnvs = context.ParseResult.GetValueForOption(envOption) ?? Array.Empty<string>();
            var requestedUser = context.ParseResult.GetValueForOption(userOption);
            var dnsServers = context.ParseResult.GetValueForOption(dnsOption) ?? Array.Empty<string>();
            var containerLogDriverRaw = context.ParseResult.GetValueForOption(containerLogDriverOption);
            var containerName = context.ParseResult.GetValueForOption(containerNameOption);
            var autoRemove = context.ParseResult.GetValueForOption(autoRemoveOption);
            var explicitHostname = context.ParseResult.GetValueForOption(hostnameOption);
            var networkRaw = context.ParseResult.GetValueForOption(networkOption) ?? "host";
            var publishRaw = context.ParseResult.GetValueForOption(publishOption) ?? Array.Empty<string>();
            var guestStatsExportDir = context.ParseResult.GetValueForOption(guestStatsExportDirOption);
            var enablePulseServer = context.ParseResult.GetValueForOption(pulseServerOption);
            var enableWaylandServer = context.ParseResult.GetValueForOption(waylandServerOption);
            var waylandDesktopSizeRaw = context.ParseResult.GetValueForOption(waylandDesktopSizeOption) ?? "1024x768";
            var waylandTheme = context.ParseResult.GetValueForOption(waylandThemeOption)?.Trim();
            var enableFbdev = context.ParseResult.GetValueForOption(fbdevOption);
            var fbdevSizeRaw = context.ParseResult.GetValueForOption(fbdevSizeOption) ?? "640x480";
            if (enableFbdev && enableWaylandServer)
            {
                Console.Error.WriteLine("[Podish.Cli] Use one display option per container. Pick --fbdev or --wayland-server.");
                context.ExitCode = 125;
                return;
            }

            if (!TryParseDisplaySize(fbdevSizeRaw, out var fbdevSize) ||
                fbdevSize.Width > FramebufferDevice.DimensionLimit || fbdevSize.Height > FramebufferDevice.DimensionLimit)
            {
                Console.Error.WriteLine(
                    $"[Podish.Cli] invalid --fbdev-size value: {fbdevSizeRaw}. Use WIDTHxHEIGHT with dimensions up to {FramebufferDevice.DimensionLimit}");
                context.ExitCode = 125;
                return;
            }

            var image = context.ParseResult.GetValueForArgument(runImageArgument);
            var useRootfs = context.ParseResult.FindResultFor(rootfsOption) != null;
            if (useRootfs)
            {
                rootfs ??= image;
                if (string.IsNullOrWhiteSpace(rootfs))
                {
                    Console.Error.WriteLine("[Podish.Cli] --rootfs requires a directory");
                    context.ExitCode = 125;
                    return;
                }

                rootfs = Path.GetFullPath(rootfs);
                image = null;
            }
            else if (string.IsNullOrWhiteSpace(image))
            {
                Console.Error.WriteLine("[Podish.Cli] image is required unless --rootfs is set");
                context.ExitCode = 125;
                return;
            }

            var checkpointFile = context.ParseResult.GetValueForOption(checkpointFileOption);
            var checkpointAfter = context.ParseResult.GetValueForOption(checkpointAfterOption);
            var restoreCheckpoint = context.ParseResult.GetValueForOption(restoreCheckpointOption);
            bool checkpointMode = checkpointFile != null || checkpointAfter.HasValue || restoreCheckpoint != null;
            bool privateAndroidCheckpoint = string.Equals(networkRaw.Trim(), "private", StringComparison.OrdinalIgnoreCase) && !useRootfs &&
                context.ParseResult.GetValueForOption(androidBinderOption);
            if (checkpointFile == null && checkpointAfter.HasValue ||
                checkpointAfter is double seconds && (!double.IsFinite(seconds) || seconds < 0 || seconds > int.MaxValue / 1000.0) ||
                checkpointMode && (interactive || tty || useInit || volumes.Length != 0 ||
                    context.ParseResult.GetValueForOption(dataVolumeOption) != null ||
                    (context.ParseResult.GetValueForOption(tmpfsMountOption)?.Length ?? 0) != 0 ||
                    enablePulseServer || enableFbdev || (enableWaylandServer && useRootfs) ||
                    (!enableWaylandServer && (context.ParseResult.GetValueForOption(kmsDrmOption) ||
                        context.ParseResult.GetValueForOption(kmsDrmDevicesOption))) ||
                    (!string.Equals(networkRaw.Trim(), "host", StringComparison.OrdinalIgnoreCase) && !privateAndroidCheckpoint) ||
                    context.ParseResult.GetValueForOption(tailscaleOption) || publishRaw.Length != 0))
            {
                Console.Error.WriteLine("[Podish.Cli] Checkpoint requires --checkpoint-file (optionally with --checkpoint-after) or --restore-checkpoint. Wayland requires OCI overlay-tmpfs. TTY, extra mounts, published ports, Tailscale, Pulse and standalone displays are unsupported. Private networking requires Android OCI overlay-tmpfs.");
                context.ExitCode = 125;
                return;
            }
            if (restoreCheckpoint != null && (guestArgs.Length != 0 ||
                    guestEnvs.Length != 0 || requestedUser != null || explicitHostname != null))
            {
                Console.Error.WriteLine("[Podish.Cli] Restore uses the saved guest command, environment, credentials and hostname; do not supply replacements.");
                context.ExitCode = 125;
                return;
            }
            var platform = context.ParseResult.GetValueForOption(runPlatformOption);
            if (!OciPullService.TryParsePlatform(platform, out _) || (useRootfs && platform != null))
            {
                Console.Error.WriteLine("[Podish.Cli] --platform requires an image and an architecture enabled in this build.");
                context.ExitCode = 125;
                return;
            }
            if (!TryParseFileSystemBackend(fsBackendRaw, useRootfs, out var fsBackend, out var fsBackendError))
            {
                Console.Error.WriteLine($"[Podish.Cli] invalid --fs-backend value: {fsBackendRaw}. {fsBackendError}");
                context.ExitCode = 125;
                return;
            }
            if (checkpointMode && (useRootfs ? fsBackend != ContainerFileSystemBackend.Hostfs :
                    fsBackend != ContainerFileSystemBackend.OverlayTmpfs))
            {
                Console.Error.WriteLine("[Podish.Cli] Checkpoint requires a direct Hostfs root or an OCI image with --fs-backend overlay-tmpfs.");
                context.ExitCode = 125;
                return;
            }
            if (image != null && File.Exists(Path.Combine(image, "image.json")))
                image = Path.GetFullPath(image);
            var exe = guestArgs.FirstOrDefault();
            var exeArgs = guestArgs.Skip(1).ToArray();

            long? memoryQuotaBytes = null;
            var virtualCpuCount = context.ParseResult.GetValueForOption(androidBinderOption) &&
                                  context.ParseResult.FindResultFor(virtualCpusOption) is not { IsImplicit: false }
                ? AndroidDeviceConfig.NativeVirtualCpuCount
                : context.ParseResult.GetValueForOption(virtualCpusOption);
            if (!ValidateVirtualCpuCount(virtualCpuCount))
            {
                context.ExitCode = 125;
                return;
            }

            if (!string.IsNullOrWhiteSpace(memoryRaw))
            {
                if (!ContainerMemoryLimits.TryParseMemoryQuotaBytes(memoryRaw!, out var parsedMemory,
                        out var memoryError))
                {
                    Console.Error.WriteLine($"[Podish.Cli] invalid --memory value: {memoryRaw}. {memoryError}");
                    context.ExitCode = 125;
                    return;
                }

                memoryQuotaBytes = parsedMemory;
            }

            var logLevelRaw = context.ParseResult.GetValueForOption(logLevelOption) ?? "warn";
            var logFile = context.ParseResult.GetValueForOption(logFileOption);

            if (!TryParseDisplaySize(waylandDesktopSizeRaw, out var waylandDesktopSize) ||
                waylandDesktopSize.Width > FramebufferDevice.DimensionLimit ||
                waylandDesktopSize.Height > FramebufferDevice.DimensionLimit)
            {
                Console.Error.WriteLine(
                    $"[Podish.Cli] invalid --wayland-desktop-size value: {waylandDesktopSizeRaw}. Use WIDTHxHEIGHT with dimensions up to {FramebufferDevice.DimensionLimit}");
                context.ExitCode = 125;
                return;
            }

            if (waylandTheme != null && (File.Exists(waylandTheme) || Directory.Exists(waylandTheme)))
                waylandTheme = Path.GetFullPath(waylandTheme);
            if (!TryLoadWaylandDesktopOptions(waylandDesktopSize, waylandTheme, out var waylandDesktopOptions))
            {
                context.ExitCode = 125;
                return;
            }

            var storage = GetStorage(context.ParseResult);
            var ociStoreImagesDir = storage.OciImages;
            var logsDir = storage.Logs;
            var containersDir = storage.Containers;

            if (!TryParsePodmanLogLevel(logLevelRaw, out var logLevel))
            {
                Console.Error.WriteLine(
                    $"[Podish.Cli] invalid --log-level value: {logLevelRaw}. Use trace|debug|info|warn|error|fatal|panic");
                context.ExitCode = 125;
                return;
            }

            logFile = ResolveEngineLogFile(logLevel, logFile, logsDir);

            if (!ContainerLogDriverParser.TryParse(containerLogDriverRaw, out var containerLogDriver))
            {
                Console.Error.WriteLine(
                    $"[Podish.Cli] invalid --log-driver value: {containerLogDriverRaw}. Use json-file|none");
                context.ExitCode = 125;
                return;
            }

            if (!TryParseNetworkMode(networkRaw, out var networkMode))
            {
                Console.Error.WriteLine($"[Podish.Cli] invalid --network value: {networkRaw}. Use host|private");
                context.ExitCode = 125;
                return;
            }

            var tailscale = context.ParseResult.GetValueForOption(tailscaleOption);
            if (tailscale && networkMode != NetworkMode.Private)
            {
                Console.Error.WriteLine("[Podish.Cli] --tailscale requires --network private.");
                context.ExitCode = 125;
                return;
            }

            if (networkMode == NetworkMode.Host && publishRaw.Length > 0)
            {
                Console.Error.WriteLine("[Podish.Cli] Error: --publish/-p is not supported in host network mode.");
                context.ExitCode = 125;
                return;
            }

            var publishedPorts = new List<PublishedPortSpec>();
            foreach (var p in publishRaw)
            {
                if (!TryParsePublishedPort(p, out var pSpec))
                {
                    Console.Error.WriteLine(
                        $"[Podish.Cli] invalid published port format: {p}. Expected hostPort:containerPort");
                    context.ExitCode = 125;
                    return;
                }

                publishedPorts.Add(pSpec);
            }

            SetupLogging(logLevel, logFile);
            using var _logScope = Logging.BeginScope(ProgramLoggerFactory);

            if (!PodishContainerMetadataStore.IsValidName(containerName))
            {
                Console.Error.WriteLine("[Podish.Cli] invalid --name. Allowed: [a-zA-Z0-9][a-zA-Z0-9_.-]*");
                context.ExitCode = 125;
                return;
            }

            if (!string.IsNullOrWhiteSpace(containerName) &&
                PodishContainerMetadataStore.ReadAll(containersDir)
                    .Any(x => string.Equals(x.Name, containerName, StringComparison.Ordinal)))
            {
                Console.Error.WriteLine($"[Podish.Cli] container name already exists: {containerName}");
                context.ExitCode = 125;
                return;
            }

            var containerId = Guid.NewGuid().ToString("N")[..12];
            var hostname = ResolveContainerHostname(explicitHostname, containerName, containerId);
            var containerDir = Path.Combine(containersDir, containerId);
            var eventStore = new ContainerEventStore(storage.Events);

            var imageRef = image ?? rootfs ?? "<unknown>";
            var rootfsPath = rootfs ?? image ?? string.Empty;
            if (image != null)
            {
                var ociStoreDir = GetImageStoreDirectory(ociStoreImagesDir, image, platform);
                if (!File.Exists(Path.Combine(rootfsPath, "image.json")) && File.Exists(Path.Combine(ociStoreDir, "image.json")))
                {
                    rootfsPath = ociStoreDir;
                }
                else if (!File.Exists(Path.Combine(rootfsPath, "image.json")))
                {
                    Console.Error.WriteLine($"[Podish.Cli] Unable to find image '{image}' locally");
                    Console.Error.WriteLine($"[Podish.Cli] Trying to pull {image}...");
                    var pullService = new OciPullService(Logger);
                    try
                    {
                        await pullService.PullAndStoreImageAsync(image, ociStoreDir, platform);
                        rootfsPath = ociStoreDir;
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[Podish.Cli Error] Failed to pull image: {ex.Message}");
                        context.ExitCode = 1;
                        return;
                    }
                }
            }
            else
            {
                if (!Directory.Exists(rootfsPath))
                {
                    Console.Error.WriteLine($"[Podish.Cli Error] --rootfs path not found: {rootfsPath}");
                    context.ExitCode = 1;
                    return;
                }
            }

            var kmsDrmDevicesOnly = context.ParseResult.GetValueForOption(kmsDrmDevicesOption);
            var rawSpec = new PodishRunSpec
            {
                Name = containerName,
                Hostname = hostname,
                AutoRemove = autoRemove,
                NetworkMode = networkMode,
                Tailscale = tailscale,
                Image = image,
                ImagePlatform = platform,
                Rootfs = rootfs,
                FileSystemBackend = ToCliValue(fsBackend),
                Exe = exe,
                ExeArgs = exeArgs,
                Volumes = volumes,
                DataVolume = context.ParseResult.GetValueForOption(dataVolumeOption),
                DataVolumeFormat = context.ParseResult.GetValueForOption(dataVolumeFormatOption)!,
                DataQuotaBytes = context.ParseResult.GetValueForOption(dataQuotaOption),
                TmpfsMounts = context.ParseResult.GetValueForOption(tmpfsMountOption) ?? [],
                Env = guestEnvs,
                User = requestedUser,
                Dns = dnsServers,
                Interactive = interactive,
                Tty = tty,
                Strace = strace,
                Init = useInit,
                PulseServer = enablePulseServer,
                WaylandServer = enableWaylandServer,
                WaylandDesktopWidth = waylandDesktopSize.Width,
                WaylandDesktopHeight = waylandDesktopSize.Height,
                WaylandTheme = waylandTheme,
                Fbdev = enableFbdev,
                Gles = context.ParseResult.GetValueForOption(glesOption),
                KmsDrm = kmsDrmDevicesOnly || context.ParseResult.GetValueForOption(kmsDrmOption),
                UseGuestKmsLibraries = kmsDrmDevicesOnly,
                AndroidBinder = context.ParseResult.GetValueForOption(androidBinderOption),
                CompositorLibraryPath = context.ParseResult.GetValueForOption(compositorLibraryOption) is { } rendererPath
                    ? Path.GetFullPath(rendererPath)
                    : null,
                FbdevWidth = fbdevSize.Width,
                FbdevHeight = fbdevSize.Height,
                MemoryQuotaBytes = memoryQuotaBytes,
                AArch64VirtualCpuCount = virtualCpuCount,
                CpuOptions = context.ParseResult.GetValueForOption(cpuOptions) ?? [],
                LogDriver = containerLogDriver.ToCliValue(),
                PublishedPorts = publishedPorts
            };
            PodishRunSpec spec;
            try
            {
                spec = ContainerLaunchSpecResolver.ResolveEffectiveSpec(rawSpec, rootfsPath, useRootfs);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Podish.Cli] invalid container launch configuration: {ex.Message}");
                context.ExitCode = 125;
                return;
            }

            Logger.LogInformationDeferred("Running image/rootfs: {Image}", $"{imageRef}");
            Logger.LogInformationDeferred("Executing: {Exe} {Args}", $"{spec.Exe}{string.Join(" ", spec.ExeArgs)}");
            Logger.LogInformationDeferred("Env: {Envs}", $"{string.Join(", ", spec.Env)}");

            var now = DateTimeOffset.UtcNow;
            var metadata = new PodishContainerMetadata
            {
                ContainerId = containerId,
                Name = containerName,
                Image = imageRef,
                State = "created",
                ExitCode = null,
                HasTerminal = interactive && tty,
                Running = false,
                CreatedAt = now,
                UpdatedAt = now,
                Spec = spec
            };
            PodishContainerMetadataStore.Write(containersDir, metadata);
            eventStore.Append(new ContainerEvent(DateTimeOffset.UtcNow, "container-create", containerId, imageRef));
            metadata.State = "running";
            metadata.Running = true;
            metadata.UpdatedAt = DateTimeOffset.UtcNow;
            PodishContainerMetadataStore.Write(containersDir, metadata);

            var exitCode = await RunContainerOnDisplayThread(spec.Fbdev || spec.WaylandServer || (spec.KmsDrm && spec.Gles), () => RunContainer(
                rootfsPath,
                spec.Exe ?? string.Empty,
                spec.ExeArgs,
                spec.WorkingDir,
                spec.Volumes,
                spec.DataVolume,
                spec.DataVolumeFormat,
                spec.DataQuotaBytes,
                spec.TmpfsMounts,
                spec.Env,
                spec.User,
                spec.Dns,
                useRootfs,
                spec.Interactive && spec.Tty,
                spec.Strace,
                spec.Init,
                fsBackend,
                containersDir,
                containerId,
                containerName,
                hostname,
                spec.NetworkMode,
                spec.Tailscale,
                imageRef,
                containerDir,
                containerLogDriver,
                eventStore,
                spec.PublishedPorts,
                guestStatsExportDir,
                spec.MemoryQuotaBytes,
                spec.AArch64VirtualCpuCount,
                spec.CpuOptions,
                spec.PulseServer,
                spec.WaylandServer,
                waylandDesktopOptions,
                spec.Fbdev ? new DisplaySize(spec.FbdevWidth, spec.FbdevHeight) : null, spec.Gles, spec.KmsDrm,
                spec.UseGuestKmsLibraries, spec.AndroidBinder, spec.CompositorLibraryPath,
                checkpointFile, checkpointAfter, restoreCheckpoint));
            metadata.State = "exited";
            metadata.Running = false;
            metadata.ExitCode = exitCode;
            metadata.UpdatedAt = DateTimeOffset.UtcNow;
            if (autoRemove)
            {
                eventStore.Append(new ContainerEvent(DateTimeOffset.UtcNow, "container-remove", containerId, imageRef));
                PodishContainerMetadataStore.Delete(containersDir, containerId);
            }
            else
            {
                PodishContainerMetadataStore.Write(containersDir, metadata);
            }

            context.ExitCode = exitCode;
        });

        // --- Start Command ---
        var startCommand = new Command("start", "Start an existing container by name or ID");
        var startContainerArgument = new Argument<string>("container", "Container name or ID");
        var startStraceOption = new Option<bool>(
            new[] { "--strace", "-s" },
            "Enable syscall tracing (strace-like logs)");
        var startArgsArgument = new Argument<string[]>(
            "exe-args",
            () => Array.Empty<string>(),
            "Override the container entrypoint (exe [args...])")
        {
            Arity = ArgumentArity.ZeroOrMore
        };
        startCommand.AddArgument(startContainerArgument);
        startCommand.AddOption(startStraceOption);
        startCommand.AddOption(guestStatsExportDirOption);
        startCommand.AddOption(cpuOptions);
        startCommand.AddArgument(startArgsArgument);
        startCommand.SetHandler(async context =>
        {
            var containerId = context.ParseResult.GetValueForArgument(startContainerArgument);
            var logLevelRaw = context.ParseResult.GetValueForOption(logLevelOption) ?? "warn";
            var logFile = context.ParseResult.GetValueForOption(logFileOption);
            var guestStatsExportDir = context.ParseResult.GetValueForOption(guestStatsExportDirOption);
            var startStrace = context.ParseResult.GetValueForOption(startStraceOption);
            var startArgs = guestArgs;
            var hasEntrypointOverride = startArgs.Length > 0;
            string? exeOverride = null;
            string[] exeArgsOverride = Array.Empty<string>();
            if (hasEntrypointOverride)
            {
                exeOverride = startArgs[0];
                exeArgsOverride = startArgs.Skip(1).ToArray();
            }

            var storage = GetStorage(context.ParseResult);
            var ociStoreImagesDir = storage.OciImages;
            var logsDir = storage.Logs;
            var containersDir = storage.Containers;

            if (!TryParsePodmanLogLevel(logLevelRaw, out var logLevel))
            {
                Console.Error.WriteLine(
                    $"[Podish.Cli] invalid --log-level value: {logLevelRaw}. Use debug|info|warn|error|fatal|panic");
                context.ExitCode = 125;
                return;
            }

            logFile = ResolveEngineLogFile(logLevel, logFile, logsDir);

            SetupLogging(logLevel, logFile);
            using var _logScope = Logging.BeginScope(ProgramLoggerFactory);

            var metadata = PodishContainerMetadataStore.Resolve(containersDir, containerId);
            if (metadata == null)
            {
                Console.Error.WriteLine($"[Podish.Cli] container not found: {containerId}");
                context.ExitCode = 125;
                return;
            }

            containerId = metadata.ContainerId;
            var containerDir = Path.Combine(containersDir, containerId);

            if (metadata?.Spec == null)
            {
                Console.Error.WriteLine("[Podish.Cli] container metadata is missing run spec");
                context.ExitCode = 125;
                return;
            }

            if (!ContainerLogDriverParser.TryParse(metadata.Spec.LogDriver, out var containerLogDriver))
            {
                Console.Error.WriteLine(
                    $"[Podish.Cli] invalid log driver in container metadata: {metadata.Spec.LogDriver}");
                context.ExitCode = 125;
                return;
            }

            var spec = metadata.Spec;
            var useRootfs = !string.IsNullOrWhiteSpace(spec.Rootfs);
            if (!OciPullService.TryParsePlatform(spec.ImagePlatform, out _))
            {
                Console.Error.WriteLine($"[Podish.Cli] unsupported stored platform: {spec.ImagePlatform}");
                context.ExitCode = 125;
                return;
            }
            if (!TryParseFileSystemBackend(spec.FileSystemBackend, useRootfs, out var fsBackend, out var fsBackendError))
            {
                Console.Error.WriteLine(
                    $"[Podish.Cli] invalid stored fs backend for container {containerId}: {spec.FileSystemBackend}. {fsBackendError}");
                context.ExitCode = 125;
                return;
            }
            var imageRef = metadata.Image ?? spec.Image ?? spec.Rootfs ?? "<unknown>";
            var rootfsPath = spec.Rootfs ?? spec.Image ?? string.Empty;
            var eventStore = new ContainerEventStore(storage.Events);

            if (!useRootfs)
            {
                if (string.IsNullOrWhiteSpace(spec.Image))
                {
                    Console.Error.WriteLine("[Podish.Cli] invalid container metadata: image is required");
                    context.ExitCode = 125;
                    return;
                }

                var ociStoreDir = GetImageStoreDirectory(ociStoreImagesDir, spec.Image, spec.ImagePlatform);
                if (!File.Exists(Path.Combine(rootfsPath, "image.json")) && File.Exists(Path.Combine(ociStoreDir, "image.json")))
                {
                    rootfsPath = ociStoreDir;
                }
                else if (!File.Exists(Path.Combine(rootfsPath, "image.json")))
                {
                    Console.Error.WriteLine($"[Podish.Cli] Unable to find image '{spec.Image}' locally");
                    Console.Error.WriteLine($"[Podish.Cli] Trying to pull {spec.Image}...");
                    var pullService = new OciPullService(Logger);
                    try
                    {
                        await pullService.PullAndStoreImageAsync(spec.Image, ociStoreDir, spec.ImagePlatform);
                        rootfsPath = ociStoreDir;
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[Podish.Cli Error] Failed to pull image: {ex.Message}");
                        context.ExitCode = 1;
                        return;
                    }
                }
            }
            else if (!Directory.Exists(rootfsPath))
            {
                Console.Error.WriteLine($"[Podish.Cli Error] --rootfs path not found: {rootfsPath}");
                context.ExitCode = 1;
                return;
            }

            if (!hasEntrypointOverride && ContainerLaunchSpecResolver.NeedsLegacyNormalization(spec))
            {
                try
                {
                    spec = ContainerLaunchSpecResolver.ResolveEffectiveSpec(spec, rootfsPath, useRootfs);
                    metadata.Spec = spec;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[Podish.Cli] invalid container launch configuration: {ex.Message}");
                    context.ExitCode = 125;
                    return;
                }
            }

            if (!TryLoadWaylandDesktopOptions(new DisplaySize(spec.WaylandDesktopWidth, spec.WaylandDesktopHeight),
                    spec.WaylandTheme, out var waylandDesktopOptions))
            {
                context.ExitCode = 125;
                return;
            }

            if (!ValidateVirtualCpuCount(spec.AArch64VirtualCpuCount))
            {
                context.ExitCode = 125;
                return;
            }

            Logger.LogInformationDeferred("Starting existing container {ContainerId}", $"{containerId}");
            if (hasEntrypointOverride)
            {
                Logger.LogInformationDeferred("Overriding entrypoint: {Exe} {Args}", $"{exeOverride}{string.Join(" ", exeArgsOverride)}");
            }
            metadata.State = "running";
            metadata.Running = true;
            metadata.ExitCode = null;
            metadata.UpdatedAt = DateTimeOffset.UtcNow;
            PodishContainerMetadataStore.Write(containersDir, metadata);
            var exitCode = await RunContainerOnDisplayThread(spec.Fbdev || spec.WaylandServer || (spec.KmsDrm && spec.Gles), () => RunContainer(
                rootfsPath,
                exeOverride ?? spec.Exe ?? string.Empty,
                hasEntrypointOverride ? exeArgsOverride : spec.ExeArgs,
                spec.WorkingDir,
                spec.Volumes,
                spec.DataVolume,
                spec.DataVolumeFormat,
                spec.DataQuotaBytes,
                spec.TmpfsMounts,
                spec.Env,
                spec.User,
                spec.Dns,
                !string.IsNullOrWhiteSpace(spec.Rootfs),
                spec.Interactive && spec.Tty,
                startStrace || spec.Strace,
                spec.Init,
                fsBackend,
                containersDir,
                containerId,
                metadata.Name,
                spec.Hostname ?? ResolveContainerHostname(null, metadata.Name, containerId),
                spec.NetworkMode,
                spec.Tailscale,
                imageRef,
                containerDir,
                containerLogDriver,
                eventStore,
                spec.PublishedPorts,
                guestStatsExportDir,
                spec.MemoryQuotaBytes,
                spec.AArch64VirtualCpuCount,
                [.. spec.CpuOptions, .. (context.ParseResult.GetValueForOption(cpuOptions) ?? [])],
                spec.PulseServer,
                spec.WaylandServer,
                waylandDesktopOptions,
                spec.Fbdev ? new DisplaySize(spec.FbdevWidth, spec.FbdevHeight) : null, spec.Gles, spec.KmsDrm,
                spec.UseGuestKmsLibraries, spec.AndroidBinder, spec.CompositorLibraryPath));
            metadata.State = "exited";
            metadata.Running = false;
            metadata.ExitCode = exitCode;
            metadata.UpdatedAt = DateTimeOffset.UtcNow;
            PodishContainerMetadataStore.Write(containersDir, metadata);
            context.ExitCode = exitCode;
        });

        // --- Pull Command ---
        var pullCommand = new Command("pull", "Pull an image from a registry");
        var pullImageArgument = new Argument<string>("image", "Image name to pull");
        var pullStoreOciOption = new Option<bool>("--store-oci", () => true) { IsHidden = true };
        var pullExtractOption = new Option<bool>("--extract", "Unpack the image to the storage root's images directory");
        var pullPlatformOption = new Option<string?>("--platform", "Select the image platform (linux/386 or linux/arm64)");
        pullCommand.AddArgument(pullImageArgument);
        pullCommand.AddOption(pullStoreOciOption);
        pullCommand.AddOption(pullExtractOption);
        pullCommand.AddOption(pullPlatformOption);
        pullCommand.SetHandler(async context =>
        {
            var image = context.ParseResult.GetValueForArgument(pullImageArgument);
            var storeOci = context.ParseResult.GetValueForOption(pullStoreOciOption);
            var extract = context.ParseResult.GetValueForOption(pullExtractOption);
            if (extract && storeOci && context.ParseResult.FindResultFor(pullStoreOciOption) is { IsImplicit: false })
            {
                Console.Error.WriteLine("[Podish.Cli] --extract and --store-oci are mutually exclusive.");
                context.ExitCode = 125;
                return;
            }

            var platform = context.ParseResult.GetValueForOption(pullPlatformOption);
            if (!OciPullService.TryParsePlatform(platform, out _))
            {
                Console.Error.WriteLine($"[Podish.Cli] unsupported platform: {platform}");
                context.ExitCode = 125;
                return;
            }
            var logLevelRaw = context.ParseResult.GetValueForOption(logLevelOption) ?? "warn";
            var logFile = context.ParseResult.GetValueForOption(logFileOption);

            var storage = GetStorage(context.ParseResult);
            var logsDir = storage.Logs;

            if (!TryParsePodmanLogLevel(logLevelRaw, out var logLevel))
            {
                Console.Error.WriteLine(
                    $"[Podish.Cli] invalid --log-level value: {logLevelRaw}. Use debug|info|warn|error|fatal|panic");
                context.ExitCode = 125;
                return;
            }

            logFile = ResolveEngineLogFile(logLevel, logFile, logsDir);

            SetupLogging(logLevel, logFile);
            using var _logScope = Logging.BeginScope(ProgramLoggerFactory);

            var pullService = new OciPullService(Logger);
            var safeImageName = OciPullService.GetImageCacheName(image, platform);


            try
            {
                if (extract || !storeOci)
                {
                    var outputDir = Path.Combine(storage.ExtractedImages, safeImageName);
                    await pullService.PullAndExtractImageAsync(image, outputDir, platform);
                    Console.WriteLine(outputDir);
                }
                else
                {
                    var storeDir = Path.Combine(storage.OciImages, safeImageName);
                    await pullService.PullAndStoreImageAsync(image, storeDir, platform);
                    Console.WriteLine(image);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Podish.Cli] Failed to pull image {image}: {ex.Message}");
                context.ExitCode = 1;
            }
        });

        // --- Save Command ---
        var saveCommand = new Command("save", "Save image(s) to an archive");
        var saveOutputOption = new Option<string?>(["--output", "-o"],
            "Write the OCI archive to a file (default: stdout)");
        var saveImagesArgument = new Argument<string[]>("images", "Image references")
        {
            Arity = ArgumentArity.OneOrMore
        };
        saveCommand.AddOption(saveOutputOption);
        saveCommand.AddArgument(saveImagesArgument);
        saveCommand.SetHandler(context =>
        {
            var logLevelRaw = context.ParseResult.GetValueForOption(logLevelOption) ?? "warn";
            var logFile = context.ParseResult.GetValueForOption(logFileOption);
            var output = context.ParseResult.GetValueForOption(saveOutputOption);
            var images = context.ParseResult.GetValueForArgument(saveImagesArgument) ?? Array.Empty<string>();

            var storage = GetStorage(context.ParseResult);
            var logsDir = storage.Logs;
            if (!TryParsePodmanLogLevel(logLevelRaw, out var logLevel))
            {
                Console.Error.WriteLine(
                    $"[Podish.Cli] invalid --log-level value: {logLevelRaw}. Use debug|info|warn|error|fatal|panic");
                context.ExitCode = 125;
                return;
            }

            logFile = ResolveEngineLogFile(logLevel, logFile, logsDir);

            SetupLogging(logLevel, logFile);
            using var _logScope = Logging.BeginScope(ProgramLoggerFactory);
            try
            {
                var svc = ImageArchiveService.ForStorageRoot(storage.Root);
                if (output is null or "-")
                {
                    using var stdout = Console.OpenStandardOutput();
                    svc.Save(stdout, images);
                }
                else
                {
                    svc.Save(output, images);
                    Console.WriteLine(output);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Podish.Cli] save failed: {ex.Message}");
                context.ExitCode = 1;
            }
        });

        // --- Load Command ---
        var loadCommand = new Command("load", "Load image(s) from an archive");
        var loadInputOption = new Option<string?>(["--input", "-i"],
            "Read an OCI archive from a file (default: stdin)");
        loadCommand.AddOption(loadInputOption);
        loadCommand.SetHandler(context =>
        {
            var logLevelRaw = context.ParseResult.GetValueForOption(logLevelOption) ?? "warn";
            var logFile = context.ParseResult.GetValueForOption(logFileOption);
            var input = context.ParseResult.GetValueForOption(loadInputOption);

            var storage = GetStorage(context.ParseResult);
            var logsDir = storage.Logs;
            if (!TryParsePodmanLogLevel(logLevelRaw, out var logLevel))
            {
                Console.Error.WriteLine(
                    $"[Podish.Cli] invalid --log-level value: {logLevelRaw}. Use debug|info|warn|error|fatal|panic");
                context.ExitCode = 125;
                return;
            }

            logFile = ResolveEngineLogFile(logLevel, logFile, logsDir);

            SetupLogging(logLevel, logFile);
            using var _logScope = Logging.BeginScope(ProgramLoggerFactory);
            try
            {
                var svc = ImageArchiveService.ForStorageRoot(storage.Root);
                using var archive = input is null or "-" ? Console.OpenStandardInput() : File.OpenRead(input);
                foreach (var image in svc.Load(archive))
                    Console.WriteLine(image);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Podish.Cli] load failed: {ex.Message}");
                context.ExitCode = 1;
            }
        });

        // --- Import Command ---
        var importCommand = new Command("import", "Import a rootfs tar as an image");
        var importSourceArgument = new Argument<string>("source", "Source rootfs tar file");
        var importReferenceArgument = new Argument<string?>("reference", () => "localhost/fiberpod-import:latest",
            "Target image reference");
        importCommand.AddArgument(importSourceArgument);
        importCommand.AddArgument(importReferenceArgument);
        importCommand.SetHandler(context =>
        {
            var logLevelRaw = context.ParseResult.GetValueForOption(logLevelOption) ?? "warn";
            var logFile = context.ParseResult.GetValueForOption(logFileOption);
            var source = context.ParseResult.GetValueForArgument(importSourceArgument);
            var reference = context.ParseResult.GetValueForArgument(importReferenceArgument)
                            ?? "localhost/fiberpod-import:latest";

            var storage = GetStorage(context.ParseResult);
            var logsDir = storage.Logs;
            if (!TryParsePodmanLogLevel(logLevelRaw, out var logLevel))
            {
                Console.Error.WriteLine(
                    $"[Podish.Cli] invalid --log-level value: {logLevelRaw}. Use debug|info|warn|error|fatal|panic");
                context.ExitCode = 125;
                return;
            }

            logFile = ResolveEngineLogFile(logLevel, logFile, logsDir);

            SetupLogging(logLevel, logFile);
            using var _logScope = Logging.BeginScope(ProgramLoggerFactory);
            try
            {
                var svc = ImageArchiveService.ForStorageRoot(storage.Root);
                var image = svc.Import(source, reference);
                Console.WriteLine(image);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Podish.Cli] import failed: {ex.Message}");
                context.ExitCode = 1;
            }
        });

        // --- Export Command ---
        var exportCommand = new Command("export", "Export a container filesystem as tar");
        var exportOutputOption = new Option<string?>(
            new[] { "--output", "-o" },
            "Write to an archive file (default: stdout)");
        var exportContainerArgument = new Argument<string>("container", "Container name or ID");
        exportCommand.AddOption(exportOutputOption);
        exportCommand.AddArgument(exportContainerArgument);
        exportCommand.SetHandler(context =>
        {
            var logLevelRaw = context.ParseResult.GetValueForOption(logLevelOption) ?? "warn";
            var logFile = context.ParseResult.GetValueForOption(logFileOption);
            var output = context.ParseResult.GetValueForOption(exportOutputOption);
            var container = context.ParseResult.GetValueForArgument(exportContainerArgument);

            var storage = GetStorage(context.ParseResult);
            var logsDir = storage.Logs;
            if (!TryParsePodmanLogLevel(logLevelRaw, out var logLevel))
            {
                Console.Error.WriteLine(
                    $"[Podish.Cli] invalid --log-level value: {logLevelRaw}. Use debug|info|warn|error|fatal|panic");
                context.ExitCode = 125;
                return;
            }

            logFile = ResolveEngineLogFile(logLevel, logFile, logsDir);

            SetupLogging(logLevel, logFile);
            using var _logScope = Logging.BeginScope(ProgramLoggerFactory);
            try
            {
                var svc = ImageArchiveService.ForStorageRoot(storage.Root);
                if (output is null or "-")
                {
                    using var stdout = Console.OpenStandardOutput();
                    svc.ExportToStream(container, stdout);
                    stdout.Flush();
                }
                else
                {
                    svc.Export(container, output);
                    Console.WriteLine(output);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Podish.Cli] export failed: {ex.Message}");
                context.ExitCode = 1;
            }
        });

        // --- PS Command ---
        var psCommand = new Command("ps", "List containers");
        var psAllOption = new Option<bool>(new[] { "--all", "-a" }, "Show all containers (default: only running)");
        var psFormatOption = new Option<string>(
            new[] { "--format" },
            () => "table",
            "Output format (table|json)");
        psCommand.AddOption(psAllOption);
        psCommand.AddOption(psFormatOption);
        psCommand.SetHandler(context =>
        {
            var showAll = context.ParseResult.GetValueForOption(psAllOption);
            var format = context.ParseResult.GetValueForOption(psFormatOption) ?? "table";
            var storage = GetStorage(context.ParseResult);
            var containersDir = storage.Containers;
            var rows = PodishContainerMetadataStore.ReadAll(containersDir)
                .Where(x => showAll || string.Equals(x.State, "running", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => x.UpdatedAt)
                .ToList();

            if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(JsonSerializer.Serialize(rows,
                    PodishCliJsonContext.Default.ListPodishContainerMetadata));
                return;
            }

            if (!string.Equals(format, "table", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine($"[Podish.Cli] invalid --format value: {format}. Use table|json");
                context.ExitCode = 125;
                return;
            }

            Console.WriteLine("CONTAINER ID   NAME                 IMAGE                           STATE     EXIT");
            foreach (var c in rows)
            {
                var id = (c.ContainerId ?? string.Empty).PadRight(14).Substring(0, 14);
                var name = (c.Name ?? string.Empty).PadRight(20).Substring(0, 20);
                var image = (c.Image ?? string.Empty).PadRight(32).Substring(0, 32);
                var state = (c.State ?? "unknown").PadRight(9).Substring(0, 9);
                var exit = c.ExitCode?.ToString() ?? "";
                Console.WriteLine($"{id} {name} {image} {state} {exit}");
            }
        });

        // --- Rename Command ---
        var renameCommand = new Command("rename", "Rename a container");
        var renameOldArgument = new Argument<string>("container", "Container name or ID");
        var renameNewArgument = new Argument<string>("new-name", "New container name");
        renameCommand.AddArgument(renameOldArgument);
        renameCommand.AddArgument(renameNewArgument);
        renameCommand.SetHandler(context =>
        {
            var oldQuery = context.ParseResult.GetValueForArgument(renameOldArgument);
            var newName = context.ParseResult.GetValueForArgument(renameNewArgument);
            var storage = GetStorage(context.ParseResult);
            var containersDir = storage.Containers;

            if (!PodishContainerMetadataStore.IsValidName(newName))
            {
                Console.Error.WriteLine("[Podish.Cli] invalid new name. Allowed: [a-zA-Z0-9][a-zA-Z0-9_.-]*");
                context.ExitCode = 125;
                return;
            }

            var all = PodishContainerMetadataStore.ReadAll(containersDir);
            var existing = all.FirstOrDefault(x =>
                string.Equals(x.Name, newName, StringComparison.Ordinal) ||
                string.Equals(x.ContainerId, newName, StringComparison.Ordinal));
            if (existing != null)
            {
                Console.Error.WriteLine($"[Podish.Cli] name already exists: {newName}");
                context.ExitCode = 125;
                return;
            }

            var target = PodishContainerMetadataStore.Resolve(containersDir, oldQuery);
            if (target == null)
            {
                Console.Error.WriteLine($"[Podish.Cli] container not found: {oldQuery}");
                context.ExitCode = 125;
                return;
            }

            target.Name = newName;
            target.UpdatedAt = DateTimeOffset.UtcNow;
            PodishContainerMetadataStore.Write(containersDir, target);
            Console.WriteLine($"{target.ContainerId} {target.Name}");
        });

        // --- RM Command ---
        var rmCommand = new Command("rm", "Remove container(s) by name or ID");
        var rmContainersArgument = new Argument<string[]>("containers", "Container names or IDs")
        {
            Arity = ArgumentArity.OneOrMore
        };
        var rmForceOption = new Option<bool>(new[] { "--force", "-f" }, "Force remove running container metadata");
        rmCommand.AddArgument(rmContainersArgument);
        rmCommand.AddOption(rmForceOption);
        rmCommand.SetHandler(context =>
        {
            var targets = context.ParseResult.GetValueForArgument(rmContainersArgument) ?? Array.Empty<string>();
            var force = context.ParseResult.GetValueForOption(rmForceOption);
            var storage = GetStorage(context.ParseResult);
            var containersDir = storage.Containers;
            var eventStore = new ContainerEventStore(storage.Events);

            foreach (var query in targets)
            {
                var metadata = PodishContainerMetadataStore.Resolve(containersDir, query);
                if (metadata == null)
                {
                    Console.Error.WriteLine($"[Podish.Cli] container not found: {query}");
                    context.ExitCode = 1;
                    continue;
                }

                if (!force && string.Equals(metadata.State, "running", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine(
                        $"[Podish.Cli] refusing to remove running container {query}; use rm -f");
                    context.ExitCode = 1;
                    continue;
                }

                PodishContainerMetadataStore.Delete(containersDir, metadata.ContainerId);

                eventStore.Append(new ContainerEvent(
                    DateTimeOffset.UtcNow,
                    "container-remove",
                    metadata.ContainerId,
                    metadata.Image ?? string.Empty));
                Console.WriteLine(metadata.ContainerId);
            }
        });

        // --- Images Command ---
        var imagesCommand = new Command("images", "List local images");
        imagesCommand.SetHandler(context =>
        {
            var storage = GetStorage(context.ParseResult);
            var ociStoreImagesDir = storage.OciImages;
            if (!Directory.Exists(ociStoreImagesDir))
                return;

            Console.WriteLine(
                "REPOSITORY                    TAG                 DIGEST                             LAYERS");
            foreach (var dir in Directory.GetDirectories(ociStoreImagesDir).OrderBy(x => x, StringComparer.Ordinal))
            {
                var imagePath = Path.Combine(dir, "image.json");
                if (!File.Exists(imagePath))
                    continue;

                try
                {
                    var image = JsonSerializer.Deserialize(File.ReadAllText(imagePath),
                        PodishCliJsonContext.Default.OciStoredImage);
                    if (image == null)
                        continue;

                    var (repo, tag) = SplitImageReference(image.ImageReference);
                    var digest = image.ManifestDigest ?? string.Empty;
                    Console.WriteLine(
                        $"{repo.PadRight(29).Substring(0, 29)} {tag.PadRight(19).Substring(0, 19)} {digest.PadRight(34).Substring(0, 34)} {image.Layers.Count}");
                }
                catch
                {
                    // ignore malformed metadata
                }
            }
        });

        // --- Image Command ---
        var imageCommand = new Command("image", "Manage images");
        var imageRmCommand = new Command("rm", "Remove image(s)");
        var imageRmTargets = new Argument<string[]>("images", "Image references")
        {
            Arity = ArgumentArity.OneOrMore
        };
        imageRmCommand.AddArgument(imageRmTargets);
        imageRmCommand.SetHandler(context =>
        {
            var targets = context.ParseResult.GetValueForArgument(imageRmTargets) ?? Array.Empty<string>();
            var storage = GetStorage(context.ParseResult);
            var ociStoreImagesDir = storage.OciImages;
            var imagesDir = storage.ExtractedImages;
            foreach (var target in targets)
            {
                var matched = FindImageDirectoryByReference(ociStoreImagesDir, target);
                if (matched == null)
                {
                    Console.Error.WriteLine($"[Podish.Cli] image not found: {target}");
                    context.ExitCode = 1;
                    continue;
                }

                Directory.Delete(matched, true);
                var extractedDir = Path.Combine(imagesDir, Path.GetFileName(matched));
                if (Directory.Exists(extractedDir))
                    Directory.Delete(extractedDir, true);
                Console.WriteLine(target);
            }
        });
        imageCommand.AddCommand(imageRmCommand);

        // --- Logs Command ---
        var logsCommand = new Command("logs", "Fetch container logs");
        var logsContainerArgument = new Argument<string>("container", "Container name or ID");
        var logsTimestampsOption = new Option<bool>(new[] { "--timestamps", "-t" }, "Show timestamps");
        logsCommand.AddArgument(logsContainerArgument);
        logsCommand.AddOption(logsTimestampsOption);
        logsCommand.SetHandler(context =>
        {
            var containerQuery = context.ParseResult.GetValueForArgument(logsContainerArgument);
            var showTimestamps = context.ParseResult.GetValueForOption(logsTimestampsOption);

            var storage = GetStorage(context.ParseResult);
            var containersDir = storage.Containers;
            var container = PodishContainerMetadataStore.Resolve(containersDir, containerQuery);
            var containerId = container?.ContainerId ?? containerQuery;
            var logPath = Path.Combine(containersDir, containerId, "ctr.log");
            if (!PodishContainerMetadataStore.IsValidName(containerId) || !File.Exists(logPath))
            {
                Console.Error.WriteLine($"[Podish.Cli] log file not found for container {containerQuery}");
                context.ExitCode = 1;
                return;
            }

            foreach (var line in File.ReadLines(logPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                ContainerLogEntry? entry;
                try
                {
                    entry = JsonSerializer.Deserialize(line, PodishCliJsonContext.Default.ContainerLogEntry);
                }
                catch
                {
                    continue;
                }

                if (entry == null) continue;

                if (showTimestamps)
                    Console.Out.Write($"{entry.Time:O} ");
                Console.Out.Write(entry.Log);
            }
        });

        // --- Events Command ---
        var eventsCommand = new Command("events", "Show container runtime events");
        var eventsFormatOption = new Option<string>(
            new[] { "--format" },
            () => "default",
            "Output format (default|json)");
        eventsCommand.AddOption(eventsFormatOption);
        eventsCommand.SetHandler(context =>
        {
            var format = context.ParseResult.GetValueForOption(eventsFormatOption) ?? "default";

            var storage = GetStorage(context.ParseResult);
            var store = new ContainerEventStore(storage.Events);
            foreach (var evt in store.ReadAll())
            {
                if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine(JsonSerializer.Serialize(evt, PodishCliJsonContext.Default.ContainerEvent));
                    continue;
                }

                var exitPart = evt.ExitCode.HasValue ? $" exit={evt.ExitCode.Value}" : string.Empty;
                var imagePart = !string.IsNullOrEmpty(evt.Image) ? $" image={evt.Image}" : string.Empty;
                var msgPart = !string.IsNullOrEmpty(evt.Message) ? $" msg={evt.Message}" : string.Empty;
                Console.WriteLine($"{evt.Time:O} {evt.Type} {evt.ContainerId}{imagePart}{exitPart}{msgPart}");
            }
        });

        // A device profile contains no raw command or host path. Native image
        // selection is explicit; execute via the existing run parser/handler.
        var androidRunCommand = new Command("android-run", "Run an Android device profile with a prepared native ARM64 image");
        var deviceConfigOption = new Option<string>("--config", "Device v1 JSON file") { IsRequired = true };
        var deviceImageOption = new Option<string>("--image", "Prepared Android ARM64 OCI image or store directory") { IsRequired = true };
        var deviceFpsOption = new Option<int?>("--fps", "Override the device frame rate limit for this run (15, 30 or 60)");
        var deviceDryRunOption = new Option<bool>("--dry-run", "Print the resolved native CLI argument array without launching");
        var deviceCheckRuntimeOption = new Option<bool>("--check-runtime",
            "With --dry-run, verify the current runtime supports and can configure the Android CPU profile");
        var deviceCpusOption = new Option<int>("--vcpus", () => AndroidDeviceConfig.NativeVirtualCpuCount,
            "Number of Android guest virtual CPUs");
        androidRunCommand.AddOption(deviceCpusOption);
        androidRunCommand.AddOption(deviceConfigOption);
        androidRunCommand.AddOption(deviceImageOption);
        androidRunCommand.AddOption(deviceFpsOption);
        androidRunCommand.AddOption(deviceDryRunOption);
        androidRunCommand.AddOption(deviceCheckRuntimeOption);
        var deviceDataOption = new Option<string?>("--data-volume", "Persistent SilkFS HOST_DIRECTORY:/data");
        var deviceQuotaOption = new Option<long?>("--data-quota-bytes", "Override logical data quota in bytes (4 GiB by default; 0 = legacy unlimited)");
        androidRunCommand.AddOption(deviceDataOption);
        androidRunCommand.AddOption(deviceQuotaOption);
        var deviceHwcOption = new Option<FileInfo?>("--hwcomposer", "Bind an Android arm64 hwcomposer.podish.so read-only over the image HAL");
        androidRunCommand.AddOption(deviceHwcOption);
        var deviceHostGlOption = new Option<DirectoryInfo?>("--host-gl-adapters", "Directory containing the Android Host GL EGL adapter and its thunk library");
        var deviceCompositorOption = new Option<FileInfo?>("--compositor", "Path to the macOS Vulkan compositor for the Android Host GL profile");
        androidRunCommand.AddOption(deviceHostGlOption);
        androidRunCommand.AddOption(deviceCompositorOption);
        var deviceTailscaleOption = new Option<bool>("--tailscale", "Join an independent Tailnet as a temporary node.");
        androidRunCommand.AddOption(deviceTailscaleOption);
        androidRunCommand.SetHandler(async context =>
        {
            try
            {
                var configPath = context.ParseResult.GetValueForOption(deviceConfigOption)!;
                if (new FileInfo(configPath).Length > 16384)
                    throw new ArgumentException("Device configuration is too large.");
                var device = AndroidDeviceConfig.Parse(await File.ReadAllTextAsync(configPath),
                    context.ParseResult.GetValueForOption(deviceFpsOption));
                var deviceCpus = context.ParseResult.GetValueForOption(deviceCpusOption);
                if (deviceCpus < 1 || deviceCpus > KernelScheduler.MaxAArch64VirtualCpuCount)
                    throw new ArgumentException($"--vcpus must be between 1 and {KernelScheduler.MaxAArch64VirtualCpuCount}.");
                var image = context.ParseResult.GetValueForOption(deviceImageOption)!;
                var data = context.ParseResult.GetValueForOption(deviceDataOption);
                var quota = context.ParseResult.GetValueForOption(deviceQuotaOption);
                var tailscale = context.ParseResult.GetValueForOption(deviceTailscaleOption);
                var hwc = context.ParseResult.GetValueForOption(deviceHwcOption);
                if (hwc is { Exists: false })
                    throw new ArgumentException($"Missing Android hardware composer: {hwc.FullName}");
                var adapters = context.ParseResult.GetValueForOption(deviceHostGlOption);
                var compositor = context.ParseResult.GetValueForOption(deviceCompositorOption);
                string[] runArgs;
                if (adapters is null && compositor is null)
                {
                    runArgs = device.NativeSoftwareRunArguments(image, data, quota, tailscale: tailscale, hwcPath: hwc?.FullName, virtualCpus: deviceCpus);
                }
                else
                {
                    if (adapters is null || compositor is null)
                        throw new ArgumentException("Use --host-gl-adapters and --compositor together.");
                    if (!OperatingSystem.IsMacOS())
                        throw new ArgumentException("The Android Host GL profile requires macOS.");
                    if (!compositor.Exists)
                        throw new ArgumentException($"Missing Android Host GL compositor: {compositor.FullName}");
                    foreach (var name in new[] { "libGLES_podish_host.so", "libGLES_podish_thunks.so" })
                        if (!File.Exists(Path.Combine(adapters.FullName, name)))
                            throw new ArgumentException($"Missing Android Host GL adapter: {Path.Combine(adapters.FullName, name)}");
                    runArgs = device.NativeHostGlRunArguments(image, adapters.FullName, compositor.FullName,
                        data, quota, tailscale: tailscale, hwcPath: hwc?.FullName, virtualCpus: deviceCpus);
                }
                if (context.ParseResult.GetValueForOption(deviceCheckRuntimeOption))
                {
                    if (!context.ParseResult.GetValueForOption(deviceDryRunOption))
                        throw new ArgumentException("--check-runtime requires --dry-run.");
#if !FIBER_GUEST_AARCH64
                    throw new InvalidOperationException("Native Android requires an AArch64 guest build.");
#else
                    // Use the actual native CPU option parser, not a build stamp
                    // or an optimistic command-line-only check. This fails on
                    // non-JIT builds before packaging opens any display.
                    var cpuOptions = new List<string>();
                    for (var i = 0; i + 1 < runArgs.Length; i++)
                        if (runArgs[i] == "--cpu-opt")
                            cpuOptions.Add(runArgs[++i]);
                    using var cpuRuntime = new MemoryRuntimeContext();
                    cpuRuntime.ConfigureCpu(cpuOptions.ToArray());
                    cpuRuntime.FinishCpuRun();
#endif
                }
                if (context.ParseResult.GetValueForOption(deviceDryRunOption))
                {
                    Console.WriteLine(JsonSerializer.Serialize(runArgs, PodishCliJsonContext.Default.StringArray));
                    return;
                }
                var root = GetStorage(context.ParseResult).Root;
                var level = context.ParseResult.GetValueForOption(logLevelOption) ?? "warn";
                var logFile = context.ParseResult.GetValueForOption(logFileOption);
                string[] launchArgs = logFile is null
                    ? ["--root", root, "--log-level", level, .. runArgs]
                    : ["--root", root, "--log-level", level, "--log-file", logFile, .. runArgs];
                context.ExitCode = await InvokeCommandAsync(launchArgs);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
            {
                Console.Error.WriteLine($"[Podish.Cli] Android device: {ex.Message}");
                context.ExitCode = 125;
            }
        });
        var androidCommand = new Command("android", "Manage Android device profiles");
        AddCommandAlias(androidCommand, "run", androidRunCommand);
        androidRunCommand.IsHidden = true;
        rootCommand.AddCommand(androidRunCommand);
        rootCommand.AddCommand(androidCommand);

        rootCommand.AddCommand(runCommand);
        rootCommand.AddCommand(startCommand);
        rootCommand.AddCommand(psCommand);
        rootCommand.AddCommand(rmCommand);
        rootCommand.AddCommand(renameCommand);
        rootCommand.AddCommand(imagesCommand);
        rootCommand.AddCommand(imageCommand);
        rootCommand.AddCommand(pullCommand);
        rootCommand.AddCommand(saveCommand);
        rootCommand.AddCommand(loadCommand);
        rootCommand.AddCommand(importCommand);
        rootCommand.AddCommand(exportCommand);

        var containerCommand = new Command("container", "Manage containers");
        foreach (var command in new[] { runCommand, startCommand, rmCommand, renameCommand, exportCommand, logsCommand })
            AddCommandAlias(containerCommand, command.Name, command);
        AddCommandAlias(containerCommand, "ls", psCommand, "list", "ps");
        rootCommand.AddCommand(containerCommand);

        foreach (var command in new[] { pullCommand, saveCommand, loadCommand, importCommand })
            AddCommandAlias(imageCommand, command.Name, command);
        AddCommandAlias(imageCommand, "ls", imagesCommand, "list");
        AddCommandAlias(rootCommand, "rmi", imageRmCommand);

        var volumeExportCommand = new Command("data-export", "Export a stopped native data volume as tar");
        var volumeStoreArgument = new Argument<string>("data-store", "Absolute native data volume directory");
        var volumeOutputOption = new Option<string>(["--output", "-o"], "Output .tar/.tar.gz/.tgz archive (must not exist)")
        {
            IsRequired = true
        };
        volumeExportCommand.AddArgument(volumeStoreArgument);
        volumeExportCommand.AddOption(volumeOutputOption);
        volumeExportCommand.SetHandler(context =>
        {
            try
            {
                DataVolumeArchive.ExportNative(
                    context.ParseResult.GetValueForArgument(volumeStoreArgument),
                    context.ParseResult.GetValueForOption(volumeOutputOption)!);
                context.ExitCode = 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Podish.Cli] Data export failed: {ex.Message}");
                context.ExitCode = 1;
            }
        });
        var volumeCommand = new Command("volume", "Manage Podish data volumes");
        AddCommandAlias(volumeCommand, "export", volumeExportCommand);
        volumeExportCommand.IsHidden = true;
        rootCommand.AddCommand(volumeExportCommand);
        rootCommand.AddCommand(volumeCommand);

        rootCommand.AddCommand(logsCommand);
        rootCommand.AddCommand(eventsCommand);

        var hostArgs = SplitGuestArguments(rootCommand, args, out guestArgs, out var unknownOption);
        if (unknownOption != null)
        {
            Console.Error.WriteLine($"[Podish.Cli] unknown option: {unknownOption}");
            return 125;
        }

        return await rootCommand.InvokeAsync(hostArgs);
    }

    private static void AddCommandAlias(Command parent, string name, Command source, params string[] aliases)
    {
        var command = new Command(name, source.Description) { Handler = source.Handler };
        foreach (var argument in source.Arguments)
            command.AddArgument(argument);
        foreach (var option in source.Options.Where(option => option.Parents.Contains(source)))
            command.AddOption(option);
        foreach (var alias in aliases)
            command.AddAlias(alias);
        parent.AddCommand(command);
    }

    private static void SetupLogging(LogLevel logLevel, string? logFile)
    {
        if (string.IsNullOrEmpty(logFile))
        {
            ProgramLoggerFactory = NullLoggerFactory.Instance;
            Logger = NullLogger<Program>.Instance;
            return;
        }

        ProgramLoggerFactory = LoggerFactory.Create(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(logLevel);
            builder.AddProvider(new FileLoggerProvider(logFile));
        });
        Logger = ProgramLoggerFactory.CreateLogger<Program>();
    }

    private static string[] SplitGuestArguments(Command root, string[] args,
        out string[] guestArgs, out string? unknownOption)
    {
        guestArgs = [];
        unknownOption = null;
        var command = root;
        var index = 0;
        while (index < args.Length)
        {
            var token = args[index++];
            var name = token.Split('=', 2)[0];
            var option = root.Options.FirstOrDefault(option => option.HasAlias(name));
            if (option != null)
            {
                if (name == token)
                    index++;
                continue;
            }

            var subcommand = command.Subcommands.FirstOrDefault(child => child.HasAlias(token));
            if (subcommand == null)
                return args;
            command = subcommand;
            if (command.Subcommands.Count == 0)
                break;
        }

        if (command.Name is not ("run" or "start") || !command.Arguments.Any())
            return args;

        var options = command.Options.Concat(root.Options)
            .SelectMany(option => option.Aliases.Select(alias => (alias, option)))
            .DistinctBy(pair => pair.alias)
            .ToDictionary(pair => pair.alias, pair => pair.option, StringComparer.Ordinal);
        var hostArgs = new List<string>(args.Take(index));
        var rootfs = false;
        var startContainerFound = false;
        for (; index < args.Length; index++)
        {
            var token = args[index];
            var equals = token.IndexOf('=');
            var name = equals < 0 ? token : token[..equals];

            if (token.StartsWith("-XX:", StringComparison.Ordinal))
            {
                hostArgs.Add(CpuOption + "=" + token[4..]);
                continue;
            }

            // Translate the CPU shorthands used by older launch scripts.
            var legacyCpuName = name switch
            {
                "--block-cache-size" => "BlockCacheSize",
                "--jit-arena-size" => "JitArenaSize",
                _ => null
            };
            if (legacyCpuName != null)
            {
                if (equals < 0 && (index + 1 >= args.Length || args[index + 1] == "--"))
                {
                    hostArgs.Add(CpuOption);
                    break;
                }

                var value = equals < 0 ? args[++index] : token[(equals + 1)..];
                hostArgs.Add($"{CpuOption}={legacyCpuName}={value}");
                continue;
            }

            if (options.TryGetValue(name, out var option))
            {
                hostArgs.Add(token);
                if (name == "--rootfs")
                {
                    // Accept --rootfs as a switch before other options, as well
                    // as the original --rootfs DIRECTORY / --rootfs=DIRECTORY forms.
                    if (equals < 0 && (index + 1 >= args.Length || args[index + 1].StartsWith('-')))
                        continue;
                    rootfs = true;
                }

                if (equals < 0 && index + 1 < args.Length &&
                    (option.ValueType != typeof(bool) || bool.TryParse(args[index + 1], out _)))
                    hostArgs.Add(args[++index]);
                continue;
            }

            if (token == "--")
            {
                index++;
                if (!rootfs && !startContainerFound && index < args.Length)
                {
                    hostArgs.Add("--");
                    hostArgs.Add(args[index++]);
                }

                guestArgs = args[index..];
                break;
            }

            if (token.StartsWith('-'))
            {
                if (token is "--help" or "-h" or "-?")
                    return hostArgs.Append(token).ToArray();

                // Keep POSIX short option bundles, including a value attached
                // to the last option. Let System.CommandLine parse the bundle.
                var shortOption = ShortOptionWithValue(name, options, out var isBundle);
                if (!isBundle)
                {
                    unknownOption = token;
                    return args;
                }

                hostArgs.Add(token);
                if (shortOption && equals < 0 && index + 1 < args.Length)
                    hostArgs.Add(args[++index]);
                continue;
            }

            if (command.Name == "start" && !startContainerFound)
            {
                startContainerFound = true;
                hostArgs.Add(token);
                continue;
            }

            // With a valued --rootfs or after the container name in start,
            // this positional is already the guest command.
            if (!rootfs && !startContainerFound)
            {
                hostArgs.Add(token);
                index++;
                if (index < args.Length && args[index] == "--")
                    index++;
            }

            guestArgs = args[index..];
            break;
        }
        return hostArgs.ToArray();
    }

    private static bool ShortOptionWithValue(string name, IReadOnlyDictionary<string, Option> options,
        out bool isBundle)
    {
        isBundle = false;
        if (name.Length <= 2 || name[1] == '-')
            return false;

        for (var index = 1; index < name.Length; index++)
        {
            if (!options.TryGetValue($"-{name[index]}", out var option))
                return false;
            if (option.ValueType != typeof(bool))
            {
                isBundle = true;
                return index == name.Length - 1;
            }
        }

        isBundle = true;
        return false;
    }

    private static string GetImageStoreDirectory(string imagesDir, string image, string? platform)
    {
        var store = Path.Combine(imagesDir, OciPullService.GetImageCacheName(image, platform));
        if (platform == null && !File.Exists(Path.Combine(store, "image.json")))
        {
            var defaultPlatformStore = Path.Combine(imagesDir,
                OciPullService.GetImageCacheName(image, OciPullService.DefaultArchitecture));
            if (File.Exists(Path.Combine(defaultPlatformStore, "image.json")))
                return defaultPlatformStore;
        }

        return store;
    }

    private static (string Repository, string Tag) SplitImageReference(string imageRef)
    {
        if (string.IsNullOrWhiteSpace(imageRef))
            return ("<none>", "<none>");
        var idx = imageRef.LastIndexOf(':');
        if (idx <= 0 || idx == imageRef.Length - 1 || imageRef[(idx - 1)..].Contains('/'))
            return (imageRef, "latest");
        return (imageRef[..idx], imageRef[(idx + 1)..]);
    }

    private static string? FindImageDirectoryByReference(string ociStoreImagesDir, string imageRef)
    {
        if (!Directory.Exists(ociStoreImagesDir))
            return null;

        foreach (var dir in Directory.GetDirectories(ociStoreImagesDir))
        {
            var imagePath = Path.Combine(dir, "image.json");
            if (!File.Exists(imagePath))
                continue;

            try
            {
                var image = JsonSerializer.Deserialize(File.ReadAllText(imagePath),
                    PodishCliJsonContext.Default.OciStoredImage);
                if (image != null && (string.Equals(image.ImageReference, imageRef, StringComparison.Ordinal) ||
                                      string.Equals(Path.GetFileName(dir), imageRef, StringComparison.Ordinal)))
                    return dir;
            }
            catch
            {
                // ignore malformed metadata
            }
        }

        return null;
    }

    private static bool TryParsePodmanLogLevel(string raw, out LogLevel level)
    {
        return PodishContext.TryParsePodmanLogLevel(raw, out level);
    }

    private static bool TryParseNetworkMode(string raw, out NetworkMode mode)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "host":
                mode = NetworkMode.Host;
                return true;
            case "private":
                mode = NetworkMode.Private;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    private static bool TryParseFileSystemBackend(string? raw, bool useRootfs,
        out ContainerFileSystemBackend backend, out string error)
    {
        var normalized = (raw ?? (useRootfs ? "hostfs" : "overlay-silkfs")).Trim().ToLowerInvariant();
        backend = normalized switch
        {
            "" when useRootfs => ContainerFileSystemBackend.Hostfs,
            "" => ContainerFileSystemBackend.OverlaySilkfs,
            "hostfs" => ContainerFileSystemBackend.Hostfs,
            "tmpfs" => ContainerFileSystemBackend.Tmpfs,
            "silkfs" => ContainerFileSystemBackend.Silkfs,
            "layerfs" => ContainerFileSystemBackend.Layerfs,
            "overlay-tmpfs" => ContainerFileSystemBackend.OverlayTmpfs,
            "overlay-silkfs" => ContainerFileSystemBackend.OverlaySilkfs,
            _ => ContainerFileSystemBackend.Hostfs
        };

        if (normalized.Length > 0 &&
            normalized is not ("hostfs" or "layerfs" or "tmpfs" or "silkfs" or "overlay-tmpfs" or "overlay-silkfs"))
        {
            error = "Use hostfs|layerfs|tmpfs|silkfs|overlay-tmpfs|overlay-silkfs";
            return false;
        }

        if (useRootfs && backend != ContainerFileSystemBackend.Hostfs)
        {
            error = "--rootfs currently only supports hostfs";
            return false;
        }

        if (!useRootfs && backend == ContainerFileSystemBackend.Hostfs)
        {
            error = "hostfs requires --rootfs";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static string ToCliValue(ContainerFileSystemBackend backend)
    {
        return backend switch
        {
            ContainerFileSystemBackend.Hostfs => "hostfs",
            ContainerFileSystemBackend.Tmpfs => "tmpfs",
            ContainerFileSystemBackend.Silkfs => "silkfs",
            ContainerFileSystemBackend.Layerfs => "layerfs",
            ContainerFileSystemBackend.OverlayTmpfs => "overlay-tmpfs",
            ContainerFileSystemBackend.OverlaySilkfs => "overlay-silkfs",
            _ => throw new ArgumentOutOfRangeException(nameof(backend), backend, null)
        };
    }

    private static string? ResolveEngineLogFile(LogLevel logLevel, string? explicitLogFile, string logsDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitLogFile))
            return explicitLogFile;
        if (logLevel > LogLevel.Debug)
            return null;

        Directory.CreateDirectory(logsDir);
        CleanupOldAutoEngineLogs(logsDir, 20);
        return Path.Combine(logsDir, $"engine_{DateTime.Now:yyyyMMdd_HHmmss}_{Environment.ProcessId}.log");
    }

    private static bool TryParsePublishedPort(string raw, out PublishedPortSpec spec)
    {
        spec = null!;
        var parts = raw.Split(':');
        if (parts.Length != 2) return false;

        if (!int.TryParse(parts[0], out var hostPort) || hostPort < 1 || hostPort > 65535) return false;
        if (!int.TryParse(parts[1], out var containerPort) || containerPort < 1 || containerPort > 65535) return false;

        spec = new PublishedPortSpec
        {
            HostPort = hostPort,
            ContainerPort = containerPort,
            Protocol = TransportProtocol.Tcp
        };
        return true;
    }

    private static bool TryLoadWaylandDesktopOptions(DisplaySize size, string? theme, out WaylandDesktopOptions options)
    {
        try
        {
            options = new WaylandDesktopOptions(size.Width, size.Height, WaylandUiTheme.Load(theme));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"[Podish.Cli] Could not load Wayland theme '{theme}': {ex.Message}");
            options = default;
            return false;
        }
    }

    private static bool TryParseDisplaySize(string raw, out DisplaySize size)
    {
        size = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var parts = raw.Split(['x', 'X'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], out var width) ||
            !int.TryParse(parts[1], out var height) ||
            width <= 0 ||
            height <= 0)
            return false;

        size = new DisplaySize(width, height);
        return true;
    }

    private static void CleanupOldAutoEngineLogs(string logsDir, int keep)
    {
        try
        {
            var oldLogs = new DirectoryInfo(logsDir)
                .GetFiles("engine_*.log", SearchOption.TopDirectoryOnly)
                .OrderByDescending(x => x.CreationTimeUtc)
                .Skip(keep);

            foreach (var file in oldLogs)
                file.Delete();
        }
        catch
        {
        }
    }

    private static string ResolveContainerHostname(string? explicitHostname, string? containerName, string containerId)
    {
        if (!string.IsNullOrWhiteSpace(explicitHostname))
            return explicitHostname.Trim();
        if (!string.IsNullOrWhiteSpace(containerName))
            return containerName.Trim();
        return containerId;
    }

    private static bool ValidateVirtualCpuCount(int count)
    {
        if (count >= 1 && count <= KernelScheduler.MaxVirtualCpuCount) return true;
        Console.Error.WriteLine(KernelScheduler.MaxVirtualCpuCount == 1
            ? "[Podish.Cli] --vcpus must be 1 in this build. Enable FiberI386Smp or FiberAArch64Smp for your guest."
            : $"[Podish.Cli] --vcpus must be between 1 and {KernelScheduler.MaxVirtualCpuCount}.");
        return false;
    }

    private static int RunContainer(string rootfsPath, string exe, string[] exeArgs, string? workingDir, string[] volumes,
        string? dataVolume, string dataVolumeFormat, long? dataQuotaBytes, string[] tmpfsMounts, string[] guestEnvs, string? user, string[] dnsServers, bool rootfsMode, bool useTty, bool strace, bool useEngineInit,
        ContainerFileSystemBackend fsBackend,
        string containersDir,
        string containerId, string? containerName, string hostname, NetworkMode networkMode, bool tailscale, string image,
        string containerDir, ContainerLogDriver logDriver,
        ContainerEventStore eventStore, IReadOnlyList<PublishedPortSpec> publishedPorts, string? guestStatsExportDir,
        long? memoryQuotaBytes, int virtualCpuCount, string[] cpuOptions, bool enablePulseServer, bool enableWaylandServer,
        WaylandDesktopOptions waylandDesktopOptions, DisplaySize? fbdevSize, bool enableGles,
        bool enableKmsDrm, bool useGuestKmsLibraries, bool enableAndroidBinder, string? compositorLibraryPath,
        string? checkpointFile = null, double? checkpointAfter = null, string? restoreCheckpoint = null)
    {
        using var _logScope = Logging.BeginScope(ProgramLoggerFactory);
        using var runtimeThread = new ContainerRuntimeThread(Logger, ProgramLoggerFactory);
        using var pulseServerState = enablePulseServer ? new PulseServerState(ProgramLoggerFactory) : null;
        if (enableWaylandServer && (waylandDesktopOptions.Width is < 1 or > FramebufferDevice.DimensionLimit ||
                                    waylandDesktopOptions.Height is < 1 or > FramebufferDevice.DimensionLimit))
        {
            Logger.LogErrorDeferred("Virtual KMS desktop dimensions must be between 1 and {Limit}", $"{FramebufferDevice.DimensionLimit}");
            return 125;
        }

        if (compositorLibraryPath != null && (!OperatingSystem.IsMacOS() || !enableWaylandServer))
        {
            Logger.LogError("--compositor requires macOS and --wayland-server.");
            return 125;
        }

        var waylandDisplayState = enableWaylandServer
            ? new WaylandDisplayServerState(ProgramLoggerFactory, waylandDesktopOptions, enableGles,
                OperatingSystem.IsMacOS() ? compositorLibraryPath : null)
            : null;
        var waylandIngressBridge = enableWaylandServer ? new WaylandDisplayIngressBridge() : null;
        bool checkpointWayland = enableWaylandServer && (checkpointFile != null || restoreCheckpoint != null);
        VirtualDisplayClock? displayClock = null;
        Podish.Cli.Display.MacDisplayLink? displayLink = null;
        var androidTouch = enableWaylandServer && enableAndroidBinder ? new VirtualConsoleInput() : null;
        var framebuffer = fbdevSize is DisplaySize size ? new FramebufferDevice(size.Width, size.Height) : null;
        var enableKmsOutput = enableKmsDrm && enableGles && framebuffer == null && !enableWaylandServer;
        var kmsInput = enableKmsOutput ? new VirtualConsoleInput() : null;
        var processController = framebuffer != null || enableKmsOutput || enableWaylandServer
            ? new ContainerProcessController()
            : null;
        using var framebufferHost = framebuffer != null ? new FramebufferDisplayHost(ProgramLoggerFactory, framebuffer) : null;
        try
        {
            using var kmsBackend = enableKmsOutput
                ? new SdlDisplayBackend(ProgramLoggerFactory.CreateLogger<SdlDisplayBackend>()) : null;
            SdlDisplayOutput? kmsWindow;
            try
            {
                kmsWindow = kmsBackend?.CreateEglOutput(new DisplayOutputOptions(
                    DrmCardInode.ModeWidth, DrmCardInode.ModeHeight, "Podish KMSDRM",
                    DisplayVSyncMode.Disabled, Resizable: false, HideSystemCursor: true));
            }
            catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
            {
                Logger.LogErrorDeferred("KMSDRM display initialization failed. {Message}", $"{ex.Message}");
                return 125;
            }
            using var kmsOutput = kmsWindow;
            try
            {
                // A short guest can finish before SDL creates its window, especially on X11.
                framebufferHost?.Start();
                waylandDisplayState?.Start();
                if (androidTouch != null && OperatingSystem.IsMacOSVersionAtLeast(14) &&
                    waylandDisplayState is { MetalView: not 0 })
                {
                    displayClock = new VirtualDisplayClock();
                    displayLink = new Podish.Cli.Display.MacDisplayLink(waylandDisplayState.MetalView, displayClock);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException
                                       or BadImageFormatException)
            {
                if (enableWaylandServer && framebufferHost == null)
                    Logger.LogErrorDeferred("Built-in Wayland compositor initialization failed. {Message}", $"{ex.Message}");
                else
                    Logger.LogErrorDeferred("Host display initialization failed. {Message}", $"{ex.Message}");
                return 125;
            }
            var runtimeTask = runtimeThread.Start(new ContainerRunRequest
            {
                RootfsPath = rootfsPath,
                CheckpointFile = checkpointFile,
                CheckpointAfter = checkpointAfter.HasValue ? TimeSpan.FromSeconds(checkpointAfter.Value) : null,
                RestoreCheckpoint = restoreCheckpoint,
                ContainerName = containerName,
                Exe = exe,
                ExeArgs = exeArgs,
                WorkingDir = workingDir,
                Volumes = volumes,
                DataVolume = dataVolume,
                DataVolumeFormat = dataVolumeFormat,
                DataQuotaBytes = dataQuotaBytes,
                TmpfsMounts = tmpfsMounts,
                GuestEnvs = guestEnvs,
                User = user,
                DnsServers = dnsServers,
                RootfsMode = rootfsMode,
                UseTty = useTty,
                Strace = strace,
                UseEngineInit = useEngineInit,
                UseOverlay = fsBackend is ContainerFileSystemBackend.OverlaySilkfs or ContainerFileSystemBackend.OverlayTmpfs,
                FileSystemBackend = fsBackend,
                ContainerId = containerId,
                Hostname = hostname,
                NetworkMode = networkMode,
                Tailscale = tailscale,
                Image = image,
                ContainerDir = containerDir,
                LogDriver = logDriver,
                EventStore = eventStore,
                PublishedPorts = publishedPorts,
                GuestStatsExportDir = guestStatsExportDir,
                Framebuffer = framebuffer,
                EnableGles = enableGles,
                EnableKmsDrm = enableKmsDrm,
                UseGuestKmsLibraries = useGuestKmsLibraries,
                EnableAndroidBinder = enableAndroidBinder,
                EnableSharedGpuBacking = waylandDisplayState?.UsesVulkan == true,
                KmsWindow = kmsOutput?.KmsWindow,
                KmsInput = kmsInput,
                CompositorScanout = waylandDisplayState?.Scanout,
                CompositorTextures = waylandDisplayState?.GuestTextures,
                ProcessController = processController,
                MemoryQuotaBytes = memoryQuotaBytes,
                AArch64VirtualCpuCount = virtualCpuCount,
                CpuOptions = cpuOptions,
                EnablePulseServer = enablePulseServer,
                EnableWaylandServer = enableWaylandServer,
                WaylandDesktopWidth = waylandDesktopOptions.Width,
                WaylandDesktopHeight = waylandDesktopOptions.Height,
                WaylandScale120 = waylandDisplayState?.Scale120 ?? 120,
                WaylandCompositorLibrary = compositorLibraryPath == null ? null : Path.GetFullPath(compositorLibraryPath),
                CheckpointWaylandFactory = checkpointWayland ? ownerPid => CreateWaylandDaemon(ownerPid,
                    waylandDesktopOptions, waylandDisplayState, waylandIngressBridge) : null,
                ConfigureCheckpointWaylandInput = checkpointWayland && androidTouch != null ?
                    (runtime, scheduler) => androidTouch.RegisterTouchscreen(runtime.Syscalls, scheduler) : null,
                ConfigureVirtualDaemons = enablePulseServer || (enableWaylandServer && !checkpointWayland)
                    ? (runtime, scheduler, uts, parentPid) =>
                    {
                        displayClock?.Register(runtime.Syscalls, scheduler);
                        androidTouch?.RegisterTouchscreen(runtime.Syscalls, scheduler);
                        RegisterVirtualDaemons(rootfsPath, runtime, scheduler, uts, parentPid, pulseServerState,
                            enableWaylandServer, waylandDesktopOptions, waylandDisplayState, waylandIngressBridge);
                    }
                    : null
            });

            if (framebufferHost != null)
            {
                try
                {
                    framebufferHost.RunMainLoop(runtimeTask);
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Framebuffer display failed");
                    return 125;
                }
                finally
                {
                    if (!runtimeTask.IsCompleted)
                    {
                        processController!.TrySignalInitProcess((int)LinuxSignal.SIGKILL);
                        runtimeTask.GetAwaiter().GetResult();
                    }
                }
            }
            else if (kmsOutput != null && kmsInput != null)
            {
                var forwarder = new DisplayInputForwarder(kmsInput);
                try
                {
                    while (!runtimeTask.IsCompleted && !kmsOutput.IsClosed)
                    {
                        kmsOutput.PumpEvents();
                        forwarder.Drain(kmsOutput);
                        Thread.Sleep(8);
                    }
                }
                finally
                {
                    forwarder.Release();
                    if (!runtimeTask.IsCompleted)
                    {
                        processController!.TrySignalInitProcess((int)LinuxSignal.SIGKILL);
                        runtimeTask.GetAwaiter().GetResult();
                    }
                }
            }
            else if (waylandDisplayState != null && waylandIngressBridge != null)
            {
                try
                {
                    waylandDisplayState.RunMainLoop(runtimeTask, waylandIngressBridge, androidTouch);
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Wayland display failed");
                    return 125;
                }
                finally
                {
                    // WindowClosed stops only the Wayland virtual daemon.
                    // Terminate the guest init and await regular container
                    // cleanup, including flushing the independent /data
                    // SilkFS store. Otherwise closing the app leaves the
                    // runtime alive forever, holding the device lock.
                    if (!runtimeTask.IsCompleted)
                    {
                        processController!.TrySignalInitProcess((int)LinuxSignal.SIGKILL);
                        runtimeTask.GetAwaiter().GetResult();
                    }
                }
            }

            return runtimeTask.GetAwaiter().GetResult();
        }
        finally
        {
            displayLink?.Dispose();
            waylandDisplayState?.Dispose();
        }
    }

    private static void RegisterVirtualDaemons(string rootfsPath, KernelRuntime runtime, KernelScheduler scheduler,
        UTSNamespace? uts, int ownerPid, PulseServerState? pulseServerState, bool enableWaylandServer,
        WaylandDesktopOptions waylandDesktopOptions, WaylandDisplayServerState? waylandDisplayState,
        WaylandDisplayIngressBridge? waylandIngressBridge)
    {
        var registry = new VirtualDaemonRegistry(runtime.Syscalls, scheduler);
        if (pulseServerState != null)
        {
            CleanupVirtualSocket(rootfsPath, runtime, ContainerRunRequest.PulseServerSocketPath,
                "Podish.RegisterVirtualDaemons.pulse.cleanup");
            var pulseDaemon = new PodishPulseVirtualDaemon(ContainerRunRequest.PulseServerSocketPath,
                ownerPid, pulseServerState);
            var pulseRuntime = registry.Spawn(pulseDaemon, parentPid: ownerPid, uts: uts);
            Logger.LogInformationDeferred("Registered Podish virtual Pulse daemon pid={Pid} ownerPid={OwnerPid} path={Path}",
                $"{pulseRuntime.Process.TGID}{ownerPid}{pulseDaemon.UnixPath}");
        }

        if (enableWaylandServer)
        {
            CleanupVirtualSocket(rootfsPath, runtime, ContainerRunRequest.WaylandDisplaySocketPath,
                "Podish.RegisterVirtualDaemons.wayland.cleanup");
            var waylandDaemon = CreateWaylandDaemon(ownerPid, waylandDesktopOptions, waylandDisplayState, waylandIngressBridge);
            var waylandRuntime = registry.Spawn(waylandDaemon, parentPid: ownerPid, uts: uts);
            Logger.LogInformationDeferred("Registered Podish virtual Wayland daemon pid={Pid} ownerPid={OwnerPid} path={Path}",
                $"{waylandRuntime.Process.TGID}{ownerPid}{waylandDaemon.UnixPath}");
        }
    }

    private static PodishWaylandVirtualDaemon CreateWaylandDaemon(int ownerPid, WaylandDesktopOptions options,
        WaylandDisplayServerState? display, WaylandDisplayIngressBridge? ingress) => new(
        ContainerRunRequest.WaylandDisplaySocketPath, ownerPid, ProgramLoggerFactory, display?.Presenter,
        ingress, display != null, options, enableGpuBuffers: display?.GuestTextures != null,
        scale120: display?.Scale120 ?? 120, enableLinearPrime: display?.UsesVulkan == true, displayState: display);

    private static void CleanupVirtualSocket(string rootfsPath, KernelRuntime runtime, string unixPath, string reason)
    {
        var hostSocketPath = Path.Combine(rootfsPath, unixPath.TrimStart('/'));
        try
        {
            if (File.Exists(hostSocketPath))
                File.Delete(hostSocketPath);
        }
        catch (Exception ex)
        {
            Logger.LogDebugDeferred(ex, "Failed to delete stale host socket path {Path}", $"{hostSocketPath}");
        }

        var existing = runtime.Syscalls.PathWalk(unixPath);
        if (existing.IsValid && existing.Dentry?.Inode?.Type == InodeType.Socket)
        {
            var (parentLoc, name, err) = runtime.Syscalls.PathWalkForCreate(unixPath);
            if (err == 0 && parentLoc.Dentry?.Inode != null && !string.IsNullOrEmpty(name))
                try
                {
                    parentLoc.Dentry.Inode.Unlink(name);
                    _ = parentLoc.Dentry.TryUncacheChild(name, reason, out _);
                }
                catch
                {
                }
        }
    }
}

internal static class ContainerLogDriverExtensions
{
    public static string ToCliValue(this ContainerLogDriver driver)
    {
        return driver == ContainerLogDriver.None ? "none" : "json-file";
    }
}

/// <summary>
///     Simple file logger provider that writes logs to a file.
/// </summary>
file class FileLoggerProvider : ILoggerProvider
{
    private readonly string _filePath;
    private readonly Lock _lock = new();
    private StreamWriter? _writer;

    public FileLoggerProvider(string filePath)
    {
        _filePath = filePath;
        if (File.Exists(filePath)) File.Delete(filePath);
        _writer = new StreamWriter(File.Open(filePath, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = true
        };
    }

    public ILogger CreateLogger(string categoryName)
    {
        return new FileLogger(categoryName, this);
    }

    public void Dispose()
    {
        _writer?.Dispose();
        _writer = null;
    }

    public void WriteLog(string message)
    {
        lock (_lock)
        {
            _writer?.WriteLine(message);
        }
    }
}

file class FileLogger : ILogger
{
    private readonly string _categoryName;
    private readonly FileLoggerProvider _provider;

    public FileLogger(string categoryName, FileLoggerProvider provider)
    {
        _categoryName = categoryName;
        _provider = provider;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        return null;
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        return true;
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var timestamp = DateTime.UtcNow.ToString("HH:mm:ss.fff");
        var level = logLevel switch
        {
            LogLevel.Trace => "TRCE",
            LogLevel.Debug => "DBUG",
            LogLevel.Information => "INFO",
            LogLevel.Warning => "WARN",
            LogLevel.Error => "FAIL",
            LogLevel.Critical => "CRIT",
            _ => logLevel.ToString().ToUpper()[..4]
        };
        var message = $"[{timestamp}] [{level}] {_categoryName}: {formatter(state, exception)}";
        if (exception != null) message += $"\n{exception}";
        _provider.WriteLog(message);
    }
}
