#if FIBER_NATIVE_KERNEL || FIBER_RUST_FUTEX
namespace Fiberish.Core;

internal static class NativeKernel
{
    // Both Rust crates are linked into one native library (including NativeAOT).
    internal const string Library = "fiberish_netstack";
}
#endif
