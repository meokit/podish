namespace Podish.Core.Graphics;

// Word-level push constant coverage in the bounded 128-byte core profile.
// A layout stores declared ranges; a shader/pipeline stores statically
// required words. Each stage has independent visibility and validity.
internal readonly record struct DirectVulkanPushCoverage(uint Vertex, uint Fragment, uint Compute)
{
    internal const uint Stages = 0x31;
    internal bool IsEmpty => (Vertex | Fragment | Compute) == 0;

    internal static bool TryWords(uint offset, uint size, uint limit, out uint words)
    {
        words = 0;
        if (limit > 128 || size == 0 || ((offset | size) & 3) != 0 ||
            offset > limit || size > limit - offset) return false;
        int count = (int)(size / 4);
        words = (count == 32 ? uint.MaxValue : (1u << count) - 1) << (int)(offset / 4);
        return true;
    }

    internal static DirectVulkanPushCoverage ForStages(uint stages, uint words) =>
        new((stages & 1) != 0 ? words : 0, (stages & 16) != 0 ? words : 0, (stages & 32) != 0 ? words : 0);
    internal DirectVulkanPushCoverage Union(DirectVulkanPushCoverage other) =>
        new(Vertex | other.Vertex, Fragment | other.Fragment, Compute | other.Compute);

    internal bool Covers(DirectVulkanPushCoverage required) =>
        (Vertex & required.Vertex) == required.Vertex &&
        (Fragment & required.Fragment) == required.Fragment &&
        (Compute & required.Compute) == required.Compute;

    internal bool TryAddRange(uint stages, uint offset, uint size, uint limit, out DirectVulkanPushCoverage result)
    {
        result = default;
        if (stages == 0 || (stages & ~Stages) != 0 || !TryWords(offset, size, limit, out var words) ||
            (stages & 1) != 0 && Vertex != 0 || (stages & 16) != 0 && Fragment != 0 ||
            (stages & 32) != 0 && Compute != 0) return false;
        result = Union(ForStages(stages, words));
        return true;
    }

    // Vulkan requires every requested stage to cover every byte, and every
    // stage whose range overlaps those bytes to be included in stageFlags.
    internal bool AllowsWrite(uint stages, uint words)
    {
        if (stages == 0 || (stages & ~Stages) != 0 || words == 0) return false;
        static bool StageAllowed(uint range, bool requested, uint words) =>
            requested ? (range & words) == words : (range & words) == 0;
        return StageAllowed(Vertex, (stages & 1) != 0, words) &&
            StageAllowed(Fragment, (stages & 16) != 0, words) &&
            StageAllowed(Compute, (stages & 32) != 0, words);
    }
}

// Native command recording contains the actual values. This only tracks
// which words are initialized per stage by a reviewed layout identity.
// An unrelated stage update must not invalidate other stages' values.
internal struct DirectVulkanPushState
{
    private ulong _vertexLayout, _fragmentLayout, _computeLayout;
    private uint _vertex, _fragment, _compute;

    internal void Record(ulong layout, uint stages, uint words)
    {
        static void Update(ref ulong previousLayout, ref uint previousWords, ulong layout, uint words)
        {
            if (previousLayout != layout) { previousLayout = layout; previousWords = 0; }
            previousWords |= words;
        }
        if ((stages & 1) != 0) Update(ref _vertexLayout, ref _vertex, layout, words);
        if ((stages & 16) != 0) Update(ref _fragmentLayout, ref _fragment, layout, words);
        if ((stages & 32) != 0) Update(ref _computeLayout, ref _compute, layout, words);
    }

    internal bool Ready(ulong layout, DirectVulkanPushCoverage required)
    {
        static bool StageReady(ulong previousLayout, uint valid, ulong layout, uint required) =>
            required == 0 || previousLayout == layout && (valid & required) == required;
        return StageReady(_vertexLayout, _vertex, layout, required.Vertex) &&
            StageReady(_fragmentLayout, _fragment, layout, required.Fragment) &&
            StageReady(_computeLayout, _compute, layout, required.Compute);
    }
}
