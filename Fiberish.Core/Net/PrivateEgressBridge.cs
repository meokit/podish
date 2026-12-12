using System.Net;
using System.Net.Sockets;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Fiberish.Core.Net;

internal interface IPrivateEgressStream : IDisposable
{
    IPEndPoint GuestRemoteEndPoint { get; }
    bool IsConnectSettled { get; }
    bool IsConnected { get; }
    int ConnectErrno { get; }
    void SettleFromSocket();
    int TrySend(ReadOnlySpan<byte> data, out int written);
    int TryReceive(Span<byte> buffer, out int read);
    bool CanRead { get; }
    bool CanWrite { get; }
    bool HasReadEof { get; }
    short QueryPollEvents(short events);
    int CloseWrite();
}

internal interface IPrivateEgressDatagram : IDisposable
{
    IPEndPoint GuestEndPoint { get; }
    int TrySend(ReadOnlySpan<byte> data, out int written);
    int TryReceive(Span<byte> buffer, out int read);
    bool CanRead { get; }
    bool CanWrite { get; }
}

internal interface IPrivateTailnetTransport : IDisposable
{
    int OpenStream(IPEndPoint guest, IPEndPoint remote, out IPrivateEgressStream? stream);
    int OpenDatagram(IPEndPoint guest, IPEndPoint remote, out IPrivateEgressDatagram? datagram);
}

/// <summary>
///     Host-OS TCP connection that backs a native private-mode guest stream socket (Option A:
///     socket-level egress NAT). The host kernel performs the NAT; the guest only ever sees the
///     private namespace addresses exposed by <see cref="Fiberish.VFS.NetstackSocketInode" />.
/// </summary>
internal sealed class PrivateEgressStream : IPrivateEgressStream
{
    private const int StatePending = 0;
    private const int StateConnected = 1;
    private const int StateFailed = 2;

    private readonly Socket _socket;
    private SocketAsyncEventArgs? _connectArgs;
    private int _connectErrno;
    private int _connectSettled;
    private int _connectState = StatePending;
    private bool _disposed;
    private bool _writeClosed;

    private PrivateEgressStream(Socket socket, IPEndPoint guestRemote, IPEndPoint hostRemote)
    {
        _socket = socket;
        GuestRemoteEndPoint = guestRemote;
        HostRemoteEndPoint = hostRemote;
    }

    public IPEndPoint GuestRemoteEndPoint { get; }
    public IPEndPoint HostRemoteEndPoint { get; }

    // 0 = pending, 1 = a callback is publishing the result, 2 = published.
    public bool IsConnectPending => Volatile.Read(ref _connectSettled) == 0;
    public bool IsConnectSettled => Volatile.Read(ref _connectSettled) == 2;
    public bool IsConnected => Volatile.Read(ref _connectState) == StateConnected;

    /// <summary>Positive errno recorded when the host connect failed, otherwise 0.</summary>
    public int ConnectErrno => Volatile.Read(ref _connectErrno);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var args = Interlocked.Exchange(ref _connectArgs, null);
        if (args != null)
        {
            args.Completed -= OnConnectCompleted;
            try { args.Dispose(); }
            catch (ObjectDisposedException) { }
        }

        try { _socket.Close(); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    public static int TryCreate(IPEndPoint guestRemote, IPEndPoint hostRemote, out PrivateEgressStream? stream)
    {
        stream = null;
        Socket socket;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                Blocking = false
            };
        }
        catch (SocketException ex)
        {
            return HostSocketInode.MapHostSocketError(ex.SocketErrorCode);
        }
        catch (PlatformNotSupportedException)
        {
            return -(int)Errno.EAFNOSUPPORT;
        }

        var created = new PrivateEgressStream(socket, guestRemote, hostRemote);
        var rc = created.StartConnect();
        if (rc != 0)
        {
            created.Dispose();
            return rc;
        }

