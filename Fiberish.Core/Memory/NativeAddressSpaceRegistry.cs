#if FIBER_NATIVE_KERNEL
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativeAddressSpaceRegistry : SafeHandleZeroOrMinusOneIsInvalid
{
    private sealed class Identity(ulong value) { internal readonly ulong Value = value; }
    private readonly ConditionalWeakTable<object, Identity> _identities = new();
    private long _nextIdentity;
    internal NativeAddressSpaceRegistry() : base(true) => SetHandle(fk_engine_registry_new());
    private ulong Id(object value) => _identities.GetValue(value,
        _ => new Identity(unchecked((ulong)Interlocked.Increment(ref _nextIdentity)))).Value;
    internal bool Register(Engine engine, VMAManager mm) => fk_engine_registry_register(this, Id(engine), Id(mm)) != 0;
    internal void Unregister(Engine engine) => fk_engine_registry_unregister(this, Id(engine));
    protected override bool ReleaseHandle() { fk_engine_registry_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_engine_registry_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_engine_registry_drop(nint registry);
    [DllImport(NativeKernel.Library)] private static extern int fk_engine_registry_register(NativeAddressSpaceRegistry registry, ulong engine, ulong mm);
    [DllImport(NativeKernel.Library)] private static extern void fk_engine_registry_unregister(NativeAddressSpaceRegistry registry, ulong engine);
}
#endif
