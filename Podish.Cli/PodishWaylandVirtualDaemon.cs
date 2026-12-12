using System.Collections.Concurrent;
using System.Text.Json;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using Podish.Cli.Wayland;
using Podish.Display;
using Podish.Wayland;

namespace Podish.Cli;

internal sealed class PodishWaylandVirtualDaemon : ICheckpointVirtualDaemon
{
    private readonly ILogger _logger;
    private readonly int _ownerPid;
    private readonly ConcurrentQueue<WaylandDisplayIngressEvent> _displayIngressQueue = [];
    private readonly bool _enableHostDisplay;
    private readonly WaylandDisplayIngressBridge? _displayIngressBridge;
    private readonly WaylandServer _server;
    private readonly WaylandDisplayServerState? _displayState;
    private WaylandApplicationIcons? _applicationIcons;
    private int _displayIngressScheduled;
    private readonly Dictionary<int, (VirtualDaemonConnection Connection, WaylandServerSession Session)> _sessions = [];
    private int _pendingSessionStarts;
    private IDisposable? _ownerExitRegistration;

    private sealed record SavedSession(int Tid, int FileId, WaylandClientCheckpoint Protocol);
    private sealed record SavedGlobal(uint Name, string Interface, uint Version);
    private sealed record SavedDaemon(int Version, SavedSession[] Sessions, SavedGlobal[] Globals,
        WaylandServer.OutputInfo Output, WaylandPresenterCheckpoint? Presenter = null);

    public PodishWaylandVirtualDaemon(string unixPath, int ownerPid, ILoggerFactory loggerFactory,
        IWaylandFramePresenter? framePresenter = null,
        WaylandDisplayIngressBridge? displayIngressBridge = null,
        bool enableHostDisplay = true,
        WaylandDesktopOptions? desktopOptions = null, bool enableGpuBuffers = false, uint scale120 = 120,
        bool enableLinearPrime = false, WaylandDisplayServerState? displayState = null)
    {
        UnixPath = unixPath;
        _ownerPid = ownerPid;
        _logger = loggerFactory.CreateLogger<PodishWaylandVirtualDaemon>();
        _enableHostDisplay = enableHostDisplay;
        _displayIngressBridge = displayIngressBridge;
        _displayState = displayState;
        WaylandDesktopOptions desktop = desktopOptions ?? WaylandDesktopOptions.Default;
        _server = new WaylandServer(framePresenter, new WaylandServer.OutputInfo(
            desktop.Width,
            desktop.Height,
            (int)((scale120 + 119) / 120),
            "WL-1",
            "Podish Virtual Output",
            "Podish",
            enableLinearPrime ? "Vulkan" : "Virtual KMS") { Scale120 = scale120 }, _logger,
            appId => _applicationIcons?.Resolve(appId), enableGpuBuffers,
            enableExplicitSync: enableLinearPrime, enableLinearPrime: enableLinearPrime);
        _server.PhysicalPresentationReady = () => _displayIngressBridge?.Post(
            new WaylandDisplayIngressEvent(WaylandDisplayIngressKind.PhysicalPresentation));
    }

    public string Name => "podish-wayland";
    public string UnixPath { get; }

    public JsonElement CaptureCheckpoint(Func<LinuxFile, int> captureFile, Action<LinuxFile, FiberTask> approveSocket)
    {
        if (_pendingSessionStarts != 0 || _displayIngressScheduled != 0 || !_displayIngressQueue.IsEmpty)
            throw new CheckpointNotQuiescentException("Wayland daemon has pending dispatch or display ingress.");
        WaylandPresenterCheckpoint? presenter;
        try { presenter = _displayState?.CaptureCheckpoint(); }
        catch (InvalidOperationException ex) { throw new CheckpointNotQuiescentException(ex.Message); }
        if (presenter?.Surfaces.Length > 1)
            throw new NotSupportedException("Wayland checkpoint supports one presented surface.");
        bool presented = presenter?.Surfaces.Length == 1;
        bool gpuLoss = presented && presenter!.Surfaces[0].LostGpu;
        var sessions = _sessions.Select(entry =>
        {
            approveSocket(entry.Value.Connection.File, entry.Value.Connection.Task);
            return new SavedSession(entry.Key, captureFile(entry.Value.Connection.File),
                entry.Value.Session.CaptureCheckpoint(captureFile, presented, gpuLoss));
        }).ToArray();
        if (sessions.Any(s => s.FileId < 0))
            throw new NotSupportedException("Wayland connection has no file graph ID.");
        var globals = _server.Globals.Globals.Select(g => new SavedGlobal(g.Name, g.Interface, g.Version)).ToArray();
        if (!ScenesMatch(sessions, presenter))
            throw new NotSupportedException("Wayland protocol and presenter scenes differ.");
        if (_displayIngressScheduled != 0 || !_displayIngressQueue.IsEmpty)
            throw new CheckpointNotQuiescentException("Wayland display ingress arrived during capture.");
        return JsonSerializer.SerializeToElement(new SavedDaemon(1, sessions, globals, _server.Output, presenter));
    }

