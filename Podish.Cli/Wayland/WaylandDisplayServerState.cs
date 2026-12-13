using System.Collections.Concurrent;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using Podish.Core.Graphics;
using Podish.Display;
using Podish.Wayland;

namespace Podish.Cli.Wayland;

internal readonly record struct WaylandDesktopOptions(int Width, int Height, WaylandUiTheme Theme)
{
    public WaylandDesktopOptions(int Width, int Height) : this(Width, Height, WaylandUiTheme.CatppuccinLatte)
    {
    }

    public static WaylandDesktopOptions Default => new(1024, 768);
}

internal sealed class WaylandDisplayServerState : IDisposable
{
    private readonly WaylandSdlDisplayHost _host;
    private readonly AutoResetEvent _wake = new(false);
    private readonly ConcurrentQueue<WaylandDisplayCommand> _commands = [];
    private readonly object _commandLock = new();
    private bool _disposed;

    public WaylandDisplayServerState(ILoggerFactory loggerFactory, WaylandDesktopOptions desktopOptions,
        bool enableGles, string? compositorLibraryPath)
    {
        LoggerFactory = loggerFactory;
        Logger = loggerFactory.CreateLogger<WaylandDisplayServerState>();
        DesktopOptions = desktopOptions;
        _host = new WaylandSdlDisplayHost(loggerFactory, desktopOptions, enableGles, compositorLibraryPath);
        Presenter = new WaylandSdlFramePresenter(
            desktopOptions,
            EnqueueCommand,
            loggerFactory.CreateLogger<WaylandSdlFramePresenter>(), _host.CanImportGpuBuffer);
    }

    public ILoggerFactory LoggerFactory { get; }
    public ILogger Logger { get; }
    public WaylandDesktopOptions DesktopOptions { get; }
    public IWaylandFramePresenter Presenter { get; }
    internal KmsEglOutput? GuestTextures => _host.GuestTextures;
    internal VirtualDrmScanout? Scanout => _host.Scanout;
    internal uint Scale120 => _host.Scale120;
    internal nint MetalView => _host.MetalView;
    internal bool UsesVulkan => _host.UsesVulkan;

    internal WaylandPresenterCheckpoint CaptureCheckpoint()
    {
        lock (_commandLock)
        {
            if (_disposed || !_commands.IsEmpty) throw new InvalidOperationException("Display commands are not quiescent.");
            var presenter = (WaylandSdlFramePresenter)Presenter;
            var checkpoint = _host.CaptureCheckpoint(presenter.CheckpointAutoCentered, presenter.CheckpointLost);
            if (checkpoint.Surfaces.Length != presenter.CheckpointSurfaceCount || presenter.CheckpointFrameSequence == ulong.MaxValue)
                throw new InvalidOperationException("Display and presenter scenes differ.");
            return checkpoint with { FrameSequence = presenter.CheckpointFrameSequence };
        }
    }

