using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text.Json;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Core;

public class EngineMmuTransferTests : IDisposable
{
    private const uint CodeAddr = 0x00401000;
    private const uint CrossPageCodeAddr = CodeAddr + LinuxConstants.PageSize - 1;
    private const uint BudgetTestCodeBaseAddr = 0x00500000;
    private static readonly byte[] SimpleCode = [0x90, 0x90];
    private readonly List<UnmanagedPageFixture> _backingPages = [];

    public void Dispose()
    {
        foreach (var page in _backingPages)
            page.Dispose();
    }

    private nint AllocateTestPage(Engine engine, uint address, byte permissions)
    {
        var backing = new UnmanagedPageFixture([]);
        _backingPages.Add(backing);
        Assert.True(engine.MemMapHostPage(address, backing.Pointer, permissions));
        return backing.Pointer;
    }

#if FIBER_GUEST_I386
    [Fact]
    public void I386_GlobalBlockCacheCapNeverAllocatesPastLimitAndReleasesOnReset()
    {
        using var code = new UnmanagedPageFixture([0x40, 0xeb, 0x00]); // inc eax; jmp next
        ulong blockBytes;
        using (var probeMemory = new MemoryRuntimeContext())
        using (var probe = new Engine(probeMemory))
        {
            MapHostPage(probe, CodeAddr, code.Pointer, Protection.Read | Protection.Exec);
            blockBytes = RunSingleBlock(probe, CodeAddr, CodeAddr + 3);
        }

        using var memory = new MemoryRuntimeContext();
        memory.ConfigureCpu(["JitMode=off", $"GlobalBlockCacheSize={blockBytes}"]);
        using var first = new Engine(memory);
        using var second = new Engine(memory);
        MapHostPage(first, CodeAddr, code.Pointer, Protection.Read | Protection.Exec);
        MapHostPage(second, CodeAddr, code.Pointer, Protection.Read | Protection.Exec);
        Assert.Equal(blockBytes, RunSingleBlock(first, CodeAddr, CodeAddr + 3));
        second.Eip = CodeAddr;
        second.Run(CodeAddr + 3, 32);
        Assert.Equal(EmuStatus.CachePressure, second.Status);
        Assert.True(memory.TryGetGlobalBlockCacheBudget(out var used, out var limit, out var pressure));
        Assert.Equal(blockBytes, used);
        Assert.Equal(blockBytes, limit);
        Assert.True(pressure > 0);
        Assert.Equal(0UL, ReadCodeCacheStats(second).CodeCacheBytesRequested);
        Assert.Equal(blockBytes, first.ReclaimBlockCacheAtSafePoint());
        Assert.True(memory.TryGetGlobalBlockCacheBudget(out used, out _, out _, takePressure: true));
        Assert.Equal(0UL, used);
        Assert.Equal(blockBytes, RunSingleBlock(second, CodeAddr, CodeAddr + 3));
        second.ResetAllCodeCache();
        Assert.True(memory.TryGetGlobalBlockCacheBudget(out used, out _, out _));
        Assert.Equal(0UL, used);
    }
#endif

#if FIBER_GUEST_AARCH64
#if FIBER_AARCH64_SMP
    [Fact]
    public void AArch64_GlobalBudgetCountsAndReclaimsEnginePrivateArenas()
    {
        using var code = new UnmanagedPageFixture([
            0x00, 0x04, 0x00, 0x91, // add x0, x0, #1
            0x01, 0x00, 0x00, 0x14  // b +4
        ]);
        using var memory = new MemoryRuntimeContext();
        memory.ConfigureCpu(["JitMode=off", "GlobalBlockCacheSize=1m"]);
        using var first = new Engine(memory);
        first.SelectArchitecture(GuestArchitecture.AArch64);
        MapHostPage(first, CodeAddr, code.Pointer, Protection.Read | Protection.Exec);
        first.InstructionPointer = CodeAddr;
        first.RunAArch64GuestSlice(2, stepping: false, sharedMemory: true);
        Assert.True(memory.TryGetGlobalBlockCacheBudget(out var firstBytes, out _, out _));
        Assert.True(firstBytes > 0);
        using var sibling = first.Clone(true);
        sibling.InstructionPointer = CodeAddr;
        sibling.RunAArch64GuestSlice(2, stepping: false, sharedMemory: true);
        Assert.True(memory.TryGetGlobalBlockCacheBudget(out var used, out _, out _));
        Assert.Equal(2 * firstBytes, used);
        Assert.Equal(firstBytes, first.ReclaimBlockCacheAtSafePoint());
        Assert.Equal(firstBytes, sibling.ReclaimBlockCacheAtSafePoint());
        Assert.True(memory.TryGetGlobalBlockCacheBudget(out used, out _, out _));
        Assert.Equal(0UL, used);
        sibling.WriteArmRegister(0, 0);
        sibling.InstructionPointer = CodeAddr;
        sibling.RunAArch64GuestSlice(2, stepping: false, sharedMemory: true);
        Assert.Equal(1UL, sibling.ReadArmRegister(0));
    }
#endif

    [Fact]
    public void AArch64_GlobalBlockCacheCapReclaimsOldestQuiescentAddressSpace()
    {
        using var code = new UnmanagedPageFixture([
            0x00, 0x04, 0x00, 0x91, // add x0, x0, #1
            0x01, 0x00, 0x00, 0x14  // b +4
        ]);
        Engine CreateMapped(MemoryRuntimeContext memory)
        {
            var cpu = new Engine(memory);
            cpu.SelectArchitecture(GuestArchitecture.AArch64);
            MapHostPage(cpu, CodeAddr, code.Pointer, Protection.Read | Protection.Exec);
            return cpu;
        }
        static void Warm(Engine cpu)
        {
            cpu.InstructionPointer = CodeAddr;
#if FIBER_AARCH64_SMP
            // Match the Android single-vCPU owner path. The low-level Run API
            // defaults to an engine-private arena in an SMP build.
            cpu.RunAArch64GuestSlice(2, stepping: false, sharedMemory: false);
#else
            cpu.Run(maxInsts: 2);
#endif
        }

        ulong blockBytes;
        using (var probeMemory = new MemoryRuntimeContext())
        using (var probe = CreateMapped(probeMemory))
        {
            Warm(probe);
            blockBytes = ReadCodeCacheStats(probe).CodeCacheBytesRequested;
            Assert.True(blockBytes > 0);
        }

        using var memory = new MemoryRuntimeContext();
        memory.ConfigureCpu(["JitMode=off", "BlockCacheSize=1m", $"GlobalBlockCacheSize={2 * blockBytes}"]);
        using var scheduler = new KernelScheduler();
        using var first = CreateMapped(memory);
        using var second = CreateMapped(memory);
        using var third = CreateMapped(memory);
        _ = new FiberTask(101, TestRuntimeFactory.CreateProcess(101, memory), first, scheduler);
        _ = new FiberTask(102, TestRuntimeFactory.CreateProcess(102, memory), second, scheduler);
        var next = new FiberTask(103, TestRuntimeFactory.CreateProcess(103, memory), third, scheduler);

        Warm(first);
        using (var shared = first.Clone(true))
        {
            Warm(shared);
            Assert.True(memory.TryGetGlobalBlockCacheBudget(out var sharedBytes, out _, out _));
            Assert.Equal(blockBytes, sharedBytes);
        }
        Warm(second);
        Warm(third);
        Assert.Equal(EmuStatus.CachePressure, third.Status);
        Assert.True(memory.TryGetGlobalBlockCacheBudget(out var used, out var limit, out var pressure));
        Assert.Equal(2 * blockBytes, used);
        Assert.Equal(2 * blockBytes, limit);
        Assert.True(pressure > 0);
        Assert.Equal(0UL, ReadCodeCacheStats(third).CodeCacheBytesRequested);

        scheduler.ReclaimGlobalCodeCacheIfNeeded(next);
        Assert.Equal(0UL, ReadCodeCacheStats(first).CodeCacheBytesRequested);
        Assert.Equal(blockBytes, ReadCodeCacheStats(second).CodeCacheBytesRequested);
        Warm(third);
        Assert.Equal(blockBytes, ReadCodeCacheStats(third).CodeCacheBytesRequested);
        Assert.True(memory.TryGetGlobalBlockCacheBudget(out used, out _, out pressure));
        Assert.Equal(limit, used);
        Assert.Equal(0UL, pressure);

        // Independent emulator sessions do not consume one another's budget.
        using var independentMemory = new MemoryRuntimeContext();
        independentMemory.ConfigureCpu(["JitMode=off", $"GlobalBlockCacheSize={blockBytes}"]);
        using var independent = CreateMapped(independentMemory);
        Warm(independent);
        Assert.True(independentMemory.TryGetGlobalBlockCacheBudget(out var independentUsed, out _, out _));
        Assert.Equal(blockBytes, independentUsed);
        Assert.True(memory.TryGetGlobalBlockCacheBudget(out used, out _, out _));
        Assert.Equal(limit, used);

        second.ResetAllCodeCache();
        Assert.True(memory.TryGetGlobalBlockCacheBudget(out used, out _, out _));
        Assert.Equal(blockBytes, used);
        third.Dispose();
        Assert.True(memory.TryGetGlobalBlockCacheBudget(out used, out _, out _));
        Assert.Equal(0UL, used);
    }

    [Fact]
    public void DisposedAArch64EngineCanBeFormatted()
    {
        using var memory = new MemoryRuntimeContext();
        using var engine = new Engine(memory);
        engine.SelectArchitecture(GuestArchitecture.AArch64);
        engine.Dispose();

        Assert.Equal("AArch64 engine (disposed)", engine.ToString());
    }
#endif

