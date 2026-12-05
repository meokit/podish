namespace Podish.Core.Graphics;

// Bounded control-flow proof for the reviewed multi-invocation buffer
// profile. SPIRV-Tools establishes structured CFG and dominance; this
// helper adds definite local index facts at joins and one canonical
// loop's stable backedge. The validator separately proves its counter.
internal sealed class DirectVulkanComputeFlow
{
    private const int BlockCap = 24, SelectionCap = 8;
    private sealed class LocalFacts(
        Dictionary<uint, DirectVulkanComputeIndex> indices, Dictionary<uint, bool> coordinates)
    {
        internal readonly Dictionary<uint, DirectVulkanComputeIndex> Indices = new(indices);
        internal readonly Dictionary<uint, bool> Coordinates = new(coordinates);

        internal void Intersect(Dictionary<uint, DirectVulkanComputeIndex> indices, Dictionary<uint, bool> coordinates)
        {
            foreach (uint key in Indices.Keys.ToArray())
                if (!indices.TryGetValue(key, out var value) || value != Indices[key]) Indices.Remove(key);
            foreach (uint key in Coordinates.Keys.ToArray())
                if (!coordinates.TryGetValue(key, out bool value) || value != Coordinates[key]) Coordinates.Remove(key);
        }

        internal bool PreservedBy(Dictionary<uint, DirectVulkanComputeIndex> indices, Dictionary<uint, bool> coordinates) =>
            Indices.All(fact => indices.TryGetValue(fact.Key, out var value) && value == fact.Value) &&
            Coordinates.All(fact => coordinates.TryGetValue(fact.Key, out bool value) && value == fact.Value);

        internal void Restore(Dictionary<uint, DirectVulkanComputeIndex> indices, Dictionary<uint, bool> coordinates)
        {
            indices.Clear(); coordinates.Clear();
            foreach (var fact in Indices) indices.Add(fact.Key, fact.Value);
            foreach (var fact in Coordinates) coordinates.Add(fact.Key, fact.Value);
        }
    }

    internal readonly record struct LoopShape(uint Header, uint Condition, uint Body, uint Continue, uint Merge, uint Preheader, uint ConditionValue);
    private sealed class Loop(uint header, uint merge, uint continuation, LocalFacts facts)
    {
        internal readonly uint Header = header, Merge = merge, Continue = continuation;
        internal readonly LocalFacts HeaderFacts = facts;
        internal uint Condition, Body, ConditionValue;
        internal bool Backedge;
    }

    private readonly HashSet<uint> _visited = [], _mergeTargets = [];
    private readonly Dictionary<uint, LocalFacts> _incoming = [];
    private readonly Dictionary<uint, uint[]> _edges = [];
    private LocalFacts? _entryFacts;
    private Loop? _loop;
    internal uint CurrentLabel { get; private set; }
    internal bool HasLoop => _loop != null;
    private bool _terminated = true;
    private uint _selectionMerge;
    private int _selections, _returns;
    internal bool Complete => _visited.Count != 0 && _terminated && _returns == 1 &&
        _incoming.Count == 0 && _mergeTargets.Count == 0 && _selectionMerge == 0 &&
        (_loop == null || TryLoopShape(out _));

    internal bool Label(uint id, Dictionary<uint, DirectVulkanComputeIndex> indices, Dictionary<uint, bool> coordinates)
    {
        if (!_terminated || id == 0 || _visited.Count == BlockCap || !_visited.Add(id)) return false;
        if (_visited.Count != 1)
        {
            if (!_incoming.Remove(id, out var facts)) return false;
            facts.Restore(indices, coordinates);
        }
        _mergeTargets.Remove(id);
        CurrentLabel = id;
        _entryFacts = new(indices, coordinates);
        _terminated = false;
        return true;
    }

    private bool Edge(uint target, Dictionary<uint, DirectVulkanComputeIndex> indices, Dictionary<uint, bool> coordinates)
    {
        if (target == 0 || _visited.Contains(target)) return false;
        if (_incoming.TryGetValue(target, out var facts)) facts.Intersect(indices, coordinates);
        else _incoming.Add(target, new(indices, coordinates));
        return _incoming.Count <= BlockCap - _visited.Count;
    }

