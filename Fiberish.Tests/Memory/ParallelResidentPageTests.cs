#if FIBER_AARCH64_SMP
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
#if FIBER_GUEST_I386
using Fiberish.X86.Native;
#endif
using Xunit;

namespace Fiberish.Tests.Memory;

public class ParallelResidentPageTests
{
    private const ulong Code = 0x100000;
    private const ulong Data = 0x200000;
    private const int PageSize = LinuxConstants.PageSize;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResidentLayerFaultsRespectAddressSpaceSharing(bool shared)
    {
        using var context = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        var dentry = CreateResidentLayer(context);
        var mapping = dentry.Inode!.Mapping!;
        var first = CreateTask(context, scheduler, dentry, 80);
        // Shared-MM lanes stage one binding each. Independent MMs may each
        // retain the same cache records at the same guest addresses.
        var second = shared
            ? await first.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD |
                                      LinuxConstants.CLONE_SIGHAND), 0, 0, 0, 0)
            : CreateTask(context, scheduler, dentry, 81);

        using var retained = new Barrier(2, barrier =>
        {
            var record = mapping.PeekVmPage((uint)barrier.CurrentPhaseNumber)!.Value;
            Assert.Equal(2, record.MapCount);
        });
        if (!shared)
        {
            foreach (var task in new[] { first, second })
                task.Process.Mem.ParallelFileBackingRetained = _ =>
                    Assert.True(retained.SignalAndWait(TimeSpan.FromSeconds(5)));
        }

        scheduler.Run(10_000);

        Assert.True(first.Exited);
        Assert.True(second.Exited);
        Assert.Equal(42, first.ExitStatus);
        Assert.Equal(42, second.ExitStatus);
        Assert.Equal(shared ? (1L, 1L, 1L, 1L) : (2L, 2L, 0L, 0L), context.GetParallelFileFaultStats());
    }

    [Fact]
    public void ConcurrentGuestRoundHoldsLifetimeGuardAndDrainsAfterJoin()
    {
        using var context = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        var file = CreateResidentLayer(context);
        var first = CreateTask(context, scheduler, file, 80);
        var second = CreateTask(context, scheduler, file, 81);
        long observed = 0;
        foreach (var task in new[] { first, second })
            task.Process.Mem.ParallelFileBackingRetained = _ =>
                Interlocked.Exchange(ref observed, (long)context.Lifetime.ActiveGuardCount);

        scheduler.Run(10_000);

        Assert.True(first.Exited);
        Assert.True(second.Exited);
        Assert.True(observed > 0, "No worker fault observed an active guest lifetime guard.");
        Assert.Equal(0UL, context.Lifetime.ActiveGuardCount);
        Assert.Equal(0, context.Lifetime.DeferredReleaseCount);
    }

    [Fact]
    public void FailedNativePublicationReleasesTransferredReference()
    {
        using var context = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(2);
        var dentry = CreateResidentLayer(context);
        var mapping = dentry.Inode!.Mapping!;
        var task = CreateTask(context, scheduler, dentry, 80);
        var mm = task.Process.Mem;
        var record = mapping.PeekVmPage(0)!.Value;
        var checkedReference = false;
        mm.ParallelFileBackingRetained = _ =>
        {
            Assert.Equal(1, record.MapCount);
            Assert.False(mapping.TryEvictCleanPage(0));
            checkedReference = true;
        };

        // The native call rejects installation outside a fault callback.
        Assert.False(mm.TryInstallParallelResidentFilePage(Code, task.CPU, execute: true, shared: false));
        Assert.True(checkedReference);
        Assert.False(mm.PageMapping.TryGet(Code, out _));
        Assert.Equal(0, record.MapCount);
        Assert.Equal((0L, 0L, 0L, 0L), context.GetParallelFileFaultStats());
        Assert.True(mapping.TryEvictCleanPage(0));
    }

