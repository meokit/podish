#if FIBER_AARCH64_SMP && (PODISH_BROWSER_SYNC || FIBER_NATIVE_KERNEL)
using System.Runtime.InteropServices;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    // Shared with Rust leases.rs OwnedRoute. Task and State are opaque numeric
    // identities addressable through the owner-rooted plan, never dereferenced.
    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct OwnedRoute
    {
        internal readonly ulong Allowed;
        internal readonly int Slot;
        internal readonly int Rank;
        internal readonly ulong Epoch;
        internal readonly ulong Task;
        internal readonly ulong State;
        internal readonly int Tid;
        internal readonly int ReadySlot;

        internal OwnedRoute(FiberTask task, ulong allowed, int slot, int rank)
        {
            Allowed = allowed;
            Slot = slot;
            Rank = rank;
            Epoch = task.LifecycleEpoch;
            Task = (ulong)(nuint)task.NativeState.DangerousGetHandle();
            State = (ulong)(nuint)task.CPU.State;
            Tid = task.TID;
            ReadySlot = task.ReadySlot;
        }
    }
}
#endif
