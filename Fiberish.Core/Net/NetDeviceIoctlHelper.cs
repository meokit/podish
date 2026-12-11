using System.Buffers.Binary;
using System.Net;
using System.Text;
using Fiberish.Native;
using Fiberish.Syscalls;

namespace Fiberish.Core.Net;

public static class NetDeviceIoctlHelper
{
    public static int Handle(SyscallManager sm, Engine engine, uint request, ulong arg)
    {
        var state = sm.GuestNetworkState;
        return request switch
        {
            LinuxConstants.SIOCGIFCONF => HandleGetIfConf(engine, arg, state),
            LinuxConstants.SIOCGIFFLAGS => HandleGetIfFlags(engine, arg, state),
            LinuxConstants.SIOCGIFADDR => HandleGetIfAddr(engine, arg, state),
            LinuxConstants.SIOCGIFNETMASK => HandleGetIfNetmask(engine, arg, state),
            LinuxConstants.SIOCGIFMTU => HandleGetIfMtu(engine, arg, state),
            LinuxConstants.SIOCGIFINDEX => HandleGetIfIndex(engine, arg, state),
            LinuxConstants.SIOCGIFTXQLEN => HandleGetIfTxQueueLen(engine, arg, state),
            LinuxConstants.SIOCGIFHWADDR => HandleGetIfHwAddr(engine, arg, state),
            LinuxConstants.SIOCSIFFLAGS => HandleSetIfFlags(engine, arg, state),
            LinuxConstants.SIOCSIFADDR => HandleSetIfAddr(engine, arg, state),
            LinuxConstants.SIOCSIFNETMASK => HandleSetIfNetmask(engine, arg, state),
            LinuxConstants.SIOCSIFMTU => HandleSetIfMtu(engine, arg, state),
            _ => -(int)Errno.ENOTTY
        };
    }

    private static int HandleGetIfConf(Engine engine, ulong arg, GuestNetworkState state)
    {
        var wordSize = engine.IsAArch64 ? 8 : 4;
        Span<byte> ifconf = stackalloc byte[wordSize * 2];
        if (!engine.CopyFromUser(arg, ifconf))
            return -(int)Errno.EFAULT;

        var maxLen = BinaryPrimitives.ReadInt32LittleEndian(ifconf[..4]);
        var ifreqPtr = engine.IsAArch64
            ? BinaryPrimitives.ReadUInt64LittleEndian(ifconf[wordSize..])
            : BinaryPrimitives.ReadUInt32LittleEndian(ifconf[wordSize..]);
        if (ifreqPtr == 0)
            return -(int)Errno.EFAULT;

        var entries = state.GetDevices().Where(d => d.Ipv4Address != null).ToList();
        var ifreqSize = IfreqSize(engine);
        var required = entries.Count * ifreqSize;
        var writable = Math.Max(0, Math.Min(maxLen, required));
        var writeCount = writable / ifreqSize;

        for (var i = 0; i < writeCount; i++)
        {
            var device = entries[i];
            var ifreq = new byte[ifreqSize];
            WriteName(ifreq, device.Name);
            WriteSockaddrIn(ifreq.AsSpan(16, 16), device.Ipv4Address!);
            if (!engine.CopyToUser(ifreqPtr + (uint)(i * ifreqSize), ifreq))
                return -(int)Errno.EFAULT;
        }

        BinaryPrimitives.WriteInt32LittleEndian(ifconf[..4], writeCount * ifreqSize);
        if (!engine.CopyToUser(arg, ifconf))
            return -(int)Errno.EFAULT;
        return 0;
    }

    private static int HandleGetIfFlags(Engine engine, ulong arg, GuestNetworkState state)
    {
        var ifreq = new byte[IfreqSize(engine)];
        if (!engine.CopyFromUser(arg, ifreq))
            return -(int)Errno.EFAULT;
        var dev = FindDevice(ifreq, state);
        if (dev == null)
            return -(int)Errno.ENODEV;

        BinaryPrimitives.WriteUInt16LittleEndian(ifreq.AsSpan(16, 2), (ushort)(dev.Flags & 0xffff));
        return engine.CopyToUser(arg, ifreq) ? 0 : -(int)Errno.EFAULT;
    }