        stream = created;
        return 0;
    }

    private int StartConnect()
    {
        var args = new SocketAsyncEventArgs { RemoteEndPoint = HostRemoteEndPoint };
        args.Completed += OnConnectCompleted;
        _connectArgs = args;
        try
        {
            if (!_socket.ConnectAsync(args))
                CompleteConnect(args.SocketError);
        }
        catch (SocketException ex)
        {
            CompleteConnect(ex.SocketErrorCode);
        }
        catch (ObjectDisposedException)
        {
            CompleteConnect(SocketError.NotConnected);
        }

        return 0;
    }

    private void OnConnectCompleted(object? sender, SocketAsyncEventArgs e)
    {
        CompleteConnect(e.SocketError);
    }

    private void CompleteConnect(SocketError error)
    {
        if (Interlocked.CompareExchange(ref _connectSettled, 1, 0) != 0) return;

        var args = Interlocked.Exchange(ref _connectArgs, null);
        if (args != null)
        {
            args.Completed -= OnConnectCompleted;
            try { args.Dispose(); }
            catch (ObjectDisposedException) { }
        }

        if (error is SocketError.Success or SocketError.IsConnected)
        {
            Volatile.Write(ref _connectState, StateConnected);
            Volatile.Write(ref _connectSettled, 2);
            return;
        }

        Volatile.Write(ref _connectErrno, ToPositiveErrno(HostSocketInode.MapHostSocketError(error)));
        Volatile.Write(ref _connectState, StateFailed);
        Volatile.Write(ref _connectSettled, 2);
    }

    /// <summary>
    ///     Resolves a connect that the host kernel already finished but whose completion callback
    ///     has not run yet. Keeps immediate failures (connection refused) observable without
    ///     entering the cooperative wait loop.
    /// </summary>
    public void SettleFromSocket()
    {
        if (!IsConnectPending) return;

        SocketError error;
        try
        {
            var option = _socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error);
            error = option switch
            {
                int value => (SocketError)value,
                SocketError socketError => socketError,
                _ => SocketError.SocketError
            };
        }
        catch (SocketException ex)
        {
            error = ex.SocketErrorCode;
        }
        catch (ObjectDisposedException)
        {
            error = SocketError.NotConnected;
        }

        if (error is SocketError.WouldBlock or SocketError.IOPending or SocketError.InProgress
            or SocketError.AlreadyInProgress)
            return;

        if (error == SocketError.Success && !_socket.Connected) return;

        CompleteConnect(error);
    }

    public int TrySend(ReadOnlySpan<byte> data, out int written)
    {
        written = 0;
        if (_disposed) return -(int)Errno.ENOTCONN;
        if (!IsConnectSettled) return -(int)Errno.EAGAIN;
        if (!IsConnected) return ConnectErrno == 0 ? -(int)Errno.ENOTCONN : -ConnectErrno;
        if (_writeClosed) return -(int)Errno.EPIPE;

        int sent;
        SocketError error;
        try
        {
            sent = _socket.Send(data, SocketFlags.None, out error);
        }
        catch (SocketException ex)
        {
            sent = 0;
            error = ex.SocketErrorCode;
        }
        catch (ObjectDisposedException)
        {
            return -(int)Errno.ENOTCONN;
        }

        if (error == SocketError.Success)
        {
            written = sent;
            return 0;
        }

        if (error is SocketError.WouldBlock or SocketError.IOPending) return -(int)Errno.EAGAIN;
        return HostSocketInode.MapHostSocketError(error);
    }

    public int TryReceive(Span<byte> buffer, out int read)
    {
        read = 0;
        if (_disposed) return -(int)Errno.ENOTCONN;
        if (!IsConnectSettled) return -(int)Errno.EAGAIN;
        if (!IsConnected) return ConnectErrno == 0 ? -(int)Errno.ENOTCONN : -ConnectErrno;

        int received;
        SocketError error;
        try
        {
            received = _socket.Receive(buffer, SocketFlags.None, out error);
        }
        catch (SocketException ex)
        {
            received = 0;
            error = ex.SocketErrorCode;
        }
        catch (ObjectDisposedException)
        {
            return -(int)Errno.ENOTCONN;
        }

        if (error == SocketError.Success)
        {
            read = received;
            return 0;
        }

        if (error is SocketError.WouldBlock or SocketError.IOPending) return -(int)Errno.EAGAIN;
        return HostSocketInode.MapHostSocketError(error);
    }

    public bool CanRead
    {
        get
        {
            if (!IsConnected) return false;
            try
            {
                return _socket.Poll(0, SelectMode.SelectRead);
            }
            catch (SocketException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    public bool HasReadEof
    {
        get
        {
            if (!IsConnected || !CanRead) return false;
            try
            {
                return _socket.Available == 0;
            }
            catch (SocketException)
            {
                return true;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }
    }

    public bool CanWrite
    {
        get
        {
            if (!IsConnected || _writeClosed) return false;
            try
            {
                return _socket.Poll(0, SelectMode.SelectWrite);
            }
            catch (SocketException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    public short QueryPollEvents(short events)
    {
        if (_disposed) return PollEvents.POLLHUP | PollEvents.POLLERR;
        SettleFromSocket();
        if (!IsConnectSettled) return 0;
        if (!IsConnected) return PollEvents.POLLERR | PollEvents.POLLHUP;

        short revents = 0;
        try
        {
            if ((events & PollEvents.POLLIN) != 0 && _socket.Poll(0, SelectMode.SelectRead))
                revents |= PollEvents.POLLIN;
            if ((events & PollEvents.POLLOUT) != 0 && !_writeClosed && _socket.Poll(0, SelectMode.SelectWrite))
                revents |= PollEvents.POLLOUT;
            if (_socket.Poll(0, SelectMode.SelectError))
                revents |= PollEvents.POLLERR | PollEvents.POLLHUP;
        }
        catch (SocketException)
        {
            return PollEvents.POLLERR | PollEvents.POLLHUP;
        }
        catch (ObjectDisposedException)
        {
            return PollEvents.POLLERR | PollEvents.POLLHUP;
        }

        if (HasReadEof)
        {
            revents |= PollEvents.POLLIN | PollEvents.POLLHUP;
            if ((events & PollEvents.POLLRDHUP) != 0) revents |= PollEvents.POLLRDHUP;
        }

        return revents;
    }

    public int CloseWrite()
    {
        if (_writeClosed) return 0;
        _writeClosed = true;
        try
        {
            _socket.Shutdown(SocketShutdown.Send);
            return 0;
        }
        catch (SocketException ex)
        {
            return HostSocketInode.MapHostSocketError(ex.SocketErrorCode);
        }
        catch (ObjectDisposedException)
        {
            return -(int)Errno.ENOTCONN;
        }
    }

    private static int ToPositiveErrno(int mapped)
    {
        return mapped < 0 ? -mapped : (int)Errno.EIO;
    }
}

/// <summary>
///     Host-OS UDP socket bound to a single guest destination. One instance per guest destination
///     keeps the reply source endpoint exact, so <c>recvfrom</c> can report the address the guest
///     actually sent to while the host kernel handles NAT.
/// </summary>
internal sealed class PrivateEgressDatagram : IPrivateEgressDatagram
{
    private readonly Socket _socket;
    private bool _disposed;

    private PrivateEgressDatagram(Socket socket, IPEndPoint guest, IPEndPoint host)
    {
        _socket = socket;
        GuestEndPoint = guest;
        HostEndPoint = host;
    }

    public IPEndPoint GuestEndPoint { get; }
    public IPEndPoint HostEndPoint { get; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _socket.Close(); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    public static int TryCreate(IPEndPoint guest, IPEndPoint host, out PrivateEgressDatagram? datagram)
    {
        datagram = null;
        try
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            {
                Blocking = false
            };
            socket.Connect(host);
            datagram = new PrivateEgressDatagram(socket, guest, host);
            return 0;
        }
        catch (SocketException ex)
        {
            return HostSocketInode.MapHostSocketError(ex.SocketErrorCode);
        }
        catch (PlatformNotSupportedException)
        {
            return -(int)Errno.EAFNOSUPPORT;
        }
        catch (ObjectDisposedException)
        {
            return -(int)Errno.ENOTCONN;
        }
    }

    public int TrySend(ReadOnlySpan<byte> data, out int written)
    {
        written = 0;
        if (_disposed) return -(int)Errno.ENOTCONN;

        int sent;
        SocketError error;
        try
        {
            sent = _socket.Send(data, SocketFlags.None, out error);
        }
        catch (SocketException ex)
        {
            sent = 0;
            error = ex.SocketErrorCode;
        }
        catch (ObjectDisposedException)
        {
            return -(int)Errno.ENOTCONN;
        }

        if (error == SocketError.Success)
        {
            written = sent;
            return 0;
        }

        if (error is SocketError.WouldBlock or SocketError.IOPending) return -(int)Errno.EAGAIN;
        return HostSocketInode.MapHostSocketError(error);
    }

    public int TryReceive(Span<byte> buffer, out int read)
    {
        read = 0;
        if (_disposed) return -(int)Errno.ENOTCONN;

        int received;
        SocketError error;
        try
        {
            received = _socket.Receive(buffer, SocketFlags.None, out error);
        }
        catch (SocketException ex)
        {
            received = 0;
            error = ex.SocketErrorCode;
        }
        catch (ObjectDisposedException)
        {
            return -(int)Errno.ENOTCONN;
        }

        if (error == SocketError.Success)
        {
            read = received;
            return 0;
        }

        if (error is SocketError.WouldBlock or SocketError.IOPending) return -(int)Errno.EAGAIN;
        return HostSocketInode.MapHostSocketError(error);
    }

    public bool CanRead
    {
        get
        {
            if (_disposed) return false;
            try
            {
                return _socket.Poll(0, SelectMode.SelectRead);
            }
            catch (SocketException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    public bool CanWrite
    {
        get
        {
            if (_disposed) return false;
            try
            {
                return _socket.Poll(0, SelectMode.SelectWrite);
            }
            catch (SocketException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }
}