    public void ResumeCheckpoint(VirtualDaemonContext context, JsonElement state, Func<int, LinuxFile> resolveFile)
    {
        var saved = state.Deserialize<SavedDaemon>() ?? throw new InvalidDataException("Missing Wayland daemon state.");
        if (saved.Version != 1 || saved.Globals == null || saved.Output != _server.Output ||
            !saved.Globals.SequenceEqual(_server.Globals.Globals.Select(g => new SavedGlobal(g.Name, g.Interface, g.Version))) ||
            saved.Sessions == null || saved.Sessions.Length > 65536 ||
            saved.Sessions.Any(s => s == null || s.Tid <= 0 || s.FileId < 0 || s.Protocol?.Objects == null ||
                s.Protocol.Objects.Any(o => o == null)) ||
            saved.Sessions.Select(s => s.Tid).Distinct().Count() != saved.Sessions.Length ||
            saved.Sessions.Select(s => s.FileId).Distinct().Count() != saved.Sessions.Length)
            throw new InvalidDataException("Invalid Wayland daemon sessions.");
        bool presented = saved.Presenter?.Surfaces?.Length == 1;
        bool gpuLoss = presented && saved.Presenter!.Surfaces[0]?.LostGpu == true;
        if (saved.Presenter?.Surfaces?.Length > 1 || (saved.Presenter != null && _displayState == null))
            throw new InvalidDataException("Wayland presenter is unavailable or has too many surfaces.");
        if (!ScenesMatch(saved.Sessions, saved.Presenter))
            throw new InvalidDataException("Wayland protocol and presenter scenes differ.");
        var files = new List<LinuxFile>();
        int transferred = 0;
        try
        {
            foreach (var session in saved.Sessions)
            {
                var file = resolveFile(session.FileId) ?? throw new InvalidDataException("Missing Wayland connection file.");
                files.Add(file);
                if (file.OpenedInode is not UnixSocketInode)
                    throw new InvalidDataException("Wayland connection is not a Unix socket.");
            }
            OnStart(context);
            if (saved.Presenter != null) _displayState!.RestoreCheckpoint(saved.Presenter);
            for (int i = 0; i < files.Count; i++)
            {
                var session = saved.Sessions[i];
                WaylandServerSession? prepared = null;
                _pendingSessionStarts++;
                // ResumeChild consumes this owned file even if preparation fails.
                transferred++;
                // The file graph resolver is only alive during this callback.
                // Restore all protocol-owned file references before scheduling.
                context.ResumeChild(session.Tid, files[i], connection =>
                    prepared = PrepareRestoredSession(connection, session.Protocol, resolveFile, presented, gpuLoss),
                    connection =>
                    {
                        _pendingSessionStarts--;
                        return new ValueTask(HandleClientAsync(connection, prepared));
                    });
            }
        }
        finally { foreach (var file in files.Skip(transferred)) file.Close(); }
    }

