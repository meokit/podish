using Fiberish.Core;
using Fiberish.Memory;
using Xunit;

namespace Fiberish.Tests.Memory;

/// <summary>
///     A guest mprotect or partial munmap splits the VMA recorded by a device driver bridge.
///     The original VMA identity check then reports "gone" even though the device mapping is still
///     installed. These tests pin the range-based liveness and teardown helpers used by the Vulkan
///     imported-memory path so a split can never be mistaken for an unmapped backing.
/// </summary>
public class DeviceMappingSplitTests
{
    private const string StagingName = "device staging test";

    private sealed class Env : IDisposable
    {
        private readonly TestRuntimeFactory _runtime = new();
        public Engine Engine { get; }
        public VMAManager Mm { get; }

        public Env()
        {
            Engine = _runtime.CreateEngine();
            Mm = _runtime.CreateAddressSpace();
            Engine.PageFaultResolver = (addr, isWrite) => Mm.HandleFault(addr, isWrite, Engine);
        }

        public void Dispose() => Engine.Dispose();
    }

    private static bool OwnsStaging(VmArea vma) => vma.Name == StagingName && vma.DontFork;

    [Fact]
    public void ProtectionAndAdviceSplits_PreserveRightSyntheticZeroBounds()
    {
        using var env = new Env();
        var area = env.Mm.MapDeviceStaging(env.Engine, 6ul * 4096, StagingName);
        var start = area.Start;
        var zeroEnd = start + 6ul * 4096 - 100;
        area.SetSyntheticZeroRange(start + 100, zeroEnd);

        Assert.Equal(0, env.Mm.Mprotect(start + 2ul * 4096, 4096, Protection.Read, env.Engine, out _));
        var right = env.Mm.FindVmArea(start + 3ul * 4096)!;
        Assert.Equal(right.Start, right.SyntheticZeroStart);
        Assert.Equal(zeroEnd, right.SyntheticZeroEnd);

        Assert.Equal(0, env.Mm.MadviseForkInheritance(start + 4ul * 4096, 4096, false));
        var last = env.Mm.FindVmArea(start + 5ul * 4096)!;
        Assert.Equal(last.Start, last.SyntheticZeroStart);
        Assert.Equal(zeroEnd, last.SyntheticZeroEnd);
    }

    [Fact]
    public void ProtectionAndAdviceSplits_PreserveBackingAndPageIndices()
    {
        using var env = new Env();
        var original = env.Mm.MapDeviceStaging(env.Engine, 5ul * 4096, StagingName);
        var start = original.Start;
        var index = original.VmPgoff;
        var mapping = original.VmMapping;
        Assert.Equal(0, env.Mm.Mprotect(start + 2ul * 4096, 4096, Protection.Read, env.Engine, out _));
        Assert.Equal(0, env.Mm.MadviseForkInheritance(start + 4096, 4096, false));
        var head = env.Mm.FindVmArea(start)!;
        var advised = env.Mm.FindVmArea(start + 4096)!;
        var protectedArea = env.Mm.FindVmArea(start + 2ul * 4096)!;
        var tail = env.Mm.FindVmArea(start + 3ul * 4096)!;
        Assert.Same(original, head);
        Assert.True(head.DontFork);
        Assert.False(advised.DontFork);
        Assert.True(protectedArea.DontFork);
        Assert.Equal(Protection.Read, protectedArea.Perms);
        Assert.Equal(index + 1, advised.VmPgoff);
        Assert.Equal(index + 2, protectedArea.VmPgoff);
        Assert.Equal(index + 3, tail.VmPgoff);
        Assert.Same(mapping, advised.VmMapping);
        Assert.Same(mapping, protectedArea.VmMapping);
        Assert.Same(mapping, tail.VmMapping);
    }

    [Fact]
    public void ProtectionSplit_RejectsPageIndexOverflowBeforeMutatingMapping()
    {
        using var env = new Env();
        var area = env.Mm.MapDeviceStaging(env.Engine, 3ul * 4096, StagingName);
        area.VmPgoff = uint.MaxValue;
#if FIBER_NATIVE_KERNEL
        var generation = env.Mm.MappingGeneration;
        Assert.Equal(-(int)Fiberish.Native.Errno.ENOMEM,
            env.Mm.Mprotect(area.Start + 4096, 4096, Protection.Read, env.Engine, out _));
        Assert.Equal(generation, env.Mm.MappingGeneration);
#else
        Assert.Throws<OverflowException>(() =>
            env.Mm.Mprotect(area.Start + 4096, 4096, Protection.Read, env.Engine, out _));
#endif
        Assert.Same(area, Assert.Single(env.Mm.VMAs));
        Assert.Equal(3ul * 4096, area.Length);
    }

