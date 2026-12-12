#if PODISH_NATIVE_VULKAN
namespace Podish.Core.Graphics;

// The guest-visible non-dispatchable identity is never a driver pointer.
// Slots are reused only after retirement, with a fresh generation.
internal sealed class DirectVulkanHandleTable<T> where T : class
{
    private sealed class Slot
    {
        internal uint Generation = 1;
        internal T? Value;
    }

    private readonly object _lock = new();
    private readonly List<Slot> _slots = [];
    private readonly Stack<int> _free = [];
    // A restore advances this floor past every generation ever issued in the
    // captured process, including slots that were already retired.
    private ulong _minimumGeneration = 1;
    private uint _generationCeiling;

    internal uint SnapshotGenerationCeiling()
    {
        lock (_lock)
            return (uint)Math.Max(_minimumGeneration - 1, _generationCeiling);
    }

    internal void AdvancePastGeneration(uint ceiling)
    {
        lock (_lock) _minimumGeneration = Math.Max(_minimumGeneration, (ulong)ceiling + 1);
    }

    internal ulong Add(T value)
    {
        lock (_lock)
        {
            if (_minimumGeneration > uint.MaxValue) throw new OutOfMemoryException("Vulkan handle generations exhausted.");
            int index;
            if (_free.TryPop(out index))
            {
                _slots[index].Generation = Math.Max(_slots[index].Generation, (uint)_minimumGeneration);
                _slots[index].Value = value;
            }
            else { index = _slots.Count; _slots.Add(new Slot { Value = value, Generation = (uint)_minimumGeneration }); }
            _generationCeiling = Math.Max(_generationCeiling, _slots[index].Generation);
            return ((ulong)_slots[index].Generation << 32) | ((uint)index + 1u);
        }
    }

    internal T? Find(ulong id)
    {
        lock (_lock)
        {
            uint index = (uint)id - 1;
            return index < _slots.Count && _slots[(int)index].Generation == id >> 32
                ? _slots[(int)index].Value : null;
        }
    }

    internal bool Remove(ulong id, T value)
    {
        lock (_lock)
        {
            uint index = (uint)id - 1;
            if (index >= _slots.Count) return false;
            var slot = _slots[(int)index];
            if (slot.Generation != id >> 32 || !ReferenceEquals(slot.Value, value)) return false;
            slot.Value = null;
            // Generation wrap would make a stale identity valid again.
            if (++slot.Generation != 0) _free.Push((int)index);
            return true;
        }
    }
}
#endif