    [Fact]
    public void SynchronousIoPreflightChecksAllPagesWithoutChangingBytes()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        const uint start = 0x00400000;
        var first = AllocateTestPage(engine, start, (byte)(Protection.Read | Protection.Write));
        var second = AllocateTestPage(engine, start + LinuxConstants.PageSize, (byte)Protection.Read);
        Marshal.WriteByte(first, LinuxConstants.PageSize - 1, 0x5A);
        Marshal.WriteByte(second, 0, 0xC3);
        Assert.True(engine.PrepareUserIoRange(start + LinuxConstants.PageSize - 1, 2, write: false));
        Assert.False(engine.PrepareUserIoRange(start + LinuxConstants.PageSize - 1, 2, write: true));
        Assert.Equal((byte)0x5A, Marshal.ReadByte(first, LinuxConstants.PageSize - 1));
        Assert.Equal((byte)0xC3, Marshal.ReadByte(second, 0));
    }

    [Fact]
    public void DetachThenAttach_RestoresMappings_AndConsumesHandle()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        const uint addr = 0x00400000;
        var perms = (byte)(Protection.Read | Protection.Write);
        var page = AllocateTestPage(engine, addr, perms);
        Assert.NotEqual(IntPtr.Zero, page);
        Marshal.WriteByte(page, 0x5A);

        var beforeIdentity = engine.CurrentMmuIdentity;
        var detached = engine.DetachMmu();
        Assert.NotEqual(beforeIdentity, engine.CurrentMmuIdentity);

        var read = new byte[1];
        Assert.False(engine.CopyFromUser(addr, read));

        engine.ReplaceMmu(detached);
        Assert.Equal(beforeIdentity, engine.CurrentMmuIdentity);

        Assert.True(engine.CopyFromUser(addr, read));
        Assert.Equal((byte)0x5A, read[0]);
        detached.Dispose();
        Assert.Throws<ObjectDisposedException>(() => engine.ReplaceMmu(detached));
    }

    [Fact]
    public void ShareMmuFrom_UsesSameMmuIdentity()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        var sharedId = parent.CurrentMmuIdentity;
        Assert.Equal(1, Engine.GetAttachmentCount(sharedId));

        using (var child = runtime.CreateEngine())
        {
            child.ShareMmuFrom(parent);
            Assert.Equal(parent.CurrentMmuIdentity, child.CurrentMmuIdentity);
            Assert.Equal(2, Engine.GetAttachmentCount(sharedId));
        }

        Assert.Equal(1, Engine.GetAttachmentCount(sharedId));
    }

    [Fact]
    public void SharedClone_ReusesSharedCodeCache()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        InstallSimpleCode(parent);
        WarmSimpleCode(parent);

        var parentStats = ReadCodeCacheStats(parent);
        Assert.True(parent.GetBlockCount() > 0);
        Assert.True(parentStats.BlockCacheSize > 0);

        using var child = parent.Clone(true);
        Assert.Equal(parent.CurrentMmuIdentity, child.CurrentMmuIdentity);
        Assert.Equal(parent.GetBlockCount(), child.GetBlockCount());
        Assert.Equal(parentStats.BlockCacheSize, ReadCodeCacheStats(child).BlockCacheSize);

        WarmSimpleCode(child);

        Assert.Equal(parent.GetBlockCount(), child.GetBlockCount());
        Assert.Equal(parentStats.BlockCacheSize, ReadCodeCacheStats(parent).BlockCacheSize);
    }

    [Fact]
    public void SharedClone_ResetAllCodeCache_InvalidatesSharedCore()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        InstallSimpleCode(parent);
        WarmSimpleCode(parent);

        using var child = parent.Clone(true);
        Assert.True(ReadCodeCacheStats(parent).BlockCacheSize > 0);

        child.ResetAllCodeCache();

        var parentStats = ReadCodeCacheStats(parent);
        var childStats = ReadCodeCacheStats(child);
        Assert.Equal(0, parentStats.BlockCacheSize);
        Assert.Equal(0, childStats.BlockCacheSize);
        Assert.Equal(0, parentStats.AllBlocksCount);
        Assert.Equal(0ul, parentStats.CodeCacheBytesRequested);
        Assert.Equal(parentStats.CodeCacheGeneration, childStats.CodeCacheGeneration);
    }

    [Fact]
    public void SharedClone_ResetAllCodeCache_ForcesParentToRehydrateBlocks()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        InstallSimpleCode(parent);
        WarmSimpleCode(parent);

        using var child = parent.Clone(true);

        // Prime the engine-local lookup cache before clearing the shared block map.
        WarmSimpleCode(parent);
        Assert.True(ReadCodeCacheStats(parent).BlockCacheSize > 0);

        child.ResetAllCodeCache();
        Assert.Equal(0, ReadCodeCacheStats(parent).BlockCacheSize);

        WarmSimpleCode(parent);

        Assert.True(ReadCodeCacheStats(parent).BlockCacheSize > 0);
    }

    [Fact]
    public void HostPageAlias_ResetAllCodeCache_SelfHealsOnFirstWrite()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var codePage = new UnmanagedPageFixture(IncEaxTwice());

        const uint rwAddr = 0x00408000;
        const uint rxAddr = 0x00409000;
        MapHostPage(engine, rwAddr, codePage.Pointer, Protection.Read | Protection.Write);
        MapHostPage(engine, rxAddr, codePage.Pointer, Protection.Read | Protection.Exec);

        RunPair(engine, rxAddr, 10, 12);
        Assert.True(ReadCodeCacheStats(engine).BlockCacheSize > 0);
        Assert.True(engine.HasSlowWrite(rwAddr));

        engine.ResetAllCodeCache();

        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);
        Assert.True(engine.HasSlowWrite(rwAddr));

        Assert.True(engine.CopyToUser(rwAddr, DecEaxTwice()));
        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);
        Assert.False(engine.HasSlowWrite(rwAddr));

        Assert.True(engine.CopyToUser(rwAddr, IncEaxTwice()));
        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);
        Assert.False(engine.HasSlowWrite(rwAddr));

        RunPair(engine, rxAddr, 10, 12);
        Assert.True(engine.HasSlowWrite(rwAddr));
    }

    [Fact]
    public void HostPageAlias_ResetAllCodeCache_CrossPageWriteSelfHealsAllTouchedPages()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var codePages = new UnmanagedPageArrayFixture(2, static i => CrossPageIncEaxTwicePage(i));

        const uint rwAddr = 0x0040A000;
        const uint rxAddr = 0x0040C000;
        var codeAddr = rxAddr + LinuxConstants.PageSize - 1;
        for (var i = 0; i < codePages.Count; i++)
        {
            var pageAddr = (uint)(i * LinuxConstants.PageSize);
            MapHostPage(engine, rwAddr + pageAddr, codePages[i], Protection.Read | Protection.Write);
            MapHostPage(engine, rxAddr + pageAddr, codePages[i], Protection.Read | Protection.Exec);
        }

        RunPair(engine, codeAddr, 10, 12);
        Assert.True(ReadCodeCacheStats(engine).BlockCacheSize > 0);
        Assert.True(engine.HasSlowWrite(rwAddr));
        Assert.True(engine.HasSlowWrite(rwAddr + LinuxConstants.PageSize));

        engine.ResetAllCodeCache();

        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);
        Assert.True(engine.HasSlowWrite(rwAddr));
        Assert.True(engine.HasSlowWrite(rwAddr + LinuxConstants.PageSize));

        Assert.True(engine.CopyToUser(rwAddr + LinuxConstants.PageSize - 1, new byte[] { 0x48, 0x48 }));
        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);
        Assert.False(engine.HasSlowWrite(rwAddr));
        Assert.False(engine.HasSlowWrite(rwAddr + LinuxConstants.PageSize));

        RunPair(engine, codeAddr, 10, 8);
        Assert.True(engine.HasSlowWrite(rwAddr));
        Assert.True(engine.HasSlowWrite(rwAddr + LinuxConstants.PageSize));
    }

    [Fact]
    public void CodeCacheBudgetFlush_LogsWarning_AndResetsRequestedBytes()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var warnings = new List<string>();
        engine.LogHandler = (_, level, message) =>
        {
            if (level >= 3 && message.Contains("CodeCacheBudgetFlush", StringComparison.Ordinal))
                warnings.Add(message);
        };

        engine.SetCodeCacheBudgetBytesForTesting(256);
        WarmUniqueSimpleBlocks(engine, BudgetTestCodeBaseAddr, 16);

        var stats = ReadCodeCacheStats(engine);
        Assert.True(stats.CodeCacheFlushCount > 0);
        Assert.True(stats.CodeCacheBytesRequested > 0);
        Assert.True(stats.CodeCacheBytesRequested <= stats.CodeCacheLimitBytes,
            $"requested={stats.CodeCacheBytesRequested} limit={stats.CodeCacheLimitBytes}");
        Assert.NotEmpty(warnings);
        Assert.Contains("budget=256", warnings[0], StringComparison.Ordinal);
        Assert.Contains("guest_eip=", warnings[0], StringComparison.Ordinal);
    }

    [Fact]
    public void HostPageAlias_CodeCacheBudgetFlush_SelfHealsOnFirstWrite()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var codePage = new UnmanagedPageFixture(IncEaxTwice());

        const uint rwAddr = 0x0040E000;
        const uint rxAddr = 0x0040F000;
        MapHostPage(engine, rwAddr, codePage.Pointer, Protection.Read | Protection.Write);
        MapHostPage(engine, rxAddr, codePage.Pointer, Protection.Read | Protection.Exec);

        RunPair(engine, rxAddr, 10, 12);
        Assert.True(engine.HasSlowWrite(rwAddr));

        engine.SetCodeCacheBudgetBytesForTesting(256);
        WarmUniqueSimpleBlocks(engine, BudgetTestCodeBaseAddr, 16);

        Assert.True(ReadCodeCacheStats(engine).CodeCacheFlushCount > 0);
        Assert.True(engine.HasSlowWrite(rwAddr));

        engine.SetCodeCacheBudgetBytesForTesting(0);

        Assert.True(engine.CopyToUser(rwAddr, DecEaxTwice()));
        Assert.False(engine.HasSlowWrite(rwAddr));

        Assert.True(engine.CopyToUser(rwAddr, IncEaxTwice()));
        Assert.False(engine.HasSlowWrite(rwAddr));

        RunPair(engine, rxAddr, 10, 12);
        Assert.True(engine.HasSlowWrite(rwAddr));
    }

    [Fact]
    public void SharedClone_CodeCacheBudgetFlush_ClearsSiblingLookupCacheAndRehydrates()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        parent.SetCodeCacheBudgetBytesForTesting(256);
        InstallSimpleCode(parent);
        WarmSimpleCode(parent);

        using var child = parent.Clone(true);
        WarmSimpleCode(parent);
        var generationBeforeFlush = ReadCodeCacheStats(parent).CodeCacheGeneration;

        WarmUniqueSimpleBlocks(child, BudgetTestCodeBaseAddr, 16);

        var afterFlushStats = ReadCodeCacheStats(parent);
        Assert.True(afterFlushStats.CodeCacheFlushCount > 0);
        Assert.True(afterFlushStats.CodeCacheGeneration > generationBeforeFlush);

        WarmSimpleCode(parent);

        var rehydratedStats = ReadCodeCacheStats(parent);
        Assert.True(rehydratedStats.BlockCacheSize > 0);
        Assert.Equal(rehydratedStats.CodeCacheGeneration, ReadCodeCacheStats(child).CodeCacheGeneration);
    }

    [Fact]
    public void HostPageAlias_ResetAllCodeCache_ExplicitInvalidationSelfHealsRequestedPages()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var codePage = new UnmanagedPageFixture(IncEaxTwice());

        const uint rwAddr = 0x00430000;
        const uint rxAddr = 0x00431000;
        MapHostPage(engine, rwAddr, codePage.Pointer, Protection.Read | Protection.Write);
        MapHostPage(engine, rxAddr, codePage.Pointer, Protection.Read | Protection.Exec);

        RunPair(engine, rxAddr, 10, 12);
        Assert.True(engine.HasSlowWrite(rwAddr));

        engine.ResetAllCodeCache();
        Assert.True(engine.HasSlowWrite(rwAddr));

        engine.ResetCodeCacheByRange(rwAddr, 1);
        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);
        Assert.False(engine.HasSlowWrite(rwAddr));

        RunPair(engine, rxAddr, 10, 12);
        Assert.True(engine.HasSlowWrite(rwAddr));

        engine.ResetAllCodeCache();
        Assert.True(engine.HasSlowWrite(rwAddr));

        Span<nint> hostPages = stackalloc nint[1];
        hostPages[0] = codePage.Pointer;
        engine.InvalidateCodeCacheHostPages(hostPages);

        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);
        Assert.False(engine.HasSlowWrite(rwAddr));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CodeCacheBudgetFlush_DirectJumpDefersReclamationUntilNextRun(bool warmSource)
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        const uint source = BudgetTestCodeBaseAddr;
        const uint target = source + 4;
        const uint end = target + 2;
        InstallDirectJumpCode(engine, source);

        var targetBytes = RunSingleBlock(engine, target, end);
        engine.ResetAllCodeCache();
        var sourceBytes = RunSingleBlock(engine, source, target);
        if (!warmSource) engine.ResetAllCodeCache();

        // Each block fits by itself. The target is too large for the remaining budget.
        engine.SetCodeCacheBudgetBytesForTesting(Math.Max(sourceBytes, targetBytes));
        var before = ReadCodeCacheStats(engine);
        engine.RegWrite(Reg.EAX, 0);
        engine.Eip = source;
        engine.Run(end, 32);

        Assert.Equal(EmuStatus.CachePressure, engine.Status);
        Assert.Equal(target + 1, engine.Eip);
        Assert.Equal(2u, engine.RegRead(Reg.EAX));
        var underPressure = ReadCodeCacheStats(engine);
        Assert.Equal(1, underPressure.AllBlocksCount);
        Assert.Equal(1, underPressure.BlockCacheSize);
        Assert.Equal(sourceBytes, underPressure.CodeCacheBytesRequested);
        Assert.Equal(before.CodeCacheGeneration, underPressure.CodeCacheGeneration);
        Assert.Equal(before.CodeCacheFlushCount, underPressure.CodeCacheFlushCount);

        engine.Run(end, 32);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(end, engine.Eip);
        Assert.Equal(3u, engine.RegRead(Reg.EAX));
        var resumed = ReadCodeCacheStats(engine);
        Assert.Equal(before.CodeCacheGeneration + 1, resumed.CodeCacheGeneration);
        Assert.Equal(before.CodeCacheFlushCount + 1, resumed.CodeCacheFlushCount);
    }

    [Fact]
    public void ResetFromBudgetWarning_DuringTargetDecodeInvalidatesSourceAndDefersReclamation()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        const uint source = BudgetTestCodeBaseAddr;
        const uint target = source + 4;
        const uint end = target + 2;
        InstallDirectJumpCode(engine, source);

        var targetBytes = RunSingleBlock(engine, target, end);
        engine.ResetAllCodeCache();
        var sourceBytes = RunSingleBlock(engine, source, target);
        engine.SetCodeCacheBudgetBytesForTesting(Math.Max(sourceBytes, targetBytes));

        var warnings = new List<string>();
        engine.LogHandler = (cpu, _, message) =>
        {
            if (!message.Contains("CodeCacheBudgetFlush", StringComparison.Ordinal)) return;
            warnings.Add(message);
            cpu.ResetAllCodeCache();
        };

        var before = ReadCodeCacheStats(engine);
        engine.RegWrite(Reg.EAX, 0);
        engine.Eip = source;
        engine.Run(end, 32);

        Assert.Contains($"guest_eip=0x{target:x8}", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.Equal(EmuStatus.CachePressure, engine.Status);
        Assert.Equal(target + 1, engine.Eip);
        Assert.Equal(2u, engine.RegRead(Reg.EAX));
        var reset = ReadCodeCacheStats(engine);
        Assert.Equal(0, reset.BlockCacheSize);
        Assert.Equal(1, reset.AllBlocksCount);
        Assert.Equal(sourceBytes, reset.CodeCacheBytesRequested);
        Assert.Equal(before.CodeCacheGeneration, reset.CodeCacheGeneration);
        Assert.Equal(before.CodeCacheFlushCount, reset.CodeCacheFlushCount);

        engine.LogHandler = null;
        engine.Run(end, 32);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(end, engine.Eip);
        Assert.Equal(3u, engine.RegRead(Reg.EAX));
        var resumed = ReadCodeCacheStats(engine);
        Assert.Equal(before.CodeCacheGeneration + 1, resumed.CodeCacheGeneration);
        Assert.Equal(before.CodeCacheFlushCount + 1, resumed.CodeCacheFlushCount);
    }

    [Fact]
    public void CodeCacheBudgetBelowOneBlock_ExecutesOnStackWithoutRepeatedlyFlushingEmptyPool()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        InstallSimpleCode(engine);
        engine.SetCodeCacheBudgetBytesForTesting(64);
        engine.Eip = CodeAddr;

        engine.Run(CodeAddr + 2, 16);
        Assert.Equal(EmuStatus.CachePressure, engine.Status);
        Assert.Equal(CodeAddr + 1, engine.Eip);
        engine.Run(CodeAddr + 2, 16);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(CodeAddr + 2, engine.Eip);
        Assert.Equal(0ul, ReadCodeCacheStats(engine).CodeCacheFlushCount);
        Assert.Equal(0, engine.GetBlockCount());
    }

    [Theory]
    [InlineData(false, 4u)]
    [InlineData(true, 2u)]
    public void CodeCacheBudgetFlush_ConditionalJumpResumesTheSelectedPath(bool branchTaken, uint expectedIncrements)
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        const uint fallthrough = BudgetTestCodeBaseAddr + LinuxConstants.PageSize;
        const uint branch = fallthrough - 2;
        const uint end = fallthrough + 4;
        var successor = branchTaken ? fallthrough + 2 : fallthrough;
        const Protection perms = Protection.Read | Protection.Write | Protection.Exec;
        var branchPage = AllocateTestPage(engine, BudgetTestCodeBaseAddr, (byte)perms);
        var successorPage = AllocateTestPage(engine, fallthrough, (byte)perms);
        // Put both successors on the next page so the decoder cannot extend the source block into them.
        Marshal.Copy(new byte[] { 0x74, 0x02 }, 0, branchPage + (int)LinuxConstants.PageSize - 2, 2);
        Marshal.Copy(new byte[] { 0x40, 0x40, 0x40, 0x40 }, 0, successorPage, 4);

        var successorBytes = RunSingleBlock(engine, successor, end);
        engine.ResetAllCodeCache();
        engine.Eflags = branchTaken ? 0x40u : 0u;
        var branchBytes = RunSingleBlock(engine, branch, successor);
        engine.SetCodeCacheBudgetBytesForTesting(Math.Max(branchBytes, successorBytes));
        var before = ReadCodeCacheStats(engine);
        engine.Eflags = branchTaken ? 0x40u : 0u;
        engine.RegWrite(Reg.EAX, 0);
        engine.Eip = branch;
        engine.Run(end, 32);

        Assert.Equal(EmuStatus.CachePressure, engine.Status);
        Assert.Equal(successor + 1, engine.Eip);
        Assert.Equal(1u, engine.RegRead(Reg.EAX));
        var underPressure = ReadCodeCacheStats(engine);
        Assert.Equal(1, underPressure.BlockCacheSize);
        Assert.Equal(branchBytes, underPressure.CodeCacheBytesRequested);
        Assert.Equal(before.CodeCacheGeneration, underPressure.CodeCacheGeneration);
        Assert.Equal(before.CodeCacheFlushCount, underPressure.CodeCacheFlushCount);

        engine.Run(end, 32);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(end, engine.Eip);
        Assert.Equal(expectedIncrements, engine.RegRead(Reg.EAX));
        var resumed = ReadCodeCacheStats(engine);
        Assert.Equal(before.CodeCacheGeneration + 1, resumed.CodeCacheGeneration);
        Assert.Equal(before.CodeCacheFlushCount + 1, resumed.CodeCacheFlushCount);
    }

    [Fact]
    public void ResetDuringExecutableFetch_DiscardsInvalidatedCandidateAndDefersPoolRelease()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        InstallSimpleCode(engine);
        WarmSimpleCode(engine);
        engine.ResetCodeCacheByRange(CodeAddr, (uint)SimpleCode.Length);
        engine.MemProtect(CodeAddr, LinuxConstants.PageSize, (byte)Protection.Read);

        var resetDuringFetch = false;
        engine.FaultHandler = (cpu, addr, _) =>
        {
            if (addr != CodeAddr) return false;
            cpu.ResetAllCodeCache();
            resetDuringFetch = true;
            cpu.MemProtect(CodeAddr, LinuxConstants.PageSize, (byte)(Protection.Read | Protection.Exec));
            return true;
        };

        var generationBefore = ReadCodeCacheStats(engine).CodeCacheGeneration;
        engine.Eip = CodeAddr;
        engine.Run(CodeAddr + 2, 16);
        Assert.True(resetDuringFetch);
        Assert.Equal(EmuStatus.CachePressure, engine.Status);
        Assert.Equal(CodeAddr + 1, engine.Eip);
        Assert.Equal(generationBefore, ReadCodeCacheStats(engine).CodeCacheGeneration);

        engine.Run(CodeAddr + 2, 16);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(CodeAddr + 2, engine.Eip);
        Assert.True(ReadCodeCacheStats(engine).CodeCacheGeneration > generationBefore);
    }