    internal void RestoreCheckpoint(WaylandPresenterCheckpoint checkpoint)
    {
        if (checkpoint == null || checkpoint.Version != 1 || checkpoint.FrameSequence == ulong.MaxValue || checkpoint.Surfaces == null || checkpoint.Surfaces.Length > 4096 ||
            checkpoint.Surfaces.Any(frame => frame == null || frame.SceneSurfaceId == 0 || frame.Width <= 0 || frame.Height <= 0 ||
                frame.Stride < (long)frame.Width * 4 || (long)frame.Stride * frame.Height > 64 * 1024 * 1024 ||
                frame.Pixels == null || (frame.LostGpu ? frame.Pixels.Length != 0 : frame.Pixels.LongLength != (long)frame.Stride * frame.Height) ||
                frame.Format is not (WlShmFormat.Argb8888 or WlShmFormat.Xrgb8888) ||
                frame.Bounds.Width <= 0 || frame.Bounds.Height <= 0 ||
                !Enum.IsDefined(frame.Layer) ||
                (frame.Mapping is { } mapping && (mapping.Width <= 0 || mapping.Height <= 0 ||
                    !float.IsFinite(mapping.U) || !float.IsFinite(mapping.V) || !float.IsFinite(mapping.Ux) ||
                    !float.IsFinite(mapping.Vx) || !float.IsFinite(mapping.Uy) || !float.IsFinite(mapping.Vy)))) ||
            checkpoint.Surfaces.Select(frame => frame.SceneSurfaceId).Distinct().Count() != checkpoint.Surfaces.Length)
            throw new InvalidDataException("Invalid presenter checkpoint.");
        for (int i = 1; i < checkpoint.Surfaces.Length; i++)
            if (checkpoint.Surfaces[i - 1].Layer > checkpoint.Surfaces[i].Layer)
                throw new InvalidDataException("Invalid presenter layer order.");
        if (checkpoint.Surfaces.Sum(frame => (long)frame.Pixels.Length) > 256 * 1024 * 1024)
            throw new InvalidDataException("Retained display pixels exceed checkpoint limit.");
        lock (_commandLock)
        {
            if (_disposed || !_commands.IsEmpty) throw new InvalidOperationException("Display is not fresh.");
            var copies = checkpoint.Surfaces.Select(frame =>
            {
                var decoration = frame.Decoration;
                if (decoration.ApplicationIcon is { } icon)
                    decoration = decoration with { ApplicationIcon = new WaylandApplicationIcon(icon.Data.ToArray(), icon.IsSvg) };
                return frame with { Pixels = (byte[])frame.Pixels.Clone(), Decoration = decoration };
            }).ToArray();
            ((WaylandSdlFramePresenter)Presenter).RestoreCheckpoint(new WaylandPresenterCheckpoint(1, copies, checkpoint.FrameSequence));
        }
    }

    public void Start()
    {
        _host.Start();
        if (Scanout is { } scanout)
            scanout.FrameReady += Wake;
    }

    public void RunMainLoop(Task runtimeTask, WaylandDisplayIngressBridge ingressBridge, VirtualConsoleInput? androidTouch)
    {
        bool needsFrame = true;
        bool touching = false;
        bool wasVisible = false;
        while (!runtimeTask.IsCompleted)
        {
            bool dirty = DrainCommands(out List<ulong> consumed, out List<ulong> readySurfaces);

            foreach (ulong leaseToken in consumed)
                ingressBridge.Post(new WaylandDisplayIngressEvent(WaylandDisplayIngressKind.BufferConsumed, LeaseToken: leaseToken));
            foreach (ulong sceneSurfaceId in readySurfaces)
                ingressBridge.Post(new WaylandDisplayIngressEvent(WaylandDisplayIngressKind.SurfaceReady, SceneSurfaceId: sceneSurfaceId));

            IReadOnlyList<DisplayInputEvent> inputEvents = _host.PumpInputEvents();
            if (inputEvents.Count > 0)
                Logger.LogDebugDeferred("Wayland host drained input events count={Count}", $"{inputEvents.Count}");

            foreach (DisplayInputEvent inputEvent in inputEvents)
            {
                Logger.LogDebugDeferred("Wayland host input kind={Kind} x={X} y={Y} button={Button} key={Key} pressed={Pressed} ts={Timestamp}",
                    $"{inputEvent.Kind}{inputEvent.X}{inputEvent.Y}{inputEvent.Button}{inputEvent.Key}{inputEvent.Pressed}{inputEvent.Timestamp}");
                ingressBridge.Post(new WaylandDisplayIngressEvent(WaylandDisplayIngressKind.Input, inputEvent));
                if (androidTouch == null)
                    continue;

                if (inputEvent.Kind == DisplayInputEventKind.PointerButton && inputEvent.Button == DisplayPointerButton.Left)
                {
                    // Ignore new touches in fullscreen letterbox margins, but
                    // always release a touch that began inside the guest.
                    if (inputEvent.Pressed && inputEvent.X >= 0 && inputEvent.Y >= 0 &&
                        inputEvent.X < DesktopOptions.Width && inputEvent.Y < DesktopOptions.Height)
                    {
                        touching = true;
                        androidTouch.PublishTouch(inputEvent.X, inputEvent.Y, DesktopOptions.Width, DesktopOptions.Height, true);
                    }
                    else if (!inputEvent.Pressed && touching)
                    {
                        touching = false;
                        androidTouch.PublishTouch(inputEvent.X, inputEvent.Y, DesktopOptions.Width, DesktopOptions.Height, false);
                    }
                }
                else if (touching && inputEvent.Kind == DisplayInputEventKind.PointerMotion)
                {
                    androidTouch.PublishTouch(inputEvent.X, inputEvent.Y, DesktopOptions.Width, DesktopOptions.Height, true);
                }
                else if (touching && inputEvent.Kind == DisplayInputEventKind.WindowFocusLost)
                {
                    touching = false;
                    androidTouch.PublishTouch(0, 0, 0, 0, false);
                }
            }

            bool outputResized = _host.RefreshOutputSize();

            if (_host.IsClosed)
            {
                ingressBridge.Post(new WaylandDisplayIngressEvent(WaylandDisplayIngressKind.WindowClosed));
                break;
            }

            bool visible = _host.CanPresent;
            needsFrame |= dirty || outputResized || (visible && !wasVisible);
            wasVisible = visible;
            if (UsesVulkan)
            {
                uint timestamp = 0; ulong frameSequence = 0; bool presented;
                lock (_commandLock) presented = needsFrame && _host.TryPresentVulkanFrame(out timestamp, out frameSequence);
                if (presented)
                {
                    ingressBridge.Post(new WaylandDisplayIngressEvent(WaylandDisplayIngressKind.VSyncTick,
                        Timestamp: timestamp, FrameSequence: frameSequence));
                    needsFrame = false;
                }
            }
            else
            {
                uint timestamp; ulong frameSequence; bool presented, queued;
                lock (_commandLock)
                {
                    presented = _host.TryPresentScanout(out timestamp, out frameSequence);
                    queued = needsFrame && _host.TryQueueScanoutFrame();
                }
                if (presented)
                    ingressBridge.Post(new WaylandDisplayIngressEvent(WaylandDisplayIngressKind.VSyncTick,
                        Timestamp: timestamp, FrameSequence: frameSequence));

                if (queued)
                    needsFrame = false;
            }

            // SDL events still need a poll, while scene and vblank notifications wake immediately.
            _wake.WaitOne(_host.HasPendingGpuUploads ? 1 : 8);
        }
    }