    private static int HandleGetIfAddr(Engine engine, ulong arg, GuestNetworkState state)
    {
        var ifreq = new byte[IfreqSize(engine)];
        if (!engine.CopyFromUser(arg, ifreq))
            return -(int)Errno.EFAULT;
        var dev = FindDevice(ifreq, state);
        if (dev == null)
            return -(int)Errno.ENODEV;
        if (dev.Ipv4Address == null)
            return -(int)Errno.EADDRNOTAVAIL;

        WriteSockaddrIn(ifreq.AsSpan(16, 16), dev.Ipv4Address);
        return engine.CopyToUser(arg, ifreq) ? 0 : -(int)Errno.EFAULT;
    }

    private static int HandleGetIfNetmask(Engine engine, ulong arg, GuestNetworkState state)
    {
        var ifreq = new byte[IfreqSize(engine)];
        if (!engine.CopyFromUser(arg, ifreq))
            return -(int)Errno.EFAULT;
        var dev = FindDevice(ifreq, state);
        if (dev == null)
            return -(int)Errno.ENODEV;
        if (dev.Ipv4Address == null)
            return -(int)Errno.EADDRNOTAVAIL;

        var mask = NetDeviceSnapshotProvider.PrefixToNetmask(dev.Ipv4PrefixLength);
        WriteSockaddrIn(ifreq.AsSpan(16, 16), mask);
        return engine.CopyToUser(arg, ifreq) ? 0 : -(int)Errno.EFAULT;
    }

    private static int HandleGetIfMtu(Engine engine, ulong arg, GuestNetworkState state)
    {
        var ifreq = new byte[IfreqSize(engine)];
        if (!engine.CopyFromUser(arg, ifreq))
            return -(int)Errno.EFAULT;
        var dev = FindDevice(ifreq, state);
        if (dev == null)
            return -(int)Errno.ENODEV;

        BinaryPrimitives.WriteInt32LittleEndian(ifreq.AsSpan(16, 4), dev.Mtu);
        return engine.CopyToUser(arg, ifreq) ? 0 : -(int)Errno.EFAULT;
    }

    private static int HandleGetIfIndex(Engine engine, ulong arg, GuestNetworkState state)
    {
        var ifreq = new byte[IfreqSize(engine)];
        if (!engine.CopyFromUser(arg, ifreq))
            return -(int)Errno.EFAULT;
        var dev = FindDevice(ifreq, state);
        if (dev == null)
            return -(int)Errno.ENODEV;

        BinaryPrimitives.WriteInt32LittleEndian(ifreq.AsSpan(16, 4), dev.IfIndex);
        return engine.CopyToUser(arg, ifreq) ? 0 : -(int)Errno.EFAULT;
    }

    private static int HandleGetIfTxQueueLen(Engine engine, ulong arg, GuestNetworkState state)
    {
        var ifreq = new byte[IfreqSize(engine)];
        if (!engine.CopyFromUser(arg, ifreq))
            return -(int)Errno.EFAULT;
        var dev = FindDevice(ifreq, state);
        if (dev == null)
            return -(int)Errno.ENODEV;

        BinaryPrimitives.WriteInt32LittleEndian(ifreq.AsSpan(16, 4), dev.TxQueueLen);
        return engine.CopyToUser(arg, ifreq) ? 0 : -(int)Errno.EFAULT;
    }

    private static int HandleGetIfHwAddr(Engine engine, ulong arg, GuestNetworkState state)
    {
        var ifreq = new byte[IfreqSize(engine)];
        if (!engine.CopyFromUser(arg, ifreq))
            return -(int)Errno.EFAULT;
        var dev = state.TryGetInterface(ReadName(ifreq));
        if (dev == null)
            return -(int)Errno.ENODEV;

        // struct sockaddr: sa_family (2) + sa_data[14]; the first 6 bytes carry the MAC.
        var sockaddr = ifreq.AsSpan(16, 16);
        sockaddr.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(sockaddr[..2], dev.HardwareType);
        var mac = dev.MacAddress;
        var copyLen = Math.Min(mac.Length, 6);
        for (var i = 0; i < copyLen; i++)
            sockaddr[2 + i] = mac[i];

        return engine.CopyToUser(arg, ifreq) ? 0 : -(int)Errno.EFAULT;
    }