    private static bool ScenesMatch(SavedSession[] sessions, WaylandPresenterCheckpoint? presenter)
    {
        var mapped = sessions.SelectMany(s => s.Protocol.Objects.Where(o => o.Kind == "surface" && o.BufferId != 0)
            .Select(o => (Session: s, Surface: o))).ToArray();
        if (sessions.SelectMany(s => s.Protocol.Objects.Where(o => o.Kind == "lost_gpu_buffer" &&
                    (o.ReleasePending || o.ExplicitReleaseId != 0))
                .Select(o => (Session: s, Buffer: o)))
            .Any(p => mapped.Length != 1 || !ReferenceEquals(p.Session, mapped[0].Session) ||
                p.Buffer.Id != mapped[0].Surface.BufferId || (p.Buffer.ReleasePending && p.Buffer.ExplicitReleaseId != 0) ||
                presenter?.Surfaces is not [{ LostGpu: true }]))
            return false;
        if (presenter == null) return mapped.Length == 0;
        if (presenter.Surfaces == null || presenter.Surfaces.Length != mapped.Length || mapped.Length > 1) return false;
        if (mapped.Length == 0) return true;
        var (session, surface) = mapped[0];
        var frame = presenter.Surfaces[0];
        if (frame == null) return false;
        string bufferKind = frame.LostGpu ? "lost_gpu_buffer" : "shm_buffer";
        var buffers = session.Protocol.Objects.Where(o => o.Id == surface.BufferId && o.Kind == bufferKind).ToArray();
        if (buffers.Length != 1) return false;
        var buffer = buffers[0];
        return frame.SceneSurfaceId == surface.SceneId && frame.Width == buffer.Width && frame.Height == buffer.Height &&
            (frame.LostGpu || (frame.Stride == buffer.Stride && frame.Format == buffer.Format));
    }

    public void OnStart(VirtualDaemonContext context)
    {
        if (_enableHostDisplay)
        {
            int iconPixels = (int)((18 * _server.Output.Scale120 + 60) / 120);
            _applicationIcons = new WaylandApplicationIcons(context.Syscalls, _logger, iconPixels);
            _displayIngressBridge?.Bind(ingress => PostDisplayIngress(context, ingress));
        }

        WatchOwner(context);
        ScheduleAcceptLoop(context);
    }

    public void OnSignal(VirtualDaemonContext context, int signo)
    {
        _logger.LogDebugDeferred("Wayland daemon received signal {Signal}", $"{signo}");
        context.Exit(128 + signo);
    }

    public void OnStop(VirtualDaemonContext context)
    {
        _ownerExitRegistration?.Dispose();
        _ownerExitRegistration = null;
        _logger.LogDebugDeferred("Wayland daemon stopping path={Path}", $"{UnixPath}");
        _server.ShutdownAsync().AsTask().GetAwaiter().GetResult();
    }

    private void ScheduleAcceptLoop(VirtualDaemonContext context)
    {
        context.Schedule(async ctx =>
        {
            var listener = ctx.EnsureUnixListener();
            listener.Flags &= ~FileFlags.O_NONBLOCK;
            if (listener.OpenedInode is UnixSocketInode socket)
                socket.RejectCheckpointForExternalOwner("the Wayland compositor");

            while (!ctx.Task.Exited)
            {
                if (OwnerExited(ctx))
                {
                    ctx.Exit(0);
                    return;
                }

                var (rc, connection) = await ctx.AcceptAsync();
                if (ctx.Task.Exited)
                    return;
                if (rc == -(int)Errno.EAGAIN) continue;

                if (rc != 0 || connection == null)
                {
                    _logger.LogDebugDeferred("Wayland accept returned rc={Rc}", $"{rc}");
                    return;
                }

                _logger.LogInformationDeferred("Wayland accepted client connection path={Path}", $"{UnixPath}");

                if (connection.File.OpenedInode is UnixSocketInode acceptedSocket)
                {
                    UnixCredentials? peerCredentials = acceptedSocket.GetPeerCredentials();
                    if (peerCredentials != null)
                        acceptedSocket.SetSendCredentialsOverride(peerCredentials);
                }

                _pendingSessionStarts++;
                ctx.ScheduleChild(childCtx =>
                {
                    _pendingSessionStarts--;
                    connection.BindTask(childCtx.Task);
                    _logger.LogDebugDeferred("Wayland scheduling child task tid={Tid}", $"{childCtx.Task.TID}");
                    return new ValueTask(HandleClientAsync(connection));
                });
            }
        });
    }

    private void PostDisplayIngress(VirtualDaemonContext context, WaylandDisplayIngressEvent ingress)
    {
        _displayIngressQueue.Enqueue(ingress);
        context.Scheduler.ScheduleFromAnyThread(() => RequestDisplayIngressPump(context));
    }

