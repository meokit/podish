#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;

namespace Fiberish.VFS;

internal static class NativeDentryBinding
{
    internal static ulong Begin(NativeDentryState state, bool positive) => fk_dentry_binding_begin(state, positive ? 1 : 0);
    internal static bool Finish(NativeDentryState state, ulong token, bool commit) => fk_dentry_binding_finish(state, token, commit ? 1 : 0) != 0;
    [DllImport(NativeKernel.Library)] private static extern ulong fk_dentry_binding_begin(NativeDentryState state, int positive);
    [DllImport(NativeKernel.Library)] private static extern int fk_dentry_binding_finish(NativeDentryState state, ulong token, int commit);
}
#endif