    private static int HandleSetIfFlags(Engine engine, ulong arg, GuestNetworkState state)
    {
        if (!HasNetAdmin(engine)) return -(int)Errno.EPERM;

        var ifreq = new byte[IfreqSize(engine)];
        if (!engine.CopyFromUser(arg, ifreq))
            return -(int)Errno.EFAULT;

        var flags = BinaryPrimitives.ReadUInt16LittleEndian(ifreq.AsSpan(16, 2));
        return state.SetInterfaceFlags(ReadName(ifreq), flags);
    }

    private static int HandleSetIfAddr(Engine engine, ulong arg, GuestNetworkState state)
    {
        if (!HasNetAdmin(engine)) return -(int)Errno.EPERM;

        var ifreq = new byte[IfreqSize(engine)];
        if (!engine.CopyFromUser(arg, ifreq))
            return -(int)Errno.EFAULT;
        if (!TryReadSockaddrIn(ifreq.AsSpan(16, 16), out var address))
            return -(int)Errno.EINVAL;

        return state.SetInterfaceAddress(ReadName(ifreq), address);
    }

    private static int HandleSetIfNetmask(Engine engine, ulong arg, GuestNetworkState state)
    {
        if (!HasNetAdmin(engine)) return -(int)Errno.EPERM;

        var ifreq = new byte[IfreqSize(engine)];
        if (!engine.CopyFromUser(arg, ifreq))
            return -(int)Errno.EFAULT;
        if (!TryReadSockaddrIn(ifreq.AsSpan(16, 16), out var netmask))
            return -(int)Errno.EINVAL;

        return state.SetInterfaceNetmask(ReadName(ifreq), netmask);
    }

    private static int HandleSetIfMtu(Engine engine, ulong arg, GuestNetworkState state)
    {
        if (!HasNetAdmin(engine)) return -(int)Errno.EPERM;

        var ifreq = new byte[IfreqSize(engine)];
        if (!engine.CopyFromUser(arg, ifreq))
            return -(int)Errno.EFAULT;

        var mtu = BinaryPrimitives.ReadInt32LittleEndian(ifreq.AsSpan(16, 4));
        return state.SetInterfaceMtu(ReadName(ifreq), mtu);
    }

    /// <summary>
    ///     Linux checks CAP_NET_ADMIN for the SIOCSIF* commands before looking the device up, so
    ///     an unprivileged caller sees EPERM even for an unknown interface name.
    /// </summary>
    private static bool HasNetAdmin(Engine engine)
    {
        var task = engine.Owner as FiberTask;
        return task != null && task.Process.HasEffectiveCapabilityOrRoot(Process.CapabilityNetAdmin);
    }

    private static int IfreqSize(Engine engine) => engine.IsAArch64 ? 40 : 32;

    private static GuestNetworkInterface? FindDevice(byte[] ifreq, GuestNetworkState state)
    {
        return state.TryGetInterface(ReadName(ifreq));
    }

    private static string ReadName(byte[] ifreq)
    {
        var n = Array.IndexOf(ifreq, (byte)0, 0, LinuxConstants.IFNAMSIZ);
        if (n < 0) n = LinuxConstants.IFNAMSIZ;
        return Encoding.ASCII.GetString(ifreq, 0, n);
    }

    private static void WriteName(byte[] buffer, string name)
    {
        var bytes = Encoding.ASCII.GetBytes(name);
        Array.Clear(buffer, 0, LinuxConstants.IFNAMSIZ);
        Array.Copy(bytes, 0, buffer, 0, Math.Min(bytes.Length, LinuxConstants.IFNAMSIZ - 1));
    }

    private static void WriteSockaddrIn(Span<byte> sockaddr, IPAddress addr)
    {
        sockaddr.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(sockaddr.Slice(0, 2), LinuxConstants.AF_INET);
        var ip = addr.GetAddressBytes();
        ip.AsSpan(0, 4).CopyTo(sockaddr.Slice(4, 4));
    }

    private static bool TryReadSockaddrIn(ReadOnlySpan<byte> sockaddr, out IPAddress address)
    {
        address = IPAddress.Any;
        if (sockaddr.Length < 8) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(sockaddr[..2]) != LinuxConstants.AF_INET) return false;
        address = new IPAddress(sockaddr.Slice(4, 4).ToArray());
        return true;
    }
}