    internal bool SelectionMerge(uint target, uint control)
    {
        if (_terminated || _selectionMerge != 0 || _selections == SelectionCap ||
            target == 0 || _visited.Contains(target) || control > 2) return false;
        _selectionMerge = target;
        _mergeTargets.Add(target);
        _selections++;
        return true;
    }

    internal bool LoopMerge(uint merge, uint continuation, uint control)
    {
        if (_terminated || _selectionMerge != 0 || _loop != null || _entryFacts == null ||
            merge == 0 || continuation == 0 || merge == continuation ||
            _visited.Contains(merge) || _visited.Contains(continuation) || control > 2)
            return false;
        _loop = new(CurrentLabel, merge, continuation, _entryFacts);
        _mergeTargets.Add(merge);
        return true;
    }

    // Only a canonical header -> separate condition -> body -> continue
    // loop is reviewed. No nested loop, early exit, continue bypass, or
    // arbitrary backward edge. The condition's local counter is proved by
    // the shader policy; the header's index facts must survive each trip.
    internal bool TryLoopShape(out LoopShape shape)
    {
        shape = default;
        if (_loop is not { Backedge: true, Condition: not 0, Body: not 0, ConditionValue: not 0 } loop) return false;
        bool To(uint from, uint target) => _edges.TryGetValue(from, out var edges) && edges.Length == 1 && edges[0] == target;
        bool FromOnly(uint to, uint from) =>
            _edges.Count(edge => edge.Value.Contains(to)) == 1 && _edges.TryGetValue(from, out var edges) && edges.Contains(to);
        var headerPreds = _edges.Where(edge => edge.Value.Contains(loop.Header)).Select(edge => edge.Key).ToArray();
        if (headerPreds.Length != 2 || !headerPreds.Contains(loop.Continue)) return false;
        uint preheader = headerPreds.Single(p => p != loop.Continue);
        if (preheader == loop.Condition || preheader == loop.Body || preheader == loop.Merge ||
            !To(preheader, loop.Header) || !To(loop.Header, loop.Condition) ||
            !FromOnly(loop.Condition, loop.Header) ||
            !_edges.TryGetValue(loop.Condition, out var condEdges) || condEdges.Length != 2 ||
            condEdges[0] != loop.Body || condEdges[1] != loop.Merge ||
            !FromOnly(loop.Body, loop.Condition) || !To(loop.Body, loop.Continue) ||
            !FromOnly(loop.Continue, loop.Body) || !To(loop.Continue, loop.Header) ||
            !FromOnly(loop.Merge, loop.Condition)) return false;
        shape = new(loop.Header, loop.Condition, loop.Body, loop.Continue, loop.Merge, preheader, loop.ConditionValue);
        return true;
    }

    internal bool Branch(uint target, Dictionary<uint, DirectVulkanComputeIndex> indices, Dictionary<uint, bool> coordinates)
    {
        if (_terminated || _selectionMerge != 0) return false;
        if (_loop is { } loop && CurrentLabel == loop.Header)
        {
            if (loop.Condition != 0 || target == loop.Merge || target == loop.Continue) return false;
            loop.Condition = target;
        }
        if (_visited.Contains(target))
        {
            if (_loop is not { Backedge: false } back || target != back.Header || CurrentLabel != back.Continue ||
                !back.HeaderFacts.PreservedBy(indices, coordinates)) return false;
            back.Backedge = true;
        }
        else if (!Edge(target, indices, coordinates)) return false;
        _edges.Add(CurrentLabel, [target]);
        _terminated = true;
        return true;
    }

    internal bool Conditional(uint yes, uint no, Dictionary<uint, DirectVulkanComputeIndex> indices, Dictionary<uint, bool> coordinates,
        uint conditionValue = 0)
    {
        if (_terminated) return false;
        if (_selectionMerge == 0)
        {
            if (_loop is not { Body: 0 } loop || CurrentLabel != loop.Condition || no != loop.Merge ||
                yes == no || yes == loop.Header || yes == loop.Continue || conditionValue == 0) return false;
            loop.Body = yes; loop.ConditionValue = conditionValue;
        }
        if (!Edge(yes, indices, coordinates) || !Edge(no, indices, coordinates)) return false;
        _edges.Add(CurrentLabel, [yes, no]);
        _selectionMerge = 0;
        _terminated = true;
        return true;
    }

    internal bool Return()
    {
        if (_terminated || _selectionMerge != 0 || _returns != 0) return false;
        _returns++;
        _terminated = true;
        return true;
    }
}