#if FIBER_GUEST_I386
    [Fact]
    public async Task MixedOwnerJoinsAndPromotesResidentLayerMappingsBeforeInterrupt()
    {
        using var context = new MemoryRuntimeContext();
        using var scheduler = new KernelScheduler(3);
        var x86 = new Engine(context);
        x86.SelectArchitecture(GuestArchitecture.I386);
        var x86Memory = new VMAManager(context);
        var process = new Process(79, x86Memory, new SyscallManager(x86, x86Memory, 0));
        scheduler.RegisterProcess(process);
        var owner = new FiberTask(79, process, x86, scheduler);
        Assert.Equal(Code, x86Memory.Mmap(Code, PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.FixedNoReplace, null, 0, "[owner]", x86));
        byte[] code =
        [
            0xb8, 20, 0, 0, 0, 0xcd, 0x80, // getpid
            0xb8, 1, 0, 0, 0, 0xbb, 23, 0, 0, 0, 0xcd, 0x80 // exit(23)
        ];
        Assert.True(x86.CopyToUser(Code, code));
        Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(x86Memory, x86, Code, PageSize,
            Protection.Read | Protection.Exec, process));
        x86.InstructionPointer = Code;

        var arm = CreateTask(context, scheduler, CreateResidentLayer(context), 80);
        var peer = await arm.Clone((int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD |
                                 LinuxConstants.CLONE_SIGHAND), 0, 0, 0, 0);
        var originalInterrupt = x86.InterruptHandler!;
        var sawPromotion = false;
        x86.InterruptHandler = (engine, vector) =>
        {
            if (vector == 0x80 && engine.RegRead(Reg.EAX) == 20)
            {
                Assert.Equal((1L, 1L, 1L, 1L), context.GetParallelFileFaultStats());
                Span<X86Native.PageMapping64> pages = stackalloc X86Native.PageMapping64[1];
                Assert.Equal(1, arm.CPU.CollectMappedPages(Code, PageSize, pages));
                Assert.Equal(1, arm.CPU.CollectMappedPages(Data, PageSize, pages));
                foreach (var armTask in new[] { arm, peer })
                {
                    using var stats = System.Text.Json.JsonDocument.Parse(armTask.CPU.DumpStats()!);
                    Assert.Equal(0, stats.RootElement.GetProperty("block_cache_size").GetInt32());
                }
                sawPromotion = true;
            }
            return originalInterrupt(engine, vector);
        };

        scheduler.Run(10_000);

        Assert.True(sawPromotion);
        Assert.Equal(23, owner.ExitStatus);
        Assert.Equal(0, owner.LastVirtualCpu);
        Assert.All(new[] { arm, peer }, task =>
        {
            Assert.True(task.Exited);
            Assert.Equal(42, task.ExitStatus);
            Assert.InRange(task.LastVirtualCpu, 1, 2);
        });
    }
