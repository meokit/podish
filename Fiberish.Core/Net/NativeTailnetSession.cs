using System.Net;
using System.Net.Sockets;
using System.Text;
using Fiberish.Core.Native;
using Fiberish.Native;
using Fiberish.Syscalls;

namespace Fiberish.Core.Net;

/// <summary>
/// A separate ephemeral tailscale-rs identity attached to a single Native
/// private namespace. Only IPv4 tailnet peer addresses are routed here.
/// </summary>
internal sealed class NativeTailnetSession : IPrivateTailnetTransport
{
    private static readonly Ipv4Cidr TailnetRange = Ipv4Cidr.Parse("100.64.0.0/10");
    private readonly Lock _gate = new();
    private nuint _handle;
    private NativeTailnetSession(nuint handle) => _handle = handle;

    internal static bool IsSupported => !OperatingSystem.IsBrowser() && NetstackNative.NativeTailnetSupported() == 1;
    internal static bool IsTailnetAddress(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork && TailnetRange.Contains(address);

    // Report a verified login link only via the calling host UI, not a guest
    // tty, container log, config file, or runtime diagnostics.
    internal static async Task<NativeTailnetSession> ConnectAsync(Action<string> authorize,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
            throw new InvalidOperationException("Native Tailscale support is not included in this build.");
        var session = new NativeTailnetSession(NetstackNative.NativeTailnetStart());
        if (session._handle == 0)
            throw new InvalidOperationException("Could not start embedded Tailscale.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            string? previous = null;
            var buffer = new byte[4096];
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var status = session.ReadStatus(buffer);
                if (status == 1) return session;
                if (status < 0) throw new InvalidOperationException("Tailscale authorization failed.");
                if (status == 2)
                {
                    var length = Array.IndexOf(buffer, (byte)0);
                    if (length <= 0) throw new InvalidOperationException("Invalid Tailscale authorization link.");
                    var link = Encoding.UTF8.GetString(buffer, 0, length);
                    if (!Uri.TryCreate(link, UriKind.Absolute, out var url) ||
                        url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort ||
                        (url.Host != "login.tailscale.com" && url.Host != "controlplane.tailscale.com") ||
                        url.UserInfo.Length != 0 || url.Fragment.Length != 0)
                        throw new InvalidOperationException("Invalid Tailscale authorization link.");
                    if (link != previous)
                    {
                        authorize(link);
                        previous = link;
                    }
                    Array.Clear(buffer);
                }
                await Task.Delay(250, timeout.Token);
            }
        }
        catch
        {
            session.Dispose();
            // Do not surface transport errors or the authorization URL in logs.
            throw new InvalidOperationException("Embedded Tailscale login did not complete.");
        }
    }

    private unsafe int ReadStatus(byte[] buffer)
    {
        lock (_gate)
        {
            if (_handle == 0) return -(int)Errno.ENOTCONN;
            fixed (byte* p = buffer)
                return NetstackNative.NativeTailnetStatus(_handle, p, (nuint)buffer.Length);
        }
    }

    public int OpenStream(IPEndPoint guest, IPEndPoint remote, out IPrivateEgressStream? stream)
    {
        var rc = Open(guest, remote, false, out var flow);
        stream = flow;
        return rc;
    }

    public int OpenDatagram(IPEndPoint guest, IPEndPoint remote, out IPrivateEgressDatagram? datagram)
    {
        var rc = Open(guest, remote, true, out var flow);
        datagram = flow;
        return rc;
    }

    private int Open(IPEndPoint guest, IPEndPoint remote, bool udp, out Flow? flow)
    {
        flow = null;
        lock (_gate)
        {
            if (_handle == 0 || !IsTailnetAddress(remote.Address) || remote.Port == 0)
                return -(int)Errno.ENETUNREACH;
            // Never fall back to a host socket when an overlay flow is refused.
            var handle = NetstackNative.NativeTailnetOpen(_handle, Ipv4Cidr.ToBe(remote.Address),
                (ushort)remote.Port, udp ? 1 : 0);
            if (handle == 0) return -(int)Errno.ENETUNREACH;
            flow = new Flow(handle, guest);
            return 0;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_handle == 0) return;
            NetstackNative.NativeTailnetStop(_handle);
            _handle = 0;
        }
    }

    private sealed class Flow(nuint handle, IPEndPoint guest) : IPrivateEgressStream, IPrivateEgressDatagram
    {
        // Poll pumps and guest syscalls can run concurrently. Serialize all
        // access to the Rust owner handle, including close.
        private readonly Lock _gate = new();
        private nuint _handle = handle;
        private int Status
        {
            get
            {
                lock (_gate)
                    return _handle == 0 ? -(int)Errno.ENOTCONN : NetstackNative.NativeTailnetPoll(_handle);
            }
        }
        public IPEndPoint GuestRemoteEndPoint => guest;
        public IPEndPoint GuestEndPoint => guest;
        public bool IsConnectSettled => Status != 0;
        public bool IsConnected => Status > 0;
        public int ConnectErrno => Math.Max(0, -Status);
        public void SettleFromSocket() { }
        // Errors must also wake an already-blocked guest operation.
        public bool CanRead { get { var status = Status; return status < 0 || (status & 2) != 0; } }
        public bool CanWrite { get { var status = Status; return status < 0 || (status & 4) != 0; } }
        public bool HasReadEof { get { var status = Status; return status > 0 && (status & 8) != 0; } }

        public unsafe int TrySend(ReadOnlySpan<byte> data, out int written)
        {
            lock (_gate)
            fixed (byte* p = data)
            {
                var rc = _handle == 0 ? -(int)Errno.ENOTCONN :
                    NetstackNative.NativeTailnetSend(_handle, p, (nuint)data.Length);
                written = Math.Max(0, rc);
                return Math.Min(0, rc);
            }
        }

        public unsafe int TryReceive(Span<byte> buffer, out int read)
        {
            lock (_gate)
            fixed (byte* p = buffer)
            {
                var rc = _handle == 0 ? -(int)Errno.ENOTCONN :
                    NetstackNative.NativeTailnetReceive(_handle, p, (nuint)buffer.Length);
                read = Math.Max(0, rc);
                return Math.Min(0, rc);
            }
        }

        public short QueryPollEvents(short events)
        {
            var status = Status;
            if (status < 0) return PollEvents.POLLERR | PollEvents.POLLHUP;
            if (status == 0) return 0;
            short result = 0;
            if ((status & 2) != 0) result |= (short)(events & PollEvents.POLLIN);
            if ((status & 4) != 0) result |= (short)(events & PollEvents.POLLOUT);
            if ((status & 8) != 0) result |= (short)(PollEvents.POLLHUP | PollEvents.POLLIN | (events & PollEvents.POLLRDHUP));
            return result;
        }

        // tailscale-rs 0.7.1 does not implement TCP half-close. Do not claim
        // to have sent a FIN; close/dispose releases the entire flow instead.
        public int CloseWrite() => -(int)Errno.EOPNOTSUPP;

        public void Dispose()
        {
            lock (_gate)
            {
                if (_handle == 0) return;
                NetstackNative.NativeTailnetClose(_handle);
                _handle = 0;
            }
        }
    }
}
