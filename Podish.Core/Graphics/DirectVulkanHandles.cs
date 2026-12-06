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

    internal ulong Add(T value)
    {
        lock (_lock)
        {
            int index;
            if (_free.TryPop(out index)) _slots[index].Value = value;
            else { index = _slots.Count; _slots.Add(new Slot { Value = value }); }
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
