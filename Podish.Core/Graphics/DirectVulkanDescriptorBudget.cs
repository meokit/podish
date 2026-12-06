using System.Buffers.Binary;

namespace Podish.Core.Graphics;

// Pipeline layout capacity counts *declared* descriptors, not just static shader
// accesses. Combined image samplers count in two categories but once in
// maxPerStageResources. Dynamic buffers also have independent totals.
internal sealed class DirectVulkanDescriptorBudget(DirectVulkanPhysicalProfile profile)
{
    private readonly uint[] _totals = new uint[6], _stages = new uint[18], _resources = new uint[3];
    private uint _dynamicUniforms, _dynamicStorages;
    private static ReadOnlySpan<int> TotalOffsets => [392, 396, 404, 412, 416, 420];
    private static ReadOnlySpan<uint> StageBits => [1, 16, 32];

    private uint Limit(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(profile.GuestProperties[offset..]);

    internal bool Add(uint type, uint count, uint stages)
    {
        if (type >= 11 || count == 0 || count > profile.DescriptorSlots || stages == 0 || (stages & ~0x31u) != 0 || type == 10 && stages != 16)
            return false;
        // Each category can fail independently. This ledger is a disposable
        // validation snapshot, never committed if a row fails.
        if (type == 8 && !Accumulate(ref _dynamicUniforms, count, profile.DynamicUniforms) ||
            type == 9 && !Accumulate(ref _dynamicStorages, count, profile.DynamicStorages)) return false;
        for (int category = 0; category < 6; category++)
        {
            bool matches = category switch
            {
                0 => type is 0 or 1, 1 => type is 6 or 8, 2 => type is 7 or 9,
                3 => type is 1 or 2 or 4, 4 => type is 3 or 5, 5 => type == 10, _ => false
            };
            if (!matches) continue;
            if (!Accumulate(ref _totals[category], count, Limit(TotalOffsets[category]))) return false;
            for (int stage = 0; stage < 3; stage++)
                if ((stages & StageBits[stage]) != 0 &&
                    !Accumulate(ref _stages[stage * 6 + category], count, Limit(364 + category * 4))) return false;
        }
        // Standalone samplers do not consume maxPerStageResources.
        for (int stage = 0; type != 0 && stage < 3; stage++)
            if ((stages & StageBits[stage]) != 0 &&
                !Accumulate(ref _resources[stage], count, Limit(388))) return false;
        return true;
    }

    internal bool FragmentColorsFit(uint colors) =>
        colors <= Limit(388) - _resources[1];

    private static bool Accumulate(ref uint current, uint count, uint limit)
    {
        if (current > limit || count > limit - current) return false;
        current += count;
        return true;
    }
}
