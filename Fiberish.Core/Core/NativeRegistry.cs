#if FIBER_NATIVE_KERNEL
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

internal sealed class RegistryHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    internal RegistryHandle() : base(true) => SetHandle(fk_registry_new());
    protected override bool ReleaseHandle() { fk_registry_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_registry_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_registry_drop(nint handle);
    [DllImport(NativeKernel.Library)] internal static extern int fk_registry_register(RegistryHandle handle, int id);
    [DllImport(NativeKernel.Library)] internal static extern int fk_registry_remove(RegistryHandle handle, int id);
    [DllImport(NativeKernel.Library)] internal static extern int fk_registry_lookup(RegistryHandle handle, int id);
    [DllImport(NativeKernel.Library)] internal static extern int fk_registry_allocate(RegistryHandle handle);
    [DllImport(NativeKernel.Library)] internal static extern void fk_registry_restore(RegistryHandle handle, int high);
    [DllImport(NativeKernel.Library)] internal static extern int fk_registry_last(RegistryHandle handle);
}

// Only the owner enumerates/mutates membership. Parallel lookups synchronize
// through publication of the managed root, never through guest execution.
internal sealed class NativeRegistry<T> where T : class
{
    private readonly RegistryHandle _handle = new();
    private readonly Lock _gate = new();
    private (int Id, T? Value)[] _roots = [];
    public int Count { get; private set; }
    public int LastId
    {
        get { lock (_gate) return RegistryHandle.fk_registry_last(_handle); }
        set { lock (_gate) RegistryHandle.fk_registry_restore(_handle, value); }
    }
    public int Allocate() { lock (_gate) return RegistryHandle.fk_registry_allocate(_handle); }

    public T this[int id]
    {
        set
        {
            lock (_gate)
            {
                if (_roots.Length == Count && RegistryHandle.fk_registry_lookup(_handle, id) < 0)
                    Array.Resize(ref _roots, Math.Max(8, Count * 2));
                var index = RegistryHandle.fk_registry_register(_handle, id);
                if (_roots[index].Value == null) Count++;
                _roots[index] = (id, value);
            }
        }
    }

    public bool TryGetValue(int id, [NotNullWhen(true)] out T? value)
    {
        lock (_gate)
        {
            var index = RegistryHandle.fk_registry_lookup(_handle, id);
            value = index < 0 ? null : _roots[index].Value;
            return value != null;
        }
    }

    public bool Remove(int id)
    {
        lock (_gate)
        {
            var index = RegistryHandle.fk_registry_remove(_handle, id);
            if (index < 0) return false;
            _roots[index] = default;
            Count--;
            return true;
        }
    }

    public IEnumerator<(int Id, T Value)> GetEnumerator()
    {
        foreach (var (id, value) in _roots)
            if (value != null) yield return (id, value);
    }

    public ValueView Values => new(_roots);
    public readonly struct ValueView((int Id, T? Value)[] roots) : IEnumerable<T>
    {
        public Enumerator GetEnumerator() => new(roots);
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
    public struct Enumerator((int Id, T? Value)[] roots) : IEnumerator<T>
    {
        private int _index = -1;
        public T Current => roots[_index].Value!;
        object IEnumerator.Current => Current;
        public bool MoveNext()
        {
            while (++_index < roots.Length)
                if (roots[_index].Value != null) return true;
            return false;
        }
        public void Reset() => _index = -1;
        public void Dispose() { }
    }
}
#endif
