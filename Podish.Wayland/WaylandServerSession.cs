using Fiberish.Core;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;

namespace Podish.Wayland;

public sealed class WaylandServerSession
{
    private readonly WaylandConnection _connection;
    private readonly WaylandClient _client;
    private readonly ILogger _logger;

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

    public async Task RunAsync(Func<ValueTask>? afterDispatch = null)
    {
        _connection.RawConnection.File.Flags &= ~FileFlags.O_NONBLOCK;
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
