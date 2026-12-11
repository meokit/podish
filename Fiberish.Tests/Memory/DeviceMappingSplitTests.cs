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