#if FIBER_GUEST_AARCH64
#if FIBER_GUEST_I386
    [Fact]
    public void SelectArchitecture_RoundTripPreservesLowAndHighMappings()
    {
        var runtime = new TestRuntimeFactory();
        using var x86Code = new UnmanagedPageFixture([0x40]); // inc eax
        using var armCode = new UnmanagedPageFixture([0x20, 0x00, 0x80, 0xd2]); // mov x0, #1
        using var engine = runtime.CreateEngine();
        const ulong highCode = (1UL << 32) + CodeAddr;
        const byte rx = (byte)(Protection.Read | Protection.Exec);
        Assert.True(engine.MemMapHostPage(CodeAddr, x86Code.Pointer, rx));

        engine.SelectArchitecture(GuestArchitecture.AArch64);
        Assert.True(engine.MemMapHostPage(highCode, armCode.Pointer, rx));
        engine.InstructionPointer = highCode;
        engine.Run(highCode + 4, 1);
        Assert.Equal(1UL, engine.ReadArmRegister(0));

        engine.SelectArchitecture(GuestArchitecture.I386);
        engine.InstructionPointer = CodeAddr;
        engine.RegWrite(Reg.EAX, 7);
        engine.Step();
        Assert.Equal(CodeAddr + 1, engine.Eip);
        Assert.Equal(8u, engine.RegRead(Reg.EAX));
        Assert.Equal(IntPtr.Zero, engine.GetPhysicalAddressSafe(highCode, false));

        engine.SelectArchitecture(GuestArchitecture.AArch64);
        engine.InstructionPointer = highCode;
        engine.WriteArmRegister(0, 0);
        engine.Run(highCode + 4, 1);
        Assert.Equal(1UL, engine.ReadArmRegister(0));
    }
