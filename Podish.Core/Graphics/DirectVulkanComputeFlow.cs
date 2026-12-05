namespace Podish.Core.Graphics;

// Forward-only control-flow proof for the reviewed multi-invocation
// buffer profile. SPIRV-Tools establishes structured CFG and dominance;
// this helper adds the bounded block domain and definite local index
// facts at joins. SSA value facts remain subject to official dominance.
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

        internal void Restore(Dictionary<uint, DirectVulkanComputeIndex> indices, Dictionary<uint, bool> coordinates)
        {
            indices.Clear(); coordinates.Clear();
            foreach (var fact in Indices) indices.Add(fact.Key, fact.Value);
            foreach (var fact in Coordinates) coordinates.Add(fact.Key, fact.Value);
        }
    }

    private readonly HashSet<uint> _visited = [], _mergeTargets = [];
    private readonly Dictionary<uint, LocalFacts> _incoming = [];
    private bool _terminated = true;
    private uint _selectionMerge;
    private int _selections, _returns;
    internal bool Complete => _visited.Count != 0 && _terminated && _returns == 1 &&
        _incoming.Count == 0 && _mergeTargets.Count == 0 && _selectionMerge == 0;

    internal bool Label(uint id, Dictionary<uint, DirectVulkanComputeIndex> indices, Dictionary<uint, bool> coordinates)
    {
        if (!_terminated || id == 0 || _visited.Count == BlockCap || !_visited.Add(id)) return false;
        if (_visited.Count != 1)
        {
            if (!_incoming.Remove(id, out var facts)) return false;
            facts.Restore(indices, coordinates);
        }
        _mergeTargets.Remove(id);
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

    internal bool Branch(uint target, Dictionary<uint, DirectVulkanComputeIndex> indices, Dictionary<uint, bool> coordinates)
    {
        if (_terminated || _selectionMerge != 0 || !Edge(target, indices, coordinates)) return false;
        _terminated = true;
        return true;
    }

    internal bool Conditional(uint yes, uint no, Dictionary<uint, DirectVulkanComputeIndex> indices, Dictionary<uint, bool> coordinates)
    {
        if (_terminated || _selectionMerge == 0 || !Edge(yes, indices, coordinates) || !Edge(no, indices, coordinates)) return false;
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