    public void Dispose()
    {
        lock (_commandLock)
        {
            _disposed = true;
            if (Scanout is { } scanout)
                scanout.FrameReady -= Wake;
        }

        while (_commands.TryDequeue(out WaylandDisplayCommand command))
        {
            command.DiscardPhysicalPresentation();
            command.ReleaseBuffer();
        }

        if (Presenter is IDisposable disposablePresenter)
            disposablePresenter.Dispose();
        _host.Dispose();
        _wake.Dispose();
    }

    private void EnqueueCommand(WaylandDisplayCommand command)
    {
        lock (_commandLock)
        {
            if (_disposed)
            {
                command.DiscardPhysicalPresentation();
                return;
            }

            // A client can destroy its surface before the display thread finishes uploading it.
            _commands.Enqueue(command.RetainBuffer());
            _wake.Set();
        }
    }

    private void Wake()
    {
        lock (_commandLock)
            if (!_disposed)
                _wake.Set();
    }

    private bool DrainCommands(out List<ulong> consumed, out List<ulong> readySurfaces)
    {
        lock (_commandLock) return DrainCommandsLocked(out consumed, out readySurfaces);
    }

    private bool DrainCommandsLocked(out List<ulong> consumed, out List<ulong> readySurfaces)
    {
        consumed = [];
        readySurfaces = [];

        var batch = new List<WaylandDisplayCommand>();
        while (_commands.TryDequeue(out WaylandDisplayCommand command))
            batch.Add(command);

        try
        {
            return _host.DrainCommands(batch, consumed, readySurfaces);
        }
        catch
        {
            foreach (WaylandDisplayCommand command in batch)
                command.DiscardPhysicalPresentation();
            throw;
        }
        finally
        {
            foreach (WaylandDisplayCommand command in batch)
                command.ReleaseBuffer();
        }
    }

}