#endif

    [Fact]
    public void AArch64_ExecutablePageCacheObservesAliasWritesAndPermissionChanges()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var code = new UnmanagedPageFixture([
            0x20, 0x00, 0x80, 0xd2, // mov x0, #1
            0x00, 0x04, 0x00, 0x91  // add x0, x0, #1
        ]);
        const uint writeAlias = CodeAddr + LinuxConstants.PageSize;
        MapHostPage(engine, CodeAddr, code.Pointer, Protection.Read | Protection.Exec);
        MapHostPage(engine, writeAlias, code.Pointer, Protection.Read | Protection.Write);
        engine.SelectArchitecture(GuestArchitecture.AArch64);
        engine.InstructionPointer = CodeAddr;
        engine.Run(maxInsts: 2);
        Assert.Equal(2ul, engine.ReadArmRegister(0));

        Assert.True(engine.CopyToUser(writeAlias, [0x60, 0x00, 0x80, 0xd2])); // mov x0, #3
        engine.InstructionPointer = CodeAddr;
        engine.Run(maxInsts: 2);
        Assert.Equal(4ul, engine.ReadArmRegister(0));

        engine.MemProtect(CodeAddr, LinuxConstants.PageSize, (byte)Protection.Read);
        engine.InstructionPointer = CodeAddr;
        engine.Run(maxInsts: 2);
        Assert.Equal(EmuStatus.Fault, engine.Status);
        Assert.Equal((ulong)CodeAddr, engine.InstructionPointer);
        Assert.Equal(4ul, engine.ReadArmRegister(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AArch64_LinkedSuccessorObservesCodeFlushAndBudget(bool crossPage)
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var source = new UnmanagedPageFixture([]);
        using var remote = new UnmanagedPageFixture([]);
        var delta = crossPage ? LinuxConstants.PageSize : 8u;
        var targetAddress = CodeAddr + delta;
        var targetPointer = crossPage ? remote.Pointer : source.Pointer + 8;
        Marshal.WriteInt32(source.Pointer, unchecked((int)(0x14000000u | (delta / 4))));
        Marshal.WriteInt32(targetPointer, 0, unchecked((int)0x91000400u)); // add x0, x0, #1
        Marshal.WriteInt32(targetPointer, 4, unchecked((int)0x91000800u)); // add x0, x0, #2
        var back = (0u - (delta + 8) / 4) & 0x03ffffff;
        Marshal.WriteInt32(targetPointer, 8, unchecked((int)(0x14000000u | back)));
        engine.SelectArchitecture(GuestArchitecture.AArch64);
        MapHostPage(engine, CodeAddr, source.Pointer, Protection.Read | Protection.Exec);
        if (crossPage)
            MapHostPage(engine, targetAddress, remote.Pointer, Protection.Read | Protection.Exec);

        engine.InstructionPointer = CodeAddr;
        engine.Run(maxInsts: 10);
        Assert.Equal(7ul, engine.ReadArmRegister(0));
        Assert.Equal(targetAddress + 4ul, engine.InstructionPointer);
        Assert.Equal(EmuStatus.Stopped, engine.Status);

        Marshal.WriteInt32(targetPointer, unchecked((int)0x91001c00)); // add x0, x0, #7
        engine.ResetCodeCacheByRange(targetAddress, 4);
        engine.InstructionPointer = CodeAddr;
        engine.Run(maxInsts: 2);
        Assert.Equal(14ul, engine.ReadArmRegister(0));
        Assert.Equal(targetAddress + 4ul, engine.InstructionPointer);
        Assert.Equal(EmuStatus.Stopped, engine.Status);

        if (!crossPage) return;
        engine.MemProtect(targetAddress, LinuxConstants.PageSize, (byte)Protection.Read);
        engine.InstructionPointer = CodeAddr;
        engine.Run(maxInsts: 10);
        Assert.Equal(EmuStatus.Fault, engine.Status);
        Assert.Equal((ulong)targetAddress, engine.InstructionPointer);
        Assert.Equal(14ul, engine.ReadArmRegister(0));
    }

    [Fact]
    public void AArch64_BlockCacheLimitFlushesBetweenRunsAndAllowsOversizedBlocks()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var code = new UnmanagedPageFixture([
            0x01, 0x00, 0x00, 0x14, // b +4
            0x00, 0x04, 0x00, 0x91, // add x0, x0, #1
            0x00, 0x04, 0x00, 0x91, // add x0, x0, #1
            0x01, 0x00, 0x00, 0x14  // b +4
        ]);
        engine.SelectArchitecture(GuestArchitecture.AArch64);
        MapHostPage(engine, CodeAddr, code.Pointer, Protection.Read | Protection.Exec);

        // Fit either of the two blocks, but leave the arena one byte short
        // of holding both. Their allocations depend on the decoded slot layout.
        engine.InstructionPointer = CodeAddr;
        engine.Run(maxInsts: 4);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        var filled = ReadCodeCacheStats(engine);
        Assert.Equal(2, filled.AllBlocksCount);
        Assert.True(filled.CodeCacheBytesRequested > 1);
        engine.ResetAllCodeCache();
        engine.SetCodeCacheBudgetBytesForTesting(filled.CodeCacheBytesRequested - 1);
        engine.WriteArmRegister(0, 0);
        engine.InstructionPointer = CodeAddr;
        engine.Run(maxInsts: 4);
        Assert.Equal(EmuStatus.CachePressure, engine.Status);
        Assert.Equal(CodeAddr + 8ul, engine.InstructionPointer);
        var before = ReadCodeCacheStats(engine);
        Assert.InRange(before.CodeCacheBytesRequested, 1ul, before.CodeCacheLimitBytes);

        engine.Run(maxInsts: 2);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(2ul, engine.ReadArmRegister(0));
        Assert.Equal(CodeAddr + 16ul, engine.InstructionPointer);
        Assert.Equal(before.CodeCacheFlushCount + 1, ReadCodeCacheStats(engine).CodeCacheFlushCount);

        engine.ResetAllCodeCache();
        engine.SetCodeCacheBudgetBytesForTesting(1);
        engine.InstructionPointer = CodeAddr;
        engine.Run(maxInsts: 4);
        Assert.Equal(EmuStatus.CachePressure, engine.Status);
        Assert.Equal(CodeAddr + 4ul, engine.InstructionPointer);
        Assert.Equal(0ul, ReadCodeCacheStats(engine).CodeCacheBytesRequested);
    }

    [Fact]
    public void AArch64_LoadFaultRefetchesCodeChangedByTheFaultHandler()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var code = new UnmanagedPageFixture([
            0x20, 0x00, 0x40, 0xb9, // ldr w0, [x1]
            0x00, 0x04, 0x00, 0x11, // add w0, w0, #1
            0x01, 0x00, 0x00, 0x14  // b +4
        ]);
        using var data = new UnmanagedPageFixture([40]);
        const uint dataAddress = CodeAddr + LinuxConstants.PageSize;
        MapHostPage(engine, CodeAddr, code.Pointer, Protection.Read | Protection.Exec);
        engine.FaultHandler = (cpu, address, write) =>
        {
            if (address != dataAddress || write) return false;
            Marshal.WriteInt32(code.Pointer, 4, 0x11000800); // add w0, w0, #2
            cpu.ResetCodeCacheByRange(CodeAddr + 4, 4);
            return cpu.MemMapHostPage(dataAddress, data.Pointer, (byte)Protection.Read);
        };
        engine.SelectArchitecture(GuestArchitecture.AArch64);
        engine.WriteArmRegister(1, dataAddress);
        engine.InstructionPointer = CodeAddr;
        engine.Run(maxInsts: 3);

        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(42ul, engine.ReadArmRegister(0));
        Assert.Equal(CodeAddr + 12ul, engine.InstructionPointer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AArch64_GuestStoreRefetchesModifiedExecutableCode(bool useAlias)
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var code = new UnmanagedPageFixture([
            0x20, 0x00, 0x00, 0xb9, // str w0, [x1]
            0x42, 0x04, 0x00, 0x91, // add x2, x2, #1
            0x42, 0x08, 0x00, 0x91, // add x2, x2, #2
            0x01, 0x00, 0x00, 0x14  // b +4
        ]);
        const Protection readExec = Protection.Read | Protection.Exec;
        engine.SelectArchitecture(GuestArchitecture.AArch64);
        var writableAddress = useAlias ? CodeAddr + LinuxConstants.PageSize : CodeAddr;
        Assert.True(engine.MemMapHostPage(CodeAddr, code.Pointer,
            (byte)(useAlias ? readExec : readExec | Protection.Write), stableBacking: true));
        if (useAlias)
            Assert.True(engine.MemMapHostPage(writableAddress, code.Pointer,
                (byte)(Protection.Read | Protection.Write), stableBacking: true));

        // Prime Dirty so the store can only be rejected by the executable-alias guard.
        Assert.True(engine.CopyToUser(writableAddress + 64, [0]));
        engine.InstructionPointer = CodeAddr;
        engine.WriteArmRegister(0, 0x91001c42); // add x2, x2, #7
        engine.WriteArmRegister(1, writableAddress + 4);
        engine.Run(maxInsts: 4);

        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(0x91001c42u, (uint)Marshal.ReadInt32(code.Pointer, 4));
        Assert.Equal(9ul, engine.ReadArmRegister(2));
        Assert.Equal(CodeAddr + 16ul, engine.InstructionPointer);
    }

    [Fact]
    public unsafe void AArch64_FlushAfterDistinctHostViewWriteInvalidatesLinks()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            file.SetLength(LinuxConstants.PageSize);
            using var backing = MemoryMappedFile.CreateFromFile(file, null, LinuxConstants.PageSize,
                MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
            using var code = backing.CreateViewAccessor(0, LinuxConstants.PageSize);
            using var writer = backing.CreateViewAccessor(0, LinuxConstants.PageSize);
            code.Write(0, 0x14000001u); // b +4
            code.Write(4, 0x91000442u); // add x2, x2, #1
            code.Write(8, 0x17fffffeu); // b -8
            byte* codePointer = null;
            byte* writerPointer = null;
            code.SafeMemoryMappedViewHandle.AcquirePointer(ref codePointer);
            writer.SafeMemoryMappedViewHandle.AcquirePointer(ref writerPointer);
            try
            {
                Assert.NotEqual((nint)codePointer, (nint)writerPointer);
                var runtime = new TestRuntimeFactory();
                using var engine = runtime.CreateEngine();
                MapHostPage(engine, CodeAddr, (nint)codePointer, Protection.Read | Protection.Exec);
                engine.SelectArchitecture(GuestArchitecture.AArch64);
                engine.InstructionPointer = CodeAddr;
                engine.Run(maxInsts: 6);
                Assert.Equal(2ul, engine.ReadArmRegister(2));
                Assert.Equal((ulong)CodeAddr, engine.InstructionPointer);

                writer.Write(4, 0x91001c42u); // add x2, x2, #7
                engine.InvalidateCodeCacheHostPages([(nint)codePointer]);
                engine.Run(maxInsts: 6);

                Assert.Equal(EmuStatus.Stopped, engine.Status);
                Assert.Equal(0x91001c42u, code.ReadUInt32(4));
                Assert.Equal(16ul, engine.ReadArmRegister(2));
                Assert.Equal((ulong)CodeAddr, engine.InstructionPointer);
            }
            finally
            {
                writer.SafeMemoryMappedViewHandle.ReleasePointer();
                code.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AArch64_StoreFaultRefetchesCodeAndCommitsPostIndexOnce()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var code = new UnmanagedPageFixture([
            0x20, 0x44, 0x00, 0xb8, // str w0, [x1], #4
            0x42, 0x04, 0x00, 0x91, // add x2, x2, #1
            0x01, 0x00, 0x00, 0x14  // b +4
        ]);
        using var data = new UnmanagedPageFixture([]);
        const uint dataAddress = CodeAddr + LinuxConstants.PageSize;
        MapHostPage(engine, CodeAddr, code.Pointer, Protection.Read | Protection.Exec);
        var faultCount = 0;
        engine.FaultHandler = (cpu, address, write) =>
        {
            if (address != dataAddress || !write) return false;
            faultCount++;
            Marshal.WriteInt32(code.Pointer, 4, unchecked((int)0x91001c42)); // add x2, x2, #7
            cpu.ResetCodeCacheByRange(CodeAddr + 4, 4);
            return cpu.MemMapHostPage(dataAddress, data.Pointer, (byte)(Protection.Read | Protection.Write));
        };
        engine.SelectArchitecture(GuestArchitecture.AArch64);
        engine.InstructionPointer = CodeAddr;
        engine.WriteArmRegister(0, 123);
        engine.WriteArmRegister(1, dataAddress);
        engine.Run(maxInsts: 3);

        Assert.Equal(1, faultCount);
        Assert.Equal(123, Marshal.ReadInt32(data.Pointer));
        Assert.Equal(dataAddress + 4ul, engine.ReadArmRegister(1));
        Assert.Equal(7ul, engine.ReadArmRegister(2));
        Assert.Equal(CodeAddr + 12ul, engine.InstructionPointer);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
    }

    [Fact]
    public unsafe void AArch64_StoreToDirtyPageStillInvokesMemoryHook()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var code = new UnmanagedPageFixture([0x20, 0x00, 0x00, 0xb9]); // str w0, [x1]
        using var data = new UnmanagedPageFixture([]);
        const uint dataAddress = CodeAddr + LinuxConstants.PageSize;
        engine.SelectArchitecture(GuestArchitecture.AArch64);
        MapHostPage(engine, CodeAddr, code.Pointer, Protection.Read | Protection.Exec);
        Assert.True(engine.MemMapHostPage(dataAddress, data.Pointer,
            (byte)(Protection.Read | Protection.Write), stableBacking: true));
        Assert.True(engine.CopyToUser(dataAddress, [0, 0, 0, 0]));
        engine.InstructionPointer = CodeAddr;
        engine.WriteArmRegister(0, 123);
        engine.WriteArmRegister(1, dataAddress);
        var observation = stackalloc ulong[4];
        observation[0] = 0;
        X86Native.SetMemHook(engine.State, &ObserveMemoryStore, (nint)observation);
        try
        {
            engine.Run(maxInsts: 1);
        }
        finally
        {
            X86Native.SetMemHook(engine.State, null, nint.Zero);
        }

        Assert.Equal(1ul, observation[0]);
        Assert.Equal((ulong)dataAddress, observation[1]);
        Assert.Equal(4ul, observation[2]);
        Assert.Equal(123ul, observation[3]);
        Assert.Equal(123, Marshal.ReadInt32(data.Pointer));
        Assert.Equal(EmuStatus.Stopped, engine.Status);
    }

    [Fact]
    public unsafe void AArch64_LoadWithWarmTranslationStillInvokesMemoryHook()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var code = new UnmanagedPageFixture([
            0x20, 0x00, 0x40, 0xb9, // ldr w0, [x1]
            0x01, 0x00, 0x00, 0x14  // b +4
        ]);
        using var data = new UnmanagedPageFixture([123]);
        const uint dataAddress = CodeAddr + LinuxConstants.PageSize;
        engine.SelectArchitecture(GuestArchitecture.AArch64);
        MapHostPage(engine, CodeAddr, code.Pointer, Protection.Read | Protection.Exec);
        MapHostPage(engine, dataAddress, data.Pointer, Protection.Read);
        engine.InstructionPointer = CodeAddr;
        engine.WriteArmRegister(1, dataAddress);
        engine.Run(maxInsts: 2);
        Assert.Equal(123ul, engine.ReadArmRegister(0));

        engine.InstructionPointer = CodeAddr;
        var accessCount = 0;
        X86Native.SetMemHook(engine.State, &CountMemoryLoad, (nint)(&accessCount));
        try
        {
            engine.Run(maxInsts: 2);
        }
        finally
        {
            X86Native.SetMemHook(engine.State, null, nint.Zero);
        }

        Assert.Equal(1, accessCount);
        Assert.Equal(123ul, engine.ReadArmRegister(0));
        Assert.Equal(CodeAddr + 8ul, engine.InstructionPointer);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
    }

    [UnmanagedCallersOnly]
    private static unsafe void CountMemoryLoad(nint state, uint address, uint size, int write, ulong value,
        nint userData)
    {
        if (write == 0) (*(int*)userData)++;
    }

    [UnmanagedCallersOnly]
    private static unsafe void ObserveMemoryStore(nint state, uint address, uint size, int write, ulong value,
        nint userData)
    {
        if (write == 0) return;
        var observation = (ulong*)userData;
        observation[0]++;
        observation[1] = address;
        observation[2] = size;
        observation[3] = value;
    }

    [Fact]
    public void AArch64_CrossPageStoreFaultPreservesMappedBytesAndPostIndex()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var code = new UnmanagedPageFixture([
            0x20, 0x44, 0x00, 0xb8, // str w0, [x1], #4
            0x01, 0x00, 0x00, 0x14  // b +4
        ]);
        using var data = new UnmanagedPageFixture([]);
        const uint dataAddress = CodeAddr + LinuxConstants.PageSize;
        const uint storeAddress = dataAddress + LinuxConstants.PageSize - 2;
        MapHostPage(engine, CodeAddr, code.Pointer, Protection.Read | Protection.Exec);
        MapHostPage(engine, dataAddress, data.Pointer, Protection.Read | Protection.Write);
        Assert.True(engine.CopyToUser(storeAddress, [0xab, 0xcd]));
        engine.SelectArchitecture(GuestArchitecture.AArch64);
        engine.InstructionPointer = CodeAddr;
        engine.WriteArmRegister(0, 0x12345678);
        engine.WriteArmRegister(1, storeAddress);
        engine.Run(maxInsts: 2);

        Assert.Equal(EmuStatus.Fault, engine.Status);
        Assert.Equal((ulong)CodeAddr, engine.InstructionPointer);
        Assert.Equal((ulong)storeAddress, engine.ReadArmRegister(1));
        Assert.Equal(0xcdab, (ushort)Marshal.ReadInt16(data.Pointer, LinuxConstants.PageSize - 2));
    }

    [Theory]
    [InlineData(0x1_00402000ul)]
    [InlineData(0xfffffffeul)]
    public void AArch64_LoadOutsideGuestAddressRangeDoesNotUseTheMappedPrefix(ulong address)
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var code = new UnmanagedPageFixture([0x20, 0x00, 0x40, 0xb9]); // ldr w0, [x1]
        MapHostPage(engine, CodeAddr, code.Pointer, Protection.Read | Protection.Exec);
        AllocateTestPage(engine, unchecked((uint)address) & LinuxConstants.PageMask, (byte)Protection.Read);
        engine.SelectArchitecture(GuestArchitecture.AArch64);
        engine.WriteArmRegister(0, 42);
        engine.WriteArmRegister(1, address);
        engine.InstructionPointer = CodeAddr;
        engine.Run(maxInsts: 1);

        Assert.Equal(EmuStatus.Fault, engine.Status);
        Assert.Equal(42ul, engine.ReadArmRegister(0));
        Assert.Equal((ulong)CodeAddr, engine.InstructionPointer);
    }
