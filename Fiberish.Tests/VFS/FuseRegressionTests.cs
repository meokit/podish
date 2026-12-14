using System.Buffers.Binary;
using System.Reflection;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class FuseRegressionTests
{
#if FIBER_NATIVE_KERNEL
    [Fact]
    public void FchdirKeepsOriginalDescriptionWhenFdIsReusedDuringFuseRefresh()
    {
        using var env = new SyscallTestEnv();
        var (conn, devFile, _) = MountMockFuse(env);
        var fd = -1;
        LinuxFile? original = null;
        var closeDuringRefresh = false;
        (int, byte[]) Respond(FuseOp op, ulong node, byte[] body)
        {
            if (op == FuseOp.Lookup && node == 1 && body.AsSpan().StartsWith("sub\0"u8))
                return (0, MakeEntryOut(3, MakeAttr(300, 0, 0x41ED, 2)));
            if (op is FuseOp.Opendir or FuseOp.Open) return (0, MakeOpenOut(22));
            if (op == FuseOp.Getattr)
            {
                if (node == 3 && closeDuringRefresh)
                {
                    closeDuringRefresh = false;
                    env.Sm.FreeFD(fd);
                    Assert.False(original!.IsClosed);
                    devFile.Get();
                    Assert.Equal(fd, env.Sm.AllocFD(devFile));
                }
                return (0, MakeAttrOut(MakeAttr(node == 3 ? 300ul : 1ul, 0, 0x41ED, 2)));
            }
            return (-(int)Errno.ENOENT, []);
        }

        env.PutString(PathAddr, "/mnt/sub");
        fd = RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.open, PathAddr,
                (uint)(FileFlags.O_RDONLY | FileFlags.O_DIRECTORY), 0), Respond);
        Assert.True(fd >= 0);
        original = env.Sm.GetFD(fd)!;
        closeDuringRefresh = true;
        var result = RunWithFuseDaemon(env, conn, devFile,
            () => (ValueTask<int>)typeof(SyscallManager)
                .GetMethod("SysFchdir", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(env.Sm, [env.Engine, (uint)fd, 0u, 0u, 0u, 0u, 0u])!, Respond);
        Assert.Equal(0, result);
        Assert.True(original.IsClosed);
        Assert.Equal("/mnt/sub", env.Sm.GetAbsolutePath(env.Sm.CurrentWorkingDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UtimensKeepsOriginalDescriptionAcrossFuseSetattr(bool time64)
    {
        using var env = new SyscallTestEnv();
        var (conn, devFile, _) = MountMockFuse(env);
        var fd = -1;
        LinuxFile? original = null;
        var closeDuringSetattr = false;
        (int, byte[]) Respond(FuseOp op, ulong node, byte[] body)
        {
            if (op == FuseOp.Lookup && node == 1 && body.AsSpan().StartsWith("file\0"u8))
                return (0, MakeEntryOut(2, MakeAttr(200, 0, 0x81A4)));
            if (op == FuseOp.Open) return (0, MakeOpenOut(11));
            if (op == FuseOp.Getattr)
                return (0, MakeAttrOut(MakeAttr(node == 2 ? 200ul : 1ul, 0, node == 2 ? 0x81A4u : 0x41EDu)));
            if (op == FuseOp.Setattr)
            {
                Assert.True((BinaryPrimitives.ReadUInt32LittleEndian(body) & 64) != 0);
                Assert.Equal(11ul, BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(8)));
                if (closeDuringSetattr)
                {
                    closeDuringSetattr = false;
                    env.Sm.FreeFD(fd);
                    Assert.False(original!.IsClosed);
                    devFile.Get();
                    Assert.Equal(fd, env.Sm.AllocFD(devFile));
                }
                return (0, MakeAttrOut(MakeAttr(200, 0, 0x81A4)));
            }
            return (-(int)Errno.ENOENT, []);
        }
        env.PutString(PathAddr, "/mnt/file");
        fd = RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.open, PathAddr, (uint)FileFlags.O_RDONLY, 0), Respond);
        Assert.True(fd >= 0);
        original = env.Sm.GetFD(fd)!;
        closeDuringSetattr = true;
        var method = typeof(SyscallManager).GetMethod(time64 ? "SysUtimensAtTime64" : "SysUtimensAt",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        object[] args = time64
            ? [env.Engine, (uint)fd, 0ul, 0ul, 0u, 0u, 0u]
            : [env.Engine, (uint)fd, 0u, 0u, 0u, 0u, 0u];
        var result = RunWithFuseDaemon(env, conn, devFile,
            () => (ValueTask<int>)method.Invoke(env.Sm, args)!, Respond);
        Assert.Equal(0, result);
        Assert.True(original.IsClosed);
    }
#endif
    private const uint ReadBufAddr = 0x10000;
    private const uint WriteBufAddr = 0x11000;
    private const uint PathAddr = 0x12000;
    private const uint Path2Addr = 0x12800;
    private const uint StatBufAddr = 0x13000;
    private const uint TimeBufAddr = 0x13800;
    private const uint OptionsAddr = 0x14000;

    private static readonly MethodInfo DrainEventsMethod =
        typeof(KernelScheduler).GetMethod("DrainEvents", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly MethodInfo? IsFuseQueryMethod = typeof(SyscallManager).GetMethod(
        "IsFuseQuerySyscall", BindingFlags.NonPublic | BindingFlags.Static);

    private static readonly MethodInfo? DispatchFuseQueryMethod = typeof(SyscallManager).GetMethod(
        "DispatchFuseQuerySyscall", BindingFlags.NonPublic | BindingFlags.Instance);

    private static byte[] MakeAttr(ulong ino, ulong size, uint mode, uint nlink = 1, uint uid = 0, uint gid = 0, long mtimeSec = 100)
    {
        var attr = new byte[88];
        BinaryPrimitives.WriteUInt64LittleEndian(attr.AsSpan(0), ino);
        BinaryPrimitives.WriteUInt64LittleEndian(attr.AsSpan(8), size);
        BinaryPrimitives.WriteInt64LittleEndian(attr.AsSpan(24), mtimeSec);
        BinaryPrimitives.WriteInt64LittleEndian(attr.AsSpan(32), mtimeSec);
        BinaryPrimitives.WriteInt64LittleEndian(attr.AsSpan(40), mtimeSec);
        BinaryPrimitives.WriteUInt32LittleEndian(attr.AsSpan(60), mode);
        BinaryPrimitives.WriteUInt32LittleEndian(attr.AsSpan(64), nlink);
        BinaryPrimitives.WriteUInt32LittleEndian(attr.AsSpan(68), uid);
        BinaryPrimitives.WriteUInt32LittleEndian(attr.AsSpan(72), gid);
        return attr;
    }

    private static byte[] MakeEntryOut(ulong nodeId, byte[] attr)
    {
        var payload = new byte[128];
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(0), nodeId);
        attr.CopyTo(payload, 40);
        return payload;
    }

    private static byte[] MakeAttrOut(byte[] attr)
    {
        var payload = new byte[104];
        attr.CopyTo(payload, 16);
        return payload;
    }

    private static byte[] MakeInitOut()
    {
        var payload = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0), 7);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), 31);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(12), 1u << 3); // FUSE_ATOMIC_O_TRUNC
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(20), (uint)FuseConnection.MaxIo);
        return payload;
    }

    private static byte[] MakeOpenOut(ulong fh)
    {
        var payload = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(0), fh);
        return payload;
    }

    private static (FuseConnection Conn, LinuxFile DevFile, int DevFd) MountMockFuse(
        SyscallTestEnv env,
        string mountPoint = "/mnt",
        int uid = 0,
        int gid = 0,
        bool allowOther = true)
    {
        env.PutString(PathAddr, mountPoint);
        Assert.Equal(0, env.Invoke("SysMkdir", PathAddr, 0x1ED));

        var devInode = new FuseDeviceInode(env.Sb);
        var devDentry = new Dentry(FsName.FromString("fuse"), devInode, env.Sb.Root, env.Sb);
        var devFile = new LinuxFile(devDentry, FileFlags.O_RDWR, env.Sm.Root.Mount!);
        devInode.BindTaskContext(devFile, env.Task);
        var devFd = env.Sm.AllocFD(devFile);
        var conn = Assert.IsType<FuseConnection>(devFile.PrivateData);

        env.PutString(PathAddr, "mockfuse");
        env.PutString(Path2Addr, mountPoint);
        env.PutString(TimeBufAddr, "fuse");
        var opts = $"fd={devFd},user_id={uid},group_id={gid},rootmode=40755" + (allowOther ? ",allow_other" : "");
        env.PutString(OptionsAddr, opts);
        Assert.Equal(0, env.Invoke("SysMount", PathAddr, Path2Addr, TimeBufAddr, 0, OptionsAddr, 0));
        return (conn, devFile, devFd);
    }

    private static void PumpOne(
        SyscallTestEnv env,
        FuseConnection conn,
        LinuxFile devFile,
        Func<FuseOp, ulong, byte[], (int error, byte[] payload)> responder, byte[]? initPayload = null)
    {
        var readIov = new[] { new Iovec { BaseAddr = ReadBufAddr, Len = 4096 } };
        var readTask = conn.Read(env.Engine, env.Task, devFile, new ArraySegment<Iovec>(readIov));
        Assert.True(readTask.IsCompleted);
        var len = readTask.GetAwaiter().GetResult();
        Assert.True(len >= 40);

        var req = new byte[len];
        Assert.True(env.Engine.CopyFromUser(ReadBufAddr, req));
        var op = (FuseOp)BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(4));
        var unique = BinaryPrimitives.ReadUInt64LittleEndian(req.AsSpan(8));
        var nodeId = BinaryPrimitives.ReadUInt64LittleEndian(req.AsSpan(16));
        var body = req[40..];

        if (op == FuseOp.Forget) return;
        var (err, payload) = op == FuseOp.Init ? (0, initPayload ?? MakeInitOut()) : responder(op, nodeId, body);
        var replyLen = err != 0 ? 16 : 16 + payload.Length;
        var outPacket = new byte[replyLen];
        BinaryPrimitives.WriteUInt32LittleEndian(outPacket.AsSpan(0), (uint)replyLen);
        BinaryPrimitives.WriteInt32LittleEndian(outPacket.AsSpan(4), unchecked((int)err));
        BinaryPrimitives.WriteUInt64LittleEndian(outPacket.AsSpan(8), unique);
        if (err == 0 && payload.Length > 0)
            payload.CopyTo(outPacket, 16);

        Assert.True(env.Engine.CopyToUser(WriteBufAddr, outPacket));
        var writeIov = new[] { new Iovec { BaseAddr = WriteBufAddr, Len = (uint)replyLen } };
        Assert.Equal(replyLen, conn.Write(env.Engine, new ArraySegment<Iovec>(writeIov)));
    }

    private static int RunWithFuseDaemon(
        SyscallTestEnv env,
        FuseConnection conn,
        LinuxFile devFile,
        Func<ValueTask<int>> runOp,
        Func<FuseOp, ulong, byte[], (int error, byte[] payload)> responder)
    {
        var seenOps = new List<string>();
        (int, byte[]) RecordingResponder(FuseOp op, ulong nodeId, byte[] body)
        {
            var r = responder(op, nodeId, body);
            seenOps.Add($"{op}({nodeId})={r.Item1}");
            return r;
        }

        env.Scheduler.CurrentTask = env.Task;
        var task = runOp().AsTask();
        var deadline = Environment.TickCount64 + 3000;
        while (!task.IsCompleted && Environment.TickCount64 < deadline)
        {
            var progressed = false;
            while (conn.HasRequests)
            {
                PumpOne(env, conn, devFile, RecordingResponder);
                progressed = true;
            }
            while ((bool)DrainEventsMethod.Invoke(env.Scheduler, null)!)
                progressed = true;
            if (!task.IsCompleted && !progressed)
                Thread.Sleep(1);
        }
        Assert.True(task.IsCompleted,
            $"FUSE operation did not complete within 3000ms. Status={task.Status}, HasReq={conn.HasRequests}, Ops=[{string.Join(", ", seenOps)}]");
        return task.GetAwaiter().GetResult();
    }

    private static ValueTask<int> DispatchQueryAsync(SyscallTestEnv env, uint syscallNumber, params ulong[] args)
    {
        var padded = new ulong[6];
        Array.Copy(args, padded, Math.Min(args.Length, 6));
        return (ValueTask<int>)DispatchFuseQueryMethod!.Invoke(
            env.Sm, [syscallNumber, syscallNumber, env.Engine, padded, 0u, env.Task])!;
    }

    [Fact]
    public void IsFuseQuerySyscall_IncludesAddedFilesystemControlAndTimeSyscalls()
    {
        Assert.NotNull(IsFuseQueryMethod);
        uint[] expected =
        [
            X86SyscallNumbers.utimes,
            X86SyscallNumbers.chroot,
            X86SyscallNumbers.inotify_add_watch,
            X86SyscallNumbers.mount,
            X86SyscallNumbers.open_tree,
            X86SyscallNumbers.move_mount,
            X86SyscallNumbers.mount_setattr,
        ];
        foreach (var nr in expected)
            Assert.True((bool)IsFuseQueryMethod!.Invoke(null, [nr])!, $"Expected syscall {nr} in IsFuseQuerySyscall");
        Assert.False((bool)IsFuseQueryMethod!.Invoke(null, [(uint)X86SyscallNumbers.umount])!);
        Assert.False((bool)IsFuseQueryMethod!.Invoke(null, [(uint)X86SyscallNumbers.umount2])!);
    }

    [Fact]
    public void StatxEmptyPath_Fstat_AndFchdir_RefreshStaleFuseAttributes()
    {
        using var env = new SyscallTestEnv();
        var (conn, devFile, _) = MountMockFuse(env);

        ulong remoteSize = 123;
        uint dirMode = 0x41ED; // 040755
        var getattrNodes = new List<ulong>();

        (int, byte[]) Responder(FuseOp op, ulong nodeId, byte[] body) => op switch
        {
            FuseOp.Lookup when nodeId == 1 && body.AsSpan().StartsWith("file.txt\0"u8) =>
                (0, MakeEntryOut(2, MakeAttr(200, remoteSize, 0x81A4))),
            FuseOp.Lookup when nodeId == 1 && body.AsSpan().StartsWith("sub\0"u8) =>
                (0, MakeEntryOut(3, MakeAttr(300, 0, dirMode, 2))),
            FuseOp.Open => (0, MakeOpenOut(nodeId == 2 ? 11ul : 12ul)),
            FuseOp.Opendir => (0, MakeOpenOut(22)),
            FuseOp.Getattr => RecordGetattr(nodeId),
            _ => (-(int)Errno.ENOENT, [])
        };

        (int, byte[]) RecordGetattr(ulong nodeId)
        {
            getattrNodes.Add(nodeId);
            return nodeId switch
            {
                1 => (0, MakeAttrOut(MakeAttr(1, 0, 0x41ED, 2))),
                2 => (0, MakeAttrOut(MakeAttr(200, remoteSize, 0x81A4))),
                3 => (0, MakeAttrOut(MakeAttr(300, 0, dirMode, 2))),
                _ => (-(int)Errno.ENOENT, [])
            };
        }

        env.PutString(PathAddr, "/mnt/file.txt");
        var fileFd = RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.open, PathAddr, (uint)FileFlags.O_RDONLY, 0),
            Responder);
        Assert.True(fileFd >= 0);

        // Daemon updates file size externally after open.
        remoteSize = 456;
        getattrNodes.Clear();

        var fstatRc = RunWithFuseDaemon(env, conn, devFile,
            () => (ValueTask<int>)typeof(SyscallManager)
                .GetMethod("SysFstat", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(env.Sm, [env.Engine, (uint)fileFd, StatBufAddr, 0u, 0u, 0u, 0u])!,
            Responder);
        Assert.Equal(0, fstatRc);
        Assert.Contains(2ul, getattrNodes);
        var statBuf = new byte[64];
        Assert.True(env.Engine.CopyFromUser(StatBufAddr, statBuf));
        Assert.Equal(456u, BinaryPrimitives.ReadUInt32LittleEndian(statBuf.AsSpan(20)));

        // Daemon updates file size again and verify statx(fd, "", AT_EMPTY_PATH).
        remoteSize = 789;
        getattrNodes.Clear();
        env.PutString(PathAddr, "");
        var statxFdRc = RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.statx, (uint)fileFd, PathAddr, LinuxConstants.AT_EMPTY_PATH,
                LinuxConstants.STATX_BASIC_STATS, StatBufAddr),
            Responder);
        Assert.Equal(0, statxFdRc);
        Assert.Contains(2ul, getattrNodes);
        var statxBuf = new byte[256];
        Assert.True(env.Engine.CopyFromUser(StatBufAddr, statxBuf));
        Assert.Equal(789ul, BinaryPrimitives.ReadUInt64LittleEndian(statxBuf.AsSpan(0x28)));

        // chdir into /mnt and verify statx(AT_FDCWD, "", AT_EMPTY_PATH) refreshes cwd inode (NodeId 1).
        env.PutString(Path2Addr, "/mnt");
        Assert.Equal(0, RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.chdir, Path2Addr),
            Responder));
        getattrNodes.Clear();
        Assert.Equal(0, RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.statx, unchecked((uint)LinuxConstants.AT_FDCWD), 0,
                LinuxConstants.AT_EMPTY_PATH, LinuxConstants.STATX_BASIC_STATS, StatBufAddr),
            Responder));
        Assert.Contains(1ul, getattrNodes);

        // Open /mnt/sub while 0755, change permissions to 0000 as non-root user, verify SysFchdir enforces refreshed mode.
        env.PutString(PathAddr, "/mnt/sub");
        var subFd = RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.open, PathAddr,
                (uint)(FileFlags.O_RDONLY | FileFlags.O_DIRECTORY), 0),
            Responder);
        Assert.True(subFd >= 0);

        dirMode = 0x4000; // 040000 (no x bit)
        env.Process.FSUID = 1000;
        env.Process.EUID = 1000;
        getattrNodes.Clear();
        var fchdirRc = RunWithFuseDaemon(env, conn, devFile,
            () => (ValueTask<int>)typeof(SyscallManager)
                .GetMethod("SysFchdir", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(env.Sm, [env.Engine, (uint)subFd, 0u, 0u, 0u, 0u, 0u])!,
            Responder);
        Assert.Contains(3ul, getattrNodes);
        Assert.Equal(-(int)Errno.EACCES, fchdirRc);
    }

    [Theory]
    [InlineData(0u, 256, 131072)]
    [InlineData(1u << 22, 32, 131072)]
    [InlineData(1u << 22, 128, 524288)]
    [InlineData(1u << 22, 256, 1048576)]
    public void InitNegotiatesPagesWithoutExceedingDaemonLimit(uint flags, int pages, int expected)
    {
        using var env = new SyscallTestEnv();
        var (conn, devFile, _) = MountMockFuse(env);
        var payload = new byte[64];
        MakeInitOut().CopyTo(payload, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(12), flags | (1u << 5));
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(28), (ushort)pages);
        PumpOne(env, conn, devFile, (_, _, _) => (-(int)Errno.EIO, []), payload);
        Assert.Equal(expected, conn.MaxWrite);
        Assert.Equal(expected, conn.MaxRead);
    }

    [Fact]
    public void ExpiredEntryAndAttributeTtlsRefreshExternalChanges()
    {
        using var env = new SyscallTestEnv();
        var (conn, devFile, _) = MountMockFuse(env);
        ulong size = 1;
        int lookups = 0;
        (int, byte[]) Respond(FuseOp op, ulong id, byte[] body)
        {
            if (op == FuseOp.Lookup)
            {
                lookups++;
                var entry = MakeEntryOut(2, MakeAttr(2, size, 0x81a4));
                BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(32), 1);
                BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(36), 1);
                return (0, entry);
            }
            if (op == FuseOp.Getattr)
                return (0, MakeAttrOut(MakeAttr(id, id == 1 ? 0 : size, id == 1 ? 0x41edu : 0x81a4u)));
            return (-(int)Errno.ENOENT, []);
        }
        env.PutString(PathAddr, "/mnt/file");
        int Stat() => RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.statx, unchecked((uint)LinuxConstants.AT_FDCWD),
                PathAddr, 0, LinuxConstants.STATX_BASIC_STATS, StatBufAddr), Respond);
        Assert.Equal(0, Stat());
        size = 9;
        int before = lookups;
        Assert.Equal(0, Stat());
        Assert.True(lookups > before);
        var stat = new byte[256];
        Assert.True(env.Engine.CopyFromUser(StatBufAddr, stat));
        Assert.Equal(9ul, BinaryPrimitives.ReadUInt64LittleEndian(stat.AsSpan(0x28)));
    }

    [Fact]
    public void PositiveTtlCachesSameCredentialsAndLocalUnlinkInvalidatesEntry()
    {
        using var env = new SyscallTestEnv();
        var (conn, devFile, _) = MountMockFuse(env);
        var calls = new List<FuseOp>();
        bool exists = true;
        byte[] Entry()
        {
            var payload = MakeEntryOut(2, MakeAttr(2, 123, 0x81a4));
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(16), 60);
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(24), 60);
            return payload;
        }
        (int, byte[]) Respond(FuseOp op, ulong id, byte[] body)
        {
            calls.Add(op);
            if (op == FuseOp.Lookup)
                return exists ? (0, Entry()) : (-(int)Errno.ENOENT, []);
            if (op == FuseOp.Unlink)
            {
                exists = false;
                return (0, []);
            }
            if (op == FuseOp.Getattr)
            {
                var attr = MakeAttrOut(MakeAttr(id, id == 1 ? 0ul : 123ul, id == 1 ? 0x41edu : 0x81a4u));
                BinaryPrimitives.WriteUInt64LittleEndian(attr, 60);
                return (0, attr);
            }
            return (-(int)Errno.ENOENT, []);
        }

        env.PutString(PathAddr, "/mnt/file");
        int Stat() => RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.statx, unchecked((uint)LinuxConstants.AT_FDCWD),
                PathAddr, 0, LinuxConstants.STATX_BASIC_STATS, StatBufAddr), Respond);
        Assert.Equal(0, Stat());
        Assert.Contains(FuseOp.Lookup, calls);
        calls.Clear();
        Assert.Equal(0, Stat());
        Assert.DoesNotContain(FuseOp.Lookup, calls);
        Assert.DoesNotContain(FuseOp.Getattr, calls);

        env.Process.FSUID = 1000;
        Assert.Equal(0, Stat());
        Assert.Contains(FuseOp.Lookup, calls);
        env.Process.FSUID = 0;
        Assert.Equal(0, RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.unlink, PathAddr), Respond));
        calls.Clear();
        Assert.Equal(-(int)Errno.ENOENT, Stat());
        Assert.Contains(FuseOp.Lookup, calls);
    }

    [Fact]
    public void PathWalker_DotDotDotAndMountPoint_RefreshAndEnforceAllows()
    {
        using var env = new SyscallTestEnv();
        var (conn, devFile, _) = MountMockFuse(env, "/mnt", uid: 1000, gid: 1000, allowOther: false);

        ulong rootSize = 111;
        ulong subSize = 222;
        var ops = new List<(FuseOp Op, ulong Node)>();

        (int, byte[]) Responder(FuseOp op, ulong nodeId, byte[] body)
        {
            ops.Add((op, nodeId));
            return op switch
            {
                FuseOp.Lookup when nodeId == 1 && body.AsSpan().StartsWith("sub\0"u8) =>
                    (0, MakeEntryOut(2, MakeAttr(2, subSize, 0x41ED, 2, 1000, 1000))),
                FuseOp.Getattr when nodeId == 1 =>
                    (0, MakeAttrOut(MakeAttr(1, rootSize, 0x41ED, 2, 1000, 1000))),
                FuseOp.Getattr when nodeId == 2 =>
                    (0, MakeAttrOut(MakeAttr(2, subSize, 0x41ED, 2, 1000, 1000))),
                _ => (-(int)Errno.ENOENT, [])
            };
        }

        // Non-owner task with allowOther=false: stat("/mnt") must deny access immediately.
        env.Process.FSUID = 2000;
        env.Process.EUID = 2000;
        env.PutString(PathAddr, "/mnt");
        Assert.Equal(-(int)Errno.EACCES, RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.statx, unchecked((uint)LinuxConstants.AT_FDCWD), PathAddr,
                0, LinuxConstants.STATX_BASIC_STATS, StatBufAddr),
            Responder));

        // Owner UID 1000: chdir("/mnt/sub"), then stat(".") and stat("..") both refresh attrs via Getattr.
        env.Process.FSUID = 1000;
        env.Process.EUID = 1000;
        env.PutString(PathAddr, "/mnt/sub");
        Assert.Equal(0, RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.chdir, PathAddr),
            Responder));

        subSize = 333;
        ops.Clear();
        env.PutString(PathAddr, ".");
        Assert.Equal(0, RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.statx, unchecked((uint)LinuxConstants.AT_FDCWD), PathAddr,
                0, LinuxConstants.STATX_BASIC_STATS, StatBufAddr),
            Responder));
        Assert.Contains((FuseOp.Getattr, 2ul), ops);
        var statxDot = new byte[256];
        Assert.True(env.Engine.CopyFromUser(StatBufAddr, statxDot));
        Assert.Equal(333ul, BinaryPrimitives.ReadUInt64LittleEndian(statxDot.AsSpan(0x28)));

        rootSize = 444;
        ops.Clear();
        env.PutString(PathAddr, "..");
        Assert.Equal(0, RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.statx, unchecked((uint)LinuxConstants.AT_FDCWD), PathAddr,
                0, LinuxConstants.STATX_BASIC_STATS, StatBufAddr),
            Responder));
        Assert.Contains((FuseOp.Getattr, 1ul), ops);
        var statxParent = new byte[256];
        Assert.True(env.Engine.CopyFromUser(StatBufAddr, statxParent));
        Assert.Equal(444ul, BinaryPrimitives.ReadUInt64LittleEndian(statxParent.AsSpan(0x28)));
    }

    [Fact]
    public void DispatchFuseQuerySyscall_RetriesUtimesAndChrootAndSendsSetattr()
    {
        using var env = new SyscallTestEnv();
        var (conn, devFile, _) = MountMockFuse(env);

        bool sawSetattr = false;
        (int, byte[]) Responder(FuseOp op, ulong nodeId, byte[] body) => op switch
        {
            FuseOp.Lookup when nodeId == 1 && body.AsSpan().StartsWith("f\0"u8) =>
                (0, MakeEntryOut(2, MakeAttr(2, 10, 0x81A4))),
            FuseOp.Lookup when nodeId == 1 && body.AsSpan().StartsWith("jail\0"u8) =>
                (0, MakeEntryOut(3, MakeAttr(3, 0, 0x41ED, 2))),
            FuseOp.Getattr when nodeId == 1 => (0, MakeAttrOut(MakeAttr(1, 0, 0x41ED, 2))),
            FuseOp.Setattr => HandleSetattr(nodeId),
            _ => (-(int)Errno.ENOENT, [])
        };

        (int, byte[]) HandleSetattr(ulong nodeId)
        {
            sawSetattr = nodeId == 2;
            return (0, MakeAttrOut(MakeAttr(2, 10, 0x81A4, mtimeSec: 777)));
        }

        // Write two timeval structs (atime=500s, mtime=777s) for utimes("/mnt/f", times).
        Span<byte> tvs = stackalloc byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(tvs[..4], 500);
        BinaryPrimitives.WriteInt32LittleEndian(tvs[8..12], 777);
        Assert.True(env.Engine.CopyToUser(TimeBufAddr, tvs));

        env.PutString(PathAddr, "/mnt/f");
        Assert.Equal(0, RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.utimes, PathAddr, TimeBufAddr),
            Responder));
        Assert.True(sawSetattr);

        // Chroot into an uncached FUSE directory triggers FuseDeferredQuery retry through DispatchFuseQuerySyscall.
        env.PutString(Path2Addr, "/mnt/jail");
        Assert.Equal(0, RunWithFuseDaemon(env, conn, devFile,
            () => DispatchQueryAsync(env, X86SyscallNumbers.chroot, Path2Addr),
            Responder));
    }

    [Fact]
    public void InvalidateMappedAliases_IgnoresSentinelZeroAndMaxInoAcrossDistinctNodes()
    {
        using var memory = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler();
        var conn = new FuseConnection(scheduler);
        var sb = new FuseSuperBlock(new DeviceNumberManager(), memory, conn, 0, 0, 0x1ED, true);
        sb.Get();
        try
        {
            var a = sb.LoadEntry(MakeEntryOut(2, MakeAttr(0, 4096, 0x81A4)))!;
            var b = sb.LoadEntry(MakeEntryOut(3, MakeAttr(0, 4096, 0x81A4)))!;
            var c = sb.LoadEntry(MakeEntryOut(4, MakeAttr(ulong.MaxValue, 4096, 0x81A4)))!;
            var d = sb.LoadEntry(MakeEntryOut(5, MakeAttr(ulong.MaxValue, 4096, 0x81A4)))!;
            var h1 = sb.LoadEntry(MakeEntryOut(6, MakeAttr(42, 4096, 0x81A4)))!;
            var h2 = sb.LoadEntry(MakeEntryOut(7, MakeAttr(42, 4096, 0x81A4)))!;

            FuseInode[] all = [a, b, c, d, h1, h2];
            foreach (var node in all)
            {
                var method = typeof(FuseInode).GetMethod("EnsureMapping", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var mapping = Assert.IsType<AddressSpace>(method.Invoke(node, null));
                mapping.GetOrCreatePage(0, static _ => true, out _);
                Assert.NotEqual(IntPtr.Zero, mapping.PeekPage(0));
            }

            sb.InvalidateMappedAliases(a, 4096);
            Assert.Equal(IntPtr.Zero, a.Mapping!.PeekPage(0));
            Assert.NotEqual(IntPtr.Zero, b.Mapping!.PeekPage(0));
            Assert.NotEqual(IntPtr.Zero, c.Mapping!.PeekPage(0));

            sb.InvalidateMappedAliases(c, 4096);
            Assert.Equal(IntPtr.Zero, c.Mapping!.PeekPage(0));
            Assert.NotEqual(IntPtr.Zero, d.Mapping!.PeekPage(0));

            // Matching non-sentinel exported st_ino still invalidates hardlink aliases together.
            sb.InvalidateMappedAliases(h1, 4096);
            Assert.Equal(IntPtr.Zero, h1.Mapping!.PeekPage(0));
            Assert.Equal(IntPtr.Zero, h2.Mapping!.PeekPage(0));
        }
        finally { sb.Put(); }
    }
}
