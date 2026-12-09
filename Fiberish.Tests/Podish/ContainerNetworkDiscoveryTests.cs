using System.Buffers.Binary;
using System.Text;
using Fiberish.Core.Net;
using Fiberish.Native;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Microsoft.Extensions.Logging.Abstractions;
using Podish.Core.Graphics;
using Podish.Core.Networking;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class ContainerNetworkDiscoveryTests
{
    private const uint PathBuffer = 0x10000;
    private const uint DataBuffer = 0x11000;

    [Theory]
    [InlineData(NetworkMode.Host, false)]
    [InlineData(NetworkMode.Private, false)]
    [InlineData(NetworkMode.Private, true)]
    public void GuestSyscalls_EnumerateSnapshotDevices(NetworkMode mode, bool hasNamespace)
    {
        using var env = new SyscallTestEnv();
        using var ns = hasNamespace ? LoopbackNetNamespace.Create(0x0a00002a, 24) : null;
        Assert.False(env.Sm.PathWalk("/sys").IsValid);
        ContainerNetworkDiscovery.Mount(env.Sm, mode, ns);

        var names = hasNamespace ? new[] { "eth0", "lo" } : new[] { "lo" };
        Assert.Equal(names, ListDirectory(env, "/sys/class/net"));
        Assert.Equal(names, ListDirectory(env, "/sys/devices/virtual/net"));
        CheckDevice(env, "lo", "1", "00:00:00:00:00:00", "65536", "0x49", "772");
        if (hasNamespace)
            CheckDevice(env, "eth0", "2", "02:42:0a:00:00:2a", "1500", "0x41", "1");
    }

    [Fact]
    public void NetworkSysfs_IsMountedReadOnly()
    {
        using var env = new SyscallTestEnv();
        ContainerNetworkDiscovery.Mount(env.Sm, NetworkMode.Private, null);

        Assert.True(env.Sm.PathWalk("/sys/class/net").Mount!.IsReadOnly);
        Assert.True(env.Sm.PathWalk("/sys/devices/virtual/net").Mount!.IsReadOnly);
    }

    [Fact]
    public void UnprivilegedGuest_CannotModifyNetworkSysfs()
    {
        using var env = new SyscallTestEnv();
        ContainerNetworkDiscovery.Mount(env.Sm, NetworkMode.Private, null);
        DropToUnprivileged(env);

        // SysOpen consults DAC before the mount flag, so a 0444 root-owned attribute
        // rejects an unprivileged writer with EACCES; either way it must not succeed.
        env.PutString(PathBuffer, "/sys/class/net/lo/mtu");
        Assert.True(env.Invoke("SysOpen", PathBuffer, (uint)FileFlags.O_WRONLY) < 0);

        // Namespace mutations are blocked by the read-only mount itself.
        foreach (var tree in new[] { "/sys/class/net", "/sys/devices/virtual/net" })
        {
            env.PutString(PathBuffer, tree + "/new");
            Assert.Equal(-(int)Errno.EROFS, env.Invoke("SysMkdir", PathBuffer, 0x1ff));
        }

        env.PutString(PathBuffer, "/sys/class/net/lo");
        Assert.Equal(-(int)Errno.EROFS, env.Invoke("SysUnlink", PathBuffer));

        // The tree is still intact and unchanged.
        Assert.Equal(new[] { "lo" }, ListDirectory(env, "/sys/class/net"));
        Assert.Equal("65536\n", ReadFile(env, "/sys/class/net/lo/mtu"));
    }

    [Fact]
    public void Root_CannotWriteThroughReadOnlyNetworkSysfs()
    {
        using var env = new SyscallTestEnv();
        ContainerNetworkDiscovery.Mount(env.Sm, NetworkMode.Private, null);

        // Root passes DAC, so this proves the read-only bind mount is what stops writes.
        env.PutString(PathBuffer, "/sys/class/net/lo/mtu");
        Assert.Equal(-(int)Errno.EROFS, env.Invoke("SysOpen", PathBuffer, (uint)FileFlags.O_WRONLY));
        Assert.Equal("65536\n", ReadFile(env, "/sys/class/net/lo/mtu"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NetworkAndGraphicsMounts_CoexistInEitherOrder(bool graphicsFirst)
    {
        using var env = new SyscallTestEnv();
        using var ns = LoopbackNetNamespace.Create(0x0a00002a, 24);
        env.Sm.MountStandardDev();
        if (graphicsFirst) MountGraphics();
        ContainerNetworkDiscovery.Mount(env.Sm, NetworkMode.Private, ns);
        if (!graphicsFirst) MountGraphics();

        Assert.Equal(new[] { "eth0", "lo" }, ListDirectory(env, "/sys/class/net"));
        Assert.Equal(new[] { "card0", "renderD128" }, ListDirectory(env, "/sys/class/drm"));
        Assert.Equal(new[] { "event0", "event1", "input0", "input1" }, ListDirectory(env, "/sys/class/input"));
        Assert.Equal("226:0\n", ReadFile(env, "/sys/class/drm/card0/dev"));
        Assert.Equal("13:64\n", ReadFile(env, "/sys/class/input/event0/dev"));
        Assert.Equal("13:64\n", ReadFile(env, "/sys/dev/char/13:64/dev"));
        Assert.Contains("ID_INPUT_KEYBOARD=1", ReadFile(env, "/run/udev/data/c13:64"));
        Assert.Equal("2\n", ReadFile(env, "/sys/class/net/eth0/ifindex"));

        void MountGraphics() => ContainerGraphics.Mount(env.Sm, env.Scheduler,
            null, new VirtualConsoleInput(), false, true, null, null, null, NullLogger.Instance);
    }

    private static void DropToUnprivileged(SyscallTestEnv env)
    {
        env.Process.UID = env.Process.EUID = env.Process.SUID = env.Process.FSUID = 99000;
        env.Process.GID = env.Process.EGID = env.Process.SGID = env.Process.FSGID = 99000;
        Array.Clear(env.Process.CapEffective);
        Array.Clear(env.Process.CapPermitted);
        Array.Clear(env.Process.CapInheritable);
    }

    private static void CheckDevice(SyscallTestEnv env, string name, string index, string address, string mtu,
        string flags, string type)
    {
        var classPath = "/sys/class/net/" + name;
        var devicePath = "/sys/devices/virtual/net/" + name;
        Assert.Equal(devicePath, ReadLink(env, classPath));
        Assert.Equal("/sys/class/net", ReadLink(env, classPath + "/subsystem"));
        var attributes = new Dictionary<string, string>
        {
            ["ifindex"] = index + "\n",
            ["address"] = address + "\n",
            ["mtu"] = mtu + "\n",
            ["flags"] = flags + "\n",
            ["tx_queue_len"] = "1000\n",
            ["type"] = type + "\n",
            ["operstate"] = "up\n",
            ["carrier"] = "1\n",
            ["addr_len"] = "6\n",
            ["uevent"] = $"INTERFACE={name}\nIFINDEX={index}\n"
        };
        foreach (var (attribute, value) in attributes)
        {
            Assert.Equal(value, ReadFile(env, classPath + "/" + attribute));
            Assert.Equal(value, ReadFile(env, devicePath + "/" + attribute));
        }

        Assert.Equal("sysfs", env.Sm.PathWalk(devicePath).Dentry!.SuperBlock.Type!.Name);
    }

    private static string[] ListDirectory(SyscallTestEnv env, string path)
    {
        env.PutString(PathBuffer, path);
        var fd = env.Invoke("SysOpen", PathBuffer, (uint)(FileFlags.O_RDONLY | FileFlags.O_DIRECTORY));
        Assert.True(fd >= 0, $"open {path}: {fd}");
        var names = new List<string>();
        int count;
        while ((count = env.Invoke("SysGetdents64", (uint)fd, DataBuffer, 4096)) > 0)
        {
            var data = ReadBytes(env, count);
            for (var offset = 0; offset < count;)
            {
                var recordLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 16, 2));
                Assert.True(recordLength >= 20 && offset + recordLength <= count);
                var name = data.AsSpan(offset + 19, recordLength - 19);
                var entry = Encoding.UTF8.GetString(name[..name.IndexOf((byte)0)]);
                if (entry != "." && entry != "..") names.Add(entry);
                offset += recordLength;
            }
        }

        Assert.Equal(0, count);
        Assert.Equal(0, env.Invoke("SysClose", (uint)fd));
        return names.Order(StringComparer.Ordinal).ToArray();
    }

    private static string ReadFile(SyscallTestEnv env, string path)
    {
        env.PutString(PathBuffer, path);
        var fd = env.Invoke("SysOpen", PathBuffer, (uint)FileFlags.O_RDONLY);
        Assert.True(fd >= 0, $"open {path}: {fd}");
        var count = env.Sm.SysRead(env.Engine, (uint)fd, DataBuffer, 4096, 0, 0, 0).GetAwaiter().GetResult();
        Assert.True(count >= 0, $"read {path}: {count}");
        Assert.Equal(0, env.Invoke("SysClose", (uint)fd));
        return Encoding.UTF8.GetString(ReadBytes(env, count));
    }

    private static string ReadLink(SyscallTestEnv env, string path)
    {
        env.PutString(PathBuffer, path);
        var count = env.Invoke("SysReadlink", PathBuffer, DataBuffer, 4096);
        Assert.True(count >= 0, $"readlink {path}: {count}");
        return Encoding.UTF8.GetString(ReadBytes(env, count));
    }

    private static byte[] ReadBytes(SyscallTestEnv env, int count)
    {
        var data = new byte[count];
        Assert.True(env.Engine.CopyFromUser(DataBuffer, data));
        return data;
    }
}