#endif

    [Fact]
    public void ResetDuringUnmappedBranchTarget_PreservesFaultAndDefersReclamation()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        const uint source = BudgetTestCodeBaseAddr;
        const uint missingSuccessor = source + LinuxConstants.PageSize;
        var page = AllocateTestPage(engine, source, (byte)(Protection.Read | Protection.Write | Protection.Exec));
        // JMP rel32 to the unmapped next page.
        Marshal.Copy(new byte[] { 0xE9, 0xFB, 0x0F, 0x00, 0x00 }, 0, page, 5);
        var resetDuringSuccessor = false;
        engine.FaultHandler = (cpu, addr, _) =>
        {
            if (addr == missingSuccessor && !resetDuringSuccessor)
            {
                resetDuringSuccessor = true;
                cpu.ResetAllCodeCache();
            }
            return false;
        };

        engine.Eip = source;
        var generationBefore = ReadCodeCacheStats(engine).CodeCacheGeneration;
        engine.Run(maxInsts: 16);
        Assert.True(resetDuringSuccessor);
        Assert.Equal(EmuStatus.Fault, engine.Status);
        Assert.Equal(missingSuccessor, engine.Eip);
        var faulted = ReadCodeCacheStats(engine);
        Assert.Equal(0, faulted.BlockCacheSize);
        Assert.Equal(1, faulted.AllBlocksCount);
        Assert.Equal(generationBefore, faulted.CodeCacheGeneration);

        engine.Run(maxInsts: 16);
        Assert.Equal(EmuStatus.Fault, engine.Status);
        Assert.Equal(missingSuccessor, engine.Eip);
        var reclaimed = ReadCodeCacheStats(engine);
        Assert.Equal(generationBefore + 1, reclaimed.CodeCacheGeneration);
        Assert.Equal(0, reclaimed.AllBlocksCount);
        Assert.Equal(0ul, reclaimed.CodeCacheBytesRequested);
        Assert.Equal(faulted.CodeCacheFlushCount, reclaimed.CodeCacheFlushCount);
    }

    [Fact]
    public void MemoryFaultCallback_CannotReenterRunAndDefersExplicitReset()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var sibling = engine.Clone(true);
        const uint dataAddr = 0x00490000;
        InstallAbsoluteAlByteReader(engine, CodeAddr, dataAddr);
        var rejectedSame = false;
        var rejectedSibling = false;
        var rejectedStep = false;
        var rejectedResetMemory = false;
        var rejectedRebind = false;
        var rejectedDestroy = false;
        using var replacement = MmuHandle.CreateEmpty();
        engine.FaultHandler = (cpu, addr, _) =>
        {
            if (addr != dataAddr) return false;
            try { cpu.Run(); }
            catch (InvalidOperationException) { rejectedSame = true; }
            try { sibling.Run(); }
            catch (InvalidOperationException) { rejectedSibling = true; }
            try { cpu.Step(); }
            catch (InvalidOperationException) { rejectedStep = true; }
            try { sibling.ResetMemory(); }
            catch (InvalidOperationException) { rejectedResetMemory = true; }
            try { cpu.ReplaceMmu(replacement); }
            catch (InvalidOperationException) { rejectedRebind = true; }
            try { cpu.Dispose(); }
            catch (InvalidOperationException) { rejectedDestroy = true; }
            sibling.ResetAllCodeCache();
            var page = AllocateTestPage(cpu, dataAddr, (byte)(Protection.Read | Protection.Write));
            Marshal.WriteByte(page, 0x5A);
            return true;
        };

        engine.Eip = CodeAddr;
        var generationBefore = ReadCodeCacheStats(engine).CodeCacheGeneration;
        engine.Run(CodeAddr + 5, 16);
        Assert.True(rejectedSame);
        Assert.True(rejectedSibling);
        Assert.True(rejectedStep);
        Assert.True(rejectedResetMemory);
        Assert.True(rejectedRebind);
        Assert.True(rejectedDestroy);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal((uint)0x5A, engine.RegRead(Reg.EAX) & 0xFF);
        Assert.Equal(generationBefore, ReadCodeCacheStats(engine).CodeCacheGeneration);

        engine.Eip = CodeAddr;
        engine.Run(CodeAddr + 5, 16);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.True(ReadCodeCacheStats(engine).CodeCacheGeneration > generationBefore);
    }

    [Fact]
    public void SharedClone_ResetCodeCacheByRange_AndMemUnmap_InvalidateSharedCore()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        InstallSimpleCode(parent);
        WarmSimpleCode(parent);

        using var child = parent.Clone(true);
        child.ResetCodeCacheByRange(CodeAddr, 1);
        Assert.Equal(0, ReadCodeCacheStats(parent).BlockCacheSize);

        WarmSimpleCode(parent);
        Assert.True(ReadCodeCacheStats(child).BlockCacheSize > 0);

        child.MemUnmap(CodeAddr, LinuxConstants.PageSize);

        Assert.Equal(0, ReadCodeCacheStats(parent).BlockCacheSize);
        Assert.False(parent.HasMappedPage(CodeAddr, 1));
        Assert.False(child.HasMappedPage(CodeAddr, 1));
    }

    [Fact]
    public void SyncEngineBeforeRun_ReplaysPendingCodeCacheInvalidation()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        mm.BindOrAssertAddressSpaceHandle(parent);
        InstallSimpleCode(parent);
        WarmSimpleCode(parent);

        using var child = parent.Clone(true);
        mm.BindOrAssertAddressSpaceHandle(child);

        ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, parent);
        ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, child);
        Assert.True(ReadCodeCacheStats(parent).BlockCacheSize > 0);

        var sequence = mm.BumpCodeCacheSequence();
        mm.RecordCodeCacheResetRange(sequence, CodeAddr, (uint)SimpleCode.Length);
        Assert.True(child.AddressSpaceCodeCacheSequenceSeen < sequence);

        ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, child);

        Assert.Equal(sequence, mm.CurrentCodeCacheSequence);
        Assert.Equal(sequence, child.AddressSpaceCodeCacheSequenceSeen);
        Assert.Equal(0, ReadCodeCacheStats(parent).BlockCacheSize);
    }

    [Fact]
    public void SharedClone_SmcRearmFlushesSiblingWriteTlbBeforeRun()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        using var codePage = new UnmanagedPageFixture(IncEaxTwice());

        const uint rwAddr = 0x00412000;
        const uint rxAddr = 0x00413000;
        const uint writerAddr = 0x00414000;
        MapHostPage(parent, rwAddr, codePage.Pointer, Protection.Read | Protection.Write);
        MapHostPage(parent, rxAddr, codePage.Pointer, Protection.Read | Protection.Exec);
        InstallAbsoluteAlByteWriter(parent, writerAddr, rwAddr);

        using var child = parent.Clone(true);
        Assert.Equal(parent.CurrentMmuIdentity, child.CurrentMmuIdentity);

        RunAbsoluteAlByteWriter(child, writerAddr, 0x40);
        Assert.Equal(1, ReadCodeCacheStats(parent).BlockCacheSize);
        Assert.False(child.HasSlowWrite(rwAddr));

        RunPair(parent, rxAddr, 10, 12);
        Assert.Equal(2, ReadCodeCacheStats(parent).BlockCacheSize);
        Assert.True(child.HasSlowWrite(rwAddr));

        RunAbsoluteAlByteWriter(child, writerAddr, 0x48);
        Assert.Equal(1, ReadCodeCacheStats(parent).BlockCacheSize);
        Assert.False(child.HasSlowWrite(rwAddr));

        RunPair(parent, rxAddr, 10, 10);
    }

    [Fact]
    public void SharedClone_SmcRearmFlushesSiblingWriteTlbBeforeStep()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        using var codePage = new UnmanagedPageFixture(IncEaxTwice());

        const uint rwAddr = 0x00415000;
        const uint rxAddr = 0x00416000;
        const uint writerAddr = 0x00417000;
        MapHostPage(parent, rwAddr, codePage.Pointer, Protection.Read | Protection.Write);
        MapHostPage(parent, rxAddr, codePage.Pointer, Protection.Read | Protection.Exec);
        InstallAbsoluteAlByteWriter(parent, writerAddr, rwAddr);

        using var child = parent.Clone(true);
        Assert.Equal(parent.CurrentMmuIdentity, child.CurrentMmuIdentity);

        StepAbsoluteAlByteWriter(child, writerAddr, 0x40);
        Assert.Equal(0, ReadCodeCacheStats(parent).BlockCacheSize);
        Assert.False(child.HasSlowWrite(rwAddr));

        RunPair(parent, rxAddr, 10, 12);
        Assert.Equal(1, ReadCodeCacheStats(parent).BlockCacheSize);
        Assert.True(child.HasSlowWrite(rwAddr));

        StepAbsoluteAlByteWriter(child, writerAddr, 0x48);
        Assert.Equal(0, ReadCodeCacheStats(parent).BlockCacheSize);
        Assert.False(child.HasSlowWrite(rwAddr));

        RunPair(parent, rxAddr, 10, 10);
    }

    [Fact]
    public void SharedClone_FaultDrivenPrivateRemap_MustFlushSiblingReadTlb()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        mm.BindOrAssertAddressSpaceHandle(parent);
        parent.FaultHandler =
            (engine, addr, isWrite) => mm.HandleFaultDetailed(addr, isWrite, engine) == FaultResult.Handled;
        parent.PageFaultResolver =
            (addr, isWrite) => mm.HandleFaultDetailed(addr, isWrite, parent) == FaultResult.Handled;

        using var child = parent.Clone(true);
        mm.BindOrAssertAddressSpaceHandle(child);
        child.FaultHandler =
            (engine, addr, isWrite) => mm.HandleFaultDetailed(addr, isWrite, engine) == FaultResult.Handled;
        child.PageFaultResolver =
            (addr, isWrite) => mm.HandleFaultDetailed(addr, isWrite, child) == FaultResult.Handled;

        const uint addr = 0x00419000;
        Assert.Equal(addr,
            mm.Mmap(addr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "shared-remap-stale-read",
                parent));

        // Align both attachments to the current code-cache sequence first so the later SyncEngineBeforeRun call
        // only observes the fault-driven remap, not the original mmap.
        ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, parent);
        ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, child);

        var read = new byte[1];
        Assert.True(parent.CopyFromUser(addr, read));
        Assert.Equal(0, read[0]);
        Assert.True(mm.PageMapping.TryGet(addr, out var zeroPage));
        Assert.NotEqual(IntPtr.Zero, zeroPage);

        var stableSeq = mm.CurrentCodeCacheSequence;
        Assert.True(child.CopyToUser(addr, new[] { (byte)0x5A }));
        Assert.Equal(stableSeq, mm.CurrentCodeCacheSequence);

        var vma = Assert.Single(mm.VMAs);
        var pageIndex = vma.GetPageIndex(addr);
        var privatePage = vma.VmAnonVma!.GetPage(pageIndex);
        Assert.NotEqual(IntPtr.Zero, privatePage);
        Assert.NotEqual(zeroPage, privatePage);
        Assert.True(mm.PageMapping.TryGet(addr, out var remappedPage));
        Assert.Equal(privatePage, remappedPage);

        // Today's managed pre-run sync keys off code-cache sequence. The fault-driven remap above never bumped it,
        // so this remains a no-op and would leave the sibling's read TLB stale if native shootdown is missing.
        ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, parent);

        Assert.True(parent.CopyFromUser(addr, read));
        Assert.Equal((byte)0x5A, read[0]);
    }

    [Fact]
    public void SharedClone_FaultDrivenPrivateRemap_GuestRunMustFlushSiblingReadTlb()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        mm.BindOrAssertAddressSpaceHandle(parent);
        parent.FaultHandler =
            (engine, addr, isWrite) => mm.HandleFaultDetailed(addr, isWrite, engine) == FaultResult.Handled;
        parent.PageFaultResolver =
            (addr, isWrite) => mm.HandleFaultDetailed(addr, isWrite, parent) == FaultResult.Handled;

        using var child = parent.Clone(true);
        mm.BindOrAssertAddressSpaceHandle(child);
        child.FaultHandler =
            (engine, addr, isWrite) => mm.HandleFaultDetailed(addr, isWrite, engine) == FaultResult.Handled;
        child.PageFaultResolver =
            (addr, isWrite) => mm.HandleFaultDetailed(addr, isWrite, child) == FaultResult.Handled;

        const uint dataAddr = 0x0041A000;
        const uint readerAddr = 0x0041B000;
        const uint writerAddr = 0x0041C000;
        Assert.Equal(dataAddr,
            mm.Mmap(dataAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "shared-remap-guest-run",
                parent));
        InstallAbsoluteAlByteReader(parent, readerAddr, dataAddr);
        InstallAbsoluteAlByteWriter(parent, writerAddr, dataAddr);

        ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, parent);
        ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, child);

        RunAbsoluteAlByteReader(parent, readerAddr, 0x00);
        Assert.True(mm.PageMapping.TryGet(dataAddr, out var zeroPage));
        Assert.NotEqual(IntPtr.Zero, zeroPage);

        var stableSeq = mm.CurrentCodeCacheSequence;
        RunAbsoluteAlByteWriter(child, writerAddr, 0x5A);
        Assert.Equal(stableSeq, mm.CurrentCodeCacheSequence);

        var vma = Assert.Single(mm.VMAs);
        var pageIndex = vma.GetPageIndex(dataAddr);
        var privatePage = vma.VmAnonVma!.GetPage(pageIndex);
        Assert.NotEqual(IntPtr.Zero, privatePage);
        Assert.NotEqual(zeroPage, privatePage);
        Assert.True(mm.PageMapping.TryGet(dataAddr, out var remappedPage));
        Assert.Equal(privatePage, remappedPage);

        ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, parent);

        RunAbsoluteAlByteReader(parent, readerAddr, 0x5A);
    }

    [Fact]
    public void SharedClone_InterveningSiblingPublish_MustNotSkipUnconsumedShootdown()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        mm.BindOrAssertAddressSpaceHandle(parent);
        parent.FaultHandler =
            (engine, addr, isWrite) => mm.HandleFaultDetailed(addr, isWrite, engine) == FaultResult.Handled;
        parent.PageFaultResolver =
            (addr, isWrite) => mm.HandleFaultDetailed(addr, isWrite, parent) == FaultResult.Handled;

        using var child = parent.Clone(true);
        mm.BindOrAssertAddressSpaceHandle(child);
        child.FaultHandler =
            (engine, addr, isWrite) => mm.HandleFaultDetailed(addr, isWrite, engine) == FaultResult.Handled;
        child.PageFaultResolver =
            (addr, isWrite) => mm.HandleFaultDetailed(addr, isWrite, child) == FaultResult.Handled;

        const uint dataAddr = 0x0041A000;
        const uint otherAddr = 0x0041D000;
        const uint readerAddr = 0x0041B000;
        const uint writerAddr = 0x0041C000;
        const uint otherWriterAddr = 0x0041E000;
        Assert.Equal(dataAddr,
            mm.Mmap(dataAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "shootdown-order-data",
                parent));
        Assert.Equal(otherAddr,
            mm.Mmap(otherAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "shootdown-order-other",
                parent));

        InstallAbsoluteAlByteReader(parent, readerAddr, dataAddr);
        InstallAbsoluteAlByteWriter(parent, writerAddr, dataAddr);
        InstallAbsoluteAlByteWriter(parent, otherWriterAddr, otherAddr);

        ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, parent);
        ProcessAddressSpaceSync.SyncEngineBeforeRun(mm, child);

        RunAbsoluteAlByteReader(parent, readerAddr, 0x00);

        // The child remaps dataAddr, publishing a shootdown the parent has not
        // consumed yet. Populating an unrelated page through the parent then
        // must not advance the parent's read cursor past that event.
        RunAbsoluteAlByteWriter(child, writerAddr, 0x5A);
        RunAbsoluteAlByteWriter(parent, otherWriterAddr, 0x11);

        RunAbsoluteAlByteReader(parent, readerAddr, 0x5A);
    }

    [Theory]
    [InlineData(33u)]
    [InlineData(1024u)]
    [InlineData(1025u)]
    public void SharedClone_ReprotectRangeFlushesSiblingAfterAliasShootdown(uint pages)
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        using var codePage = new UnmanagedPageFixture(IncEaxTwice());

        const uint rangeStart = 0x00600000;
        const uint aliasAddr = rangeStart + LinuxConstants.PageSize;
        const uint writerAddr = 0x00410000;
        var rangeLength = pages * LinuxConstants.PageSize;
        var lastPage = rangeStart + rangeLength - LinuxConstants.PageSize;

        MapHostPage(parent, rangeStart, codePage.Pointer, Protection.Read | Protection.Exec);
        MapHostPage(parent, aliasAddr, codePage.Pointer, Protection.Read | Protection.Write);
        Assert.NotEqual(IntPtr.Zero,
            AllocateTestPage(parent, lastPage, (byte)(Protection.Read | Protection.Write)));
        InstallAbsoluteAlByteWriter(parent, writerAddr, lastPage);

        using var child = parent.Clone(true);
        RunPair(parent, rangeStart, 10, 12);
        Assert.True(child.HasSlowWrite(aliasAddr));
        RunAbsoluteAlByteWriter(child, writerAddr, 0x5A);

        // Dropping execute permission disarms the writable alias during the
        // range update. The sibling must also invalidate the range's last page.
        parent.MemProtect(rangeStart, rangeLength, (byte)Protection.Read);
        Assert.False(child.HasSlowWrite(aliasAddr));

        child.RegWrite(Reg.EAX, 0xA5);
        child.Eip = writerAddr;
        child.Run(writerAddr + 5, 16);
        Assert.Equal(EmuStatus.Fault, child.Status);

        Span<byte> result = stackalloc byte[1];
        Assert.True(parent.CopyFromUser(lastPage, result));
        Assert.Equal((byte)0x5A, result[0]);
    }

    [Fact]
    public void SamePageSelfModifyingRun_SecondPatchMustNotExecuteStaleTailBytes()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        const uint codeAddr = 0x00418000;
        using var codePage = new UnmanagedPageFixture(TwoSamePagePatchesThenTail(codeAddr));

        MapHostPage(engine, codeAddr, codePage.Pointer, Protection.Read | Protection.Write | Protection.Exec);

        engine.RegWrite(Reg.EAX, 0);
        engine.Eip = codeAddr;
        engine.Run(codeAddr + 16, 32);

        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(codeAddr + 16, engine.Eip);
        Assert.Equal((uint)0x42, engine.RegRead(Reg.EAX));
        Assert.Equal((byte)0x40, (byte)Marshal.ReadByte(codePage.Pointer, 14));
        Assert.Equal((byte)0x40, (byte)Marshal.ReadByte(codePage.Pointer, 15));
    }

    [Fact]
    public void ResetCodeCacheByRange_ReusesInvalidatedBlock_WhenCodeUnchanged()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        InstallSimpleCode(engine);
        WarmSimpleCode(engine);

        var initialBlockCount = engine.GetBlockCount();
        Assert.True(initialBlockCount > 0);

        engine.ResetCodeCacheByRange(CodeAddr, 1);
        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);

        WarmSimpleCode(engine);

        Assert.Equal(initialBlockCount, engine.GetBlockCount());
        Assert.Equal(1, ReadCodeCacheStats(engine).BlockCacheSize);
    }

    [Fact]
    public void ResetCodeCacheByRange_OnTrailingPage_InvalidatesCrossPageBlock()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        InstallCrossPageCode(engine);
        WarmSimpleCode(engine, CrossPageCodeAddr);

        var initialBlockCount = engine.GetBlockCount();
        Assert.True(initialBlockCount > 0);
        Assert.Equal(1, ReadCodeCacheStats(engine).BlockCacheSize);

        engine.ResetCodeCacheByRange(CrossPageCodeAddr + 1, 1);
        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);

        WarmSimpleCode(engine, CrossPageCodeAddr);

        Assert.Equal(initialBlockCount, engine.GetBlockCount());
        Assert.Equal(1, ReadCodeCacheStats(engine).BlockCacheSize);
    }

    [Fact]
    public void DetachAndReattach_PreservesOriginalCoreCodeCache()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        InstallSimpleCode(engine);
        WarmSimpleCode(engine);

        var warmedBlockCount = engine.GetBlockCount();
        var warmedStats = ReadCodeCacheStats(engine);
        Assert.True(warmedBlockCount > 0);
        Assert.True(warmedStats.BlockCacheSize > 0);

        using var detached = engine.DetachMmu();
        Assert.Equal(0, engine.GetBlockCount());
        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);

        engine.ReplaceMmu(detached);

        Assert.Equal(warmedBlockCount, engine.GetBlockCount());
        Assert.Equal(warmedStats.BlockCacheSize, ReadCodeCacheStats(engine).BlockCacheSize);
    }

    [Fact]
    public void ForkedMmu_BorrowsMappedPagesAndStartsWithAnEmptyCodeCache()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        InstallSimpleCode(parent);
        WarmSimpleCode(parent);
        Assert.True(parent.GetBlockCount() > 0);

        using var forked = parent.Clone(false);
        Assert.NotEqual(parent.CurrentMmuIdentity, forked.CurrentMmuIdentity);
        Assert.Equal(parent.GetPhysicalAddressSafe(CodeAddr, false), forked.GetPhysicalAddressSafe(CodeAddr, false));
        Assert.Equal(0, forked.GetBlockCount());
        Assert.Equal(0, ReadCodeCacheStats(forked).BlockCacheSize);
        WarmSimpleCode(forked);
        Assert.True(forked.GetBlockCount() > 0);
    }

    [Fact]
    public void MemProtect_RestoresAccessToTheSameBackingAtTheTopOfTheAddressSpace()
    {
        var runtime = new TestRuntimeFactory();
        using var backing = new UnmanagedPageFixture([0x5A]);
        using var engine = runtime.CreateEngine();
        const uint address = 0xFFFFF000;
        MapHostPage(engine, address, backing.Pointer, Protection.None);
        Assert.Equal(IntPtr.Zero, engine.GetPhysicalAddressSafe(address, false));
        var mappings = new X86Native.PageMapping[1];
        Assert.Equal(1, engine.CollectMappedPages(address, LinuxConstants.PageSize, mappings));
        Assert.Equal(backing.Pointer, mappings[0].HostPage);
        Assert.Equal(0, mappings[0].Perms);

        engine.MemProtect(address, LinuxConstants.PageSize, (byte)Protection.Read);
        Assert.Equal(backing.Pointer, engine.GetPhysicalAddressSafe(address, false));

        engine.MemUnmap(address, LinuxConstants.PageSize);
        Assert.Equal(0, engine.CollectMappedPages(address, LinuxConstants.PageSize, mappings));
        Assert.Equal((byte)0x5A, Marshal.ReadByte(backing.Pointer));
    }

    [Fact]
    public void DisposingSharedPeer_DoesNotCorruptSharedCodeCache()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        InstallSimpleCode(parent);
        WarmSimpleCode(parent);
        var warmedBlockCount = parent.GetBlockCount();

        using (var child = parent.Clone(true))
        {
            WarmSimpleCode(child);
            Assert.Equal(warmedBlockCount, child.GetBlockCount());
        }

        WarmSimpleCode(parent);

        Assert.Equal(EmuStatus.Stopped, parent.Status);
        Assert.Equal(warmedBlockCount, parent.GetBlockCount());
        Assert.True(ReadCodeCacheStats(parent).BlockCacheSize > 0);
    }

    [Fact]
    public void SharedClone_ResetMemory_ClearsMappingsAndSharedCodeCache()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        InstallSimpleCode(parent);
        WarmSimpleCode(parent);

        using var child = parent.Clone(true);
        child.ResetMemory();

        var stats = ReadCodeCacheStats(parent);
        Assert.Equal(0, stats.BlockCacheSize);
        Assert.Equal(0, stats.AllBlocksCount);
        Assert.Equal(0ul, stats.CodeCacheBytesRequested);
        Assert.False(parent.HasMappedPage(CodeAddr, 1));
        Assert.False(child.HasMappedPage(CodeAddr, 1));
    }

    [Fact]
    public void AddressSpaceHandle_BindsSharedClone_AndRejectsForkedMmu()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        mm.BindOrAssertAddressSpaceHandle(parent);

        using var shared = parent.Clone(true);
        mm.BindOrAssertAddressSpaceHandle(shared);

        using var forked = parent.Clone(false);
        var ex = Assert.Throws<InvalidOperationException>(() => mm.BindOrAssertAddressSpaceHandle(forked));
        Assert.Contains("does not match address-space MMU identity", ex.Message);
    }

    [Fact]
    public void AddressSpaceHandle_DetachFromSharedEngine_CreatesNewIdentity()
    {
        var runtime = new TestRuntimeFactory();
        using var parent = runtime.CreateEngine();
        var sharedMm = runtime.CreateAddressSpace();
        sharedMm.BindOrAssertAddressSpaceHandle(parent);
        var sharedIdentity = sharedMm.AddressSpaceIdentity;

        using var child = parent.Clone(true);
        Assert.Equal(sharedIdentity, child.CurrentMmuIdentity);

        var detachedMm = runtime.CreateAddressSpace();
        detachedMm.BindAddressSpaceHandle(ProcessAddressSpaceHandle.DetachFromSharedEngine(child));

        Assert.Equal(detachedMm.AddressSpaceIdentity, child.CurrentMmuIdentity);
        Assert.NotEqual(sharedIdentity, detachedMm.AddressSpaceIdentity);
        Assert.Equal(sharedIdentity, parent.CurrentMmuIdentity);
    }

    [Fact]
    public void ForkedClone_HostPageMappingsStartDisarmedUntilChildDecodes()
    {
        var runtime = new MemoryRuntimeContext();
        using var fixture = new TmpfsFileFixture(runtime, IncEaxTwice());
        using var parentEngine = new Engine(runtime);
        var parentMm = new VMAManager(runtime);
        parentMm.BindOrAssertAddressSpaceHandle(parentEngine);
        parentEngine.PageFaultResolver =
            (addr, isWrite) => parentMm.HandleFaultDetailed(addr, isWrite, parentEngine) == FaultResult.Handled;

        var rwFile = fixture.Open();
        var rxFile = fixture.Open();
        try
        {
            const uint rwAddr = 0x00410000;
            const uint rxAddr = 0x00411000;
            Assert.Equal(rwAddr,
                parentMm.Mmap(rwAddr, LinuxConstants.PageSize, Protection.Read | Protection.Write,
                    MapFlags.Shared | MapFlags.Fixed, rwFile, 0, "forked-clone-rw", parentEngine));
            Assert.Equal(rxAddr,
                parentMm.Mmap(rxAddr, LinuxConstants.PageSize, Protection.Read | Protection.Exec,
                    MapFlags.Shared | MapFlags.Fixed, rxFile, 0, "forked-clone-rx", parentEngine));
            Assert.True(parentMm.HandleFault(rwAddr, false, parentEngine));
            Assert.True(parentMm.HandleFault(rxAddr, false, parentEngine));

            RunPair(parentEngine, rxAddr, 10, 12);
            Assert.True(ReadCodeCacheStats(parentEngine).BlockCacheSize > 0);

            using var childEngine = parentEngine.Clone(false);
            var childMm = parentMm.Clone();
            childMm.BindOrAssertAddressSpaceHandle(childEngine);
            childMm.RebuildPageBindingsFromNative(childEngine, childMm.VMAs);
            childEngine.PageFaultResolver =
                (addr, isWrite) => childMm.HandleFaultDetailed(addr, isWrite, childEngine) == FaultResult.Handled;

            Assert.Equal(0, ReadCodeCacheStats(childEngine).BlockCacheSize);
            Assert.False(childEngine.HasSlowWrite(rwAddr));

            Assert.True(childEngine.CopyToUser(rwAddr, DecEaxTwice()));
            Assert.Equal(0, ReadCodeCacheStats(childEngine).BlockCacheSize);
            Assert.False(childEngine.HasSlowWrite(rwAddr));

            RunPair(childEngine, rxAddr, 10, 8);
            Assert.True(ReadCodeCacheStats(childEngine).BlockCacheSize > 0);
            Assert.True(childEngine.HasSlowWrite(rwAddr));

            Assert.True(childEngine.CopyToUser(rwAddr, IncEaxTwice()));
            Assert.Equal(0, ReadCodeCacheStats(childEngine).BlockCacheSize);
            Assert.False(childEngine.HasSlowWrite(rwAddr));

            RunPair(childEngine, rxAddr, 10, 12);
        }
        finally
        {
            rwFile.Close();
            rxFile.Close();
        }
    }

    [Fact]
    public void HostPageAlias_ReprotectDroppingExec_DisarmsSlowWriteWithoutInvalidatingLiveBlocks()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var codePage = new UnmanagedPageFixture(IncEaxTwice());

        const uint rwAddr = 0x00420000;
        const uint rxAddr = 0x00421000;
        MapHostPage(engine, rwAddr, codePage.Pointer, Protection.Read | Protection.Write);
        MapHostPage(engine, rxAddr, codePage.Pointer, Protection.Read | Protection.Exec);

        RunPair(engine, rxAddr, 10, 12);
        Assert.True(ReadCodeCacheStats(engine).BlockCacheSize > 0);
        Assert.True(engine.HasSlowWrite(rwAddr));

        engine.MemProtect(rxAddr, LinuxConstants.PageSize, (byte)Protection.Read);

        Assert.False(engine.HasSlowWrite(rwAddr));
        Assert.True(ReadCodeCacheStats(engine).BlockCacheSize > 0);

        Assert.True(engine.CopyToUser(rwAddr, DecEaxTwice()));
        Assert.False(engine.HasSlowWrite(rwAddr));
        Assert.True(ReadCodeCacheStats(engine).BlockCacheSize > 0);
    }

    [Fact]
    public void HostPageAlias_UnmappingExecAlias_DisarmsSlowWriteWithoutInvalidatingLiveBlocks()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var codePage = new UnmanagedPageFixture(IncEaxTwice());

        const uint rwAddr = 0x00422000;
        const uint rxAddr = 0x00423000;
        MapHostPage(engine, rwAddr, codePage.Pointer, Protection.Read | Protection.Write);
        MapHostPage(engine, rxAddr, codePage.Pointer, Protection.Read | Protection.Exec);

        RunPair(engine, rxAddr, 10, 12);
        Assert.True(ReadCodeCacheStats(engine).BlockCacheSize > 0);
        Assert.True(engine.HasSlowWrite(rwAddr));

        engine.MemUnmap(rxAddr, LinuxConstants.PageSize);

        Assert.False(engine.HasSlowWrite(rwAddr));
        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);

        Assert.True(engine.CopyToUser(rwAddr, DecEaxTwice()));
        Assert.False(engine.HasSlowWrite(rwAddr));
        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);
    }

    [Fact]
    public void HostPageAlias_RemapWritableAliasToDifferentHostPage_DisarmsOldExecCoupling()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var codePage = new UnmanagedPageFixture(IncEaxTwice());
        using var replacementPage = new UnmanagedPageFixture([0x90, 0x90]);

        const uint rwAddr = 0x00424000;
        const uint rxAddr = 0x00425000;
        MapHostPage(engine, rwAddr, codePage.Pointer, Protection.Read | Protection.Write);
        MapHostPage(engine, rxAddr, codePage.Pointer, Protection.Read | Protection.Exec);

        RunPair(engine, rxAddr, 10, 12);
        Assert.True(ReadCodeCacheStats(engine).BlockCacheSize > 0);
        Assert.True(engine.HasSlowWrite(rwAddr));

        MapHostPage(engine, rwAddr, replacementPage.Pointer, Protection.Read | Protection.Write);

        Assert.False(engine.HasSlowWrite(rwAddr));
        Assert.True(ReadCodeCacheStats(engine).BlockCacheSize > 0);

        Assert.True(engine.CopyToUser(rwAddr, new byte[] { 0xCC }));
        Assert.False(engine.HasSlowWrite(rwAddr));
        Assert.True(ReadCodeCacheStats(engine).BlockCacheSize > 0);

        RunPair(engine, rxAddr, 10, 12);
    }

    [Fact]
    public void CodeCacheInvalidation_SupportsHostPageSetSpillAndDedup()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        using var pages = new UnmanagedPageArrayFixture(6, static _ => IncEaxTwice());

        const uint baseAddr = 0x00430000;
        for (var i = 0; i < pages.Count; i++)
        {
            MapHostPage(engine, baseAddr + (uint)(i * LinuxConstants.PageSize), pages[i], Protection.Read | Protection.Exec);
            RunPair(engine, baseAddr + (uint)(i * LinuxConstants.PageSize), 10, 12);
        }

        Assert.Equal(pages.Count, ReadCodeCacheStats(engine).BlockCacheSize);

        engine.ResetCodeCacheByRange(baseAddr, (uint)(pages.Count * LinuxConstants.PageSize));
        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);

        for (var i = 0; i < pages.Count; i++)
            RunPair(engine, baseAddr + (uint)(i * LinuxConstants.PageSize), 10, 12);

        Span<nint> hostPages = stackalloc nint[8];
        for (var i = 0; i < pages.Count; i++)
            hostPages[i] = pages[i];
        hostPages[6] = pages[4];
        hostPages[7] = pages[4];

        engine.InvalidateCodeCacheHostPages(hostPages);
        Assert.Equal(0, ReadCodeCacheStats(engine).BlockCacheSize);
    }

    [Fact]
    public void HostPageSet_DedupsFifthInsertedPageAfterSpill()
    {
        using var pages = new UnmanagedPageArrayFixture(5, static _ => IncEaxTwice());

        Span<nint> hostPages = stackalloc nint[6];
        for (var i = 0; i < pages.Count; i++)
            hostPages[i] = pages[i];
        hostPages[5] = pages[4];

        Assert.Equal(5, X86Native.DebugHostPageSetUniqueCount(hostPages));
    }

    private void InstallSimpleCode(Engine engine)
    {
        InstallSimpleCode(engine, CodeAddr);
    }

    private void InstallSimpleCode(Engine engine, uint addr)
    {
        var perms = (byte)(Protection.Read | Protection.Write | Protection.Exec);
        var page = AllocateTestPage(engine, addr, perms);
        Assert.NotEqual(IntPtr.Zero, page);
        Marshal.Copy(SimpleCode, 0, page, SimpleCode.Length);
    }

    private void InstallDirectJumpCode(Engine engine, uint addr)
    {
        var perms = (byte)(Protection.Read | Protection.Write | Protection.Exec);
        var page = AllocateTestPage(engine, addr, perms);
        Assert.NotEqual(IntPtr.Zero, page);
        // INC EAX; JMP target; DEC EAX (skipped); target: INC EAX; INC EAX.
        byte[] code = [0x40, 0xEB, 0x01, 0x48, 0x40, 0x40];
        Marshal.Copy(code, 0, page, code.Length);
    }

    private void InstallCrossPageCode(Engine engine)
    {
        var perms = (byte)(Protection.Read | Protection.Write | Protection.Exec);
        var firstPage = AllocateTestPage(engine, CodeAddr, perms);
        var secondPage = AllocateTestPage(engine, CodeAddr + LinuxConstants.PageSize, perms);
        Assert.NotEqual(IntPtr.Zero, firstPage);
        Assert.NotEqual(IntPtr.Zero, secondPage);

        Marshal.WriteByte(firstPage, LinuxConstants.PageSize - 1, SimpleCode[0]);
        Marshal.WriteByte(secondPage, 0, SimpleCode[1]);
    }

    private static void WarmSimpleCode(Engine engine)
    {
        WarmSimpleCode(engine, CodeAddr);
    }

    private static void WarmSimpleCode(Engine engine, uint addr)
    {
        engine.Eip = addr;
        for (var attempt = 0; attempt < 16; ++attempt)
        {
            engine.Run(addr + (uint)SimpleCode.Length, 16);
            if (engine.Status != EmuStatus.CachePressure) break;
        }
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(addr + (uint)SimpleCode.Length, engine.Eip);
    }

    private void WarmUniqueSimpleBlocks(Engine engine, uint baseAddr, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var addr = baseAddr + (uint)(i * LinuxConstants.PageSize);
            InstallSimpleCode(engine, addr);
            WarmSimpleCode(engine, addr);
        }
    }

    private static byte[] IncEaxTwice()
    {
        return [0x40, 0x40];
    }

    private static byte[] DecEaxTwice()
    {
        return [0x48, 0x48];
    }

    private static byte[] CrossPageIncEaxTwicePage(int pageIndex)
    {
        var bytes = new byte[LinuxConstants.PageSize];
        if (pageIndex == 0)
            bytes[LinuxConstants.PageSize - 1] = 0x40;
        else if (pageIndex == 1)
            bytes[0] = 0x40;
        return bytes;
    }

    private static byte[] TwoSamePagePatchesThenTail(uint addr)
    {
        byte[] code = new byte[16];
        code[0] = 0xB0; // mov al, 0x40
        code[1] = 0x40;
        code[2] = 0xA2; // mov [moffs8], al
        BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(3, 4), addr + 14);
        code[7] = 0xA2; // mov [moffs8], al
        BinaryPrimitives.WriteUInt32LittleEndian(code.AsSpan(8, 4), addr + 15);
        code[12] = 0x90; // nop
        code[13] = 0x90; // nop
        code[14] = 0x48; // dec eax, patched to inc eax
        code[15] = 0x48; // dec eax, patched to inc eax
        return code;
    }

    private void InstallAbsoluteAlByteWriter(Engine engine, uint addr, uint targetAddr)
    {
        var perms = (byte)(Protection.Read | Protection.Write | Protection.Exec);
        var page = AllocateTestPage(engine, addr, perms);
        Assert.NotEqual(IntPtr.Zero, page);

        Span<byte> code = stackalloc byte[5];
        code[0] = 0xA2; // mov [moffs8], al
        BinaryPrimitives.WriteUInt32LittleEndian(code[1..], targetAddr);
        Assert.True(engine.CopyToUser(addr, code));
    }

    private void InstallAbsoluteAlByteReader(Engine engine, uint addr, uint targetAddr)
    {
        var perms = (byte)(Protection.Read | Protection.Write | Protection.Exec);
        var page = AllocateTestPage(engine, addr, perms);
        Assert.NotEqual(IntPtr.Zero, page);

        Span<byte> code = stackalloc byte[5];
        code[0] = 0xA0; // mov al, [moffs8]
        BinaryPrimitives.WriteUInt32LittleEndian(code[1..], targetAddr);
        Assert.True(engine.CopyToUser(addr, code));
    }

    private static void RunAbsoluteAlByteWriter(Engine engine, uint addr, byte value)
    {
        engine.RegWrite(Reg.EAX, value);
        engine.Eip = addr;
        engine.Run(addr + 5, 16);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(addr + 5, engine.Eip);
    }

    private static void RunAbsoluteAlByteReader(Engine engine, uint addr, byte expectedValue)
    {
        engine.RegWrite(Reg.EAX, 0);
        engine.Eip = addr;
        engine.Run(addr + 5, 16);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(addr + 5, engine.Eip);
        Assert.Equal((uint)expectedValue, engine.RegRead(Reg.EAX));
    }

    private static void StepAbsoluteAlByteWriter(Engine engine, uint addr, byte value)
    {
        engine.RegWrite(Reg.EAX, value);
        engine.Eip = addr;
        var stepResult = engine.Step();
        Assert.NotEqual((int)EmuStatus.Fault, stepResult);
        Assert.Equal(addr + 5, engine.Eip);
    }

    private static void MapHostPage(Engine engine, uint addr, nint hostPage, Protection perms)
    {
        Assert.True(engine.MemMapHostPage(addr, hostPage, (byte)perms));
    }

    private static void RunPair(Engine engine, uint codeAddr, uint initialEax, uint expectedEax)
    {
        engine.RegWrite(Reg.EAX, initialEax);
        engine.Eip = codeAddr;
        engine.Run(codeAddr + 2, 16);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(codeAddr + 2, engine.Eip);
        Assert.Equal(expectedEax, engine.RegRead(Reg.EAX));
    }

    private static ulong RunSingleBlock(Engine engine, uint start, uint end)
    {
        engine.Eip = start;
        engine.Run(end, 32);
        Assert.Equal(EmuStatus.Stopped, engine.Status);
        Assert.Equal(end, engine.Eip);
        var stats = ReadCodeCacheStats(engine);
        Assert.Equal(1, stats.BlockCacheSize);
        Assert.True(stats.CodeCacheBytesRequested > 0);
        return stats.CodeCacheBytesRequested;
    }

    private static CodeCacheStats ReadCodeCacheStats(Engine engine)
    {
        var json = engine.DumpStats();
        Assert.False(string.IsNullOrEmpty(json));

        using var doc = JsonDocument.Parse(json!);
        var root = doc.RootElement;
        return new CodeCacheStats(
            root.GetProperty("all_blocks_count").GetInt32(),
            root.GetProperty("block_cache_size").GetInt32(),
            root.GetProperty("page_to_blocks_size").GetInt32(),
            root.GetProperty("code_cache_bytes_requested").GetUInt64(),
            root.GetProperty("code_cache_limit_bytes").GetUInt64(),
            root.GetProperty("code_cache_flush_count").GetUInt64(),
            root.GetProperty("code_cache_generation").GetUInt64());
    }

    private readonly record struct CodeCacheStats(int AllBlocksCount, int BlockCacheSize, int PageToBlocksSize,
        ulong CodeCacheBytesRequested, ulong CodeCacheLimitBytes, ulong CodeCacheFlushCount, ulong CodeCacheGeneration);

    private sealed class TmpfsFileFixture : IDisposable
    {
        private readonly SuperBlock _superBlock;
        private readonly Dentry _root;

        public TmpfsFileFixture(MemoryRuntimeContext memoryContext, byte[] contents)
        {
            var fsType = new FileSystemType
            {
                Name = "tmpfs",
                Factory = static _ => new Tmpfs(),
                FactoryWithContext = static (_, memoryContext) => new Tmpfs(memoryContext: memoryContext)
            };
            _superBlock = fsType.CreateAnonymousFileSystem(memoryContext).ReadSuper(fsType, 0, "tmp", null);
            _root = _superBlock.Root;
            Dentry = new Dentry(FsName.FromString("engine-mmu-transfer.bin"), null, _root, _superBlock);
            _root.Inode!.Create(Dentry, 0x1B6, 0, 0);

            var file = Open();
            try
            {
                Assert.Equal(contents.Length, Dentry.Inode!.WriteFromHost(null, file, contents, 0));
            }
            finally
            {
                file.Close();
            }
        }

        public Dentry Dentry { get; }

        public LinuxFile Open()
        {
            return new LinuxFile(Dentry, FileFlags.O_RDWR, null!);
        }

        public void Dispose()
        {
        }
    }

    private sealed class UnmanagedPageFixture : IDisposable
    {
        public UnmanagedPageFixture(byte[] contents)
        {
            Pointer = Marshal.AllocHGlobal(LinuxConstants.PageSize);
            var buffer = new byte[LinuxConstants.PageSize];
            Array.Copy(contents, buffer, Math.Min(contents.Length, buffer.Length));
            Marshal.Copy(buffer, 0, Pointer, buffer.Length);
        }

        public nint Pointer { get; private set; }

        public void Dispose()
        {
            if (Pointer == IntPtr.Zero) return;
            Marshal.FreeHGlobal(Pointer);
            Pointer = IntPtr.Zero;
        }
    }

    private sealed class UnmanagedPageArrayFixture : IDisposable
    {
        private readonly UnmanagedPageFixture[] _pages;

        public UnmanagedPageArrayFixture(int count, Func<int, byte[]> factory)
        {
            _pages = new UnmanagedPageFixture[count];
            for (var i = 0; i < count; i++)
                _pages[i] = new UnmanagedPageFixture(factory(i));
        }

        public int Count => _pages.Length;

        public nint this[int index] => _pages[index].Pointer;

        public void Dispose()
        {
            foreach (var page in _pages)
                page.Dispose();
        }
    }

    private sealed class MappedPageFixture : IDisposable
    {
        private readonly Dentry _fileDentry;
        private readonly Mount _mount;
        private readonly Dentry _root;
        private readonly TestSuperBlock _sb;

        public MappedPageFixture()
        {
            _sb = new TestSuperBlock();
            var rootInode = new TestInode(_sb);
            _root = new Dentry(FsName.Empty, rootInode, null, _sb);
            _sb.Root = _root;

            Inode = new TrackingMappedPageInode(_sb);
            _fileDentry = new Dentry(FsName.FromBytes("mapped"u8), Inode, _root, _sb);
            _mount = new Mount(_sb, _root);
            File = new LinuxFile(_fileDentry, FileFlags.O_RDONLY, _mount);
            Vma = new VmArea
            {
                Start = 0x40000000,
                End = 0x40001000,
                Perms = Protection.Read,
                Flags = MapFlags.Shared,
                FileMapping = new VmaFileMapping(File),
                Offset = 0,
                VmPgoff = 0,
                Name = "mapped-test",
                VmMapping = null,
                VmAnonVma = null
            };
        }

        public TrackingMappedPageInode Inode { get; }
        public LinuxFile File { get; }
        public VmArea Vma { get; }

        public void Dispose()
        {
            Vma.FileMapping?.Release();
            _mount.Put();
            Inode.DisposePage();
        }
    }

    private sealed class TrackingMappedPageInode : TestInode
    {
        private readonly IntPtr _ptr = Marshal.AllocHGlobal(LinuxConstants.PageSize);

        public TrackingMappedPageInode(SuperBlock sb) : base(sb)
        {
        }

        public int DisposeCount { get; private set; }

        public void DisposePage()
        {
            Marshal.FreeHGlobal(_ptr);
        }

        public override bool TryAcquireMappedPageHandle(LinuxFile? linuxFile, long pageIndex, long absoluteFileOffset,
            bool writable, out BackingPageHandle backingPageHandle)
        {
            _ = linuxFile;
            _ = pageIndex;
            _ = absoluteFileOffset;
            _ = writable;
            backingPageHandle = BackingPageHandle.CreateOwned(_ptr, this, 1);
            return true;
        }

        protected internal override void ReleaseMappedPageHandle(long releaseToken)
        {
            Assert.Equal(1, releaseToken);
            DisposeCount++;
        }
    }

    private sealed class TestSuperBlock : SuperBlock
    {
        public TestSuperBlock() : base(null, new MemoryRuntimeContext())
        {
        }
    }

    private class TestInode : Inode
    {
        public TestInode(SuperBlock sb)
        {
            SuperBlock = sb;
            Type = InodeType.File;
            Mode = 0x1A4;
            sb.EnsureInodeTracked(this);
        }

        public override bool SupportsMmap => true;
    }
}
