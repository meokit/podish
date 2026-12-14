#if FIBER_NATIVE_KERNEL
using System.Collections;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

// This gate protects both native borrows and host roots. Higher-level VFS
// operations retain their existing synchronization for multi-step transitions.
public sealed class NativeDentryChildren : IEnumerable<KeyValuePair<FsName, Dentry>>
{
    private Handle? _cache;
    private readonly Dictionary<ulong, KeyValuePair<FsName, Dentry>> _roots = [];
    private ulong _nextRoot;
    public int Count { get { lock (_roots) return _cache == null ? 0 : checked((int)fk_dcache_count(_cache)); } }
    public IEnumerable<Dentry> Values => this.Select(static pair => pair.Value);

    // Only Dentry mutators publish hash state. The raw collection API is also
    // used for isolated indexes which do not represent a live parent.
    internal unsafe bool Publish(ReadOnlySpan<byte> key, Dentry? next, out Dentry? previous)
    {
        lock (_roots)
        {
            previous = null;
            if (_cache == null && next == null) return false;
            _cache ??= new Handle(fk_dcache_new());
            var hash = FsName.ComputeHash(key);
            fixed (byte* bytes = key)
            {
                var old = fk_dcache_lookup(_cache, hash, bytes, (nuint)key.Length);
                if (old != 0) previous = _roots[old].Value;
                if (previous == null && next == null) return false;
                var id = next == null ? 0UL : checked(++_nextRoot);
                if (next != null) _roots.Add(id, new(next.Name, next));
                if (fk_dcache_publish(_cache, hash, bytes, (nuint)key.Length, old, id,
                        (previous ?? next!).CacheState, (next ?? previous!).CacheState) == 0)
                {
                    if (id != 0) _roots.Remove(id);
                    return false;
                }
                if (old != 0) _roots.Remove(old);
                return true;
            }
        }
    }

    [DllImport(Lib)] private static extern unsafe int fk_dcache_publish(Handle cache, int hash, byte* key, nuint length,
        ulong old, ulong next, NativeDentryState previous, NativeDentryState replacement);

    public unsafe void Set(FsName key, Dentry value)
    {
        lock (_roots)
        {
            _cache ??= new Handle(fk_dcache_new());
            var id = checked(++_nextRoot);
            _roots.Add(id, new(key, value));
            ulong old;
            fixed (byte* bytes = key.Bytes)
                old = fk_dcache_set(_cache, key.GetHashCode(), bytes, (nuint)key.Length, id);
            if (old != 0) _roots.Remove(old);
        }
    }
    public bool TryGetValue(FsName key, out Dentry value) => TryGetValue(key.Bytes, out value);
    public unsafe bool TryGetValue(ReadOnlySpan<byte> key, out Dentry value)
    {
        lock (_roots)
        {
            ulong id = 0;
            if (_cache != null)
                fixed (byte* bytes = key) id = fk_dcache_lookup(_cache, FsName.ComputeHash(key), bytes, (nuint)key.Length);
            if (id != 0) { value = _roots[id].Value; return true; }
            value = null!;
            return false;
        }
    }
    public bool Remove(FsName key, out Dentry? removed) => Remove(key.Bytes, out removed);
    public bool Remove(FsName key) => Remove(key.Bytes, out _);
    public bool Remove(ReadOnlySpan<byte> key) => Remove(key, out _);
    public unsafe bool Remove(ReadOnlySpan<byte> key, out Dentry? removed)
    {
        lock (_roots)
        {
            ulong id = 0;
            if (_cache != null)
                fixed (byte* bytes = key) id = fk_dcache_remove(_cache, FsName.ComputeHash(key), bytes, (nuint)key.Length);
            if (id == 0) { removed = null; return false; }
            removed = _roots[id].Value;
            _roots.Remove(id);
            return true;
        }
    }
    public void Clear()
    {
        lock (_roots)
        {
            _cache?.Dispose();
            _cache = null;
            _roots.Clear();
        }
    }
    public unsafe IEnumerator<KeyValuePair<FsName, Dentry>> GetEnumerator()
    {
        lock (_roots)
        {
            if (_cache == null) return ((IEnumerable<KeyValuePair<FsName, Dentry>>)Array.Empty<KeyValuePair<FsName, Dentry>>()).GetEnumerator();
            var ids = new ulong[checked((int)fk_dcache_count(_cache))];
            fixed (ulong* output = ids)
                if (fk_dcache_snapshot(_cache, output, (nuint)ids.Length) != (nuint)ids.Length)
                    throw new InvalidOperationException("Dentry cache changed during snapshot");
            var entries = new KeyValuePair<FsName, Dentry>[ids.Length];
            for (var i = 0; i < ids.Length; i++) entries[i] = _roots[ids[i]];
            return ((IEnumerable<KeyValuePair<FsName, Dentry>>)entries).GetEnumerator();
        }
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal Handle(nint value) : base(true) => SetHandle(value);
        protected override bool ReleaseHandle() { fk_dcache_drop(handle); return true; }
    }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_dcache_new();
    [DllImport(Lib)] private static extern void fk_dcache_drop(nint cache);
    [DllImport(Lib)] private static extern nuint fk_dcache_count(Handle cache);
    [DllImport(Lib)] private static extern unsafe ulong fk_dcache_lookup(Handle cache, int hash, byte* bytes, nuint len);
    [DllImport(Lib)] private static extern unsafe ulong fk_dcache_set(Handle cache, int hash, byte* bytes, nuint len, ulong root);
    [DllImport(Lib)] private static extern unsafe ulong fk_dcache_remove(Handle cache, int hash, byte* bytes, nuint len);
    [DllImport(Lib)] private static extern unsafe nuint fk_dcache_snapshot(Handle cache, ulong* output, nuint capacity);
}
#endif
