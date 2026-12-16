using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

// Shared Rust task/thread-group lifetime epochs. Every queued signal ingress
// carries the epoch captured at admission and revalidates it on the owner, so
// a recycled TID or TGID cannot receive an older task's signal.
internal sealed class NativeExitCoordinator : SafeHandleZeroOrMinusOneIsInvalid
{
    private const string Lib = NativeKernel.Library;

    internal NativeExitCoordinator() : base(true) => SetHandle(fk_exit_new());
    protected override bool ReleaseHandle() { fk_exit_free(handle); return true; }

    internal ulong RegisterGroup(int tgid) => fk_exit_group_register(this, tgid);
    internal ulong EnsureGroup(int tgid) => fk_exit_group_ensure(this, tgid);
    internal ulong GroupEpoch(int tgid) => fk_exit_group_epoch(this, tgid);
    internal bool GroupValid(int tgid, ulong epoch) => fk_exit_group_valid(this, tgid, epoch) != 0;
    internal ulong RegisterTask(int tid, int tgid, ulong groupEpoch, NativeTask task) =>
        fk_exit_task_register_owned(this, tid, tgid, groupEpoch, task);
    internal ulong TaskEpoch(int tid) => fk_exit_task_epoch(this, tid);
    internal bool TaskValid(int tid, ulong epoch) => fk_exit_task_valid(this, tid, epoch) != 0;
    internal bool CloseTask(int tid, ulong epoch) => fk_exit_task_close(this, tid, epoch) != 0;
    internal bool TryClaimReady(ulong epoch, NativeTask task) =>
        fk_exit_task_claim_ready(this, epoch, task) != 0;
    internal int CloseGroup(int tgid, ulong epoch) => fk_exit_group_close(this, tgid, epoch);

    [DllImport(Lib)] private static extern nint fk_exit_new();
    [DllImport(Lib)] private static extern void fk_exit_free(nint coordinator);
    [DllImport(Lib)] private static extern ulong fk_exit_group_register(NativeExitCoordinator coordinator, int tgid);
    [DllImport(Lib)] private static extern ulong fk_exit_group_ensure(NativeExitCoordinator coordinator, int tgid);
    [DllImport(Lib)] private static extern ulong fk_exit_group_epoch(NativeExitCoordinator coordinator, int tgid);
    [DllImport(Lib)] private static extern int fk_exit_group_valid(NativeExitCoordinator coordinator, int tgid, ulong epoch);
    [DllImport(Lib)] private static extern ulong fk_exit_task_register_owned(NativeExitCoordinator coordinator, int tid, int tgid, ulong groupEpoch, NativeTask task);
    [DllImport(Lib)] private static extern ulong fk_exit_task_epoch(NativeExitCoordinator coordinator, int tid);
    [DllImport(Lib)] private static extern int fk_exit_task_valid(NativeExitCoordinator coordinator, int tid, ulong epoch);
    [DllImport(Lib)] private static extern int fk_exit_task_close(NativeExitCoordinator coordinator, int tid, ulong epoch);
    [DllImport(Lib)] private static extern int fk_exit_task_claim_ready(NativeExitCoordinator coordinator, ulong epoch, NativeTask task);
    [DllImport(Lib)] private static extern int fk_exit_group_close(NativeExitCoordinator coordinator, int tgid, ulong epoch);
}
