using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;

namespace Podish.Core.Graphics;

/// <summary>
/// Guest-owned string storage for the generated GLES ABI, scoped to one open
/// device session. Native/JS driver pointers never escape to the guest.
/// </summary>
public sealed class GuestGraphicsStringCache : IDisposable
{
    private const int MaxMapped = 1024 * 1024;
    private readonly Lock _gate = new();
    private readonly Dictionary<Key, Mapping> _strings = [];
    private bool _disposed;
    private int _mapped;
    private readonly record struct Key(Process Process, uint Context, uint Name, uint Index, bool Indexed);
    private sealed record Mapping(Process Process, VMAManager Memory, VmArea Area, ulong Address, int Length)
    {
        internal bool Valid => !Process.MemoryReleased && ReferenceEquals(Process.Mem, Memory) &&
            ReferenceEquals(Memory.FindVmArea(Address), Area) && Area.Start == Address && Area.Length == (ulong)Length;

        internal void Release()
        {
            if (!Valid) return;
            var thread = Process.Threads.FirstOrDefault(thread => !thread.Exited);
            if (thread != null) Memory.UnmapDeviceStaging(thread.CPU, Area, Address, (ulong)Length);
        }
    }

    public bool TryGet(FiberTask task, uint context, uint name, uint index, bool indexed, out ulong address)
    {
        lock (_gate) return TryGetLocked(task, context, name, index, indexed, out address);
    }

    private bool TryGetLocked(FiberTask task, uint context, uint name, uint index, bool indexed, out ulong address)
    {
        var key = new Key(task.Process, context, name, index, indexed);
        if (_strings.TryGetValue(key, out var mapping))
        {
            if (mapping.Valid)
            {
                address = mapping.Address;
                return true;
            }
            _mapped -= mapping.Length;
            _strings.Remove(key);
        }
        address = 0;
        return false;
    }

    public ulong Store(FiberTask task, uint context, uint name, uint index, bool indexed, ReadOnlySpan<byte> text)
    {
        lock (_gate)
        {
            if (_disposed) return 0;
            if (TryGetLocked(task, context, name, index, indexed, out var existing)) return existing;
            return StoreLocked(task, context, name, index, indexed, text);
        }
    }

    private ulong StoreLocked(FiberTask task, uint context, uint name, uint index, bool indexed, ReadOnlySpan<byte> text)
    {
        int nul = text.IndexOf((byte)0);
        if (nul < 0) return 0;
        text = text[..(nul + 1)];
        if (text.Length > MaxMapped) return 0;
        int length = (text.Length + LinuxConstants.PageSize - 1) & ~(LinuxConstants.PageSize - 1);
        if (length > MaxMapped - _mapped) return 0;
        var memory = task.Process.Mem;
        VmArea area;
        try { area = memory.MapDeviceGuestMetadata(task.CPU, (ulong)length, "GLES string cache"); }
        catch (OutOfMemoryException) { return 0; }
        var mapping = new Mapping(task.Process, memory, area, area.Start, length);
        if (!task.CPU.IsAArch64 && area.End > (1UL << 32) ||
            !task.CPU.CopyToUser(area.Start, text))
        {
            mapping.Release();
            return 0;
        }
        _strings.Add(new Key(task.Process, context, name, index, indexed), mapping);
        _mapped += length;
        return area.Start;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var mapping in _strings.Values) mapping.Release();
            _strings.Clear();
            _mapped = 0;
        }
    }
}
