using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;
using Podish.Core;
using Podish.Wayland;

namespace Podish.Browser;

[SupportedOSPlatform("browser")]
internal sealed partial class BrowserAndroidDesktop : IVirtualDaemon, IWaylandFramePresenter
{
    internal const int Width = 540;
    internal const int Height = 320;
    private const int MaxFrameBytes = 16 * 1024 * 1024;

    private readonly ILogger _logger = Fiberish.Diagnostics.Logging.CreateLogger<BrowserAndroidDesktop>();
    private readonly WaylandServer _server;
    private byte[] _pixels = [];
    private ulong? _displayedSurface;

    private BrowserAndroidDesktop(int width, int height)
    {
        _server = new WaylandServer(this, new WaylandServer.OutputInfo(width, height), _logger);
    }

    internal static void Register(KernelRuntime runtime, KernelScheduler scheduler, UTSNamespace? uts, int ownerPid,
        int width, int height)
    {
        var registry = new VirtualDaemonRegistry(runtime.Syscalls, scheduler);
        registry.Spawn(new BrowserAndroidDesktop(width, height), parentPid: ownerPid, uts: uts);
    }

    public string Name => "podish-wayland";
    public string UnixPath => ContainerRunRequest.WaylandDisplaySocketPath;

    public void OnStart(VirtualDaemonContext context)
    {
        context.Schedule(async ctx =>
        {
            ctx.EnsureUnixListener();
            while (!ctx.Task.Exited)
            {
                var (result, connection) = await ctx.AcceptAsync();
                if (result == -(int)Errno.EINTR)
                    continue;
                if (result != 0 || connection == null)
                    return;
                ctx.ScheduleChild(child =>
                {
                    connection.BindTask(child.Task);
                    return new ValueTask(HandleClientAsync(connection));
                });
            }
        });
    }

    public void OnSignal(VirtualDaemonContext context, int signo) => context.Exit(128 + signo);

    public void OnStop(VirtualDaemonContext context) =>
        _server.ShutdownAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Wayland clients accepted since process start (diagnostic only).</summary>
    public static int AcceptedClients => Volatile.Read(ref _acceptedClients);

    /// <summary>Frames presented since process start (diagnostic only).</summary>
    public static int PresentedFrames => Volatile.Read(ref _presentedFrames);

    private static int _acceptedClients;
    private static int _presentedFrames;

    private async Task HandleClientAsync(VirtualDaemonConnection connection)
    {
        Interlocked.Increment(ref _acceptedClients);
        using (connection)
        {
            var session = new WaylandServerSession(connection, _server, _logger);
            try
            {
                await session.RunAsync(() => _server.HandlePresentationTickAsync(unchecked((uint)Environment.TickCount)));
            }
            catch (IOException ex)
            {
                _logger.LogDebug(ex, "Browser Wayland client disconnected");
            }
            finally
            {
                await _server.DisconnectClientAsync(session.Client);
            }
        }
    }

    public async ValueTask PresentSurfaceAsync(ulong sceneSurfaceId, WaylandShmFrame? frame,
        CancellationToken cancellationToken = default)
    {
        if (frame is not { } buffer)
        {
            if (_displayedSurface == sceneSurfaceId)
            {
                ClearDesktop();
                _displayedSurface = null;
            }
            return;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Draw(buffer))
            {
                _displayedSurface = sceneSurfaceId;
                Interlocked.Increment(ref _presentedFrames);
            }
        }
        finally
        {
            await _server.HandleBufferConsumedAsync(buffer.LeaseToken);
        }
    }

    private unsafe bool Draw(WaylandShmFrame frame)
    {
        var imageBytes = (long)frame.Stride * frame.Height;
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Stride < (long)frame.Width * 4 ||
            imageBytes > MaxFrameBytes || frame.File.OpenedInode is not { } inode ||
            frame.Format is not (WlShmFormat.Argb8888 or WlShmFormat.Xrgb8888))
            return false;

        var length = (int)imageBytes;
        if (_pixels.Length < length)
            _pixels = GC.AllocateUninitializedArray<byte>(length);
        var copied = 0;
        foreach (var segment in inode.GetReadableSegments(frame.File, frame.Offset, length))
        {
            segment.CopyTo(_pixels.AsSpan(copied));
            copied += segment.Length;
        }
        if (copied != length)
            return false;

        fixed (byte* address = _pixels)
            DrawDesktop((int)address, frame.Width, frame.Height, frame.Stride);
        return true;
    }

    [JSImport("drawDesktop", "podish-worker.mjs")]
    private static partial void DrawDesktop(int address, int width, int height, int stride);

    [JSImport("clearDesktop", "podish-worker.mjs")]
    private static partial void ClearDesktop();
}