    private void RequestDisplayIngressPump(VirtualDaemonContext context)
    {
        if (Interlocked.Exchange(ref _displayIngressScheduled, 1) != 0)
            return;

        context.ScheduleChild(_ => new ValueTask(RunDisplayIngressPumpAsync(context)));
    }

    private async Task RunDisplayIngressPumpAsync(VirtualDaemonContext context)
    {
        try
        {
            while (_displayIngressQueue.TryDequeue(out WaylandDisplayIngressEvent ingress))
                if (!await HandleDisplayIngressAsync(ingress, context))
                    return;
        }
        finally
        {
            Interlocked.Exchange(ref _displayIngressScheduled, 0);
            if (!_displayIngressQueue.IsEmpty)
                RequestDisplayIngressPump(context);
        }
    }

    private bool OwnerExited(VirtualDaemonContext context)
    {
        if (_ownerPid <= 0)
            return false;

        var owner = context.Scheduler.GetProcess(_ownerPid);
        return owner == null || owner.State is ProcessState.Zombie or ProcessState.Dead;
    }

    private void WatchOwner(VirtualDaemonContext context)
    {
        if (_ownerPid <= 0) return;
        if (OwnerExited(context)) { context.Exit(0); return; }
        var owner = context.Scheduler.GetProcess(_ownerPid)!;
        _ownerExitRegistration = owner.StateChangeEvent.RegisterCancelableOnNextSignal(() =>
        {
            _ownerExitRegistration = null;
            if (context.Task.Exited) return;
            WatchOwner(context);
        }, context.Scheduler);
    }