    [Fact]
    public void PartialUnmap_PreservesMetadataAndClampsZeroRanges()
    {
        using var env = new Env();
        var original = env.Mm.MapDeviceStaging(env.Engine, 7ul * 4096, StagingName);
        var start = original.Start;
        var initialPage = original.VmPgoff;
        original.GrowDownLimit = 123;
        original.GrowDownGuardGap = 456;
        original.WipeOnFork = true;
        original.SetSyntheticZeroRange(start + 100, start + 7ul * 4096 - 100);

        Assert.Equal(0, env.Mm.Munmap(start + 2ul * 4096, 4096, env.Engine));
        var left = env.Mm.FindVmArea(start)!;
        var right = env.Mm.FindVmArea(start + 3ul * 4096)!;
        Assert.Same(original, left);
        Assert.Equal(start + 2ul * 4096, left.End);
        Assert.Equal(start + 100, left.SyntheticZeroStart);
        Assert.Equal(left.End, left.SyntheticZeroEnd);
        Assert.Equal(initialPage + 3, right.VmPgoff);
        Assert.Equal(right.Start, right.SyntheticZeroStart);
        Assert.Equal(start + 7ul * 4096 - 100, right.SyntheticZeroEnd);
        Assert.Equal(left.Perms, right.Perms);
        Assert.Equal(left.Flags, right.Flags);
        Assert.Equal(left.VmMapping, right.VmMapping);
        Assert.True(right.DontFork);
        Assert.True(right.WipeOnFork);
        Assert.Equal(123ul, right.GrowDownLimit);
        Assert.Equal(456ul, right.GrowDownGuardGap);

        Assert.Equal(0, env.Mm.Munmap(start + 3ul * 4096, 4096, env.Engine));
        Assert.Equal(start + 4ul * 4096, right.Start);
        Assert.Equal(initialPage + 4, right.VmPgoff);
        Assert.Equal(right.Start, right.SyntheticZeroStart);
        Assert.Equal(0, env.Mm.Munmap(start + 6ul * 4096, 4096, env.Engine));
        Assert.Equal(start + 6ul * 4096, right.End);
        Assert.Equal(right.End, right.SyntheticZeroEnd);
    }

    [Fact]
    public void SplitStagingMapping_StillReportsLive_AndTearsDownEveryFragment()
    {
        using var env = new Env();
        var area = env.Mm.MapDeviceStaging(env.Engine, 3ul * 4096, StagingName);
        Assert.True(env.Mm.HasDeviceMapping(env.Engine, area.Start, area.Length, OwnsStaging));

        // A guest mprotect of the middle page splits the recorded VMA into three objects.
        Assert.Equal(0, env.Mm.Mprotect(area.Start + 4096, 4096, Protection.Read, env.Engine, out _));
        Assert.NotSame(area, env.Mm.FindVmArea(area.Start + 4096));

        // The head fragment keeps the original object identity but no longer spans the mapping:
        // identity alone must not be read as "the whole device mapping is intact".
        Assert.Equal(4096ul, env.Mm.FindVmArea(area.Start)!.Length);

        Assert.True(env.Mm.HasDeviceMapping(env.Engine, area.Start, 3ul * 4096, OwnsStaging));
        Assert.True(env.Mm.TryUnmapDeviceMapping(env.Engine, area.Start, 3ul * 4096, OwnsStaging));
        Assert.Empty(env.Mm.VMAs);
    }

    [Fact]
    public void PartialGuestUnmap_LeavesRemainingFragmentsLive_AndTearsThemDown()
    {
        using var env = new Env();
        var area = env.Mm.MapDeviceStaging(env.Engine, 3ul * 4096, StagingName);
        ulong start = area.Start;

        // The guest unmaps the middle page itself.
        Assert.Equal(0, env.Mm.Munmap(start + 4096, 4096, env.Engine));
        Assert.True(env.Mm.HasDeviceMapping(env.Engine, start, 3ul * 4096, OwnsStaging));
        Assert.True(env.Mm.TryUnmapDeviceMapping(env.Engine, start, 3ul * 4096, OwnsStaging));
        Assert.Empty(env.Mm.VMAs);
    }

    [Fact]
    public void ForeignMappingInsideRange_BlocksTeardown_AndLeavesEverythingInstalled()
    {
        using var env = new Env();
        var area = env.Mm.MapDeviceStaging(env.Engine, 3ul * 4096, StagingName);
        ulong start = area.Start;

        Assert.Equal(0, env.Mm.Munmap(start + 4096, 4096, env.Engine));
        var foreign = env.Mm.Mmap(start + 4096, 4096, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous | MapFlags.Fixed, null, 0, "unrelated guest mapping", env.Engine);
        Assert.Equal(start + 4096, foreign);

        Assert.True(env.Mm.HasDeviceMapping(env.Engine, start, 3ul * 4096, OwnsStaging));
        Assert.False(env.Mm.TryUnmapDeviceMapping(env.Engine, start, 3ul * 4096, OwnsStaging));
        // Nothing was torn down: both the device fragments and the foreign mapping remain.
        Assert.Equal(3, env.Mm.VMAs.Count);
        Assert.NotNull(env.Mm.FindVmArea(start + 4096));
        Assert.Equal("unrelated guest mapping", env.Mm.FindVmArea(start + 4096)!.Name);
    }

    [Fact]
    public void FullyUnmappedRange_ReportsNotLive_AndTeardownIsANoOp()
    {
        using var env = new Env();
        var area = env.Mm.MapDeviceStaging(env.Engine, 2ul * 4096, StagingName);
        ulong start = area.Start;
        Assert.Equal(0, env.Mm.Munmap(start, 2ul * 4096, env.Engine));

        Assert.False(env.Mm.HasDeviceMapping(env.Engine, start, 2ul * 4096, OwnsStaging));
        Assert.True(env.Mm.TryUnmapDeviceMapping(env.Engine, start, 2ul * 4096, OwnsStaging));
        Assert.Empty(env.Mm.VMAs);
    }
}
