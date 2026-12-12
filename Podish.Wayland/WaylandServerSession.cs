using Fiberish.Core;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;

namespace Podish.Wayland;

public sealed class WaylandServerSession
{
    private readonly WaylandConnection _connection;
    private readonly WaylandClient _client;
    private readonly ILogger _logger;
    private bool _restoreStartupPending;

    public WaylandServerSession(VirtualDaemonConnection connection, WaylandServer server, ILogger logger)
    {
        _connection = new WaylandConnection(connection);
        _logger = logger;
        _client = server.CreateClient(message =>
        {
            WaylandMessageHeader header = WaylandMessageHeader.Decode(message.Buffer);
            var (interfaceName, messageName) = DescribeOutgoing(header);
            _logger.LogDebugDeferred(
                "Wayland send object={ObjectId} interface={Interface} opcode={Opcode} message={Message} size={Size} fds={FdCount}",
                $"{header.ObjectId}{interfaceName}{header.Opcode}{messageName}{header.Size}{message.Fds?.Count ?? 0}");
            return _connection.SendAsync(message);
        }, connection.Task);
        _client.OnClosed += () =>
        {
            try
            {
                _connection.RawConnection.Dispose();
            }
            catch
            {
                // ignore
            }
        };
    }

    public WaylandClient Client => _client;

    // Call only from the owning scheduler at a daemon dispatch/ingress boundary.
    // An outstanding receive that has consumed no bytes is restartable.
    public WaylandClientCheckpoint CaptureCheckpoint(Func<LinuxFile, int>? captureFile = null,
        bool allowPresentedSurface = false, bool allowGpuLoss = false)
    {
        if (_restoreStartupPending || !_connection.IsCheckpointIdle)
            throw new CheckpointNotQuiescentException("Wayland session has a partial message, pending descriptors or send.");
        return _client.CaptureCheckpoint(captureFile, allowPresentedSurface, allowGpuLoss);
    }

    public void RestoreCheckpoint(WaylandClientCheckpoint checkpoint, Func<int, LinuxFile>? restoreFile = null,
        bool allowPresentedSurface = false, bool allowGpuLoss = false)
    {
        if (!_connection.IsCheckpointIdle)
            throw new InvalidOperationException("Wayland session is not idle.");
        _client.RestoreCheckpoint(checkpoint, restoreFile, allowPresentedSurface, allowGpuLoss);
        _restoreStartupPending = true;
    }

    public async Task RunAsync(Func<ValueTask>? afterDispatch = null)
    {
        _connection.RawConnection.File.Flags &= ~FileFlags.O_NONBLOCK;
        await _client.ReleaseLostBuffersAfterRestoreAsync();
        _restoreStartupPending = false;
        _logger.LogDebug("Wayland session entering receive loop");
        while (true)
        {
            WaylandIncomingMessage? message = await _connection.ReceiveAsync();
            if (message == null)
            {
                _logger.LogDebug("Wayland session got EOF");
                return;
            }

            int expectedFdCount = _client.GetExpectedFdCount(message.Header);
            if (expectedFdCount > 0)
                message = message with { Fds = _connection.TakePendingFds(expectedFdCount) };

            var (interfaceName, messageName) = DescribeIncoming(message.Header);
            _logger.LogDebugDeferred(
                "Wayland recv object={ObjectId} interface={Interface} opcode={Opcode} message={Message} size={Size} fds={FdCount}",
                $"{message.Header.ObjectId}{interfaceName}{message.Header.Opcode}{messageName}{message.Header.Size}{message.Fds.Count}");

            if (string.Equals(interfaceName, WlRegistryProtocol.InterfaceName, StringComparison.Ordinal) &&
                message.Header.Opcode == 0)
            {
                var bind = WlRegistryProtocol.DecodeBind(message.Body, message.Fds);
                _logger.LogDebugDeferred(
                    "Wayland registry bind global={GlobalName} interface={BindInterface} version={Version} newId={NewId}",
                    $"{bind.Name}{bind.Interface}{bind.Version}{bind.Id}");
            }

            try
            {
                await _client.ProcessMessageAsync(message);
                if (afterDispatch != null)
                    await afterDispatch();
                _connection.CompleteMessage();
                _logger.LogDebugDeferred("Wayland dispatch completed object={ObjectId} interface={Interface} opcode={Opcode} message={Message}",
                    $"{message.Header.ObjectId}{interfaceName}{message.Header.Opcode}{messageName}");
            }
            catch (WaylandProtocolException ex)
            {
                _logger.LogWarningDeferred(ex, "Wayland protocol error object={ObjectId} code={Code}", $"{ex.ObjectId}{ex.ErrorCode}");
                await _client.SendProtocolErrorAsync(ex.ObjectId, ex.ErrorCode, ex.Message);
                return;
            }
        }
    }

    private (string Interface, string Message) DescribeIncoming(WaylandMessageHeader header)
    {
        if (!_client.Objects.TryGetValue(header.ObjectId, out WaylandResource? resource) || resource is null)
            return ("<unknown>", "<unknown>");

        var messageName = header.Opcode < resource.Requests.Count
            ? resource.Requests[header.Opcode].Name
            : "<unknown>";
        return (resource.InterfaceName, messageName);
    }

    private (string Interface, string Message) DescribeOutgoing(WaylandMessageHeader header)
    {
        if (!_client.Objects.TryGetValue(header.ObjectId, out WaylandResource? resource) || resource is null)
            return ("<unknown>", "<unknown>");

        return (resource.InterfaceName, $"event#{header.Opcode}");
    }
}
