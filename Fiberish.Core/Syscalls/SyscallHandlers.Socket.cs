using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
#pragma warning disable CS1998

    private async ValueTask<int> SysSocket(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        var domain = (int)a1;
        var type = (int)a2; // May contain SOCK_NONBLOCK / SOCK_CLOEXEC
        var protocol = (int)a3;

        var realType = type & 0xf;
        AddressFamily af;
        SocketType sockType;
        ProtocolType proto;

        if (domain == LinuxConstants.AF_NETLINK)
        {
            if (realType != LinuxConstants.SOCK_RAW && realType != LinuxConstants.SOCK_DGRAM)
                return -(int)Errno.ESOCKTNOSUPPORT;
            if (protocol is not (LinuxConstants.NETLINK_ROUTE or LinuxConstants.NETLINK_KOBJECT_UEVENT))
                return -(int)Errno.EPROTONOSUPPORT;

            var inode = new NetlinkSocketInode(0, MemfdSuperBlock, task.CommonKernel,
                protocol == LinuxConstants.NETLINK_ROUTE ? GuestNetworkState : null);
            var fileFlags = FileFlags.O_RDWR;
            if ((type & LinuxConstants.SOCK_NONBLOCK) != 0) fileFlags |= FileFlags.O_NONBLOCK;
            if ((type & LinuxConstants.SOCK_CLOEXEC) != 0) fileFlags |= FileFlags.O_CLOEXEC;

            var dentry = new Dentry($"socket:[{inode.Ino}]", inode, null, MemfdSuperBlock);
            var file = new LinuxFile(dentry, fileFlags, AnonMount);
            return AllocFD(file);
        }

        if (domain == LinuxConstants.AF_UNIX)
        {
            if (protocol != 0 && protocol != LinuxConstants.AF_UNIX)
                return -(int)Errno.EPROTONOSUPPORT;

            if (realType == LinuxConstants.SOCK_STREAM) sockType = SocketType.Stream;
            else if (realType == LinuxConstants.SOCK_DGRAM) sockType = SocketType.Dgram;
            else if (realType == LinuxConstants.SOCK_SEQPACKET) sockType = SocketType.Seqpacket;
            else return -(int)Errno.EINVAL;

            var inode = new UnixSocketInode(0, MemfdSuperBlock, sockType, task.CommonKernel);
            var fileFlags = FileFlags.O_RDWR;
            if ((type & LinuxConstants.SOCK_NONBLOCK) != 0) fileFlags |= FileFlags.O_NONBLOCK;
            if ((type & LinuxConstants.SOCK_CLOEXEC) != 0) fileFlags |= FileFlags.O_CLOEXEC;

            var dentry = new Dentry($"socket:[{inode.Ino}]", inode, null, MemfdSuperBlock);
            var file = new LinuxFile(dentry, fileFlags, AnonMount);
            return AllocFD(file);
        }

        if (domain == LinuxConstants.AF_INET) af = AddressFamily.InterNetwork;
        else if (domain == LinuxConstants.AF_INET6) af = AddressFamily.InterNetworkV6;
        else return -(int)Errno.EAFNOSUPPORT;

        // Browsers expose HTTP but cannot open the host .NET sockets used for these families.
        if (OperatingSystem.IsBrowser() && NetworkMode != NetworkMode.Private) return -(int)Errno.EAFNOSUPPORT;

        if (realType == LinuxConstants.SOCK_STREAM) sockType = SocketType.Stream;
        else if (realType == LinuxConstants.SOCK_DGRAM) sockType = SocketType.Dgram;
        else if (realType == LinuxConstants.SOCK_RAW) sockType = SocketType.Raw;
        else return -(int)Errno.EINVAL;

        if (NetworkMode == NetworkMode.Private)
        {
            if (af != AddressFamily.InterNetwork && af != AddressFamily.InterNetworkV6)
                return -(int)Errno.EAFNOSUPPORT;
            var icmp = TryGetPrivateNetNamespace()?.Transport == NetworkNamespaceTransport.Tunnel &&
                       af == AddressFamily.InterNetwork && sockType == SocketType.Dgram &&
                       protocol == LinuxConstants.IPPROTO_ICMP;
            if (sockType == SocketType.Stream)
            {
                if (protocol != 0 && protocol != LinuxConstants.IPPROTO_TCP)
                    return -(int)Errno.EPROTONOSUPPORT;
            }
            else if (sockType == SocketType.Dgram)
            {
                if (!icmp && protocol != 0 && protocol != LinuxConstants.IPPROTO_UDP)
                    return -(int)Errno.EPROTONOSUPPORT;
            }
            else
            {
                return -(int)Errno.ESOCKTNOSUPPORT;
            }

            var ns = GetOrCreatePrivateNetNamespace();
            var inode = new NetstackSocketInode(0, MemfdSuperBlock, ns, sockType, af,
                ns.Transport == NetworkNamespaceTransport.Tunnel ? GuestNetworkState : null, icmp);
            var fileFlags = FileFlags.O_RDWR;
            if ((type & LinuxConstants.SOCK_NONBLOCK) != 0) fileFlags |= FileFlags.O_NONBLOCK;
            if ((type & LinuxConstants.SOCK_CLOEXEC) != 0) fileFlags |= FileFlags.O_CLOEXEC;

            var dentry = new Dentry($"socket:[{inode.Ino}]", inode, null, MemfdSuperBlock);
            var file = new LinuxFile(dentry, fileFlags, AnonMount);
            return AllocFD(file); // AllocFD consumes the file reference on success AND failure.
        }

        if (OperatingSystem.IsMacOS() && sockType == SocketType.Raw)
        {
            if (af == AddressFamily.InterNetwork) proto = ProtocolType.Icmp;
            else if (af == AddressFamily.InterNetworkV6) proto = ProtocolType.IcmpV6;
            else return -(int)Errno.EPROTONOSUPPORT;
        }
        else if (protocol == 0)
        {
            if (sockType == SocketType.Stream) proto = ProtocolType.Tcp;
            else if (sockType == SocketType.Dgram) proto = ProtocolType.Udp;
            else return -(int)Errno.EPROTONOSUPPORT;
        }
        else if (protocol == LinuxConstants.IPPROTO_TCP && sockType == SocketType.Stream)
        {
            proto = ProtocolType.Tcp;
        }
        else if (protocol == LinuxConstants.IPPROTO_UDP && sockType == SocketType.Dgram)
        {
            proto = ProtocolType.Udp;
        }
        else if (protocol == LinuxConstants.IPPROTO_ICMP &&
                 (sockType == SocketType.Raw || sockType == SocketType.Dgram) &&
                 af == AddressFamily.InterNetwork)
        {
            proto = ProtocolType.Icmp;
        }
        else if (protocol == LinuxConstants.IPPROTO_ICMPV6 &&
                 (sockType == SocketType.Raw || sockType == SocketType.Dgram) &&
                 af == AddressFamily.InterNetworkV6)
        {
            proto = ProtocolType.IcmpV6;
        }
        else
        {
            return -(int)Errno.EPROTONOSUPPORT;
        }

        try
        {
            HostSocketInode inode;
            if ((sockType == SocketType.Dgram || sockType == SocketType.Raw) &&
                (protocol == LinuxConstants.IPPROTO_ICMP || protocol == LinuxConstants.IPPROTO_ICMPV6))
                inode = CreateHostSocketForPingSemantics(this, af, proto, sockType);
            else
                inode = new HostSocketInode(0, MemfdSuperBlock, af, sockType, proto);

            var fileFlags = FileFlags.O_RDWR;

            if ((type & LinuxConstants.SOCK_NONBLOCK) != 0) fileFlags |= FileFlags.O_NONBLOCK;
            if ((type & LinuxConstants.SOCK_CLOEXEC) != 0) fileFlags |= FileFlags.O_CLOEXEC;

            var dentry = new Dentry($"socket:[{inode.Ino}]", inode, null, MemfdSuperBlock);
            var file = new LinuxFile(dentry, fileFlags, AnonMount);

            return AllocFD(file);
        }
        catch (SocketException ex)
        {
            return -LinuxToWindowsSocketError(ex.SocketErrorCode);
        }
    }

    /// <summary>
    ///     Maps Linux ping/raw socket semantics onto a host socket shape we can actually support.
    ///     We prefer host datagram sockets for ICMP/ICMPv6 so Linux guest ping follows the same
    ///     shape as the macOS path, while HostSocketInode preserves guest-visible SO_TYPE via
    ///     LinuxSocketType. Keep this policy here, not in HostSocketInode, so the data path stays uniform.
    /// </summary>
    private static HostSocketInode CreateHostSocketForPingSemantics(SyscallManager sm, AddressFamily af,
        ProtocolType proto, SocketType linuxSocketType)
    {
        try
        {
            return new HostSocketInode(0, sm.MemfdSuperBlock, af, SocketType.Dgram, proto, linuxSocketType);
        }
        catch (SocketException ex) when (
            ex.SocketErrorCode is SocketError.ProtocolNotSupported or SocketError.OperationNotSupported or
                SocketError.AccessDenied)
        {
            // Some hosts only support raw ICMP, or they gate ping sockets by capability/group policy.
            // Fall back to raw so privileged environments still work, but keep Linux-visible SO_TYPE.
            return new HostSocketInode(0, sm.MemfdSuperBlock, af, SocketType.Raw, proto, linuxSocketType);
        }
    }

    private async ValueTask<int> SysConnect(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;
        var fd = (int)a1;
        var addrPtr = a2;
        var addrLen = (int)a3;

        var file = GetFD(fd);
        if (file == null) return -(int)Errno.EBADF;

        var (endpoint, err) = ReadAnySockaddr(engine, file, addrPtr, addrLen, requireNonNull: true);
        if (err < 0) return err;
        if (endpoint == null) return -(int)Errno.EINVAL;

        if (file.TryGetSocketEndpointOps(out var ops))
            return await ops.ConnectAsync(file, task, endpoint);

        if (file.OpenedInode is NetlinkSocketInode netlinkConnect && endpoint is NetlinkSocketAddress netlinkPeer)
            return netlinkConnect.Connect(task, netlinkPeer);

        return -(int)Errno.ENOTSOCK;
    }

    private async ValueTask<int> SysBind(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;
        var fd = (int)a1;
        var addrPtr = a2;
        var addrLen = (int)a3;

        var file = GetFD(fd);
        if (file == null) return -(int)Errno.EBADF;

        var (endpoint, err) = ReadAnySockaddr(engine, file, addrPtr, addrLen, requireNonNull: true);
        if (err < 0) return err;
        if (endpoint == null) return -(int)Errno.EINVAL;

        if (file.TryGetSocketEndpointOps(out var ops))
            return ops.Bind(file, task, endpoint);

        if (file.OpenedInode is NetlinkSocketInode netlink && endpoint is NetlinkSocketAddress address)
            return netlink.Bind(task, address);

        return -(int)Errno.ENOTSOCK;
    }

    private async ValueTask<int> SysListen(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;
        var fd = (int)a1;
        var backlog = (int)a2;

        var file = GetFD(fd);
        if (file == null) return -(int)Errno.EBADF;

        if (file.TryGetSocketEndpointOps(out var ops))
            return ops.Listen(file, task, backlog);

        return -(int)Errno.ENOTSOCK;
    }

    private ValueTask<int> SysAccept(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6) =>
        SysAccept4(engine, a1, a2, a3, 0, 0, 0);

    private static int ValidateOptionalSockaddrPair(ulong addrPtr, ulong addrLenPtr)
    {
        return (addrPtr == 0) != (addrLenPtr == 0) ? -(int)Errno.EFAULT : 0;
    }

    private async ValueTask<int> SysGetSockName(Engine engine, uint a1, ulong a2, ulong a3, uint a4, uint a5,
        uint a6)
    {
        var fd = (int)a1;
        var addrPtr = a2;
        var addrLenPtr = a3;

        var file = GetFD(fd);
        if (file == null) return -(int)Errno.EBADF;

        if (file.TryGetSocketEndpointOps(out var ops))
        {
            if (addrPtr == 0 || addrLenPtr == 0) return -(int)Errno.EFAULT;
            var res = ops.GetSockName(file, engine.Owner as FiberTask ?? throw new InvalidOperationException());
            return WriteAnySockaddr(engine, file, addrPtr, addrLenPtr, res);
        }

        if (file.OpenedInode is NetlinkSocketInode netlink)
        {
            if (addrPtr == 0 || addrLenPtr == 0) return -(int)Errno.EFAULT;
            return WriteSockaddrNetlink(engine, addrPtr, addrLenPtr, netlink.Address);
        }

        return -(int)Errno.ENOTSOCK;
    }

    private async ValueTask<int> SysGetPeerName(Engine engine, uint a1, ulong a2, ulong a3, uint a4, uint a5,
        uint a6)
    {
        var fd = (int)a1;
        var addrPtr = a2;
        var addrLenPtr = a3;

        var file = GetFD(fd);
        if (file == null) return -(int)Errno.EBADF;

        if (file.TryGetSocketEndpointOps(out var ops))
        {
            var res = ops.GetPeerName(file, engine.Owner as FiberTask ?? throw new InvalidOperationException());
            if (res.Rc < 0) return res.Rc;
            if (addrPtr == 0 || addrLenPtr == 0) return -(int)Errno.EFAULT;
            return WriteAnySockaddr(engine, file, addrPtr, addrLenPtr, res);
        }

        if (file.OpenedInode is NetlinkSocketInode netlinkPeer)
        {
            if (netlinkPeer.Peer == null) return -(int)Errno.ENOTCONN;
            if (addrPtr == 0 || addrLenPtr == 0) return -(int)Errno.EFAULT;
            return WriteSockaddrNetlink(engine, addrPtr, addrLenPtr, netlinkPeer.Peer);
        }

        return -(int)Errno.ENOTSOCK;
    }

    private ValueTask<int> SysAccept4(Engine engine, uint a1, ulong a2, ulong a3, uint a4, uint a5, uint a6)
    {
        if (engine.Owner is not FiberTask task) return new ValueTask<int>(-(int)Errno.EPERM);
        var fd = (int)a1;
        var flags = (int)a4;
        var pairRc = ValidateOptionalSockaddrPair(a2, a3);
        if (pairRc < 0) return new ValueTask<int>(pairRc);
        var file = GetFD(fd);
        if (file == null || (file.Flags & FileFlags.O_PATH) != 0 || file is MountFile)
            return new ValueTask<int>(-(int)Errno.EBADF);
        if (!file.TryGetSocketEndpointOps(out var ops)) return new ValueTask<int>(-(int)Errno.ENOTSOCK);
        if (file.IoInode is NetstackSocketInode netstack && (file.Flags & FileFlags.O_NONBLOCK) == 0 &&
            netstack.PrepareCheckpointAcceptWait())
        {
            var wait = new CheckpointNetstackAcceptWait(this, task, file, netstack, fd, a2, a3, flags);
            try { if (task.TryWaitFile(wait, out var pending)) return pending; }
            catch { wait.Dispose(); throw; }
            wait.Dispose();
        }
        if (file.IoInode is UnixSocketInode unix)
        {
            var rc = unix.TryCheckpointAccept(out var accepted, out var timeout);
            if (rc == 0)
                return new ValueTask<int>(CompleteAcceptedSocket(task, file, flags, a2, a3,
                    new AcceptedSocketResult(0, accepted, null, accepted!.GetPeerSunPathRaw())));
            if (rc != -(int)Errno.EAGAIN || (file.Flags & FileFlags.O_NONBLOCK) != 0 || timeout == 0)
                return new ValueTask<int>(rc);
            if (timeout < 0 || timeout <= int.MaxValue)
            {
                var wait = new CheckpointUnixAcceptWait(task, file, unix, fd, a2, a3, flags, timeout >= 0);
                if (task.TryWaitFile(wait, out var pending, timeout >= 0 ? (int)timeout : null)) return pending;
            }
        }
        return AwaitAcceptLegacy(task, file, ops, flags, a2, a3);
    }

    private async ValueTask<int> AwaitAcceptLegacy(FiberTask task, LinuxFile file, ISocketEndpointOps ops,
        int flags, ulong address, ulong addressLength)
    {
        var accepted = await ops.AcceptAsync(file, task, flags);
        return CompleteAcceptedSocket(task, file, flags, address, addressLength, accepted);
    }

    private int CompleteAcceptedSocket(FiberTask task, LinuxFile file, int flags, ulong address, ulong addressLength,
        AcceptedSocketResult accepted)
    {
        if (accepted.Rc != 0 || accepted.Inode == null) return accepted.Rc;
        var fileFlags = FileFlags.O_RDWR;
        if ((flags & LinuxConstants.SOCK_NONBLOCK) != 0 || (flags & 0x800) != 0) fileFlags |= FileFlags.O_NONBLOCK;
        if ((flags & LinuxConstants.SOCK_CLOEXEC) != 0 || (flags & 0x80000) != 0) fileFlags |= FileFlags.O_CLOEXEC;
        var dentry = new Dentry($"socket:[{accepted.Inode.Ino}]", accepted.Inode, null, MemfdSuperBlock);
        var newFile = new LinuxFile(dentry, fileFlags, AnonMount);
        if (address != 0 && addressLength != 0)
        {
            var addrRes = new SocketAddressResult(accepted.PeerEndPoint, accepted.PeerUnixAddressRaw);
            var writeRc = WriteAnySockaddr(task.CPU, file, address, addressLength, addrRes);
            if (writeRc < 0) { newFile.Close(); return writeRc; }
        }
        return AllocFD(newFile, task: task);
    }

    private async ValueTask<int> SysSend(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        return await SysSendTo(engine, a1, a2, a3, a4, 0, 0);
    }

    private async ValueTask<int> SysRecv(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        return await SysRecvFrom(engine, a1, a2, a3, a4, 0, 0);
    }

    private async ValueTask<int> SysShutdown(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5, uint a6)
    {
        var fd = (int)a1;
        var how = (int)a2;
        var file = GetFD(fd);
        if (file == null) return -(int)Errno.EBADF;

        if (file.TryGetSocketEndpointOps(out var ops))
            return ops.Shutdown(file, engine.Owner as FiberTask ?? throw new InvalidOperationException(), how);

        return -(int)Errno.ENOTSOCK;
    }

    private async ValueTask<int> SysSendTo(Engine engine, uint a1, ulong a2, uint a3, uint a4, ulong a5, uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        var fd = (int)a1;
        var bufPtr = a2;
        var len = (int)a3;
        var flags = (int)a4;
        var destAddrPtr = a5;
        var destAddrLen = (int)a6;

        var file = GetFD(fd);
        if (file == null) return -(int)Errno.EBADF;
        if (len < 0) return -(int)Errno.EINVAL;
        if ((flags & LinuxConstants.MSG_OOB) != 0 && file.OpenedInode is not HostSocketInode)
            return -(int)Errno.EOPNOTSUPP;
        var buf = new byte[len];
        if (len > 0 && !task.CPU.CopyFromUser(bufPtr, buf)) return -(int)Errno.EFAULT;

        if (file.TryGetSocketDataOps(out var ops))
        {
            // Linux ignores the destination address for a connected stream socket.
            if (destAddrPtr != 0 && file.OpenedInode is not ISocketStreamInfo { IsStreamSocket: true })
            {
                var (endpoint, err) = ReadAnySockaddr(engine, file, destAddrPtr, destAddrLen, requireNonNull: true);
                if (err < 0) return err;
                if (endpoint == null) return -(int)Errno.EINVAL;
                return await ops.SendToAsync(file, task, buf, flags, endpoint);
            }

            return await ops.SendAsync(file, task, buf, flags);
        }

        if (file.OpenedInode is NetlinkSocketInode netlinkInode)
        {
            if (destAddrPtr != 0)
            {
                var (dest, err) = ReadAnySockaddr(engine, file, destAddrPtr, destAddrLen, requireNonNull: true);
                if (err < 0) return err;
                if (dest is not NetlinkSocketAddress destAddress || destAddress.PortId != 0)
                    return -(int)Errno.ECONNREFUSED;
            }

            return await netlinkInode.SendAsync(file, task, buf, flags);
        }

        return -(int)Errno.ENOTSOCK;
    }

    private ValueTask<int> SysRecvFrom(Engine engine, uint a1, ulong a2, uint a3, uint a4, ulong a5, ulong a6)
    {
        if (TryBeginCheckpointUnixRecvFrom(engine, (int)a1, a2, a3, (int)a4, a5, a6, out var pending))
            return pending;
        return SysRecvFromLegacy(engine, a1, a2, a3, a4, a5, a6);
    }

    private async ValueTask<int> SysRecvFromLegacy(Engine engine, uint a1, ulong a2, uint a3, uint a4, ulong a5, ulong a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        var fd = (int)a1;
        var bufPtr = a2;
        var len = (int)a3;
        var flags = (int)a4;
        var srcAddrPtr = a5;
        var addrLenPtr = a6;

        var pairRc = ValidateOptionalSockaddrPair(srcAddrPtr, addrLenPtr);
        if (pairRc < 0) return pairRc;

        var file = GetFD(fd);
        if (file == null) return -(int)Errno.EBADF;
        if (len < 0) return -(int)Errno.EINVAL;
        if ((flags & LinuxConstants.MSG_OOB) != 0 && file.OpenedInode is not HostSocketInode)
            return -(int)Errno.EINVAL;
        if ((flags & LinuxConstants.MSG_ERRQUEUE) != 0) return -(int)Errno.EAGAIN;
        if (addrLenPtr != 0)
        {
            Span<byte> lenBuf = stackalloc byte[4];
            if (!engine.CopyFromUser(addrLenPtr, lenBuf)) return -(int)Errno.EFAULT;
            if (BinaryPrimitives.ReadInt32LittleEndian(lenBuf) < 0) return -(int)Errno.EINVAL;
        }

        if (file.TryGetSocketDataOps(out var ops))
        {
            if (file.TryGetSocketUserBufferOps(out var userOps))
                return await FinalizeRecvFromResult(
                    await userOps.RecvFromUserAsync(file, task, engine, bufPtr, flags, len),
                    file,
                    engine,
                    srcAddrPtr,
                    addrLenPtr);

            byte[]? rented = null;
            try
            {
                rented = ArrayPool<byte>.Shared.Rent(len);
                var res = await ops.RecvFromAsync(file, task, rented, flags, len);
                return await FinalizeRecvFromResult(res, file, engine, srcAddrPtr, addrLenPtr, rented, bufPtr);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }

        if (file.OpenedInode is NetlinkSocketInode netlinkInode)
        {
            var buf = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                var recvRes = await netlinkInode.RecvPacketAsync(file, task, buf, flags, len);
                if (recvRes.CopiedBytes < 0) return recvRes.CopiedBytes;
                if (recvRes.CopiedBytes > 0 &&
                    !task.CPU.CopyToUser(bufPtr, buf.AsSpan(0, recvRes.CopiedBytes)))
                    return -(int)Errno.EFAULT;
                if (srcAddrPtr != 0 && addrLenPtr != 0)
                {
                    var addrRc = WriteSockaddrNetlink(engine, srcAddrPtr, addrLenPtr,
                        new NetlinkSocketAddress(0, recvRes.MulticastGroup));
                    if (addrRc < 0) return addrRc;
                }

                return (flags & LinuxConstants.MSG_TRUNC) != 0
                    ? recvRes.OriginalLength
                    : recvRes.CopiedBytes;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        return -(int)Errno.ENOTSOCK;

        async ValueTask<int> FinalizeRecvFromResult(
            RecvMessageResult res,
            LinuxFile recvFile,
            Engine recvEngine,
            ulong recvSrcAddrPtr,
            ulong recvAddrLenPtr,
            byte[]? recvBuf = null,
            ulong recvBufPtr = 0)
        {
            var bytes = res.BytesRead;
            if (bytes < 0)
            {
                CloseReceivedFiles(res.Fds);
                return bytes;
            }

            if (recvBuf != null && bytes > 0 && !task.CPU.CopyToUser(recvBufPtr, recvBuf.AsSpan(0, bytes)))
            {
                CloseReceivedFiles(res.Fds);
                return -(int)Errno.EFAULT;
            }

            if (recvSrcAddrPtr != 0 && recvAddrLenPtr != 0)
            {
                var addrRes = new SocketAddressResult(res.SourceEndPoint, res.SourceSunPathRaw);
                var addrRc = WriteAnySockaddr(recvEngine, recvFile, recvSrcAddrPtr, recvAddrLenPtr, addrRes);
                if (addrRc < 0)
                {
                    CloseReceivedFiles(res.Fds);
                    return addrRc;
                }
            }

            CloseReceivedFiles(res.Fds);
            return bytes;
        }

        static void CloseReceivedFiles(List<LinuxFile>? fds)
        {
            if (fds == null) return;
            foreach (var receivedFile in fds)
                receivedFile.Close();
        }
    }

    private async ValueTask<int> SysSendMsg(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;
        var fd = (int)a1;
        var msgPtr = a2;
        var flags = (int)a3;

        var file = GetFD(fd);
        if (file == null) return -(int)Errno.EBADF;

        var msgRes = ReadMsgHdr(engine, msgPtr);
        if (msgRes.Error < 0) return msgRes.Error;
        var msg = msgRes.Value;

        if (msg.msg_controllen < 0) return -(int)Errno.EINVAL;
        if (msg.msg_controllen > 0 && msg.msg_controllen < CmsgHeaderSize(engine)) return -(int)Errno.EINVAL;
        if (msg.msg_control == 0 && msg.msg_controllen != 0) return -(int)Errno.EINVAL;

        object? endpoint = null;
        if (msg.msg_name != 0 && msg.msg_namelen > 0)
        {
            var (ep, err) = ReadAnySockaddr(engine, file, msg.msg_name, (int)msg.msg_namelen);
            if (err < 0) return err;
            endpoint = ep;
        }

        var bufRes = ReadIovecs(engine, msg.msg_iov, msg.msg_iovlen);
        if (bufRes.Error < 0) return bufRes.Error;
        var buf = bufRes.Buffer;

        List<LinuxFile>? fds = null;
        if (msg.msg_controllen > 0)
        {
            var res = ReadCmsgFds(engine, msg.msg_control, msg.msg_controllen);
            if (res.Error < 0) return res.Error;
            fds = res.Fds;
        }

        // Match Linux: copy msghdr and control data before the protocol rejects
        // MSG_OOB for a socket family that does not support urgent data.
        if ((flags & LinuxConstants.MSG_OOB) != 0 &&
            (file.OpenedInode is UnixSocketInode ||
             file.OpenedInode is ISocketStreamInfo { IsStreamSocket: false }))
            return -(int)Errno.EOPNOTSUPP;

        if (file.TryGetSocketDataOps(out var ops))
            return await ops.SendMsgAsync(file, task, buf, fds, flags | msg.msg_flags, endpoint);

        if (file.OpenedInode is NetlinkSocketInode netlinkInode)
            return await netlinkInode.SendAsync(file, task, buf, flags | msg.msg_flags);

        return -(int)Errno.ENOTSOCK;
    }

    private ValueTask<int> SysRecvMsg(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        if (TryBeginCheckpointNetlinkReceive(engine, (int)a1, a2, (int)a3, out var result) ||
            TryBeginCheckpointUnixReceive(engine, (int)a1, a2, (int)a3, out result)) return result;
        return SysRecvMsgLegacy(engine, a1, a2, a3, a4, a5, a6);
    }

    private async ValueTask<int> SysRecvMsgLegacy(Engine engine, uint a1, ulong a2, uint a3, uint a4, uint a5, uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;
        var fd = (int)a1;
        var msgPtr = a2;
        var flags = (int)a3;

        var file = GetFD(fd);
        if (file == null) return -(int)Errno.EBADF;

        var msgRes = ReadMsgHdr(engine, msgPtr);
        if (msgRes.Error < 0) return msgRes.Error;
        var msg = msgRes.Value;

        if ((flags & LinuxConstants.MSG_OOB) != 0 && file.OpenedInode is not HostSocketInode)
            return -(int)Errno.EINVAL;
        if ((flags & LinuxConstants.MSG_ERRQUEUE) != 0) return -(int)Errno.EAGAIN;
        // This is output capacity, not an input sockaddr to copy/allocate. Large buffers are legal.
        if (msg.msg_name != 0 && msg.msg_namelen < 0) return -(int)Errno.EINVAL;

        var totalLen = 0;
        var iovsRes = ReadIovecsDef(engine, msg.msg_iov, msg.msg_iovlen);
        if (iovsRes.Error < 0) return iovsRes.Error;

        foreach (var iov in iovsRes.Iovecs)
            totalLen += (int)iov.Len;

        // Small IPC receives are frequent. Keep a rented buffer for the whole
        // awaited operation, preserving the caller's original capacity and
        // returning it on every completion/error path.
        const int maxPooledReceive = 64 * 1024;
        var pooled = totalLen is > 0 and <= maxPooledReceive;
        var buf = pooled ? ArrayPool<byte>.Shared.Rent(totalLen) : new byte[totalLen];
        if (pooled) buf.AsSpan(0, totalLen).Clear();
        try
        {
            if (file.TryGetSocketDataOps(out var ops))
            {
                // msg_flags is output-only for recvmsg; only the syscall's flags control the receive.
                var res = await ops.RecvMsgAsync(file, task, buf, flags, totalLen);
                return CompleteSocketRecvMsg(engine, file, msgPtr, flags, msg, iovsRes.Iovecs, buf, totalLen, res);
            }

            if (file.OpenedInode is NetlinkSocketInode netlinkInode)
            {
                var recvRes = await netlinkInode.RecvPacketAsync(file, task, buf, flags, totalLen);
                if (recvRes.CopiedBytes < 0) return recvRes.CopiedBytes;

                return CompleteNetlinkRecvMsg(engine, file, netlinkInode, msgPtr, flags, msg,
                    iovsRes.Iovecs, buf, recvRes);
            }

            return -(int)Errno.ENOTSOCK;
        }
        finally
        {
            if (pooled) ArrayPool<byte>.Shared.Return(buf, clearArray: true);
        }
    }

    private int CompleteSocketRecvMsg(Engine engine, LinuxFile file, ulong msgPtr, int flags, MsgHdr msg,
        Iovec[] iovs, byte[] buffer, int totalLength, RecvMessageResult result)
    {
        var bytes = result.BytesRead;
        if (bytes < 0) return bytes;
        var writeRc = WriteIovecs(engine, buffer.AsSpan(0, totalLength)[..bytes], iovs);
        if (writeRc < 0)
        {
            if (result.Fds != null) foreach (var received in result.Fds) received.Close();
            return writeRc;
        }
        if (msg.msg_name != 0 && msg.msg_namelen > 0)
        {
            var addr = new SocketAddressResult(result.SourceEndPoint, result.SourceSunPathRaw);
            var rc = WriteAnySockaddr(engine, file, msg.msg_name, msgPtr + (uint)GuestWordSize(engine), addr);
            if (rc < 0)
            {
                if (result.Fds != null) foreach (var received in result.Fds) received.Close();
                return rc;
            }
        }
        var outFlags = 0;
        if ((result.Fds is { Count: > 0 } || result.Credentials != null) && msg.msg_control != 0 &&
            msg.msg_controllen >= MinControlLength(engine))
        {
            var cloexec = (flags & LinuxConstants.MSG_CMSG_CLOEXEC) != 0;
            var rc = WriteCmsg(engine, msg.msg_control, msg.msg_controllen, result.Fds, result.Credentials,
                out var length, out var truncated, cloexec);
            if (rc < 0) return rc;
            if (truncated) outFlags |= LinuxConstants.MSG_CTRUNC;
            WriteBackMsgControllen(engine, msgPtr, length);
        }
        else
        {
            if (result.Fds != null)
            {
                if (result.Fds.Count > 0) outFlags |= LinuxConstants.MSG_CTRUNC;
                foreach (var received in result.Fds) received.Close();
            }
            WriteBackMsgControllen(engine, msgPtr, 0);
        }
        WriteBackMsgFlags(engine, msgPtr, outFlags);
        return bytes;
    }

    private int CompleteNetlinkRecvMsg(Engine engine, LinuxFile file, NetlinkSocketInode netlinkInode,
        ulong msgPtr, int flags, MsgHdr msg, Iovec[] iovs, byte[] buffer, NetlinkRecvResult result)
    {
        if (result.CopiedBytes < 0) return result.CopiedBytes;
        var writeRc = WriteIovecs(engine, buffer.AsSpan(0, result.CopiedBytes), iovs);
        if (writeRc < 0) return writeRc;
        if (msg.msg_name != 0 && msg.msg_namelen > 0)
        {
            var addrRc = WriteSockaddrNetlink(engine, msg.msg_name, msgPtr + (uint)GuestWordSize(engine),
                new NetlinkSocketAddress(0, result.MulticastGroup));
            if (addrRc < 0) return addrRc;
        }
        var outFlags = result.OriginalLength > result.CopiedBytes ? LinuxConstants.MSG_TRUNC : 0;
        if (netlinkInode.PassCred && msg.msg_control != 0 && msg.msg_controllen > 0)
        {
            var rc = WriteCmsg(engine, msg.msg_control, msg.msg_controllen, null, new UnixCredentials(0, 0, 0),
                out var length, out var truncated);
            if (rc < 0) return rc;
            if (truncated) outFlags |= LinuxConstants.MSG_CTRUNC;
            WriteBackMsgControllen(engine, msgPtr, length);
        }
        else
        {
            if (netlinkInode.PassCred && msg.msg_controllen > 0) outFlags |= LinuxConstants.MSG_CTRUNC;
            WriteBackMsgControllen(engine, msgPtr, 0);
        }
        WriteBackMsgFlags(engine, msgPtr, outFlags);
        return (flags & LinuxConstants.MSG_TRUNC) != 0 ? result.OriginalLength : result.CopiedBytes;
    }

    private async ValueTask<int> SysSocketPair(Engine engine, uint a1, uint a2, uint a3, ulong a4, uint a5,
        uint a6)
    {
        var task = engine.Owner as FiberTask;
        if (task == null) return -(int)Errno.EPERM;

        var domain = (int)a1;
        var type = (int)a2;
        var protocol = (int)a3;
        var svPtr = a4;

        if (domain != LinuxConstants.AF_UNIX) return -(int)Errno.EAFNOSUPPORT; // AF_UNIX only

        if (protocol != 0 && protocol != LinuxConstants.AF_UNIX) return -(int)Errno.EPROTONOSUPPORT;

        var realType = type & 0xf;
        SocketType sockType;
        if (realType == LinuxConstants.SOCK_STREAM) sockType = SocketType.Stream;
        else if (realType == LinuxConstants.SOCK_DGRAM) sockType = SocketType.Dgram;
        else if (realType == LinuxConstants.SOCK_SEQPACKET) sockType = SocketType.Seqpacket;
        else return -(int)Errno.EINVAL;

        var fileFlags = FileFlags.O_RDWR;
        if ((type & LinuxConstants.SOCK_NONBLOCK) != 0) fileFlags |= FileFlags.O_NONBLOCK;
        if ((type & LinuxConstants.SOCK_CLOEXEC) != 0) fileFlags |= FileFlags.O_CLOEXEC;

        var inode1 = new UnixSocketInode(0, MemfdSuperBlock, sockType, task.CommonKernel);
        var inode2 = new UnixSocketInode(0, MemfdSuperBlock, sockType, task.CommonKernel);
        inode1.ConnectPair(inode2);
        inode2.ConnectPair(inode1);
        // unix_socketpair() runs init_peercred() on both ends, so each side's
        // SO_PEERCRED reports this task rather than -1. Chromium's renderer bridge
        // and Android's JDWP handoff both read it on a socketpair fd.
        var pairCredentials = new UnixCredentials(task.Process.TGID, task.Process.EUID, task.Process.EGID);
        inode1.SetPeerCredentials(pairCredentials);
        inode2.SetPeerCredentials(pairCredentials);

        var file1 = new LinuxFile(new Dentry($"socket:[{inode1.Ino}]", inode1, null, MemfdSuperBlock),
            fileFlags, AnonMount);
        var file2 = new LinuxFile(new Dentry($"socket:[{inode2.Ino}]", inode2, null, MemfdSuperBlock),
            fileFlags, AnonMount);

        var fd1 = AllocFD(file1);
        if (fd1 < 0)
        {
            file2.Close();
            return fd1;
        }

        var fd2 = AllocFD(file2);
        if (fd2 < 0)
        {
            FreeFD(fd1);
            return fd2;
        }

        var buf = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), fd1);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), fd2);
        if (!engine.CopyToUser(svPtr, buf))
        {
            FreeFD(fd1);
            FreeFD(fd2);
            return -(int)Errno.EFAULT;
        }

        return 0;
    }

    private async ValueTask<int> SysSocketCall(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5,
        uint a6)
    {
        var call = (int)a1;
        var argsPtr = a2;

        var args = new uint[6];
        var argCount = GetSocketCallArgCount(call);
        if (argCount < 0) return -(int)Errno.ENOSYS;
        if (argCount > 0)
        {
            var argsRaw = new byte[argCount * 4];
            if (!engine.CopyFromUser(argsPtr, argsRaw))
            {
                Logger.LogWarningDeferred(
                    "[Socket] socketcall failed to read args call={Call} argsPtr=0x{ArgsPtr:X8} argCount={ArgCount}",
                    $"{call}{argsPtr}{argCount}");
                return -(int)Errno.EFAULT;
            }

            for (var i = 0; i < argCount; i++)
                args[i] = BinaryPrimitives.ReadUInt32LittleEndian(argsRaw.AsSpan(i * 4, 4));
        }

        return call switch
        {
            1 /* SYS_SOCKET */ => await SysSocket(engine, args[0], args[1], args[2], 0, 0, 0),
            2 /* SYS_BIND */ => await SysBind(engine, args[0], args[1], args[2], 0, 0, 0),
            3 /* SYS_CONNECT */ => await SysConnect(engine, args[0], args[1], args[2], 0, 0, 0),
            4 /* SYS_LISTEN */ => await SysListen(engine, args[0], args[1], args[2], 0, 0, 0),
            5 /* SYS_ACCEPT */ => await SysAccept(engine, args[0], args[1], args[2], 0, 0, 0),
            6 /* SYS_GETSOCKNAME */ => await SysGetSockName(engine, args[0], args[1], args[2], 0, 0, 0),
            7 /* SYS_GETPEERNAME */ => await SysGetPeerName(engine, args[0], args[1], args[2], 0, 0, 0),
            8 /* SYS_SOCKETPAIR */ => await SysSocketPair(engine, args[0], args[1], args[2], args[3], 0, 0),
            9 /* SYS_SEND */ => await SysSend(engine, args[0], args[1], args[2], args[3], 0, 0),
            10 /* SYS_RECV */ => await SysRecv(engine, args[0], args[1], args[2], args[3], 0, 0),
            11 /* SYS_SENDTO */ => await SysSendTo(engine, args[0], args[1], args[2], args[3], args[4], args[5]),
            12 /* SYS_RECVFROM */ => await SysRecvFrom(engine, args[0], args[1], args[2], args[3], args[4], args[5]),
            13 /* SYS_SHUTDOWN */ => await SysShutdown(engine, args[0], args[1], 0, 0, 0, 0),
            14 /* SYS_SETSOCKOPT */ => await SysSetSockOpt(engine, args[0], args[1], args[2], args[3], args[4], 0),
            15 /* SYS_GETSOCKOPT */ => await SysGetSockOpt(engine, args[0], args[1], args[2], args[3], args[4], 0),
            16 /* SYS_SENDMSG */ => await SysSendMsg(engine, args[0], args[1], args[2], 0, 0, 0),
            17 /* SYS_RECVMSG */ => await SysRecvMsg(engine, args[0], args[1], args[2], 0, 0, 0),
            18 /* SYS_ACCEPT4 */ => await SysAccept4(engine, args[0], args[1], args[2], args[3], 0, 0),
            19 /* SYS_RECVMMSG */ => await SysRecvMMsg(engine, args[0], args[1], args[2], args[3], args[4], 0),
            20 /* SYS_SENDMMSG */ => await SysSendMMsg(engine, args[0], args[1], args[2], args[3], 0, 0),
            _ => -(int)Errno.ENOSYS
        };
    }


    private static (object? Endpoint, int Error) ReadAnySockaddr(Engine engine, LinuxFile file, ulong addrPtr,
        int addrLen, bool requireNonNull = false)
    {
        if (addrPtr == 0) return (null, requireNonNull ? -(int)Errno.EFAULT : 0);
        if (addrLen < 0) return (null, -(int)Errno.EINVAL);
        if (file.OpenedInode is NetlinkSocketInode)
        {
            Span<byte> address = stackalloc byte[12];
            if (addrLen < address.Length) return (null, -(int)Errno.EINVAL);
            if (!engine.CopyFromUser(addrPtr, address)) return (null, -(int)Errno.EFAULT);
            if (BinaryPrimitives.ReadUInt16LittleEndian(address) != LinuxConstants.AF_NETLINK)
                return (null, -(int)Errno.EAFNOSUPPORT);
            return (new NetlinkSocketAddress(BinaryPrimitives.ReadUInt32LittleEndian(address[4..]),
                BinaryPrimitives.ReadUInt32LittleEndian(address[8..])), 0);
        }
        if (file.TryGetSocketEndpointOps(out var ops) && ops.SocketAddressFamily == AddressFamily.Unix)
        {
            var res = ReadUnixSockaddr(engine, addrPtr, addrLen);
            return (res.Address, res.Error);
        }

        return ReadSockaddr(engine, addrPtr, addrLen);
    }

    private static int WriteAnySockaddr(Engine engine, LinuxFile file, ulong addrPtr, ulong addrLenPtr,
        SocketAddressResult res)
    {
        if (addrPtr == 0 || addrLenPtr == 0) return -(int)Errno.EFAULT;
        if (res.UnixAddressRaw != null ||
            (file.TryGetSocketEndpointOps(out var ops) &&
             ops.SocketAddressFamily == AddressFamily.Unix) ||
            file.OpenedInode is NetlinkSocketInode)
            return WriteSockaddrUnix(engine, addrPtr, addrLenPtr, res.UnixAddressRaw);
        if (res.EndPoint != null) return WriteSockaddr(engine, addrPtr, addrLenPtr, res.EndPoint);
        return 0;
    }

    private static int GetSocketCallArgCount(int call)
    {
        return call switch
        {
            1 => 3, // socket
            2 => 3, // bind
            3 => 3, // connect
            4 => 2, // listen
            5 => 3, // accept
            6 => 3, // getsockname
            7 => 3, // getpeername
            8 => 4, // socketpair
            9 => 4, // send
            10 => 4, // recv
            11 => 6, // sendto
            12 => 6, // recvfrom
            13 => 2, // shutdown
            14 => 5, // setsockopt
            15 => 5, // getsockopt
            16 => 3, // sendmsg
            17 => 3, // recvmsg
            18 => 4, // accept4
            19 => 5, // recvmmsg
            20 => 4, // sendmmsg
            _ => -1
        };
    }

    private struct MsgHdr
    {
        public ulong msg_name;
        public uint msg_namelen;
        public ulong msg_iov;
        public int msg_iovlen;
        public ulong msg_control;
        public int msg_controllen;
        public int msg_flags;
    }


    private static int MessageHeaderSize(Engine engine) => engine.IsAArch64 ? 56 : 28;

    private static (MsgHdr Value, int Error) ReadMsgHdr(Engine engine, ulong msgPtr)
    {
        var wordSize = GuestWordSize(engine);
        Span<byte> raw = stackalloc byte[MessageHeaderSize(engine)];
        if (!engine.CopyFromUser(msgPtr, raw)) return (default, -(int)Errno.EFAULT);

        var name = ReadGuestWord(raw, wordSize);
        var iov = ReadGuestWord(raw[(2 * wordSize)..], wordSize);
        var iovCount = ReadGuestWord(raw[(3 * wordSize)..], wordSize);
        var control = ReadGuestWord(raw[(4 * wordSize)..], wordSize);
        var controlLength = ReadGuestWord(raw[(5 * wordSize)..], wordSize);
        if (iovCount > 1024) return (default, -(int)Errno.EMSGSIZE);
        if (controlLength > 1 << 20) return (default, -(int)Errno.EINVAL);
        return (new MsgHdr
        {
            msg_name = name,
            msg_namelen = BinaryPrimitives.ReadUInt32LittleEndian(raw[wordSize..]),
            msg_iov = iov,
            msg_iovlen = (int)iovCount,
            msg_control = control,
            msg_controllen = (int)controlLength,
            msg_flags = BinaryPrimitives.ReadInt32LittleEndian(raw[(6 * wordSize)..])
        }, 0);
    }

    private (byte[] Buffer, int Error) ReadIovecs(Engine engine, ulong iovPtr, int iovLen)
    {
        if (iovLen == 0) return ([], 0);
        var res = ReadIovecsDef(engine, iovPtr, iovLen);
        if (res.Error < 0) return ([], res.Error);
        long totalBytes = 0;
        foreach (var iov in res.Iovecs) totalBytes += iov.Len;
        var buffer = new byte[(int)totalBytes];
        var offset = 0;
        foreach (var iov in res.Iovecs)
            if (iov.Len > 0)
            {
                if (!engine.CopyFromUser(iov.BaseAddr, buffer.AsSpan(offset, (int)iov.Len)))
                    return ([], -(int)Errno.EFAULT);
                offset += (int)iov.Len;
            }

        return (buffer, 0);
    }

    private (Iovec[] Iovecs, int Error) ReadIovecsDef(Engine engine, ulong iovPtr, int iovLen)
    {
        if (iovLen == 0) return ([], 0);
        var wordSize = GuestWordSize(engine);
        var entrySize = wordSize * 2;
        if (!engine.IsUserRange(iovPtr, (uint)(iovLen * entrySize)))
            return ([], -(int)Errno.EFAULT);

        var iovs = new Iovec[iovLen];
        Span<byte> raw = stackalloc byte[entrySize];
        long totalBytes = 0;
        for (var i = 0; i < iovLen; i++)
        {
            if (!engine.CopyFromUser(iovPtr + (uint)(i * entrySize), raw)) return ([], -(int)Errno.EFAULT);
            var address = ReadGuestWord(raw, wordSize);
            var length = ReadGuestWord(raw[wordSize..], wordSize);
            if (length > int.MaxValue || totalBytes + (long)length > int.MaxValue)
                return ([], -(int)Errno.EINVAL);
            if (!engine.IsUserRange(address, length))
                return ([], -(int)Errno.EFAULT);
            iovs[i] = new Iovec { BaseAddr = address, Len = (uint)length };
            totalBytes += (long)length;
        }

        return (iovs, 0);
    }

    private int WriteIovecs(Engine engine, ReadOnlySpan<byte> data, Iovec[] iovs)
    {
        var offset = 0;
        foreach (var iov in iovs)
            if (iov.Len > 0 && offset < data.Length)
            {
                var len = (int)Math.Min(iov.Len, (uint)(data.Length - offset));
                if (!engine.CopyToUser(iov.BaseAddr, data.Slice(offset, len))) return -(int)Errno.EFAULT;
                offset += len;
            }

        return 0;
    }

    private static int CmsgHeaderSize(Engine engine) => GuestWordSize(engine) + 8;

    private static int MinControlLength(Engine engine) => CmsgHeaderSize(engine) + sizeof(int);

    private (int Error, List<LinuxFile>? Fds) ReadCmsgFds(Engine engine, ulong controlPtr, int controlLen)
    {
        var wordSize = GuestWordSize(engine);
        var headerSize = CmsgHeaderSize(engine);
        var cmRaw = new byte[controlLen];
        if (!engine.CopyFromUser(controlPtr, cmRaw)) return (-(int)Errno.EFAULT, null);

        List<LinuxFile> sendFds = new();
        var cmsgOffset = 0;
        var totalFds = 0;
        while (cmsgOffset + headerSize <= controlLen)
        {
            var header = cmRaw.AsSpan(cmsgOffset, headerSize);
            var length = ReadGuestWord(header, wordSize);
            if (length < (uint)headerSize || length > (uint)(controlLen - cmsgOffset))
                return (-(int)Errno.EINVAL, null);
            var cmsgLen = (int)length;
            var cmsgLevel = BinaryPrimitives.ReadInt32LittleEndian(header[wordSize..]);
            var cmsgType = BinaryPrimitives.ReadInt32LittleEndian(header[(wordSize + 4)..]);

            if (cmsgLevel == LinuxConstants.SOL_SOCKET && cmsgType == LinuxConstants.SCM_RIGHTS)
            {
                var fdCount = (cmsgLen - headerSize) / 4;
                if (totalFds + fdCount > LinuxConstants.SCM_MAX_FD)
                    return (-(int)Errno.EINVAL, null);
                totalFds += fdCount;

                for (var j = 0; j < fdCount; j++)
                {
                    var cmsgFd = BinaryPrimitives.ReadInt32LittleEndian(cmRaw.AsSpan(cmsgOffset + headerSize + j * 4));
                    var file = GetFD(cmsgFd);
                    if (file == null) return (-(int)Errno.EBADF, null);
                    sendFds.Add(file);
                }
            }

            cmsgOffset += (cmsgLen + wordSize - 1) & ~(wordSize - 1);
        }

        return (0, sendFds.Count > 0 ? sendFds : null);
    }

    private int WriteCmsg(Engine engine, ulong controlPtr, int controlLen, List<LinuxFile>? fds,
        UnixCredentials? credentials, out int writtenBytes, out bool truncated, bool cloexec = false)
    {
        writtenBytes = 0;
        truncated = false;
        var wordSize = GuestWordSize(engine);
        var headerSize = wordSize + 8;
        var cmRaw = new byte[controlLen];
        var installedFds = new List<int>();

        if (fds is { Count: > 0 })
        {
            var maxFds = Math.Max(0, (controlLen - headerSize) / 4);
            var numFds = Math.Min(fds.Count, maxFds);
            var consumed = 0;
            for (var i = 0; i < numFds; i++)
            {
                var fd = AllocFD(fds[i], closeOnExec: cloexec, task: engine.Owner as FiberTask);
                consumed++; // AllocFD consumes even an EMFILE reference.
                if (fd < 0) break;
                installedFds.Add(fd);
                BinaryPrimitives.WriteInt32LittleEndian(cmRaw.AsSpan(headerSize + i * 4), fd);
            }

            for (var i = consumed; i < fds.Count; i++) fds[i].Close();
            if (installedFds.Count != 0)
                writtenBytes = WriteHeader(0, installedFds.Count * 4, LinuxConstants.SCM_RIGHTS);
            truncated = installedFds.Count < fds.Count;
        }

        if (credentials != null)
        {
            const int ucredSize = 12;
            if (writtenBytes + headerSize + ucredSize > controlLen)
            {
                truncated = true;
            }
            else
            {
                var headerOffset = writtenBytes;
                var payload = cmRaw.AsSpan(headerOffset + headerSize);
                BinaryPrimitives.WriteInt32LittleEndian(payload, credentials.Pid);
                BinaryPrimitives.WriteInt32LittleEndian(payload[4..], credentials.Uid);
                BinaryPrimitives.WriteInt32LittleEndian(payload[8..], credentials.Gid);
                writtenBytes = WriteHeader(headerOffset, ucredSize, LinuxConstants.SCM_CREDENTIALS);
            }
        }

        if (writtenBytes > 0 && !engine.CopyToUser(controlPtr, cmRaw.AsSpan(0, writtenBytes)))
        {
            foreach (var fd in installedFds) TryFreeFD(fd, engine.Owner as FiberTask);
            return -(int)Errno.EFAULT;
        }
        return 0;

        int WriteHeader(int offset, int payloadLength, int type)
        {
            var header = cmRaw.AsSpan(offset, headerSize);
            var length = headerSize + payloadLength;
            WriteGuestWord(header, wordSize, (uint)length);
            BinaryPrimitives.WriteInt32LittleEndian(header[wordSize..], LinuxConstants.SOL_SOCKET);
            BinaryPrimitives.WriteInt32LittleEndian(header[(wordSize + 4)..], type);
            return offset + Math.Min(controlLen - offset, (length + wordSize - 1) & ~(wordSize - 1));
        }
    }

    private static void WriteBackMsgFlags(Engine engine, ulong msgPtr, int msgFlags)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, msgFlags);
        engine.CopyToUser(msgPtr + (uint)(6 * GuestWordSize(engine)), buf);
    }

    private static void WriteBackMsgControllen(Engine engine, ulong msgPtr, int writtenLen)
    {
        var wordSize = GuestWordSize(engine);
        Span<byte> buf = stackalloc byte[wordSize];
        WriteGuestWord(buf, wordSize, (uint)writtenLen);
        engine.CopyToUser(msgPtr + (uint)(5 * wordSize), buf);
    }

    // --- Helpers ---


    internal static (UnixSockaddrInfo? Address, int Error) ReadUnixSockaddr(Engine engine, ulong addrPtr, int addrLen)
    {
        if (addrPtr == 0) return (null, -(int)Errno.EFAULT);
        if (addrLen < 2 || addrLen > 110) return (null, -(int)Errno.EINVAL);

        var buf = new byte[addrLen];
        if (!engine.CopyFromUser(addrPtr, buf)) return (null, -(int)Errno.EFAULT);

        var family = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(0, 2));
        if (family != LinuxConstants.AF_UNIX) return (null, -(int)Errno.EAFNOSUPPORT);

        var sunPathLen = addrLen - 2;
        if (sunPathLen <= 0)
            return (new UnixSockaddrInfo { SunPathRaw = [], IsAbstract = false }, 0);

        var raw = buf.AsSpan(2, sunPathLen).ToArray();
        if (raw[0] == 0)
        {
            var abstractBody = raw.Length > 1 ? raw.AsSpan(1).ToArray() : [];
            return (new UnixSockaddrInfo
            {
                SunPathRaw = raw,
                IsAbstract = true,
                AbstractKey = Convert.ToHexString(abstractBody)
            }, 0);
        }

        var nul = Array.IndexOf(raw, (byte)0);
        var pathLen = nul >= 0 ? nul : raw.Length;
        if (pathLen <= 0) return (null, -(int)Errno.EINVAL);

        var pathBytes = raw.AsSpan(0, pathLen).ToArray();
        var canonicalRaw = new byte[pathBytes.Length + 1];
        pathBytes.CopyTo(canonicalRaw.AsSpan(0, pathBytes.Length));
        canonicalRaw[^1] = 0;
        return (new UnixSockaddrInfo
        {
            SunPathRaw = canonicalRaw,
            IsAbstract = false,
            PathBytes = pathBytes
        }, 0);
    }

    internal static int WriteSockaddrUnix(Engine engine, ulong addrPtr, ulong addrLenPtr, byte[]? sunPathRaw)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        if (!engine.CopyFromUser(addrLenPtr, lenBuf)) return -(int)Errno.EFAULT;
        var maxLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (maxLen < 0) return -(int)Errno.EINVAL;

        var raw = sunPathRaw ?? [];
        var fullLen = 2 + raw.Length;
        var buf = new byte[Math.Max(fullLen, 2)];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), LinuxConstants.AF_UNIX);
        if (raw.Length > 0)
            raw.CopyTo(buf.AsSpan(2));

        var toCopy = Math.Min(maxLen, fullLen);
        if (toCopy > 0 && !engine.CopyToUser(addrPtr, buf.AsSpan(0, toCopy)))
            return -(int)Errno.EFAULT;

        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, fullLen);
        return engine.CopyToUser(addrLenPtr, lenBuf) ? 0 : -(int)Errno.EFAULT;
    }

    private static bool WriteInt32ToUser(Engine engine, ulong ptr, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        return engine.CopyToUser(ptr, buf);
    }

    private static void RollbackAllocatedFds(SyscallManager sm, List<int> fds)
    {
        foreach (var fd in fds)
            sm.FreeFD(fd);
        fds.Clear();
    }

    private static void ReleaseReceivedRights(List<LinuxFile>? fds)
    {
        if (fds == null || fds.Count == 0) return;
        foreach (var file in fds)
            file.Close();
    }

    private static (EndPoint? Endpoint, int Error) ReadSockaddr(Engine engine, ulong addrPtr, int addrLen)
    {
        if (addrPtr == 0) return (null, -(int)Errno.EFAULT);
        if (addrLen < 2 || addrLen > 128) return (null, -(int)Errno.EINVAL);
        var buf = new byte[addrLen];
        if (!engine.CopyFromUser(addrPtr, buf)) return (null, -(int)Errno.EFAULT);

        var family = BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(0, 2));

        if (family == 2) // AF_INET
        {
            if (addrLen < 16) return (null, -(int)Errno.EINVAL);
            var port = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(2, 2)); // Network byte order!
            var ipBuf = buf.AsSpan(4, 4).ToArray();
            var ip = new IPAddress(ipBuf);
            return (new IPEndPoint(ip, port), 0);
        }

        if (family == 10) // AF_INET6
        {
            if (addrLen < 28) return (null, -(int)Errno.EINVAL);
            var port = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(2, 2));
            // flowinfo = 4..8
            var ipBuf = buf.AsSpan(8, 16).ToArray();
            var ip = new IPAddress(ipBuf);
            // scope_id = 24..28
            return (new IPEndPoint(ip, port), 0);
        }

        return (null, -(int)Errno.EAFNOSUPPORT);
    }

    private static int WriteSockaddr(Engine engine, ulong addrPtr, ulong addrLenPtr, EndPoint? ep)
    {
        if (ep == null) return 0;

        Span<byte> lenBuf = stackalloc byte[4];
        if (!engine.CopyFromUser(addrLenPtr, lenBuf)) return -(int)Errno.EFAULT;
        var maxLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (maxLen < 0) return -(int)Errno.EINVAL;

        if (ep is IPEndPoint ipEp)
        {
            if (ipEp.AddressFamily == AddressFamily.InterNetwork)
            {
                var buf = new byte[16];
                BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(0, 2), 2); // AF_INET
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), (ushort)ipEp.Port);
                ipEp.Address.TryWriteBytes(buf.AsSpan(4, 4), out _);

                var toCopy = Math.Min(maxLen, 16);
                if (toCopy > 0 && !engine.CopyToUser(addrPtr, buf.AsSpan(0, toCopy)))
                    return -(int)Errno.EFAULT;

                BinaryPrimitives.WriteInt32LittleEndian(lenBuf, 16);
                return engine.CopyToUser(addrLenPtr, lenBuf) ? 0 : -(int)Errno.EFAULT;
            }
            else if (ipEp.AddressFamily == AddressFamily.InterNetworkV6)
            {
                var buf = new byte[28];
                BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(0, 2), 10); // AF_INET6
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), (ushort)ipEp.Port);
                ipEp.Address.TryWriteBytes(buf.AsSpan(8, 16), out _);

                var toCopy = Math.Min(maxLen, 28);
                if (toCopy > 0 && !engine.CopyToUser(addrPtr, buf.AsSpan(0, toCopy)))
                    return -(int)Errno.EFAULT;

                BinaryPrimitives.WriteInt32LittleEndian(lenBuf, 28);
                return engine.CopyToUser(addrLenPtr, lenBuf) ? 0 : -(int)Errno.EFAULT;
            }
        }

        return 0;
    }

    private static int WriteSockaddrNetlink(Engine engine, ulong addrPtr, ulong addrLenPtr,
        NetlinkSocketAddress? bound = null)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        if (!engine.CopyFromUser(addrLenPtr, lenBuf)) return -(int)Errno.EFAULT;
        var maxLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (maxLen < 0) return -(int)Errno.EINVAL;

        Span<byte> addr = stackalloc byte[12];
        addr.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(addr.Slice(0, 2), LinuxConstants.AF_NETLINK);
        if (bound != null)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(addr[4..], bound.PortId);
            BinaryPrimitives.WriteUInt32LittleEndian(addr[8..], bound.Groups);
        }
        var toCopy = Math.Min(maxLen, 12);
        if (toCopy > 0 && !engine.CopyToUser(addrPtr, addr.Slice(0, toCopy)))
            return -(int)Errno.EFAULT;

        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, 12);
        return engine.CopyToUser(addrLenPtr, lenBuf) ? 0 : -(int)Errno.EFAULT;
    }

    private static int LinuxToWindowsSocketError(SocketError err)
    {
        return err switch
        {
            SocketError.AccessDenied => (int)Errno.EACCES,
            SocketError.AddressFamilyNotSupported => (int)Errno.EAFNOSUPPORT,
            SocketError.AddressAlreadyInUse => (int)Errno.EADDRINUSE,
            SocketError.AddressNotAvailable => (int)Errno.EADDRNOTAVAIL,
            SocketError.NetworkDown => (int)Errno.ENETDOWN,
            SocketError.NetworkUnreachable => (int)Errno.ENETUNREACH,
            SocketError.NetworkReset => (int)Errno.ENETRESET,
            SocketError.ConnectionAborted => (int)Errno.ECONNABORTED,
            SocketError.ConnectionReset => (int)Errno.ECONNRESET,
            SocketError.NoBufferSpaceAvailable => (int)Errno.ENOBUFS,
            SocketError.IsConnected => (int)Errno.EISCONN,
            SocketError.NotConnected => (int)Errno.ENOTCONN,
            SocketError.TimedOut => (int)Errno.ETIMEDOUT,
            SocketError.ConnectionRefused => (int)Errno.ECONNREFUSED,
            SocketError.HostUnreachable => (int)Errno.EHOSTUNREACH,
            SocketError.WouldBlock => (int)Errno.EAGAIN,
            SocketError.InvalidArgument => (int)Errno.EINVAL,
            SocketError.MessageSize => (int)Errno.EMSGSIZE,
            SocketError.ProtocolNotSupported => (int)Errno.EPROTONOSUPPORT,
            SocketError.SocketNotSupported => (int)Errno.ESOCKTNOSUPPORT,
            _ => (int)Errno.EIO
        };
    }
#pragma warning restore CS1998
}
