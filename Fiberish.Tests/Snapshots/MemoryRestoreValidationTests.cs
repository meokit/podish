using Fiberish.Core;
using Fiberish.Memory;
using Xunit;

namespace Fiberish.Tests.Snapshots;

public sealed class MemoryRestoreValidationTests
{
    private static EngineSnapshot Snapshot() => new()
    {
        Architecture = GuestArchitecture.I386,
        Registers = new ulong[15],
        Segments = new uint[6],
        FloatingPoint = new byte[208]
    };

    private static EngineSnapshotMapping Mapping(ulong start, ulong length) => new()
    {
        Start = start, Length = length,
        Flags = MapFlags.Private | MapFlags.Anonymous,
        Protection = Protection.Read | Protection.Write
    };

    [Fact]
    public void RejectsOverlappingMappingsEvenWhenInputIsUnsorted()
    {
        var snapshot = Snapshot();
        snapshot.Mappings.Add(Mapping(0x2000, 0x2000));
        snapshot.Mappings.Add(Mapping(0x1000, 0x2000));
        Assert.Throws<InvalidDataException>(() => EngineSnapshotCodec.Restore(snapshot));
    }

    [Fact]
    public void RejectsDuplicatePrivatePageOffsets()
    {
        var snapshot = Snapshot();
        var mapping = Mapping(0x1000, 0x2000);
        mapping.Pages.Add(new EngineSnapshotPage { Offset = 0x1000, Data = new byte[4096] });
        mapping.Pages.Add(new EngineSnapshotPage { Offset = 0x1000, Data = new byte[4096] });
        snapshot.Mappings.Add(mapping);
        Assert.Throws<InvalidDataException>(() => EngineSnapshotCodec.Restore(snapshot));
    }
}
