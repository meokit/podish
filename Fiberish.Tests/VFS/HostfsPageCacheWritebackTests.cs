using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class HostfsPageCacheWritebackTests
{
#if FIBER_NATIVE_KERNEL
    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method,
        Name = "BindOwnerThreadIfNeeded")]
    private static extern void BindOwnerThreadIfNeeded(KernelScheduler scheduler);

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method,
        Name = "DrainEvents")]
    private static extern bool DrainEvents(KernelScheduler scheduler);

    [Theory]
    [InlineData("reuse")]
    [InlineData("resize")]
    [InlineData("unmap")]
    public async Task ColdMappingReadRevalidatesAndPublishesOriginalHostWindow(string change)
    {
        if (OperatingSystem.IsWindows() || !HostMemoryMapGeometry.CreateCurrent().SupportsMappedFileBackend) return;
        var root = Directory.CreateTempSubdirectory("hostfs-cold-map-");
        try
        {
            var path = Path.Combine(root.FullName, "original");
            File.WriteAllText(path, "old");
            using var observer = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            using var env = new Fiberish.Tests.Syscalls.SyscallTestEnv();
            var sb = new HostSuperBlock(new FileSystemType { Name = "hostfs" }, root.FullName,
                HostfsMountOptions.Parse("rw"), memoryContext: env.Sb.MemoryContext);
            sb.Root = sb.GetDentry(root.FullName, FsName.Empty, null)!;
            var file = new LinuxFile(sb.Root.Inode!.Lookup("original")!, FileFlags.O_RDWR, null);
            var inode = Assert.IsType<HostInode>(file.OpenedInode);
            var fd = (uint)env.Sm.AllocFD(file);
            const uint address = 0x54000000;
            const NativeFaultAccess access = NativeFaultAccess.Read;
            Assert.Equal(address, (uint)env.Invoke("SysMmap2", address, LinuxConstants.PageSize,
                (uint)Protection.Read, (uint)(MapFlags.Shared | MapFlags.Fixed), fd));
            Assert.Equal(0, env.Invoke("SysClose", fd));
            BindOwnerThreadIfNeeded(env.Scheduler);
            Assert.True(env.Mem.TryGetFilePageRead(address, access, out var request));
            Assert.Equal(3, request.Length);
            Assert.Equal(-(int)Errno.EAGAIN,
                await env.Mem.PrepareFilePageAsync(env.Task, address, access, noWait: true));
            var data = new byte[request.Length];
            var pending = env.Mem.ReadFilePageDataAsync(env.Task, address, access, request, data);
            Assert.False(pending.IsCompleted);
            Assert.False(inode.HasResidentMappingPage(0));
            if (change == "unmap")
                env.Mem.Munmap(address, LinuxConstants.PageSize, env.Engine);
            else if (change == "resize")
            {
                Assert.Equal(0, inode.Truncate(0));
                Assert.Equal(0, inode.Truncate(3));
            }
            else
            {
                File.Delete(path);
                File.WriteAllText(path, "replacement");
            }

            Assert.True(SpinWait.SpinUntil(() =>
            {
                DrainEvents(env.Scheduler);
                return pending.IsCompleted;
            }, TimeSpan.FromSeconds(5)));
            var count = await pending;
            var decision = env.Mem.FinishFileRead(env.Task, address, access, request, VMAManager.ReadPurpose.Prepare,
                count, data);
            Assert.Equal(change == "resize" ? VMAManager.ReadDecision.Retry : VMAManager.ReadDecision.Done, decision);
            if (change == "reuse")
            {
                Assert.Equal("old"u8.ToArray(), data);
                Assert.True(inode.TryGetMappingPageRecord(0, out var record));
                Assert.Equal(FilePageBackingKind.HostMappedWindow, record.BackingKind);
                Assert.True(env.Mem.HandleFault(address, false, env.Engine));
                RandomAccess.Write(observer, "abc"u8, 0);
                Assert.True(env.Engine.CopyFromUser(address, data));
                Assert.Equal("abc"u8.ToArray(), data);
                Assert.Equal("replacement", File.ReadAllText(path));
            }
            else Assert.False(inode.HasResidentMappingPage(0));
            if (change != "unmap") env.Mem.Munmap(address, LinuxConstants.PageSize, env.Engine);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MsyncWaitsOnOriginalHostHandleWithoutLosingLaterStores(bool unmap)
    {
        if (OperatingSystem.IsWindows() || !HostMemoryMapGeometry.CreateCurrent().SupportsMappedFileBackend) return;
        var root = Directory.CreateTempSubdirectory("hostfs-msync-");
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            var path = Path.Combine(root.FullName, "original");
            File.WriteAllBytes(path, new byte[2 * LinuxConstants.PageSize]);
            using var env = new Fiberish.Tests.Syscalls.SyscallTestEnv();
            var sb = new HostSuperBlock(new FileSystemType { Name = "hostfs" }, root.FullName,
                HostfsMountOptions.Parse("rw"), memoryContext: env.Sb.MemoryContext);
            sb.Root = sb.GetDentry(root.FullName, FsName.Empty, null)!;
            var file = new LinuxFile(sb.Root.Inode!.Lookup("original")!, FileFlags.O_RDWR, null);
            var inode = Assert.IsType<HostInode>(file.OpenedInode);
            var fd = (uint)env.Sm.AllocFD(file);
            const uint address = 0x55000000;
            const uint length = 2 * LinuxConstants.PageSize;
            Assert.Equal(address, (uint)env.Invoke("SysMmap2", address, length,
                (uint)(Protection.Read | Protection.Write), (uint)(MapFlags.Shared | MapFlags.Fixed), fd));
            Assert.Equal(0, env.Invoke("SysClose", fd));
            BindOwnerThreadIfNeeded(env.Scheduler);
            foreach (uint page in new[] { address, address + LinuxConstants.PageSize })
            {
                Assert.True(env.Mem.HandleFault(page, true, env.Engine));
                Assert.True(env.Engine.CopyToUser(page, "A"u8));
            }
            env.Mem.CaptureDirtySharedPages(env.Engine);
            Assert.True(inode.Mapping!.IsDirty(0));
            Assert.True(inode.Mapping.IsDirty(1));
            HostInode.FlushToDiskOverrideForTests = handle =>
            {
                if (!HostInodeIdentityResolver.TryResolveOpenHandle(handle, out var id) || id != inode.Identity)
                    return 0;
                started.Set();
                if (Environment.CurrentManagedThreadId == env.Scheduler.OwnerThreadId ||
                    !release.Wait(TimeSpan.FromSeconds(8))) return -(int)Errno.EIO;
                Span<byte> data = stackalloc byte[1];
                if (RandomAccess.Read(handle, data, 0) != 1 || data[0] != (byte)'B') return -(int)Errno.EIO;
                RandomAccess.FlushToDisk(handle);
                return 0;
            };
            const uint msSync = 4;
            var pending = ProcessAddressSpaceSync.SyncSharedRangeAsync(env.Mem, env.Engine,
                address, address + LinuxConstants.PageSize, msSync);
            Assert.False(pending.IsCompleted);
            Assert.True(started.Wait(TimeSpan.FromSeconds(3)));
            Assert.False(inode.Mapping.IsDirty(0));
            Assert.True(inode.Mapping.IsDirty(1));
            Assert.True(env.Engine.CopyToUser(address, "B"u8));
            env.Mem.CaptureDirtySharedPages(env.Engine);
            Assert.True(inode.Mapping.IsDirty(0));
            if (unmap)
            {
                env.Mem.Munmap(address, length, env.Engine);
                File.Delete(path);
                File.WriteAllText(path, "replacement");
            }
            release.Set();
            Assert.True(SpinWait.SpinUntil(() =>
            {
                DrainEvents(env.Scheduler);
                return pending.IsCompleted;
            }, TimeSpan.FromSeconds(5)));
            Assert.Equal(0, await pending);
            if (unmap) Assert.Equal("replacement", File.ReadAllText(path));
            else
            {
                Assert.True(inode.Mapping.IsDirty(0));
                Assert.True(inode.Mapping.IsDirty(1));
                env.Mem.Munmap(address, length, env.Engine);
            }
        }
        finally
        {
            release.Set();
            HostInode.FlushToDiskOverrideForTests = null;
            root.Delete(true);
        }
    }

    [Fact]
    public void UnlinkedFileMappingUsesRetainedOpenDescription()
    {
        if (OperatingSystem.IsWindows() || !HostMemoryMapGeometry.CreateCurrent().SupportsMappedFileBackend)
            return;
        var root = Path.Combine(Path.GetTempPath(), "hostfs-unlinked-map-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var original = Path.Combine(root, "original");
        File.WriteAllBytes(original, Enumerable.Repeat((byte)'a', LinuxConstants.PageSize).ToArray());
        try
        {
            using var observer = File.OpenHandle(original, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var type = new FileSystemType { Name = "hostfs" };
            var sb = new HostSuperBlock(type, root, HostfsMountOptions.Parse("rw"), memoryContext: _runtime.MemoryContext);
            sb.Root = sb.GetDentry(root, FsName.Empty, null)!;
            var parent = sb.Root.Inode!;
            var dentry = parent.Lookup("original")!;
            var inode = Assert.IsType<HostInode>(dentry.Inode);
            var file = new LinuxFile(dentry, FileFlags.O_RDWR, null);
            // Open status may still carry creation flags; mapping must duplicate,
            // never retry a create-exclusive open on the pathname.
            file.Flags |= FileFlags.O_CREAT | FileFlags.O_EXCL;
            Assert.Equal(0, parent.Rename("original", parent, "renamed"));
            Assert.Equal(0, parent.Unlink("renamed"));
            var hold = new LinuxFile(file.LivePath, file.Flags, LinuxFile.ReferenceKind.MmapHold,
                inode, mmapSource: file);
            file.Close();
            Assert.True(file.IsClosed);
            try
            {
                Span<byte> buffered = stackalloc byte[1];
                Assert.Equal(1, inode.BackendRead(hold, buffered, 1));
                Assert.Equal((byte)'a', buffered[0]);
                Assert.Equal(1, inode.BackendWrite(hold, "b"u8, 1));
                Assert.True(inode.TryAcquireMappedPageHandle(hold, 0, 0, true, out var page));
                try
                {
                    Assert.Equal((byte)'a', Marshal.ReadByte(page.Pointer));
                    Marshal.WriteByte(page.Pointer, (byte)'z');
                    Assert.True(inode.TryFlushMappedPage(hold, 0));
                    Span<byte> content = stackalloc byte[1];
                    Assert.Equal(1, RandomAccess.Read(observer, content, 0));
                    Assert.Equal((byte)'z', content[0]);
                }
                finally { BackingPageHandle.Release(ref page); }
            }
            finally { hold.Close(); }
            Assert.True(file.IsClosed);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void QueuedHandle_RetainsOriginalObjectAcrossLastCloseAndNameReuse()
    {
        if (OperatingSystem.IsWindows()) return; // Windows opens identity-checked transient handles.
        var root = Directory.CreateTempSubdirectory("hostfs-queued-handle-");
        try
        {
            var path = Path.Combine(root.FullName, "original");
            File.WriteAllText(path, "old");
            var sb = new HostSuperBlock(new FileSystemType { Name = "hostfs" }, root.FullName,
                HostfsMountOptions.Parse("rw"), memoryContext: _runtime.MemoryContext);
            sb.Root = sb.GetDentry(root.FullName, FsName.Empty, null)!;
            var entry = sb.Root.Inode!.Lookup("original")!;
            var inode = Assert.IsType<HostInode>(entry.Inode);
            var file = new LinuxFile(entry, FileFlags.O_RDWR, null);
            HostInode.HostHandleLease lease;
            using (file)
                lease = Assert.IsType<HostInode.HostHandleLease>(inode.HoldOpenHandle(file, writable: true));
            var handle = lease.Handle;
            using (lease)
            {
                Assert.True(file.IsClosed);
                File.Delete(path);
                File.WriteAllText(path, "new");
                Span<byte> bytes = stackalloc byte[3];
                Assert.Equal(3, RandomAccess.Read(handle, bytes, 0));
                Assert.True(bytes.SequenceEqual("old"u8));
                RandomAccess.FlushToDisk(handle);
            }
            Assert.True(handle.IsClosed);
        }
        finally { root.Delete(true); }
    }

    [Fact(Timeout = 10000)]
    public async Task QueuedFlush_IndependentFileCanFinishOnReusedDescriptorBeforeOriginalFlush()
    {
        var root = Directory.CreateTempSubdirectory("hostfs-queued-flush-");
        File.WriteAllText(Path.Combine(root.FullName, "first"), "old");
        File.WriteAllText(Path.Combine(root.FullName, "second"), "new");
        using var engine = _runtime.CreateEngine();
        using var peer = _runtime.CreateEngine();
        var mm = _runtime.CreateAddressSpace();
        var sm = new SyscallManager(engine, mm, 0);
        sm.MountRootHostfs(root.FullName);
        using var scheduler = new KernelScheduler();
        var process = new Process(5040, mm, sm);
        scheduler.RegisterProcess(process);
        FiberTask Register(int tid, Engine cpu)
        {
            var task = new FiberTask(tid, process, cpu, scheduler);
            scheduler.RegisterTask(task);
            task.Status = FiberTaskStatus.Waiting;
            task.ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
            cpu.Owner = task;
            return task;
        }
        var firstTask = Register(5040, engine);
        var secondTask = Register(5041, peer);
        var first = new LinuxFile(sm.PathWalkWithFlags("/first", LookupFlags.FollowSymlink), FileFlags.O_RDWR);
        var second = new LinuxFile(sm.PathWalkWithFlags("/second", LookupFlags.FollowSymlink), FileFlags.O_RDWR);
        var fd = sm.AllocFD(first, task: firstTask);
        Assert.True(fd >= 0);
        var original = Assert.IsType<HostInode>(first.OpenedInode).Identity;
        var replacement = Assert.IsType<HostInode>(second.OpenedInode).Identity;

        using var blocked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var firstResult = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResult = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstWorker = 0;
        var secondWorker = 0;
        HostInode.FlushToDiskOverrideForTests = handle =>
        {
            if (!HostInodeIdentityResolver.TryResolveOpenHandle(handle, out var id))
                return -(int)Errno.EIO;
            if (id == original)
            {
                firstWorker = Environment.CurrentManagedThreadId;
                blocked.Set();
                if (!release.Wait(8000)) return -(int)Errno.EIO;
                Span<byte> bytes = stackalloc byte[3];
                if (RandomAccess.Read(handle, bytes, 0) != 3 || !bytes.SequenceEqual("old"u8))
                    return -(int)Errno.EIO;
            }
            else if (id == replacement)
                secondWorker = Environment.CurrentManagedThreadId;
            RandomAccess.FlushToDisk(handle);
            return 0;
        };

        var runner = Task.Run(() => scheduler.Run());
        try
        {
            Assert.True(WaitForSchedulerReady(scheduler, firstTask, TimeSpan.FromSeconds(2)));
            scheduler.ScheduleFromAnyThread(() => StartScheduledAction(
                () => CallSys(sm, engine, "SysFsync", (uint)fd), firstResult), firstTask);
            Assert.True(blocked.Wait(2000));
            scheduler.ScheduleFromAnyThread(() => StartScheduledAction(async () =>
            {
                Assert.True(sm.TryFreeFD(fd, firstTask));
                Assert.Equal(fd, sm.AllocFD(second, fd, task: secondTask));
                var bytes = new byte[8];
                var read = second.OpenedInode!.ReadToHostAsync(secondTask, second, bytes, 0);
                Assert.False(read.IsCompleted);
                Assert.Equal(3, await read);
                Assert.True(bytes.AsSpan(0, 3).SequenceEqual("new"u8));
                return await CallSys(sm, peer, "SysFsync", (uint)fd);
            }, secondResult), secondTask);
            Assert.Equal(0, await secondResult.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(firstResult.Task.IsCompleted);
            Assert.NotEqual(0, secondWorker);
            Assert.NotEqual(firstWorker, secondWorker);
            Assert.NotEqual(scheduler.OwnerThreadId, secondWorker);
            release.Set();
            Assert.Equal(0, await firstResult.Task);
        }
        finally
        {
            release.Set();
            HostInode.FlushToDiskOverrideForTests = null;
            await StopSchedulerAsync(scheduler, firstTask, runner);
            sm.TryFreeFD(fd, firstTask);
            sm.TryFreeFD(fd, secondTask);
            if (!second.IsClosed) second.Close();
            root.Delete(true);
        }
    }
#endif

    private readonly TestRuntimeFactory _runtime = new();
    private static readonly HostMemoryMapGeometry BufferedOnlyGeometry =
        new(LinuxConstants.PageSize, LinuxConstants.PageSize, LinuxConstants.PageSize, false, false);
    private static readonly bool AsyncFsyncDebugEnabled =
        Environment.GetEnvironmentVariable("FIBERISH_DEBUG_BLOCKING_HOST_OP") == "1";

    [Fact]
    public async Task MacHostfs_UnmappedVectorWrite_StopsAtGuestFaultAndSharedMapSeesData()
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(11))
            return;

        var root = Path.Combine(Path.GetTempPath(), "hostfs-unmapped-write-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "initial:");

        try
        {
            using var engine = _runtime.CreateEngine();
            var mm = _runtime.CreateAddressSpace();
            engine.PageFaultResolver = (address, isWrite) => mm.HandleFault(address, isWrite, engine);
            var file = OpenHostFile(root, "data.bin", _runtime.MemoryContext);
            try
            {
                var inode = Assert.IsType<HostInode>(file.OpenedInode);
                file.Position = 8;
                const uint guestBuffer = 0x41000000;
                const uint pageSize = LinuxConstants.PageSize;
                mm.Mmap(guestBuffer, pageSize, Protection.Read | Protection.Write,
                    MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "test buffer", engine);
                Assert.True(engine.CopyToUser(guestBuffer, "AB"u8));
                Assert.True(engine.CopyToUser(guestBuffer + pageSize - 2, "CD"u8));
                Assert.Null(inode.Mapping);
                Assert.Equal(4, await inode.WriteV(engine, file, null, new Iovec[]
                {
                    new() { BaseAddr = guestBuffer, Len = 2 },
                    new() { BaseAddr = guestBuffer + pageSize - 2, Len = 4 }
                }, -1, 0));
                Assert.Null(inode.Mapping);
                Assert.Equal(12, file.Position);
                Assert.Equal(12UL, inode.Size);
                Assert.Equal("initial:ABCD", ReadAllTextWithUnixCompatibleSharing(hostFile));
                Assert.Equal(-(int)Errno.EFAULT, await inode.WriteV(engine, file, null,
                    new Iovec[] { new() { BaseAddr = guestBuffer + pageSize, Len = 1 } }, -1, 0));
                Assert.Equal(12, file.Position);

                const uint mapAddr = 0x42000000;
                mm.Mmap(mapAddr, pageSize, Protection.Read | Protection.Write,
                    MapFlags.Shared | MapFlags.Fixed, file, 0, "shared file", engine);
                Assert.True(mm.HandleFault(mapAddr, false, engine));
                Assert.NotNull(inode.Mapping);
                Assert.Equal(2, await inode.WriteV(engine, file, null,
                    new Iovec[] { new() { BaseAddr = guestBuffer, Len = 2 } }, -1, 0));

                var mapped = new byte[14];
                Assert.True(engine.CopyFromUser(mapAddr, mapped));
                Assert.Equal("initial:ABCDAB", Encoding.ASCII.GetString(mapped));
                mm.Munmap(mapAddr, pageSize, engine);
            }
            finally
            {
                file.Close();
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void MapShared_SyncVma_WritesBackPageCacheToHostFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-writeback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "hello");

        try
        {
            using var engine = _runtime.CreateEngine();
            var mm = _runtime.CreateAddressSpace();
            var file = OpenHostFile(root, "data.bin");

            const uint mapAddr = 0x41000000;
            mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "MAP_SHARED", engine);
            Assert.True(mm.HandleFault(mapAddr, false, engine));

            Assert.True(engine.CopyToUser(mapAddr + 1, "ABC"u8.ToArray()));

            var vma = mm.FindVmArea(mapAddr);
            Assert.NotNull(vma);
            VMAManager.SyncVmArea(vma!, engine, mapAddr, mapAddr + LinuxConstants.PageSize);

        Assert.Equal("hABCo", ReadAllTextWithUnixCompatibleSharing(hostFile));
            file.Dentry.Inode!.Release(file);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void MapShared_Munmap_WritebackOnlyFlushesHostMappedWindowBeforeUnmap()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-munmap-writeback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "world");

        try
        {
            using var engine = _runtime.CreateEngine();
            var mm = _runtime.CreateAddressSpace();
            var file = OpenHostFile(root, "data.bin");

            const uint mapAddr = 0x42000000;
            mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "MAP_SHARED", engine);
            Assert.True(mm.HandleFault(mapAddr, true, engine));

            Assert.True(engine.CopyToUser(mapAddr + 2, "XY"u8.ToArray()));

            mm.Munmap(mapAddr, LinuxConstants.PageSize, engine);

        Assert.Equal("woXYd", ReadAllTextWithUnixCompatibleSharing(hostFile));
            file.Dentry.Inode!.Release(file);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void MapShared_Munmap_WritebackOnlyFlushesAllocatedPageCacheBeforeUnmap()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-munmap-buffered-writeback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "world");

        try
        {
            var runtime = new TestRuntimeFactory(BufferedOnlyGeometry);
            using var engine = runtime.CreateEngine();
            var mm = runtime.CreateAddressSpace();
            var file = OpenHostFile(root, "data.bin", runtime.MemoryContext);

            const uint mapAddr = 0x42100000;
            mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "MAP_SHARED", engine);
            Assert.True(mm.HandleFault(mapAddr, true, engine));

            Assert.True(engine.CopyToUser(mapAddr + 2, "XY"u8.ToArray()));
        Assert.Equal("world", ReadAllTextWithUnixCompatibleSharing(hostFile));

            mm.Munmap(mapAddr, LinuxConstants.PageSize, engine);

        Assert.Equal("woXYd", ReadAllTextWithUnixCompatibleSharing(hostFile));
            file.Dentry.Inode!.Release(file);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Close_MustNotFlushDirtyHostMappedPages()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-close-no-flush-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "world");

        try
        {
            using var engine = _runtime.CreateEngine();
            var mm = _runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);

            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            var fd = sm.AllocFD(file);
            var inode = Assert.IsType<HostInode>(loc.Dentry.Inode);

            const uint bufAddr = 0x42200000;
            MapUserPage(mm, engine, bufAddr);
            Assert.True(engine.CopyToUser(bufAddr, "XY"u8.ToArray()));

            var writeRc = await CallSys(sm, engine, "SysWrite", (uint)fd, bufAddr, 2);
            Assert.Equal(2, writeRc);
            Assert.NotNull(inode.Mapping);
            Assert.True(inode.Mapping!.IsDirty(0));

            using var flushCalled = new ManualResetEventSlim(false);
            WindowedMappedFilePageBackend.FlushOverrideForTests = (_, _) =>
            {
                flushCalled.Set();
                return true;
            };

            try
            {
                var closeRc = await CallSys(sm, engine, "SysClose", (uint)fd);
                Assert.Equal(0, closeRc);
                Assert.False(flushCalled.IsSet);
            }
            finally
            {
                WindowedMappedFilePageBackend.FlushOverrideForTests = null;
            }
        }
        finally
        {
            WindowedMappedFilePageBackend.FlushOverrideForTests = null;
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task MapShared_Fsync_WritesBackMappedDirtyPages()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-fsync-writeback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "abcde");

        try
        {
            using var engine = _runtime.CreateEngine();
            var mm = _runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            var fd = sm.AllocFD(file);

            const uint mapAddr = 0x43000000;
            mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "MAP_SHARED", engine);
            Assert.True(mm.HandleFault(mapAddr, true, engine));
            Assert.True(engine.CopyToUser(mapAddr + 1, "ZZ"u8.ToArray()));

            var rc = await CallSys(sm, engine, "SysFsync", (uint)fd);
            Assert.Equal(0, rc);
        Assert.Equal("aZZde", ReadAllTextWithUnixCompatibleSharing(hostFile));
            sm.FreeFD(fd);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task MapShared_Fsync_WritesBackDirtyPagesFromPeerThreadEngine()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-fsync-peer-thread-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "abcde");

        try
        {
            using var engine = _runtime.CreateEngine();
            var mm = _runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);

            var scheduler = new KernelScheduler();

            var process = new Process(5001, mm, sm);
            scheduler.RegisterProcess(process);
            var task = new FiberTask(5001, process, engine, scheduler);
            engine.Owner = task;

            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            var fd = sm.AllocFD(file);

            const uint mapAddr = 0x43100000;
            mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "MAP_SHARED", engine);
            Assert.True(mm.HandleFault(mapAddr, true, engine));

            var peer = await task.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD), 0, 0, 0, 0);
            Assert.True(peer.CPU.CopyToUser(mapAddr + 1, "ZZ"u8.ToArray()));

            var rc = await CallSys(sm, engine, "SysFsync", (uint)fd);
            Assert.Equal(0, rc);
        Assert.Equal("aZZde", ReadAllTextWithUnixCompatibleSharing(hostFile));

            sm.FreeFD(fd);
            GC.KeepAlive(peer);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task MapShared_Munmap_WritebackOnlyFlushesDirtyHostMappedPagesFromPeerThreadEngine()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-munmap-peer-thread-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "abcde");

        try
        {
            using var engine = _runtime.CreateEngine();
            var mm = _runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);

            var scheduler = new KernelScheduler();

            var process = new Process(5002, mm, sm);
            scheduler.RegisterProcess(process);
            var task = new FiberTask(5002, process, engine, scheduler);
            engine.Owner = task;

            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);

            const uint mapAddr = 0x43200000;
            mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "MAP_SHARED", engine);
            Assert.True(mm.HandleFault(mapAddr, true, engine));

            var peer = await task.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD), 0, 0, 0, 0);
            Assert.True(peer.CPU.CopyToUser(mapAddr + 1, "ZZ"u8.ToArray()));

            ProcessAddressSpaceSync.Munmap(mm, engine, mapAddr, LinuxConstants.PageSize, process);
        Assert.Equal("aZZde", ReadAllTextWithUnixCompatibleSharing(hostFile));

            GC.KeepAlive(peer);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task MapShared_Fsync_AfterPeerThreadExit_StillWritesBackDirtyPages()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-fsync-peer-exit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "abcde");

        try
        {
            using var engine = _runtime.CreateEngine();
            var mm = _runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);

            var scheduler = new KernelScheduler();

            var process = new Process(5003, mm, sm);
            scheduler.RegisterProcess(process);
            var task = new FiberTask(5003, process, engine, scheduler);
            engine.Owner = task;

            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            var fd = sm.AllocFD(file);

            const uint mapAddr = 0x43300000;
            mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "MAP_SHARED", engine);
            Assert.True(mm.HandleFault(mapAddr, true, engine));

            var peer = await task.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD), 0, 0, 0, 0);
            Assert.True(peer.CPU.CopyToUser(mapAddr + 1, "ZZ"u8.ToArray()));

            _ = scheduler.DetachTask(peer);

            var rc = await CallSys(sm, engine, "SysFsync", (uint)fd);
            Assert.Equal(0, rc);
        Assert.Equal("aZZde", ReadAllTextWithUnixCompatibleSharing(hostFile));

            sm.FreeFD(fd);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact(Timeout = 5000)]
    public async Task Fsync_AsyncDurableFlush_MustNotBlockUnrelatedSchedulerWork()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-fsync-async-yield-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "abcde");

        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        var sm = new SyscallManager(engine, mm, 0);
        sm.MountRootHostfs(root);
        var scheduler = new KernelScheduler();
        var process = new Process(5010, mm, sm);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(5010, process, engine, scheduler);
        scheduler.RegisterTask(task);
        task.Status = FiberTaskStatus.Waiting;
        task.ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
        engine.Owner = task;

        var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
        Assert.True(loc.IsValid);
        var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
        loc.Dentry!.Inode!.Open(file);
        var fd = sm.AllocFD(file);

        using var flushStarted = new ManualResetEventSlim(false);
        using var flushRelease = new ManualResetEventSlim(false);
        var fsyncTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherWorkTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        HostInode.FlushToDiskOverrideForTests = _ =>
        {
            TraceAsyncFsyncTest("flush override entered");
            flushStarted.Set();
            flushRelease.Wait();
            TraceAsyncFsyncTest("flush override released");
            return 0;
        };

        TraceAsyncFsyncTest("starting scheduler thread");
        var schedulerThread = Task.Run(() => scheduler.Run());
        try
        {
            TraceAsyncFsyncTest("waiting for scheduler ready");
            Assert.True(WaitForSchedulerReady(scheduler, task, TimeSpan.FromSeconds(1)));

            TraceAsyncFsyncTest("queueing fsync action");
            scheduler.ScheduleFromAnyThread(() =>
                StartScheduledAction(() => CallSys(sm, engine, "SysFsync", (uint)fd), fsyncTcs), task);

            Assert.True(flushStarted.Wait(1000), "FlushToDisk worker did not start in time.");
            TraceAsyncFsyncTest("flush worker started; scheduling unrelated work");

            scheduler.ScheduleFromAnyThread(() => otherWorkTcs.TrySetResult(), task);
            Assert.True(await Task.WhenAny(otherWorkTcs.Task, Task.Delay(1000)) == otherWorkTcs.Task,
                "Scheduler did not process unrelated work while fsync flush was blocked.");

            TraceAsyncFsyncTest("releasing flush worker");
            flushRelease.Set();
            Assert.Equal(0, await fsyncTcs.Task);
            TraceAsyncFsyncTest("fsync action completed");
        Assert.Equal("abcde", ReadAllTextWithUnixCompatibleSharing(hostFile));

            scheduler.ScheduleFromAnyThread(() =>
            {
                sm.FreeFD(fd);
                closeTcs.TrySetResult();
            }, task);
            await closeTcs.Task;
        }
        finally
        {
            HostInode.FlushToDiskOverrideForTests = null;
            flushRelease.Set();
            await StopSchedulerAsync(scheduler, task, schedulerThread);
            Directory.Delete(root, true);
        }
    }

    [Fact(Timeout = 5000)]
    public async Task Fsync_AsyncDurableFlush_MustKeepHandleAliveWhenFdClosesMidFlush()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-fsync-async-handle-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "abcde");

        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        var sm = new SyscallManager(engine, mm, 0);
        sm.MountRootHostfs(root);
        var scheduler = new KernelScheduler();
        var process = new Process(5020, mm, sm);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(5020, process, engine, scheduler);
        scheduler.RegisterTask(task);
        task.Status = FiberTaskStatus.Waiting;
        task.ExecutionMode = TaskExecutionMode.WaitingAsyncSyscall;
        engine.Owner = task;

        var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
        Assert.True(loc.IsValid);
        var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
        loc.Dentry!.Inode!.Open(file);
        var fd = sm.AllocFD(file);

        using var flushStarted = new ManualResetEventSlim(false);
        using var flushRelease = new ManualResetEventSlim(false);
        var fsyncTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        HostInode.FlushToDiskOverrideForTests = _ =>
        {
            TraceAsyncFsyncTest("flush override entered");
            flushStarted.Set();
            flushRelease.Wait();
            TraceAsyncFsyncTest("flush override released");
            return 0;
        };

        TraceAsyncFsyncTest("starting scheduler thread");
        var schedulerThread = Task.Run(() => scheduler.Run());
        try
        {
            TraceAsyncFsyncTest("waiting for scheduler ready");
            Assert.True(WaitForSchedulerReady(scheduler, task, TimeSpan.FromSeconds(1)));

            TraceAsyncFsyncTest("queueing fsync action");
            scheduler.ScheduleFromAnyThread(() =>
                StartScheduledAction(() => CallSys(sm, engine, "SysFsync", (uint)fd), fsyncTcs), task);

            Assert.True(flushStarted.Wait(1000), "FlushToDisk worker did not start in time.");
            TraceAsyncFsyncTest("flush worker started; closing fd");

            scheduler.ScheduleFromAnyThread(() =>
            {
                sm.FreeFD(fd);
                closeTcs.TrySetResult();
            }, task);
            await closeTcs.Task;

            TraceAsyncFsyncTest("releasing flush worker");
            flushRelease.Set();
            Assert.Equal(0, await fsyncTcs.Task);
            TraceAsyncFsyncTest("fsync action completed");
        Assert.Equal("abcde", ReadAllTextWithUnixCompatibleSharing(hostFile));
        }
        finally
        {
            HostInode.FlushToDiskOverrideForTests = null;
            flushRelease.Set();
            await StopSchedulerAsync(scheduler, task, schedulerThread);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Sync_WritesBackMappedDirtyPagesAcrossFds()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-sync-writeback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "12345");

        try
        {
            using var engine = _runtime.CreateEngine();
            var mm = _runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            _ = sm.AllocFD(file);

            const uint mapAddr = 0x44000000;
            mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file, 0, "MAP_SHARED", engine);
            Assert.True(mm.HandleFault(mapAddr, true, engine));
            Assert.True(engine.CopyToUser(mapAddr + 2, "QQ"u8.ToArray()));

            var rc = await CallSys(sm, engine, "SysSync");
            Assert.Equal(0, rc);
        Assert.Equal("12QQ5", ReadAllTextWithUnixCompatibleSharing(hostFile));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Sync_WritesBackMappedDirtyPagesFromOtherProcessInSameContainer()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-sync-container-wide-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "ABCDE");

        try
        {
            var runtime1 = new TestRuntimeFactory(BufferedOnlyGeometry);
            var runtime2 = new TestRuntimeFactory(BufferedOnlyGeometry);
            using var engine1 = runtime1.CreateEngine();
            using var engine2 = runtime2.CreateEngine();
            var mm1 = runtime1.CreateAddressSpace();
            var mm2 = runtime2.CreateAddressSpace();
            var sm1 = new SyscallManager(engine1, mm1, 0);
            var sm2 = new SyscallManager(engine2, mm2, 0);
            sm1.MountRootHostfs(root);
            sm2.MountRootHostfs(root);

            var scheduler = new KernelScheduler();
            var task1 = AttachTaskToScheduler(scheduler, 1001, mm1, engine1, sm1);
            var task2 = AttachTaskToScheduler(scheduler, 1002, mm2, engine2, sm2);

            var loc2 = sm2.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc2.IsValid);
            var file2 = new LinuxFile(loc2.Dentry!, FileFlags.O_RDWR, loc2.Mount!);
            loc2.Dentry!.Inode!.Open(file2);
            _ = sm2.AllocFD(file2);

            const uint mapAddr = 0x45000000;
            mm2.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file2, 0, "MAP_SHARED", engine2);
            Assert.True(mm2.HandleFault(mapAddr, true, engine2));
            Assert.True(engine2.CopyToUser(mapAddr + 1, "xy"u8.ToArray()));
            Assert.Equal("ABCDE", ReadAllTextWithUnixCompatibleSharing(hostFile));

            var rc = await CallSys(sm1, engine1, "SysSync");
            Assert.Equal(0, rc);
            Assert.Equal("AxyDE", ReadAllTextWithUnixCompatibleSharing(hostFile));
            GC.KeepAlive(task1);
            GC.KeepAlive(task2);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Sync_DoesNotWriteBackMappedDirtyPagesFromUnrelatedRuntime()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-sync-unrelated-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "ABCDE");

        try
        {
            var runtime1 = new TestRuntimeFactory(BufferedOnlyGeometry);
            var runtime2 = new TestRuntimeFactory(BufferedOnlyGeometry);
            using var engine1 = runtime1.CreateEngine();
            using var engine2 = runtime2.CreateEngine();
            var mm1 = runtime1.CreateAddressSpace();
            var mm2 = runtime2.CreateAddressSpace();
            var sm1 = new SyscallManager(engine1, mm1, 0);
            var sm2 = new SyscallManager(engine2, mm2, 0);
            sm1.MountRootHostfs(root);
            sm2.MountRootHostfs(root);

            var scheduler1 = new KernelScheduler();
            var scheduler2 = new KernelScheduler();
            var task1 = AttachTaskToScheduler(scheduler1, 1021, mm1, engine1, sm1);
            var task2 = AttachTaskToScheduler(scheduler2, 1022, mm2, engine2, sm2);

            var loc2 = sm2.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc2.IsValid);
            var file2 = new LinuxFile(loc2.Dentry!, FileFlags.O_RDWR, loc2.Mount!);
            loc2.Dentry!.Inode!.Open(file2);
            _ = sm2.AllocFD(file2);

            const uint mapAddr = 0x45100000;
            mm2.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file2, 0, "MAP_SHARED", engine2);
            Assert.True(mm2.HandleFault(mapAddr, true, engine2));
            Assert.True(engine2.CopyToUser(mapAddr + 1, "xy"u8.ToArray()));
            Assert.Equal("ABCDE", ReadAllTextWithUnixCompatibleSharing(hostFile));

            var rc = await CallSys(sm1, engine1, "SysSync");
            Assert.Equal(0, rc);
            Assert.Equal("ABCDE", ReadAllTextWithUnixCompatibleSharing(hostFile));

            rc = await CallSys(sm2, engine2, "SysSync");
            Assert.Equal(0, rc);
            Assert.Equal("AxyDE", ReadAllTextWithUnixCompatibleSharing(hostFile));
            GC.KeepAlive(task1);
            GC.KeepAlive(task2);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Sync_WritesBackMappedDirtyPagesFromSharedAddressSpacePeer()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-sync-shared-mm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "ABCDE");

        try
        {
            using var engine1 = _runtime.CreateEngine();
            using var engine2 = _runtime.CreateEngine();
            var mm = _runtime.CreateAddressSpace();
            var sm1 = new SyscallManager(engine1, mm, 0);
            var sm2 = new SyscallManager(engine2, mm, 0);
            sm1.MountRootHostfs(root);
            sm2.MountRootHostfs(root);

            var scheduler = new KernelScheduler();


            var process1 = new Process(1011, mm, sm1);
            var process2 = new Process(1012, mm, sm2);
            scheduler.RegisterProcess(process1);
            scheduler.RegisterProcess(process2);

            var task1 = new FiberTask(1011, process1, engine1, scheduler);
            var task2 = new FiberTask(1012, process2, engine2, scheduler);
            engine1.Owner = task1;
            engine2.Owner = task2;

            var loc2 = sm2.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc2.IsValid);
            var file2 = new LinuxFile(loc2.Dentry!, FileFlags.O_RDWR, loc2.Mount!);
            loc2.Dentry!.Inode!.Open(file2);
            _ = sm2.AllocFD(file2);

            const uint mapAddr = 0x45200000;
            mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file2, 0, "MAP_SHARED", engine2);
            Assert.True(mm.HandleFault(mapAddr, true, engine2));
            Assert.True(engine2.CopyToUser(mapAddr + 1, "xy"u8.ToArray()));

            var rc = await CallSys(sm1, engine1, "SysSync");
            Assert.Equal(0, rc);
            Assert.Equal("AxyDE", ReadAllTextWithUnixCompatibleSharing(hostFile));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Fsync_WritesBackMappedDirtyPagesFromOtherProcessInSameContainer()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-fsync-container-wide-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "ABCDE");

        try
        {
            var runtime1 = new TestRuntimeFactory();
            var runtime2 = new TestRuntimeFactory();
            using var engine1 = runtime1.CreateEngine();
            using var engine2 = runtime2.CreateEngine();
            var mm1 = runtime1.CreateAddressSpace();
            var mm2 = runtime2.CreateAddressSpace();
            var sm1 = new SyscallManager(engine1, mm1, 0);
            sm1.MountRootHostfs(root);
            _ = new SyscallManager(engine2, mm2, 0);

            var loc1 = sm1.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc1.IsValid);
            var file1 = new LinuxFile(loc1.Dentry!, FileFlags.O_RDWR, loc1.Mount!);
            loc1.Dentry!.Inode!.Open(file1);
            var fd1 = sm1.AllocFD(file1);

            // Use the same dentry/mount object so both mappings target the exact same inode identity.
            var file2 = new LinuxFile(loc1.Dentry!, FileFlags.O_RDWR, loc1.Mount!);
            loc1.Dentry!.Inode!.Open(file2);
            var fd2 = sm1.AllocFD(file2);

            const uint mapAddr = 0x45100000;
            mm2.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Shared | MapFlags.Fixed, file2, 0, "MAP_SHARED", engine2);
            Assert.True(mm2.HandleFault(mapAddr, true, engine2));
            Assert.True(engine2.CopyToUser(mapAddr + 1, "xy"u8.ToArray()));

            var rc = await CallSys(sm1, engine1, "SysFsync", (uint)fd1);
            Assert.Equal(0, rc);
        Assert.Equal("AxyDE", ReadAllTextWithUnixCompatibleSharing(hostFile));

            sm1.FreeFD(fd1);
            sm1.FreeFD(fd2);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Fsync_MustFlushBufferedWritePageCacheForSameFd()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-fsync-write-buffered-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "abcde");

        try
        {
            using var engine = _runtime.CreateEngine();
            var mm = _runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            var fd = sm.AllocFD(file);

            var mappingRef = ((MappingBackedInode)file.Dentry.Inode!).AcquireMappingRef();
            try
            {
                var writeRc = file.Dentry.Inode!.WriteFromHost(null, file, "XY"u8.ToArray(), 1);
                Assert.Equal(2, writeRc);
        Assert.Equal("aXYde", ReadAllTextWithUnixCompatibleSharing(hostFile));

                var fsyncRc = await CallSys(sm, engine, "SysFsync", (uint)fd);
                Assert.Equal(0, fsyncRc);
        Assert.Equal("aXYde", ReadAllTextWithUnixCompatibleSharing(hostFile));

                sm.FreeFD(fd);
            }
            finally
            {
                mappingRef.Release();
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Close_MustFlushBufferedWritePageCacheWhenMappedBackendUnsupported()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-close-write-buffered-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "abcde");

        try
        {
            var runtime = new TestRuntimeFactory(BufferedOnlyGeometry);
            using var engine = runtime.CreateEngine();
            var mm = runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            var fd = sm.AllocFD(file);

            var writeRc = file.Dentry.Inode!.WriteFromHost(null, file, "XY"u8.ToArray(), 1);
            Assert.Equal(2, writeRc);
        Assert.Equal("abcde", ReadAllTextWithUnixCompatibleSharing(hostFile));

            sm.FreeFD(fd);
        Assert.Equal("aXYde", ReadAllTextWithUnixCompatibleSharing(hostFile));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void BufferedAppendWriteback_MustRespectPageOffsetsInsteadOfReappendingDirtyPages()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-append-writeback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, string.Empty);

        try
        {
            var runtime = new TestRuntimeFactory(BufferedOnlyGeometry);
            using var engine = runtime.CreateEngine();
            var mm = runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var file = new LinuxFile(loc.Dentry!, FileFlags.O_WRONLY | FileFlags.O_APPEND, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            var fd = sm.AllocFD(file);
            var inode = loc.Dentry.Inode!;

            Assert.Equal(1, inode.WriteFromHost(null, file, "A"u8.ToArray(), (long)inode.Size));
        Assert.Equal("A", ReadAllTextWithUnixCompatibleSharing(hostFile));

            Assert.Equal(1, inode.WriteFromHost(null, file, "B"u8.ToArray(), (long)inode.Size));
        Assert.Equal("AB", ReadAllTextWithUnixCompatibleSharing(hostFile));

            Assert.Equal(1, inode.WriteFromHost(null, file, "C"u8.ToArray(), (long)inode.Size));
        Assert.Equal("ABC", ReadAllTextWithUnixCompatibleSharing(hostFile));

            sm.FreeFD(fd);
        Assert.Equal("ABC", ReadAllTextWithUnixCompatibleSharing(hostFile));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Reopen_MustInvalidateCleanCachedPagesAfterHostRewrite()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-reopen-refresh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "hello");

        LinuxFile? first = null;
        LinuxFile? second = null;
        try
        {
            var runtime = new TestRuntimeFactory(BufferedOnlyGeometry);
            first = OpenHostFile(root, "data.bin", runtime.MemoryContext);
            var inode = Assert.IsType<HostInode>(first.Dentry.Inode);

            var warm = new byte[5];
            Assert.Equal(5, inode.ReadToHost(null, first, warm, 0));
            Assert.Equal("hello", System.Text.Encoding.ASCII.GetString(warm));

            first.Close();
            first = null;

            File.WriteAllText(hostFile, "HELLO!!!");

            second = new LinuxFile(inode.Dentries[0], FileFlags.O_RDONLY, null!);
            second.Dentry.Inode!.Open(second);

            var readBack = new byte[8];
            var readRc = inode.ReadToHost(null, second, readBack, 0);
            Assert.Equal(8, readRc);
            Assert.Equal("HELLO!!!", System.Text.Encoding.ASCII.GetString(readBack));
        }
        finally
        {
            second?.Close();
            first?.Close();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Reopen_SameLengthHostRewrite_MustInvalidateCleanCachedPages()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-reopen-refresh-same-length-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "hello");

        LinuxFile? first = null;
        LinuxFile? second = null;
        try
        {
            var runtime = new TestRuntimeFactory(BufferedOnlyGeometry);
            first = OpenHostFile(root, "data.bin", runtime.MemoryContext);
            var inode = Assert.IsType<HostInode>(first.Dentry.Inode);

            var warm = new byte[5];
            Assert.Equal(5, inode.ReadToHost(null, first, warm, 0));
            Assert.Equal("hello", System.Text.Encoding.ASCII.GetString(warm));

            first.Close();
            first = null;

            File.WriteAllText(hostFile, "HELLO");

            second = new LinuxFile(inode.Dentries[0], FileFlags.O_RDONLY, null!);
            second.Dentry.Inode!.Open(second);

            var readBack = new byte[5];
            var readRc = inode.ReadToHost(null, second, readBack, 0);
            Assert.Equal(5, readRc);
            Assert.Equal("HELLO", System.Text.Encoding.ASCII.GetString(readBack));
        }
        finally
        {
            second?.Close();
            first?.Close();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Reopen_UnchangedHostBacking_MustNotTearDownLivePrivateExecutableMapping()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-reopen-live-private-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        WriteFilledFile(hostFile, LinuxConstants.PageSize, (byte)'e');

        try
        {
            var runtime = new TestRuntimeFactory(BufferedOnlyGeometry);
            using var engine = runtime.CreateEngine();
            var mm = runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);

            using var mappedFile = new LinuxFile(loc.Dentry!, FileFlags.O_RDONLY, loc.Mount!);
            const uint mapAddr = 0x47580000;
            mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Exec,
                MapFlags.Private | MapFlags.Fixed, mappedFile, 0, "MAP_PRIVATE_EXEC_REOPEN", engine);

            Assert.Equal(FaultResult.Handled, mm.HandleFaultDetailed(mapAddr, false, engine));
            Assert.True(mm.PageMapping.TryGet(mapAddr, out _));

            var inode = Assert.IsType<HostInode>(loc.Dentry!.Inode);
            var diagnosticsBeforeReopen = inode.GetMappedPageCacheDiagnostics();
            var inodePagesBeforeReopen = inode.Mapping?.PageCount ?? 0;
            Assert.True(inodePagesBeforeReopen > 0);

            using var reopen = new LinuxFile(loc.Dentry!, FileFlags.O_RDONLY, loc.Mount!);

            var diagnosticsAfterReopen = inode.GetMappedPageCacheDiagnostics();
            var mappingStillResident = mm.PageMapping.TryGet(mapAddr, out _);
            var inodePagesAfterReopen = inode.Mapping?.PageCount ?? 0;

            Assert.True(mappingStillResident,
                $"Reopen dropped a live MAP_PRIVATE executable mapping even though the host file length did not change. " +
                $"inodePagesBefore={inodePagesBeforeReopen} inodePagesAfter={inodePagesAfterReopen} " +
                $"guestPagesBefore={diagnosticsBeforeReopen.GuestPageCount} guestPagesAfter={diagnosticsAfterReopen.GuestPageCount} " +
                $"windowsBefore={diagnosticsBeforeReopen.WindowCount} windowsAfter={diagnosticsAfterReopen.WindowCount}");

            Assert.True(inodePagesAfterReopen > 0,
                "Reopening an unchanged host file should not drop the clean page-cache pages backing the live executable mapping.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Reopen_UnchangedHostBacking_ExplicitRefaultCanRebuildPrivateExecutableMapping()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-reopen-live-private-refault-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        WriteFilledFile(hostFile, LinuxConstants.PageSize, (byte)'r');

        try
        {
            var runtime = new TestRuntimeFactory(BufferedOnlyGeometry);
            using var engine = runtime.CreateEngine();
            var mm = runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);

            using var mappedFile = new LinuxFile(loc.Dentry!, FileFlags.O_RDONLY, loc.Mount!);
            const uint mapAddr = 0x47590000;
            mm.Mmap(mapAddr, LinuxConstants.PageSize, Protection.Read | Protection.Exec,
                MapFlags.Private | MapFlags.Fixed, mappedFile, 0, "MAP_PRIVATE_EXEC_REOPEN_REFAULT", engine);

            Assert.Equal(FaultResult.Handled, mm.HandleFaultDetailed(mapAddr, false, engine));
            Assert.True(mm.PageMapping.TryGet(mapAddr, out _));

            var inode = Assert.IsType<HostInode>(loc.Dentry!.Inode);
            using var reopen = new LinuxFile(loc.Dentry!, FileFlags.O_RDONLY, loc.Mount!);

            inode.UnmapMappingRange(0, long.MaxValue, true);
            inode.InvalidateInodePages2Range(0, uint.MaxValue);

            Assert.False(mm.PageMapping.TryGet(mapAddr, out _));
            Assert.Equal(FaultResult.Handled, mm.HandleFaultDetailed(mapAddr, false, engine));
            Assert.True(mm.PageMapping.TryGet(mapAddr, out _));

            var probe = new byte[8];
            Assert.True(engine.CopyFromUser(mapAddr, probe));
            Assert.All(probe, b => Assert.Equal((byte)'r', b));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Reopen_MustInvalidateCleanMappedTailPageAfterShrinkAndHostRegrow()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-reopen-tail-refresh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        var initial = new byte[LinuxConstants.PageSize + 123];
        Array.Fill(initial, (byte)'x');
        File.WriteAllBytes(hostFile, initial);

        try
        {
            var runtime = new TestRuntimeFactory(BufferedOnlyGeometry);
            using var engine = runtime.CreateEngine();
            var mm = runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);

            using var mappedFile = new LinuxFile(loc.Dentry!, FileFlags.O_RDONLY, loc.Mount!);
            const uint mapAddr = 0x47600000;
            mm.Mmap(mapAddr, LinuxConstants.PageSize * 2, Protection.Read,
                MapFlags.Private | MapFlags.Fixed, mappedFile, 0, "MAP_PRIVATE_TAIL_REOPEN", engine);

            var tailPageAddr = mapAddr + LinuxConstants.PageSize;
            Assert.Equal(FaultResult.Handled, mm.HandleFaultDetailed(tailPageAddr, false, engine));
            Assert.True(mm.PageMapping.TryGet(tailPageAddr, out _));

            var inode = Assert.IsType<HostInode>(loc.Dentry!.Inode);
            var initialTail = new byte[32];
            Assert.True(engine.CopyFromUser(tailPageAddr + 17, initialTail));
            Assert.All(initialTail, b => Assert.Equal((byte)'x', b));

            Assert.Equal(0, inode.Truncate(LinuxConstants.PageSize + 17, new FileMutationContext(mm, engine)));
            Assert.True(mm.PageMapping.TryGet(tailPageAddr, out _));

            var zeroTail = new byte[32];
            Assert.True(engine.CopyFromUser(tailPageAddr + 17, zeroTail));
            Assert.All(zeroTail, b => Assert.Equal((byte)0, b));

            var regrown = new byte[LinuxConstants.PageSize + 123];
            Array.Fill(regrown, (byte)'y');
            File.WriteAllBytes(hostFile, regrown);

            using var reopen = new LinuxFile(loc.Dentry!, FileFlags.O_RDONLY, loc.Mount!);
            Assert.False(mm.PageMapping.TryGet(tailPageAddr, out _));
            Assert.Equal(FaultResult.Handled, mm.HandleFaultDetailed(tailPageAddr, false, engine));

            var refreshedTail = new byte[32];
            Assert.True(engine.CopyFromUser(tailPageAddr + 17, refreshedTail));
            Assert.All(refreshedTail, b => Assert.Equal((byte)'y', b));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Reopen_RepeatedTailShrinkRegrowCycles_MustNotAccumulateHostMappedWindows()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = Path.Combine(Path.GetTempPath(), "hostfs-reopen-tail-pressure-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        WriteFilledFile(hostFile, LinuxConstants.PageSize + 123, (byte)'a');

        try
        {
            var runtime = new TestRuntimeFactory();
            using var engine = runtime.CreateEngine();
            var mm = runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);

            var inode = Assert.IsType<HostInode>(loc.Dentry!.Inode);
            const uint mapAddr = 0x47640000;
            const int iterations = 64;

            for (var i = 0; i < iterations; i++)
            {
                var fill = (byte)('a' + (i % 26));
                WriteFilledFile(hostFile, LinuxConstants.PageSize + 123, fill);

                var mappedFile = new LinuxFile(loc.Dentry!, FileFlags.O_RDONLY, loc.Mount!);
                mm.Mmap(mapAddr, LinuxConstants.PageSize * 2, Protection.Read,
                    MapFlags.Private | MapFlags.Fixed, mappedFile, 0, "MAP_PRIVATE_TAIL_PRESSURE", engine);

                var tailPageAddr = mapAddr + LinuxConstants.PageSize;
                Assert.Equal(FaultResult.Handled, mm.HandleFaultDetailed(tailPageAddr, false, engine));
                Assert.True(mm.PageMapping.TryGet(tailPageAddr, out _));

                Assert.Equal(0, inode.Truncate(LinuxConstants.PageSize + 17, new FileMutationContext(mm, engine)));
                mm.Munmap(mapAddr, LinuxConstants.PageSize * 2, engine);

                WriteFilledFile(hostFile, LinuxConstants.PageSize + 123, (byte)(fill + 1));

                using var reopen = new LinuxFile(loc.Dentry!, FileFlags.O_RDONLY, loc.Mount!);

                var diagnostics = inode.GetMappedPageCacheDiagnostics();
                Assert.Equal(0, diagnostics.WindowCount);
                Assert.Equal(0, diagnostics.WindowBytes);
                Assert.Equal(0, diagnostics.GuestPageCount);

                var memoryStats = sm.MemoryContext.CaptureMemoryStats(sm);
                Assert.Equal(0, memoryStats.HostMappedWindowCount);
                Assert.Equal(0, memoryStats.HostMappedWindowBytes);
                Assert.Equal(0, memoryStats.HostMappedGuestPageCount);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Reopen_TailShrinkRegrowCycle_MustReleasePageCacheHostRefs()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = Path.Combine(Path.GetTempPath(), "hostfs-reopen-tail-hostrefs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        WriteFilledFile(hostFile, LinuxConstants.PageSize + 123, (byte)'m');

        try
        {
            var runtime = new TestRuntimeFactory();
            using var engine = runtime.CreateEngine();
            var mm = runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);

            var inode = Assert.IsType<HostInode>(loc.Dentry!.Inode);
            const uint mapAddr = 0x47680000;
            var mappedFile = new LinuxFile(loc.Dentry!, FileFlags.O_RDONLY, loc.Mount!);
            mm.Mmap(mapAddr, LinuxConstants.PageSize * 2, Protection.Read,
                MapFlags.Private | MapFlags.Fixed, mappedFile, 0, "MAP_PRIVATE_TAIL_HOSTREFS", engine);

            var tailPageAddr = mapAddr + LinuxConstants.PageSize;
            Assert.Equal(FaultResult.Handled, mm.HandleFaultDetailed(tailPageAddr, false, engine));
            Assert.True(mm.PageMapping.TryGet(tailPageAddr, out _));

            var warmStats = runtime.MemoryContext.CaptureHostPageRefStats().PageCache;
            Assert.True(warmStats.PageCount > 0);
            Assert.True(warmStats.TotalRefCount > 0);

            Assert.Equal(0, inode.Truncate(LinuxConstants.PageSize + 17, new FileMutationContext(mm, engine)));
            mm.Munmap(mapAddr, LinuxConstants.PageSize * 2, engine);
            WriteFilledFile(hostFile, LinuxConstants.PageSize + 123, (byte)'n');

            using var reopen = new LinuxFile(loc.Dentry!, FileFlags.O_RDONLY, loc.Mount!);

            AssertNoPageCacheHostRefs(runtime.MemoryContext);
            Assert.Equal(0, inode.GetMappedPageCacheDiagnostics().GuestPageCount);
            Assert.Equal(0, inode.GetMappedPageCacheDiagnostics().WindowCount);
            Assert.Equal(0, sm.MemoryContext.CaptureMemoryStats(sm).HostMappedWindowCount);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void DirtyLogicalSize_Size_MustExposeGuestLengthBeforeFlush()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-dirty-size-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "abcde");

        try
        {
            var runtime = new TestRuntimeFactory(BufferedOnlyGeometry);
            using var engine = runtime.CreateEngine();
            var mm = runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            var inode = Assert.IsType<HostInode>(loc.Dentry.Inode);
            var mapping = inode.AcquireMappingRef();

            try
            {
                var warm = new byte[5];
                Assert.Equal(5, inode.ReadToHost(null, file, warm, 0));
                Assert.NotEqual(IntPtr.Zero, mapping.GetPage(0));

                inode.Size = 8;
                inode.SetPageDirty(1);
                mapping.MarkDirty(1);

                Assert.Equal(8UL, inode.Size);
                Assert.Equal(5L, new FileInfo(hostFile).Length);
            }
            finally
            {
                mapping.Release();
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Close_MustFlushBufferedOutOfOrderWritesAcrossPageBoundaryWithoutShrinkingLogicalSize()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-out-of-order-cross-page-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, string.Empty);

        try
        {
            var runtime = new TestRuntimeFactory(BufferedOnlyGeometry);
            using var engine = runtime.CreateEngine();
            var mm = runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            var inode = Assert.IsType<HostInode>(loc.Dentry!.Inode);
            var fd = sm.AllocFD(file);

            var tailOffset = LinuxConstants.PageSize - 32;
            var tailWrite = new byte[64];
            Array.Fill(tailWrite, (byte)'T');
            var headWrite = "head"u8.ToArray();

            Assert.Equal(tailWrite.Length, inode.WriteFromHost(null, file, tailWrite, tailOffset));
            Assert.Equal((ulong)(tailOffset + tailWrite.Length), inode.Size);

            Assert.Equal(headWrite.Length, inode.WriteFromHost(null, file, headWrite, 0));
            Assert.Equal((ulong)(tailOffset + tailWrite.Length), inode.Size);

            sm.FreeFD(fd);

        var bytes = ReadAllBytesWithUnixCompatibleSharing(hostFile);
            Assert.Equal(tailOffset + tailWrite.Length, bytes.Length);
            Assert.Equal(headWrite, bytes[..headWrite.Length]);
            Assert.All(bytes.AsSpan(headWrite.Length, tailOffset - headWrite.Length).ToArray(), b => Assert.Equal(0, b));
            Assert.Equal(tailWrite, bytes[tailOffset..(tailOffset + tailWrite.Length)]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void EvictUnusedInodes_MustWriteBackBufferedDirtyPagesBeforeDroppingHostfsPageCache()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-evict-write-buffered-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "abcde");

        try
        {
            var runtime = new TestRuntimeFactory(BufferedOnlyGeometry);
            using var engine = runtime.CreateEngine();
            var mm = runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            var fd = sm.AllocFD(file);
            var hostInode = Assert.IsType<HostInode>(loc.Dentry!.Inode);

            var writeRc = hostInode.WriteFromHost(null, file, "XY"u8.ToArray(), 1);
            Assert.Equal(2, writeRc);
        Assert.Equal("abcde", ReadAllTextWithUnixCompatibleSharing(hostFile));

            sm.FreeFD(fd);
        Assert.Equal("aXYde", ReadAllTextWithUnixCompatibleSharing(hostFile));

            var pagePtr = hostInode.Mapping!.PeekPage(0);
            Assert.NotEqual(IntPtr.Zero, pagePtr);
            Marshal.WriteByte(pagePtr, 1, (byte)'Z');
            Marshal.WriteByte(pagePtr, 2, (byte)'Z');
            hostInode.SetPageDirty(0);
            hostInode.Mapping.MarkDirty(0);

        Assert.Equal("aXYde", ReadAllTextWithUnixCompatibleSharing(hostFile));
            Assert.Contains(hostInode, hostInode.SuperBlock.Inodes);
            hostInode.RefCount = 0;

            var evicted = VfsShrinker.EvictUnusedInodes(hostInode.SuperBlock);
        Assert.Equal("aZZde", ReadAllTextWithUnixCompatibleSharing(hostFile));
            Assert.Equal(1, evicted);
            Assert.True(hostInode.IsCacheEvicted);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ExternalHostShrinkAfterReclaim_MustNotRefaultZeroExtendedData()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-refault-host-shrink-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "hello");

        LinuxFile? file = null;
        AddressSpace? cache = null;
        try
        {
            var runtime = new TestRuntimeFactory(BufferedOnlyGeometry);
            file = OpenHostFile(root, "data.bin", runtime.MemoryContext);
            var inode = Assert.IsType<HostInode>(file.Dentry.Inode);
            cache = inode.AcquireMappingRef();

            var warm = new byte[5];
            Assert.Equal(5, inode.ReadToHost(null, file, warm, 0));
            Assert.Equal("hello", System.Text.Encoding.ASCII.GetString(warm));
            Assert.NotEqual(IntPtr.Zero, cache.GetPage(0));

            File.WriteAllText(hostFile, "he");
            Assert.Equal(2UL, inode.Size);

            var reclaimed = runtime.MemoryContext.AddressSpacePolicy.TryReclaimBytes(LinuxConstants.PageSize);
            Assert.True(reclaimed >= LinuxConstants.PageSize);
            Assert.Equal(0, cache.PageCount);

            var readBack = new byte[5];
            var n = inode.ReadToHost(null, file, readBack, 0);
            Assert.Equal(2, n);
            Assert.Equal("he", System.Text.Encoding.ASCII.GetString(readBack, 0, n));
        }
        finally
        {
            if (file?.Dentry.Inode != null) file.Dentry.Inode.Release(file);
            cache?.Release();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Mmap_HoldsFileReference_AfterFdCloseUntilMunmap()
    {
        var root = Path.Combine(Path.GetTempPath(), "hostfs-mmap-file-ref-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostFile = Path.Combine(root, "data.bin");
        File.WriteAllText(hostFile, "abcde");

        try
        {
            using var engine = _runtime.CreateEngine();
            var mm = _runtime.CreateAddressSpace();
            var sm = new SyscallManager(engine, mm, 0);
            sm.MountRootHostfs(root);
            var loc = sm.PathWalkWithFlags("/data.bin", LookupFlags.FollowSymlink);
            Assert.True(loc.IsValid);
            var file = new LinuxFile(loc.Dentry!, FileFlags.O_RDWR, loc.Mount!);
            loc.Dentry!.Inode!.Open(file);
            var fd = sm.AllocFD(file);
            var inode = loc.Dentry.Inode!;
            var refBeforeMmap = inode.RefCount;

            const uint mapAddr = 0x46000000;
            var mmapRc = await CallSys(
                sm,
                engine,
                "SysMmap2",
                mapAddr,
                LinuxConstants.PageSize,
                (uint)(Protection.Read | Protection.Write),
                (uint)(MapFlags.Shared | MapFlags.Fixed),
                (uint)fd);
            Assert.Equal(mapAddr, (uint)mmapRc);
            Assert.Equal(refBeforeMmap + 1, inode.RefCount);

            sm.FreeFD(fd);
            Assert.Equal(refBeforeMmap, inode.RefCount);

            Assert.True(mm.HandleFault(mapAddr, true, engine));
            Assert.True(engine.CopyToUser(mapAddr + 1, "ZZ"u8.ToArray()));

            mm.Munmap(mapAddr, LinuxConstants.PageSize, engine);
            Assert.Equal(refBeforeMmap - 1, inode.RefCount);
        Assert.Equal("aZZde", ReadAllTextWithUnixCompatibleSharing(hostFile));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static LinuxFile OpenHostFile(string rootDir, string relativePath, MemoryRuntimeContext? memoryContext = null)
    {
        var fsType = new FileSystemType { Name = "hostfs" };
        var opts = HostfsMountOptions.Parse("rw");
        var sb = new HostSuperBlock(fsType, rootDir, opts, memoryContext: memoryContext);
        sb.Root = sb.GetDentry(rootDir, FsName.Empty, null)!;
        var dentry = sb.Root.Inode!.Lookup(relativePath);
        Assert.NotNull(dentry);
        var file = new LinuxFile(dentry!, FileFlags.O_RDWR, null!);
        dentry!.Inode!.Open(file);
        return file;
    }

    private static void WriteFilledFile(string path, int length, byte fill)
    {
        var content = new byte[length];
        Array.Fill(content, fill);
        File.WriteAllBytes(path, content);
    }

    private static void AssertNoPageCacheHostRefs(MemoryRuntimeContext memoryContext)
    {
        var stats = memoryContext.CaptureHostPageRefStats().PageCache;
        Assert.Equal(0, stats.PageCount);
        Assert.Equal(0, stats.OwnerResidentRefCount);
        Assert.Equal(0, stats.MapRefCount);
        Assert.Equal(0, stats.PinRefCount);
        Assert.Equal(0, stats.TotalRefCount);
        Assert.Equal(0, stats.OwnerRootPageCount);
        Assert.Equal(0, stats.BackedPageCount);
    }

    private static async ValueTask<int> CallSys(SyscallManager sm, Engine engine, string methodName, uint a1 = 0,
        uint a2 = 0, uint a3 = 0, uint a4 = 0, uint a5 = 0, uint a6 = 0)
    {
        var method = typeof(SyscallManager).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        var task = (ValueTask<int>)method!.Invoke(sm, [engine, a1, a2, a3, a4, a5, a6])!;
        return await task;
    }

    private static FiberTask AttachTaskToScheduler(KernelScheduler scheduler, int pid, VMAManager mm, Engine engine,
        SyscallManager sm)
    {
        var process = new Process(pid, mm, sm);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(pid, process, engine, scheduler);
        engine.Owner = task;
        scheduler.CurrentTask = task;
        return task;
    }

    private static void MapUserPage(VMAManager mm, Engine engine, uint addr)
    {
        mm.Mmap(addr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[test]",
            engine);
        Assert.True(mm.HandleFault(addr, true, engine));
    }

    private static void StartScheduledAction<T>(Func<ValueTask<T>> action, TaskCompletionSource<T> tcs)
    {
        TraceAsyncFsyncTest($"StartScheduledAction begin thread={Environment.CurrentManagedThreadId}");
        ValueTask<T> pending;
        try
        {
            pending = action();
        }
        catch (Exception ex)
        {
            TraceAsyncFsyncTest($"StartScheduledAction sync-throw {ex.GetType().Name}");
            tcs.TrySetException(ex);
            return;
        }

        if (pending.IsCompletedSuccessfully)
        {
            TraceAsyncFsyncTest("StartScheduledAction completed synchronously");
            tcs.TrySetResult(pending.Result);
            return;
        }

        TraceAsyncFsyncTest("StartScheduledAction awaiting asynchronously");
        _ = CompleteScheduledActionAsync(pending, tcs);
    }

    private static async Task CompleteScheduledActionAsync<T>(ValueTask<T> pending, TaskCompletionSource<T> tcs)
    {
        try
        {
            TraceAsyncFsyncTest($"CompleteScheduledActionAsync awaiting thread={Environment.CurrentManagedThreadId}");
            tcs.TrySetResult(await pending);
            TraceAsyncFsyncTest("CompleteScheduledActionAsync completed");
        }
        catch (Exception ex)
        {
            TraceAsyncFsyncTest($"CompleteScheduledActionAsync throw {ex.GetType().Name}");
            tcs.TrySetException(ex);
        }
    }

    private static bool WaitForSchedulerReady(KernelScheduler scheduler, FiberTask task, TimeSpan timeout)
    {
        TraceAsyncFsyncTest("WaitForSchedulerReady enqueue");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.ScheduleFromAnyThread(() =>
        {
            TraceAsyncFsyncTest($"WaitForSchedulerReady callback thread={Environment.CurrentManagedThreadId}");
            ready.TrySetResult();
        }, task);
        var ok = ready.Task.Wait(timeout);
        TraceAsyncFsyncTest($"WaitForSchedulerReady done ok={ok}");
        return ok;
    }

    private static async Task StopSchedulerAsync(KernelScheduler scheduler, FiberTask task, Task schedulerThread)
    {
        TraceAsyncFsyncTest("StopSchedulerAsync enqueue");
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.ScheduleFromAnyThread(() =>
        {
            TraceAsyncFsyncTest($"StopSchedulerAsync callback thread={Environment.CurrentManagedThreadId}");
            task.Exited = true;
            task.Status = FiberTaskStatus.Terminated;
            scheduler.Running = false;
            stopped.TrySetResult();
        }, task);
        await stopped.Task;
        TraceAsyncFsyncTest("StopSchedulerAsync waiting scheduler thread");
        await schedulerThread;
        TraceAsyncFsyncTest("StopSchedulerAsync completed");
    }

    private static string ReadAllTextWithUnixCompatibleSharing(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static byte[] ReadAllBytesWithUnixCompatibleSharing(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static void TraceAsyncFsyncTest(string message)
    {
        if (!AsyncFsyncDebugEnabled)
            return;

        Console.Error.WriteLine($"[HostfsAsyncFsyncTest {DateTime.UtcNow:O}] {message}");
    }
}
