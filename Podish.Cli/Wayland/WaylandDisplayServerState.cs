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
    internal bool UsesVulkan => _host.UsesVulkan;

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
            bool dirty = DrainCommands(out List<ulong> consumed);

            foreach (ulong leaseToken in consumed)
                ingressBridge.Post(new WaylandDisplayIngressEvent(WaylandDisplayIngressKind.BufferConsumed, LeaseToken: leaseToken));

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
                if (needsFrame && _host.TryPresentVulkanFrame(out uint timestamp, out ulong frameSequence))
                {
                    ingressBridge.Post(new WaylandDisplayIngressEvent(WaylandDisplayIngressKind.VSyncTick,
                        Timestamp: timestamp, FrameSequence: frameSequence));
                    needsFrame = false;
                }
            }
            else
            {
                if (_host.TryPresentScanout(out uint timestamp, out ulong frameSequence))
                    ingressBridge.Post(new WaylandDisplayIngressEvent(WaylandDisplayIngressKind.VSyncTick,
                        Timestamp: timestamp, FrameSequence: frameSequence));

                if (needsFrame && _host.TryQueueScanoutFrame())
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

    private bool DrainCommands(out List<ulong> consumed)
    {
        consumed = [];

        var batch = new List<WaylandDisplayCommand>();
        while (_commands.TryDequeue(out WaylandDisplayCommand command))
            batch.Add(command);

        try
        {
            return _host.DrainCommands(batch, consumed);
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