    private WaylandServerSession PrepareRestoredSession(VirtualDaemonConnection connection,
        WaylandClientCheckpoint checkpoint, Func<int, LinuxFile> restoreFile, bool allowPresentedSurface, bool allowGpuLoss)
    {
        var session = new WaylandServerSession(connection, _server, _logger);
        try
        {
            session.RestoreCheckpoint(checkpoint, restoreFile, allowPresentedSurface, allowGpuLoss);
            return session;
        }
        catch
        {
            _server.DisconnectClientAsync(session.Client).AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    private async Task HandleClientAsync(VirtualDaemonConnection connection, WaylandServerSession? prepared = null)
    {
        WaylandServerSession? session = null;
        try
        {
            using (connection)
            {
                _logger.LogInformation("Wayland client handler starting");
                session = prepared ?? new WaylandServerSession(connection, _server, _logger);
                _sessions.Add(connection.Task.TID, (connection, session));
                await session.RunAsync();
                _logger.LogInformation("Wayland client handler completed");
            }
        }
        catch (IOException ex)
        {
            _logger.LogInformation(ex, "Wayland client disconnected while sending or receiving");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Wayland client handler failed");
            throw;
        }
        finally
        {
            if (session != null)
            {
                _sessions.Remove(connection.Task.TID);
                await _server.DisconnectClientAsync(session.Client);
            }
        }
    }

    private async ValueTask HandleInputEventAsync(DisplayInputEvent inputEvent)
    {
        if (_server.FramePresenter is IWaylandSceneView sceneView &&
            inputEvent.Kind is DisplayInputEventKind.PointerMotion or DisplayInputEventKind.PointerButton)
        {
            if (sceneView.TryGetSurfaceAt(inputEvent.X, inputEvent.Y, out WaylandSurfaceHit hit))
                _logger.LogDebugDeferred("Wayland input kind={Kind} x={X} y={Y} hit sceneSurfaceId={SceneSurfaceId} sx={SurfaceX} sy={SurfaceY} button={Button} pressed={Pressed}",
                    $"{inputEvent.Kind}{inputEvent.X}{inputEvent.Y}{hit.SceneSurfaceId}{hit.SurfaceX}{hit.SurfaceY}{inputEvent.Button}{inputEvent.Pressed}");
            else
            {
                if (_server.FramePresenter is IWaylandSceneDebugView debugView &&
                    inputEvent.Kind == DisplayInputEventKind.PointerButton)
                {
                    string surfaces = string.Join(", ", debugView.SnapshotSurfaceBounds()
                        .Select(entry => $"#{entry.SceneSurfaceId}@({entry.Bounds.X},{entry.Bounds.Y},{entry.Bounds.Width}x{entry.Bounds.Height})"));
                    _logger.LogDebugDeferred("Wayland input kind={Kind} x={X} y={Y} hit none button={Button} pressed={Pressed} scene=[{Scene}]",
                        $"{inputEvent.Kind}{inputEvent.X}{inputEvent.Y}{inputEvent.Button}{inputEvent.Pressed}{surfaces}");
                }
                else
                {
                    _logger.LogDebugDeferred("Wayland input kind={Kind} x={X} y={Y} hit none button={Button} pressed={Pressed}",
                        $"{inputEvent.Kind}{inputEvent.X}{inputEvent.Y}{inputEvent.Button}{inputEvent.Pressed}");
                }
            }
        }
        else
        {
            _logger.LogDebugDeferred("Wayland input kind={Kind} x={X} y={Y} button={Button} key={Key} pressed={Pressed}",
                $"{inputEvent.Kind}{inputEvent.X}{inputEvent.Y}{inputEvent.Button}{inputEvent.Key}{inputEvent.Pressed}");
        }

        switch (inputEvent.Kind)
        {
            case DisplayInputEventKind.PointerMotion:
                await _server.HandlePointerMotionAsync(inputEvent.X, inputEvent.Y, inputEvent.Timestamp);
                break;
            case DisplayInputEventKind.PointerButton:
                await _server.HandlePointerMotionAsync(inputEvent.X, inputEvent.Y, inputEvent.Timestamp);
                await _server.HandlePointerButtonAsync((uint)inputEvent.Button, inputEvent.Pressed, inputEvent.Timestamp);
                break;
            case DisplayInputEventKind.PointerWheel:
                await _server.HandlePointerAxisAsync(inputEvent.DeltaX * 15, -inputEvent.DeltaY * 15, inputEvent.Timestamp);
                break;
            case DisplayInputEventKind.PointerLeave:
                await _server.ClearPointerFocusAsync();
                break;
            case DisplayInputEventKind.KeyboardKey:
                await _server.HandleKeyboardKeyAsync(inputEvent.Key, inputEvent.Pressed, inputEvent.Timestamp, inputEvent.HandledByIme);
                break;
            case DisplayInputEventKind.TextInput:
                await _server.HandleTextInputCommitAsync(inputEvent.Text ?? string.Empty);
                break;
            case DisplayInputEventKind.TextEditing:
                await _server.HandleTextInputPreeditAsync(inputEvent.Text ?? string.Empty, inputEvent.CursorBegin, inputEvent.CursorEnd);
                break;
            case DisplayInputEventKind.WindowFocusLost:
                await _server.HandleHostTextInputFocusLostAsync();
                break;
            case DisplayInputEventKind.WindowFocusGained:
                await _server.HandleHostTextInputFocusGainedAsync();
                break;
        }
    }

    private async ValueTask<bool> HandleDisplayIngressAsync(WaylandDisplayIngressEvent ingress, VirtualDaemonContext? context)
    {
        switch (ingress.Kind)
        {
            case WaylandDisplayIngressKind.Input:
                await HandleInputEventAsync(ingress.InputEvent);
                return true;
            case WaylandDisplayIngressKind.BufferConsumed:
                await _server.HandleBufferConsumedAsync(ingress.LeaseToken);
                return true;
            case WaylandDisplayIngressKind.PhysicalPresentation:
                await _server.HandlePhysicalPresentationAsync();
                return true;
            case WaylandDisplayIngressKind.SurfaceReady:
                (_displayState?.Presenter as WaylandSdlFramePresenter)?.MarkSurfaceReady(ingress.SceneSurfaceId);
                return true;
            case WaylandDisplayIngressKind.WindowClosed:
                _logger.LogInformation("Wayland display output closed, exiting wayland compositor");
                context?.Exit(0);
                return false;
            case WaylandDisplayIngressKind.VSyncTick:
                await _server.HandlePresentationTickAsync(ingress.Timestamp != 0
                    ? ingress.Timestamp
                    : unchecked((uint)Environment.TickCount64), ingress.FrameSequence);
                return true;
            default:
                return true;
        }
    }
}