#endif

    private static Dentry CreateResidentLayer(MemoryRuntimeContext context)
    {
        var bytes = new byte[2 * PageSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0xb9400140); // ldr w0, [x10]
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 0xd2800ba8); // mov x8, #93 (exit)
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), 0xd4000001); // svc #0
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(PageSize), 42);
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/program", InodeType.File, 0x1ed, Size: (ulong)bytes.Length,
            InlineData: bytes));
        var layer = new LayerFileSystem(memoryContext: context).ReadSuper(new FileSystemType { Name = "layerfs" },
            0, "layer", new LayerMountOptions { Index = index, ContentProvider = new InMemoryLayerContentProvider() });
        var file = layer.Root.Inode!.Lookup("program")!;
        var inode = Assert.IsType<LayerInode>(file.Inode);
        Assert.True(inode.InstallReadMappingPage(0, bytes.AsSpan(0, PageSize)));
        Assert.True(inode.InstallReadMappingPage(1, bytes.AsSpan(PageSize)));
        return file;
    }

    private static FiberTask CreateTask(MemoryRuntimeContext context, KernelScheduler scheduler, Dentry file, int tid)
    {
        var cpu = new Engine(context);
        cpu.SelectArchitecture(GuestArchitecture.AArch64);
        var mm = new VMAManager(context);
        var process = new Process(tid, mm, new SyscallManager(cpu, mm, 0));
        scheduler.RegisterProcess(process);
        var task = new FiberTask(tid, process, cpu, scheduler);
        MapFile(Code, Protection.Read | Protection.Exec, 0);
        MapFile(Data, Protection.Read, PageSize);
        cpu.InstructionPointer = Code;
        cpu.WriteArmRegister(10, Data);
        return task;

        void MapFile(ulong address, Protection permissions, long offset) =>
            Assert.Equal(address, ProcessAddressSpaceSync.Mmap(mm, cpu, address, PageSize, permissions,
                MapFlags.Private | MapFlags.FixedNoReplace, new LinuxFile(file, FileFlags.O_RDONLY, null!),
                offset, "[resident-layer-fault-test]"));
    }

    [Fact]
    public void PublishedResidentSlotRejectsNewWritableAlias()
    {
        using var context = new MemoryRuntimeContext();
        var cache = new AddressSpace(context, AddressSpaceKind.File);
        var mm = new VMAManager(context);
        var writable = new VmArea { Start = 0x10000, End = 0x11000, Perms = Protection.Read | Protection.Write };
        try
        {
            cache.GetOrCreatePage(0, null, out _);
            var entry = cache.PeekVmPage(0)!.Value;
            Span<byte> output = stackalloc byte[4];
            Assert.True(cache.Pages.TryCopyImmutableResidentPage(0, 0, output));
            Assert.True(cache.Pages.TryRetainImmutableFilePageForMapping(0, out var retained));
            Assert.Equal(1, entry.MapCount);
            retained.HostPage.ReleaseMappingReference();

            entry.HostPage.AddOrUpdateRmapRef(mm, writable, HostPageOwnerKind.AddressSpace, 0, writable.Start);
            Assert.False(cache.Pages.TryCopyImmutableResidentPage(0, 0, output));
            Assert.False(cache.Pages.TryRetainImmutableFilePageForMapping(0, out _));
            entry.HostPage.RemoveRmapRef(mm, writable, HostPageOwnerKind.AddressSpace, 0);
            Assert.True(cache.Pages.TryCopyImmutableResidentPage(0, 0, output));
            Assert.Equal(0, entry.MapCount);
        }
        finally
        {
            cache.Release();
        }
    }

    [Fact]
    public async Task BorrowersOverlapAndRetainOldBackingAcrossTruncateAndRebind()
    {
        using var context = new MemoryRuntimeContext();
        using var borrowed = new Barrier(3);
        using var copy = new ManualResetEventSlim();
        var cache = new AddressSpace(context, AddressSpaceKind.File);
        var original = Install(0x11223344);
        var oldPage = cache.PeekVmPage(0)!.Value;
        var timeout = TimeSpan.FromSeconds(5);
        cache.Pages.ImmutableResidentPagePinned = _ =>
        {
            Assert.True(borrowed.SignalAndWait(timeout));
            Assert.True(copy.Wait(timeout));
        };
        var first = ReadAsync();
        var second = ReadAsync();
        try
        {
            Assert.True(borrowed.SignalAndWait(timeout));
            Assert.Equal(0, oldPage.PinCount);
            Assert.False(cache.TryEvictCleanPage(0));

            cache.TruncateToSize(0);
            Assert.Equal(1, oldPage.PinCount);
            Assert.Equal(0, cache.PageCount);
            cache.Pages.ImmutableResidentPagePinned = null;
            Assert.False(cache.Pages.TryCopyImmutableResidentPage(0, 0, new byte[4]));

            var replacement = Install(0x44332211);
            Assert.NotEqual(original, replacement);
            Assert.Equal(0x44332211, Read());
        }
        finally
        {
            copy.Set();
            try
            {
                Assert.All(await Task.WhenAll(first, second), value => Assert.Equal(0x11223344, value));
                Assert.False(context.HostPages.TryLookup(original, out _));
                Assert.True(cache.TryEvictCleanPage(0));
            }
            finally
            {
                cache.Release();
            }
        }

        IntPtr Install(int value)
        {
            var pointer = cache.GetOrCreatePage(0, ptr =>
            {
                Marshal.WriteInt32(ptr, value);
                return true;
            }, out var created);
            Assert.True(created);
            Assert.NotEqual(IntPtr.Zero, pointer);
            return pointer;
        }

        int Read()
        {
            Span<byte> bytes = stackalloc byte[4];
            Assert.True(cache.Pages.TryCopyImmutableResidentPage(0, 0, bytes));
            return BitConverter.ToInt32(bytes);
        }

        Task<int> ReadAsync() => Task.Factory.StartNew(Read, CancellationToken.None, TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }
}
#endif
