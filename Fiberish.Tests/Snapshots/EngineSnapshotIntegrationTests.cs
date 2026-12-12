using Fiberish.Core;
using Fiberish.Auth.Permission;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.X86.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Snapshots;

public sealed class EngineSnapshotIntegrationTests
{
    private const ulong Code = 0x10000;
    private const ulong Data = 0x20000;
    private const ulong Page = LinuxConstants.PageSize;

    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
    public void FreshEngineContinuesGuestInstructionsAndRetainsSparseMemory(GuestArchitecture architecture)
    {
        using var image = new MemoryStream();
        using (var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false))
        {
            var cpu = source.Engine;
            cpu.SelectArchitecture(architecture);
            // i386: inc eax; inc eax. AArch64: add x0,x0,#1; add x0,x0,#1.
            byte[] program = architecture == GuestArchitecture.I386
                ? [0x40, 0x40]
                : [0x00, 0x04, 0x00, 0x91, 0x00, 0x04, 0x00, 0x91];
            Map(source, Code, Page, Protection.Read | Protection.Write | Protection.Exec);
            Map(source, Data, 64 * Page, Protection.Read | Protection.Write);
            Assert.True(cpu.CopyToUser(Code, program));
            Assert.True(cpu.CopyToUser(Data + 7, [42]));
            Assert.True(cpu.CopyToUser(Data + 63 * Page + 8, [99]));
            cpu.InstructionPointer = Code;
            cpu.StackPointer = Data + 60 * Page;
            if (cpu.IsAArch64)
            {
                cpu.WriteArmRegister(0, 40);
                cpu.WriteArmRegister(33, Data + 16); // TPIDR_EL0
                cpu.WriteArmRegister(65, 0x8877665544332211UL); // high half of V0
            }
            else
            {
                cpu.RegWrite(Reg.EAX, 40);
                cpu.SetSegBase(Seg.GS, (uint)Data + 16);
            }
            ulong step = cpu.IsAArch64 ? 4UL : 1UL;
            cpu.Run(Code + step, 1);
            Assert.Equal(Code + step, cpu.InstructionPointer);
            Assert.Equal(41UL, cpu.ReturnValue);
            var snapshot = EngineSnapshotCodec.Capture(cpu, source.Memory);
            Assert.True(snapshot.Mappings.Sum(m => m.Pages.Count) < 10);
            snapshot.Write(image);
        }
        image.Position = 0;
        using var restored = EngineSnapshotCodec.Restore(EngineSnapshot.Read(image));
        var target = restored.Engine;
        Assert.Equal(architecture, target.Architecture);
        Assert.Equal(41UL, target.ReturnValue);
        Assert.Equal(Data + 60 * Page, target.StackPointer);
        if (target.IsAArch64)
        {
            Assert.Equal(Data + 16, target.ReadArmRegister(33));
            Assert.Equal(0x8877665544332211UL, target.ReadArmRegister(65));
        }
        else Assert.Equal((uint)Data + 16, target.GetSegBase(Seg.GS));
        target.Run(Code + (target.IsAArch64 ? 8UL : 2UL), 1);
        Assert.Equal(42UL, target.ReturnValue);
        Assert.Equal(42, ReadByte(target, Data + 7));
        Assert.Equal(99, ReadByte(target, Data + 63 * Page + 8));
        Assert.Equal(0, ReadByte(target, Data + 32 * Page));
    }

    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
    public void CpuOnlyCheckpointRestoresIndependentThreadRegisters(GuestArchitecture architecture)
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        source.Engine.SelectArchitecture(architecture);
        target.Engine.SelectArchitecture(architecture);
        source.Engine.InstructionPointer = Code;
        source.Engine.StackPointer = Data;
        if (architecture == GuestArchitecture.AArch64)
        {
            source.Engine.WriteArmRegister(0, 42);
            target.Engine.WriteArmRegister(0, 9);
        }
        else
        {
            source.Engine.RegWrite(Reg.EAX, 42);
            target.Engine.RegWrite(Reg.EAX, 9);
        }
        var state = EngineSnapshotCodec.CaptureCpu(source.Engine);
        Assert.Empty(state.Mappings);
        EngineSnapshotCodec.RestoreCpu(target.Engine, state);
        Assert.Equal(42UL, target.Engine.ReturnValue);
        Assert.Equal(Code, target.Engine.InstructionPointer);
        Assert.Equal(Data, target.Engine.StackPointer);
        Assert.Empty(target.Memory.VMAs);
        state.Registers = [];
        Assert.Throws<InvalidDataException>(() => EngineSnapshotCodec.RestoreCpu(target.Engine, state));
        Assert.Equal(42UL, target.Engine.ReturnValue);
    }

    [Theory]
    [InlineData(GuestArchitecture.I386)]
    [InlineData(GuestArchitecture.AArch64)]
    public void RunnableThreadsRestoreIntoFreshRuntimeAndContinueIndependently(GuestArchitecture architecture)
    {
        using var image = new MemoryStream();
        using (var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false))
        using (var scheduler = new KernelScheduler())
        {
            source.Syscalls.MountRootHostfs(".");
            source.Engine.SelectArchitecture(architecture);
            var layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024, 8 * 1024 * 1024), new byte[24]);
            source.Memory.Layout = architecture == GuestArchitecture.AArch64 ? layout.WithAArch64AddressLimit() : layout;
            Map(source, Code, Page, Protection.Read | Protection.Write | Protection.Exec);
            byte[] program = architecture == GuestArchitecture.I386 ? [0x40, 0x40] : [0x00, 0x04, 0x00, 0x91, 0x00, 0x04, 0x00, 0x91];
            Assert.True(source.Engine.CopyToUser(Code, program));
            var pid = scheduler.AllocateTaskId(); scheduler.SetInitPid(pid);
            var process = new Fiberish.Core.Process(pid, source.Memory, source.Syscalls);
            scheduler.RegisterProcess(process);
            var main = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            source.Syscalls.RegisterTaskFileDescriptors(main);
            var siblingCpu = main.CPU.Clone(true);
            var sibling = new FiberTask(scheduler.AllocateTaskId(), process, siblingCpu, scheduler);
            source.Syscalls.InheritTaskFileDescriptors(main, sibling, true);
            var step = architecture == GuestArchitecture.I386 ? 1UL : 4UL;
            main.CPU.InstructionPointer = Code; sibling.CPU.InstructionPointer = Code + step;
            if (architecture == GuestArchitecture.I386) { main.CPU.RegWrite(Reg.EAX, 10); sibling.CPU.RegWrite(Reg.EAX, 20); }
            else { main.CPU.WriteArmRegister(0, 10); sibling.CPU.WriteArmRegister(0, 20); }
            // Both threads share a TSYNC-style filter chain and the strict identity baseline.
            uint getpid = architecture == GuestArchitecture.I386 ? X86SyscallNumbers.getpid : 172u;
            byte[] programFilter = [0x20, 0, 0, 0, 0, 0, 0, 0, 0x15, 0, 0, 1,
                (byte)getpid, (byte)(getpid >> 8), (byte)(getpid >> 16), (byte)(getpid >> 24),
                0x06, 0, 0, 0, 1, 0, 5, 0, 0x06, 0, 0, 0, 0, 0, 0xff, 0x7f];
            var baseline = SeccompFilter.Verify(programFilter, null)!;
            var top = SeccompFilter.Verify([0x06, 0, 0, 0, 0, 0, 0xff, 0x7f], baseline)!;
            process.NoNewPrivs = true; process.StrictIdentityCapabilities = true;
            process.IdentityCapabilityConstraint = baseline;
            main.SeccompFilters = sibling.SeccompFilters = top;
            var snapshot = GuestTaskGraphCheckpoint.Capture(source, scheduler, _ => throw new InvalidOperationException());
            Assert.Equal(3 + EngineSnapshotCodec.PrivateBackingVersionOffset, snapshot.Version);
            snapshot.Write(image);
            source.Syscalls.UnshareFdTable(sibling);
            Assert.Throws<NotSupportedException>(() => GuestTaskGraphCheckpoint.Capture(source, scheduler, _ => throw new InvalidOperationException()));
        }
        image.Position = 0;
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var restoredScheduler = new KernelScheduler();
        target.Syscalls.MountRootHostfs(".");
        var restored = GuestTaskGraphCheckpoint.RestoreInto(GuestTaskGraphSnapshot.Read(image), target, restoredScheduler,
            entry => target.Syscalls.ResolveFileSnapshotPath(entry));
        Assert.Equal(2, restored.Count);
        Assert.Same(restored[0].Process, restored[1].Process);
        Assert.True(restored[0].Process.NoNewPrivs);
        Assert.Same(restored[0].SeccompFilters, restored[1].SeccompFilters);
        Assert.Same(restored[0].Process.IdentityCapabilityConstraint, restored[0].SeccompFilters!.Previous);
        var engine = restored[0].CPU;
        if (architecture == GuestArchitecture.I386) engine.RegWrite(Reg.EAX, X86SyscallNumbers.getpid);
        else engine.WriteArmRegister(8, 172);
        Assert.True(restored[0].Process.Syscalls.Handle(engine, 0x80));
        Assert.Equal(architecture == GuestArchitecture.I386 ? (ulong)uint.MaxValue : ulong.MaxValue, engine.ReturnValue);
        if (architecture == GuestArchitecture.I386) engine.RegWrite(Reg.EAX, 10); else engine.WriteArmRegister(0, 10);
        Assert.Equal(10UL, restored[0].CPU.ReturnValue);
        Assert.Equal(20UL, restored[1].CPU.ReturnValue);
        var instructionSize = architecture == GuestArchitecture.I386 ? 1UL : 4UL;
        restored[0].CPU.Run(Code + instructionSize, 1);
        restored[1].CPU.Run(Code + 2 * instructionSize, 1);
        Assert.Equal(11UL, restored[0].CPU.ReturnValue);
        Assert.Equal(21UL, restored[1].CPU.ReturnValue);
    }

    [Fact]
    public void InvalidArchivedSeccompProgramsAndReferencesAreRejected()
    {
        var invalidProgram = new List<CheckpointSeccompFilter> { new() { Program = [0xff, 0xff, 0, 0, 0, 0, 0, 0] } };
        Assert.Throws<InvalidDataException>(() => CheckpointSeccomp.Restore(invalidProgram, [], []));
        var cyclic = new List<CheckpointSeccompFilter> { new() { PreviousId = 1, Program = [0x06, 0, 0, 0, 0, 0, 0xff, 0x7f] } };
        Assert.Throws<InvalidDataException>(() => CheckpointSeccomp.Restore(cyclic, [], []));
        Assert.False(CheckpointSeccomp.MatchesVersion(1, [], invalidProgram));
    }

    [Fact]
    public void DetachedProcessRuntimeRetainsSharedMemoryContextAfterOwnerDisposal()
    {
        var owner = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var scheduler = new KernelScheduler();
        owner.Syscalls.MountRootHostfs(".");
        var pid = scheduler.AllocateTaskId();
        var process = new Fiberish.Core.Process(pid, owner.Memory, owner.Syscalls);
        scheduler.RegisterProcess(process);
        var task = new FiberTask(pid, process, owner.Engine, scheduler) { OwnsCPU = false };
        using var child = owner.CreateCheckpointProcessRuntime(task);
        Assert.Same(owner.MemoryContext, child.MemoryContext);
        Assert.NotSame(owner.Memory, child.Memory);
        Assert.Same(owner.Syscalls.RootMount, child.Syscalls.RootMount);
        Assert.Empty(child.Syscalls.FDs);
        Assert.Null(child.Engine.Owner);
        owner.Dispose();
        Map(child, Code, Page, Protection.Read | Protection.Write | Protection.Exec);
        Assert.True(child.Engine.CopyToUser(Code, [0x40]));
        child.Engine.InstructionPointer = Code;
        child.Engine.RegWrite(Reg.EAX, 10);
        child.Engine.Run(Code + 1, 1);
        Assert.Equal(11UL, child.Engine.ReturnValue);
    }

    [Theory]
    [InlineData(GuestArchitecture.I386)]
    [InlineData(GuestArchitecture.AArch64)]
    public void RunnableProcessesRestoreFreshAndRetainParentage(GuestArchitecture architecture)
    {
        using var image = new MemoryStream();
        var rootDirectory = Path.GetDirectoryName(typeof(EngineSnapshotIntegrationTests).Assembly.Location)!;
        var guestFile = "/" + Path.GetFileName(typeof(EngineSnapshotIntegrationTests).Assembly.Location);
        using (var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false))
        using (var scheduler = new KernelScheduler())
        {
            source.Syscalls.MountRootHostfs(rootDirectory);
            source.Engine.SelectArchitecture(architecture);
            var layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024, 8 * 1024 * 1024), new byte[24]);
            source.Memory.Layout = architecture == GuestArchitecture.AArch64 ? layout.WithAArch64AddressLimit() : layout;
            Map(source, Code, Page, Protection.Read | Protection.Write | Protection.Exec);
            byte[] program = architecture == GuestArchitecture.I386 ? [0x40, 0x40] : [0, 4, 0, 0x91, 0, 4, 0, 0x91];
            Assert.True(source.Engine.CopyToUser(Code, program));
            var pid = scheduler.AllocateTaskId(); scheduler.SetInitPid(pid);
            var process = new Fiberish.Core.Process(pid, source.Memory, source.Syscalls);
            scheduler.RegisterProcess(process);
            var main = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            source.Syscalls.RegisterEngine(main.CPU);
            var file = new LinuxFile(source.Syscalls.PathWalk(guestFile), FileFlags.O_RDONLY) { Position = 5 };
            Assert.Equal(7, source.Syscalls.AllocFD(file, 7));
            var child = main.Clone(0, 0, 0, 0, 0).GetAwaiter().GetResult();
            var siblingCpu = child.CPU.Clone(true);
            var sibling = new FiberTask(scheduler.AllocateTaskId(), child.Process, siblingCpu, scheduler);
            child.Process.Syscalls.InheritTaskFileDescriptors(child, sibling, true);
            var step = architecture == GuestArchitecture.I386 ? 1UL : 4UL;
            main.CPU.InstructionPointer = Code; child.CPU.InstructionPointer = Code + step; sibling.CPU.InstructionPointer = Code + step;
            if (architecture == GuestArchitecture.I386) { main.CPU.RegWrite(Reg.EAX, 10); child.CPU.RegWrite(Reg.EAX, 20); sibling.CPU.RegWrite(Reg.EAX, 30); }
            else { main.CPU.WriteArmRegister(0, 10); child.CPU.WriteArmRegister(0, 20); sibling.CPU.WriteArmRegister(0, 30); }
            GuestProcessGraphCheckpoint.Capture(source, scheduler, _ => guestFile).Write(image);
        }
        image.Position = 0;
        var malformed = GuestProcessGraphSnapshot.Read(image);
        malformed.Processes.Single(p => p.State.Process.Pid != malformed.MainPid).State.Engine.Registers = [];
        using (var failedTarget = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false))
        using (var failedScheduler = new KernelScheduler())
        {
            failedTarget.Syscalls.MountRootHostfs(rootDirectory);
            Assert.Throws<InvalidDataException>(() => GuestProcessGraphCheckpoint.RestoreInto(malformed, failedTarget, failedScheduler,
                entry => failedTarget.Syscalls.ResolveFileSnapshotPath(entry)));
            Assert.Empty(failedScheduler.GetProcessesSnapshot());
        }
        image.Position = 0;
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var restoredScheduler = new KernelScheduler();
        target.Syscalls.MountRootHostfs(rootDirectory);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(GuestProcessGraphSnapshot.Read(image), target, restoredScheduler,
            entry => target.Syscalls.ResolveFileSnapshotPath(entry));
        var mainTask = restored.Tasks.Single(t => t.PID == 1);
        var childTask = restored.Tasks.Single(t => t.PID != 1 && t.TID == t.PID);
        var siblingTask = restored.Tasks.Single(t => t.PID != 1 && t.TID != t.PID);
        Assert.Same(childTask.Process, siblingTask.Process);
        Assert.Equal(mainTask.PID, childTask.Process.PPID);
        Assert.Contains(childTask.PID, mainTask.Process.Children);
        Assert.Same(mainTask.Process.UTS, childTask.Process.UTS);
        Assert.NotSame(mainTask.Process.Mem, childTask.Process.Mem);
        Assert.Same(mainTask.Process.Syscalls.FDs[7], childTask.Process.Syscalls.FDs[7]);
        Assert.Equal(5, childTask.Process.Syscalls.FDs[7].Position);
        var instructionSize = architecture == GuestArchitecture.I386 ? 1UL : 4UL;
        mainTask.CPU.Run(Code + instructionSize, 1); childTask.CPU.Run(Code + instructionSize * 2, 1);
        siblingTask.CPU.Run(Code + instructionSize * 2, 1);
        Assert.Equal(11UL, mainTask.CPU.ReturnValue); Assert.Equal(21UL, childTask.CPU.ReturnValue);
        Assert.Equal(31UL, siblingTask.CPU.ReturnValue);
    }

    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
    public async Task ExitedChildGroupLeaderRestoresOriginalSurvivingThreadIds(GuestArchitecture architecture)
    {
        using var image = new MemoryStream();
        var rootDirectory = Path.GetDirectoryName(typeof(EngineSnapshotIntegrationTests).Assembly.Location)!;
        var guestFile = "/" + Path.GetFileName(typeof(EngineSnapshotIntegrationTests).Assembly.Location);
        int childPid, firstTid, secondTid;
        using (var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false))
        using (var scheduler = new KernelScheduler())
        {
            source.Syscalls.MountRootHostfs(rootDirectory); source.Engine.SelectArchitecture(architecture);
            var layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024, 8 * 1024 * 1024), new byte[24]);
            source.Memory.Layout = architecture == GuestArchitecture.AArch64 ? layout.WithAArch64AddressLimit() : layout;
            Map(source, Code, Page, Protection.Read | Protection.Write | Protection.Exec);
            byte[] program = architecture == GuestArchitecture.I386 ? [0x40, 0x40] : [0, 4, 0, 0x91, 0, 4, 0, 0x91];
            Assert.True(source.Engine.CopyToUser(Code, program));
            int pid = scheduler.AllocateTaskId(); scheduler.SetInitPid(pid);
            var process = new Fiberish.Core.Process(pid, source.Memory, source.Syscalls); scheduler.RegisterProcess(process);
            var main = new FiberTask(pid, process, source.Engine, scheduler) { OwnsCPU = false };
            source.Syscalls.RegisterEngine(main.CPU);
            var file = new LinuxFile(source.Syscalls.PathWalk(guestFile), FileFlags.O_RDONLY) { Position = 5 };
            Assert.Equal(7, source.Syscalls.AllocFD(file, 7));
            var child = await main.Clone(0, 0, 0, 0, 0); childPid = child.PID;
            var first = new FiberTask(scheduler.AllocateTaskId(), child.Process, child.CPU.Clone(true), scheduler);
            child.Process.Syscalls.InheritTaskFileDescriptors(child, first, true); firstTid = first.TID;
            var second = new FiberTask(scheduler.AllocateTaskId(), child.Process, child.CPU.Clone(true), scheduler);
            child.Process.Syscalls.InheritTaskFileDescriptors(child, second, true); secondTid = second.TID;
            main.CPU.InstructionPointer = first.CPU.InstructionPointer = second.CPU.InstructionPointer = Code;
            if (architecture == GuestArchitecture.I386) { first.CPU.RegWrite(Reg.EAX, 30); second.CPU.RegWrite(Reg.EAX, 40); }
            else { first.CPU.WriteArmRegister(0, 30); second.CPU.WriteArmRegister(0, 40); }
            var exit = typeof(SyscallManager).GetMethod("SysExit", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            Assert.Equal(0, await (ValueTask<int>)exit.Invoke(child.Process.Syscalls, [child.CPU, 0u, 0u, 0u, 0u, 0u, 0u])!);
            Assert.True(child.TryFinalizeTaskRetirement());
            typeof(KernelScheduler).GetMethod("DrainEvents", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(scheduler, null);
            Assert.Null(scheduler.GetTask(childPid)); Assert.Same(first.Process, scheduler.GetProcess(childPid));
            var checkpoint = GuestProcessGraphCheckpoint.Capture(source, scheduler, _ => guestFile);
            Assert.Equal(firstTid, checkpoint.Processes.Single(p => p.State.Process.Pid == childPid).RepresentativeTid);
            checkpoint.Write(image);
        }
        image.Position = 0; var snapshot = GuestProcessGraphSnapshot.Read(image);
        Assert.True(snapshot.Version >= 131072);
        using (var invalidTarget = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false))
        using (var invalidScheduler = new KernelScheduler())
        {
            invalidTarget.Syscalls.MountRootHostfs(rootDirectory);
            snapshot.Version -= 131072;
            Assert.Throws<InvalidDataException>(() => GuestProcessGraphCheckpoint.RestoreInto(snapshot, invalidTarget, invalidScheduler,
                entry => invalidTarget.Syscalls.ResolveFileSnapshotPath(entry)));
            snapshot.Version += 131072;
            var record = snapshot.Processes.Single(p => p.State.Process.Pid == childPid);
            record.RepresentativeTid = childPid;
            Assert.Throws<InvalidDataException>(() => GuestProcessGraphCheckpoint.RestoreInto(snapshot, invalidTarget, invalidScheduler,
                entry => invalidTarget.Syscalls.ResolveFileSnapshotPath(entry)));
            record.RepresentativeTid = firstTid;
        }
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var resumed = new KernelScheduler(); target.Syscalls.MountRootHostfs(rootDirectory);
        using var restored = GuestProcessGraphCheckpoint.RestoreInto(snapshot, target, resumed,
            entry => target.Syscalls.ResolveFileSnapshotPath(entry));
        Assert.Null(resumed.GetTask(childPid));
        var firstRestored = Assert.Single(restored.Tasks, t => t.TID == firstTid);
        var secondRestored = Assert.Single(restored.Tasks, t => t.TID == secondTid);
        Assert.Equal(childPid, firstRestored.PID); Assert.Same(firstRestored.Process, secondRestored.Process);
        Assert.Same(firstRestored.Process, resumed.GetProcess(childPid));
        Assert.Contains(childPid, resumed.GetProcess(snapshot.MainPid)!.Children);
        Assert.Same(firstRestored.Process.Syscalls.FDs[7], secondRestored.Process.Syscalls.FDs[7]);
        ulong step = architecture == GuestArchitecture.I386 ? 1UL : 4UL;
        firstRestored.CPU.Run(Code + step, 1); secondRestored.CPU.Run(Code + step, 1);
        Assert.Equal(31UL, firstRestored.CPU.ReturnValue); Assert.Equal(41UL, secondRestored.CPU.ReturnValue);
    }

    [Fact]
    public void ProtectionNoneRoundTripRetainsDataWithoutExposingIt()
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        Map(source, Data, Page, Protection.Read | Protection.Write);
        Assert.True(source.Engine.CopyToUser(Data, [77]));
        Assert.Equal(0, source.Memory.Mprotect(Data, Page, Protection.None, source.Engine, out _));
        using var image = new MemoryStream();
        EngineSnapshotCodec.Capture(source.Engine, source.Memory).Write(image);
        image.Position = 0;
        using var restored = EngineSnapshotCodec.Restore(EngineSnapshot.Read(image));
        Assert.Equal(Protection.None, restored.Memory.FindVmArea(Data)!.Perms);
        Assert.Equal(FaultResult.Segv, restored.Memory.HandleFaultDetailed(Data, false, restored.Engine));
        Assert.Equal(0, restored.Memory.Mprotect(Data, Page, Protection.Read, restored.Engine, out _));
        Assert.Equal(77, ReadByte(restored.Engine, Data));
    }

    [Fact]
    public void RejectsUnsupportedSharedStateAndMalformedImage()
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var state = EngineSnapshotCodec.Capture(source.Engine, source.Memory);
        state.Version = 999;
        Assert.Throws<InvalidDataException>(() => EngineSnapshotCodec.Restore(state));
        state.Version = 1;
        state.Mappings.Add(new EngineSnapshotMapping
        {
            Start = ulong.MaxValue & ~4095UL,
            Length = Page,
            Flags = MapFlags.Private | MapFlags.Anonymous,
            Protection = Protection.Read
        });
        Assert.Throws<InvalidDataException>(() => EngineSnapshotCodec.Restore(state));
        source.Memory.Mmap(Data, Page, Protection.Read | Protection.Write,
            MapFlags.Shared | MapFlags.Anonymous | MapFlags.Fixed, null, 0, "shared", source.Engine);
        Assert.Throws<NotSupportedException>(() => EngineSnapshotCodec.Capture(source.Engine, source.Memory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrivateHostfsMappingRoundTripRetainsCowButNotLostCleanBacking(bool delete)
    {
        var root = Path.Combine(Path.GetTempPath(), $"engine-file-snapshot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "backing");
        try
        {
            File.WriteAllBytes(path, Enumerable.Repeat((byte)12, (int)(2 * Page)).ToArray());
            using var image = new MemoryStream();
            using (var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false))
            {
                source.Syscalls.MountRootHostfs(root);
                var loc = source.Syscalls.PathWalkWithFlags("/backing", LookupFlags.FollowSymlink);
                using var file = new LinuxFile(loc, FileFlags.O_RDWR);
                file.Get();
                Assert.Equal(Data, source.Memory.Mmap(Data, 2 * Page, Protection.Read | Protection.Write,
                    MapFlags.Private | MapFlags.Fixed, file, 0, "file-backed", source.Engine));
                Assert.True(source.Engine.CopyToUser(Data + 13, [77]));
                Assert.Equal(12, ReadByte(source.Engine, Data + Page));
                var snapshot = EngineSnapshotCodec.Capture(source.Engine, source.Memory);
                Assert.Single(snapshot.Files);
                Assert.Single(Assert.Single(snapshot.Mappings).Pages);
                snapshot.Write(image);
                Assert.Equal(0, source.Memory.Munmap(Data, 2 * Page, source.Engine));
            }
            if (delete) File.Delete(path);
            image.Position = 0;
            using var target = EngineSnapshotCodec.Restore(EngineSnapshot.Read(image), (runtime, _) =>
            {
                runtime.Syscalls.MountRootHostfs(root);
                var loc = runtime.Syscalls.PathWalkWithFlags("/backing", LookupFlags.FollowSymlink);
                return loc.IsValid ? loc : runtime.Syscalls.PathWalkWithFlags("/", LookupFlags.FollowSymlink);
            });
            Assert.Equal(77, ReadByte(target.Engine, Data + 13));
            if (delete)
                Assert.Equal(FaultResult.BusError, target.Memory.HandleFaultDetailed(Data + Page, false, target.Engine));
            else
                Assert.Equal(12, ReadByte(target.Engine, Data + Page));
            Assert.Equal(0, target.Memory.Munmap(Data, 2 * Page, target.Engine));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Map(KernelRuntime runtime, ulong addr, ulong length, Protection protection)
    {
        Assert.Equal(addr, runtime.Memory.Mmap(addr, length, protection,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.Fixed, null, 0, "snapshot-test", runtime.Engine));
    }

    private static byte ReadByte(Engine engine, ulong address)
    {
        var data = new byte[1];
        Assert.True(engine.CopyFromUser(address, data));
        return data[0];
    }
}
