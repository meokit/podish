using System.Globalization;
using System.Text;
using Fiberish.Core.Net;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Podish.Core.Networking;

/// <summary>
///     Publishes the guest's network devices as a synthetic, read-only sysfs tree.
///     Android netd (<c>netdutils::getIfaceNames()</c>, <c>XfrmController::flushInterfaces()</c>,
///     <c>EthernetTracker</c>) and Linux userspace enumerate interfaces through
///     <c>/sys/class/net</c>, so the guest needs the same hierarchy a real kernel exposes.
///     Devices always come from <see cref="NetDeviceSnapshotProvider" /> so sysfs, netlink and
///     ioctl stay consistent; this helper never invents interfaces of its own.
/// </summary>
public static class ContainerNetworkDiscovery
{
    private const string DevicesSubtree = "devices/virtual/net";
    private const string ClassSubtree = "class/net";
    private const string ClassGuestPath = "/sys/class/net";
    private const string DevicesGuestPath = "/sys/devices/virtual/net";

    /// <summary>sysfs attributes are world readable; the read-only bind mount blocks writes.</summary>
    private const int AttributeMode = 0x124; // 0444

    private const int LoopbackArpType = 772; // ARPHRD_LOOPBACK

    /// <summary>
    ///     Mounts <c>/sys/class/net</c> and <c>/sys/devices/virtual/net</c> for the devices that
    ///     <see cref="NetDeviceSnapshotProvider.Capture" /> reports for <paramref name="mode" />.
    ///     Only the two network subtrees are bind mounted, so the graphics sysfs trees
    ///     (<c>/sys/class/drm</c>, <c>/sys/class/input</c>, <c>/sys/devices/virtual/input</c>) may be
    ///     mounted either before or after this call without colliding.
    /// </summary>
    public static void Mount(SyscallManager syscalls, NetworkMode mode, LoopbackNetNamespace? privateNamespace)
    {
        ArgumentNullException.ThrowIfNull(syscalls);

        var snapshot = syscalls.NetworkMode == mode &&
                       ReferenceEquals(syscalls.TryGetPrivateNetNamespace(), privateNamespace)
            ? NetDeviceSnapshotProvider.Capture(syscalls)
            : NetDeviceSnapshotProvider.Capture(mode, privateNamespace);
        using var source = new MountFile(syscalls.CreateDetachedTmpfsMount("podish-network-sysfs"));
        var mount = source.Mount!;
        // libudev and netd verify the filesystem type of the canonical device directory.
        mount.Root.SuperBlock.Type = new FileSystemType { Name = "sysfs" };

        foreach (var device in snapshot.Devices)
            WriteDevice(syscalls, mount, device);

        foreach (var device in snapshot.Devices)
            syscalls.CreateSymlinkInDetachedMount(mount, $"{ClassSubtree}/{device.Name}",
                $"{DevicesGuestPath}/{device.Name}");

        syscalls.BindMountSubtree(mount, DevicesSubtree, DevicesGuestPath, readOnly: true);
        syscalls.BindMountSubtree(mount, ClassSubtree, ClassGuestPath, readOnly: true);
    }

    private static void WriteDevice(SyscallManager syscalls, Mount mount, NetDeviceSnapshot device)
    {
        var directory = $"{DevicesSubtree}/{device.Name}";
        var loopback = (device.Flags & LinuxConstants.IFF_LOOPBACK) != 0;
        var up = (device.Flags & LinuxConstants.IFF_UP) != 0;
        var carrier = (device.Flags & LinuxConstants.IFF_RUNNING) != 0;
        var ifIndex = device.IfIndex.ToString(CultureInfo.InvariantCulture);

        Write(syscalls, mount, directory + "/ifindex", ifIndex);
        Write(syscalls, mount, directory + "/address", FormatMacAddress(device.MacAddress));
        Write(syscalls, mount, directory + "/mtu", device.Mtu.ToString(CultureInfo.InvariantCulture));
        Write(syscalls, mount, directory + "/flags",
            "0x" + device.Flags.ToString("x", CultureInfo.InvariantCulture));
        Write(syscalls, mount, directory + "/tx_queue_len",
            device.TxQueueLen.ToString(CultureInfo.InvariantCulture));
        Write(syscalls, mount, directory + "/type",
            (loopback ? LoopbackArpType : LinuxConstants.ARPHRD_ETHER).ToString(CultureInfo.InvariantCulture));
        Write(syscalls, mount, directory + "/operstate", up ? "up" : "down");
        Write(syscalls, mount, directory + "/carrier", carrier ? "1" : "0");
        Write(syscalls, mount, directory + "/addr_len",
            device.MacAddress.Length.ToString(CultureInfo.InvariantCulture));
        Write(syscalls, mount, directory + "/uevent", $"INTERFACE={device.Name}\nIFINDEX={ifIndex}");

        syscalls.CreateSymlinkInDetachedMount(mount, directory + "/subsystem", ClassGuestPath);
    }

    private static void Write(SyscallManager syscalls, Mount mount, string relativePath, string value)
        => syscalls.WriteFileInDetachedMount(mount, relativePath, Encoding.ASCII.GetBytes(value + "\n"),
            AttributeMode);

    private static string FormatMacAddress(byte[] mac)
        => string.Join(':', mac.Select(octet => octet.ToString("x2", CultureInfo.InvariantCulture)));
}
