#if FIBER_NATIVE_KERNEL
using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Syscalls;

// CLR roots and weak object-to-token mapping only; Rust owns snapshot membership and IDs.
internal sealed class NativeCaptureIds<T> : SafeHandleZeroOrMinusOneIsInvalid, IEnumerable<KeyValuePair<T, int>> where T : class
{
    private sealed class Identity { internal readonly ulong Id = checked((ulong)Interlocked.Increment(ref _next)); }
    private static long _next;
    private static readonly ConditionalWeakTable<T, Identity> Identities = new();
    private readonly List<KeyValuePair<T, int>> _roots = [];
    internal NativeCaptureIds() : base(true) => SetHandle(NativeCaptureAbi.New());
    internal static ulong IdentityOf(T key) => Identities.GetValue(key, static _ => new Identity()).Id;
    internal int Count => checked((int)NativeCaptureAbi.Count(this));
    internal bool TryGetValue(T key, out int value)
    {
        value = NativeCaptureAbi.Lookup(this, IdentityOf(key));
        return value >= 0;
    }
    internal bool ContainsKey(T key) => TryGetValue(key, out _);
    internal void Add(T key, int value)
    {
        _roots.EnsureCapacity(checked(_roots.Count + 1));
        if (NativeCaptureAbi.Add(this, IdentityOf(key), value) == 0)
            throw new ArgumentException("Duplicate or invalid snapshot identity");
        _roots.Add(new KeyValuePair<T, int>(key, value));
    }
    public IEnumerator<KeyValuePair<T, int>> GetEnumerator() => _roots.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    protected override bool ReleaseHandle() { NativeCaptureAbi.Drop(handle); return true; }
}
internal static class NativeCaptureAbi
{
    [DllImport(NativeKernel.Library, EntryPoint = "fk_capture_ids_new")] internal static extern nint New();
    [DllImport(NativeKernel.Library, EntryPoint = "fk_capture_ids_drop")] internal static extern void Drop(nint ids);
    [DllImport(NativeKernel.Library, EntryPoint = "fk_capture_ids_lookup")] internal static extern int Lookup(SafeHandle ids, ulong key);
    [DllImport(NativeKernel.Library, EntryPoint = "fk_capture_ids_count")] internal static extern nuint Count(SafeHandle ids);
    [DllImport(NativeKernel.Library, EntryPoint = "fk_capture_ids_add")] internal static extern int Add(SafeHandle ids, ulong key, int value);
}
#endif
