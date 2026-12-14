#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

public partial class VMAManager
{
    private readonly List<(ulong Page, LockedGuestPageEntry Entry)> _pinRoots = [];
    private const string PinLib = NativeKernel.Library;
    [DllImport(PinLib)] private static extern int fk_vm_pin_slot(NativeVmaIndex index, ulong page, int action);
    [DllImport(PinLib)] private static extern int fk_vm_pin_future(NativeVmaIndex index, ulong bit, int set);
    [DllImport(PinLib)] private static extern long fk_vm_bytes(NativeVmaIndex index, ulong start, ulong end, int kind);
    [DllImport(PinLib)] private static extern int fk_vm_pin_first(NativeVmaIndex index, ulong start, ulong end, out ulong page);
    [DllImport(PinLib)] private static extern void fk_vm_pin_mode(NativeVmaIndex index, int unlock, int future, int onFault);

    public bool LockFutureMappings
    {
        get => fk_vm_pin_future(_vmas.Index, 1, -1) != 0;
        set => fk_vm_pin_future(_vmas.Index, 1, value ? 1 : 0);
    }
    public bool LockFutureOnFault
    {
        get => fk_vm_pin_future(_vmas.Index, 2, -1) != 0;
        set => fk_vm_pin_future(_vmas.Index, 2, value ? 1 : 0);
    }

    public long GetTotalVmBytes() => fk_vm_bytes(_vmas.Index, 0, ulong.MaxValue, 0);
    public long GetTotalLockedVmBytes() => fk_vm_bytes(_vmas.Index, 0, ulong.MaxValue, 1);
    public long GetAdditionalLockBytes(ulong start, ulong end) => fk_vm_bytes(_vmas.Index, start, end, 2);

    [StructLayout(LayoutKind.Sequential)]
    private struct PinRequest { public ulong Page; public int Slot; }
    private enum PinAction { Done, Fault, Resident, Pin }

    private sealed class PinPlan : SafeHandleZeroOrMinusOneIsInvalid
    {
        [DllImport(PinLib)] private static extern nint fk_vm_pin_begin(NativeVmaIndex index, ulong start, ulong end,
            int all, int onFault, int future);
        [DllImport(PinLib)] private static extern void fk_vm_pin_drop(nint plan);
        [DllImport(PinLib)] internal static extern PinAction fk_vm_pin_step(PinPlan plan, NativeVmaIndex index,
            int reply, out PinRequest request);
        [DllImport(PinLib)] internal static extern int fk_vm_pin_rollback(PinPlan plan, out ulong page);
        internal PinPlan(NativeVmaIndex index, ulong start, ulong end, bool all, bool onFault, bool future) : base(true)
            => SetHandle(fk_vm_pin_begin(index, start, end, all ? 1 : 0, onFault ? 1 : 0, future ? 1 : 0));
        protected override bool ReleaseHandle() { fk_vm_pin_drop(handle); return true; }
    }

    public int LockRange(ulong start, ulong len, bool onFault, Engine engine)
    {
        if (len == 0) return 0;
        var rc = NativeFlags(start, len, EditKind.Split);
        return rc != 0 ? rc : RunPinPlan(start, start + len, false, false, onFault, engine);
    }

    public int MlockAll(bool current, bool future, bool onFault, Engine engine)
    {
        if (current) return RunPinPlan(0, ulong.MaxValue, true, future, onFault, engine);
        fk_vm_pin_mode(_vmas.Index, 0, future ? 1 : 0, onFault ? 1 : 0);
        return 0;
    }

    public void MunlockAll()
    {
        fk_vm_pin_mode(_vmas.Index, 1, 0, 0);
        ReleaseAllGuestPageLocks();
    }

    private int RunPinPlan(ulong start, ulong end, bool all, bool future, bool onFault, Engine engine)
    {
        using var plan = new PinPlan(_vmas.Index, start, end, all, onFault, future);
        var reply = 0;
        try
        {
            while (true)
            {
                var action = PinPlan.fk_vm_pin_step(plan, _vmas.Index, reply, out var request);
                switch (action)
                {
                    case PinAction.Fault:
                        reply = (int)HandleFaultDetailedCore(request.Page, false, engine, autoLock: false);
                        break;
                    case PinAction.Resident:
                        reply = IsPageResident(_vmas[request.Slot], request.Page) ? 1 : 0;
                        break;
                    case PinAction.Pin:
                        reply = AcquirePin(_vmas[request.Slot], request.Page);
                        break;
                    default:
                        return (int)action;
                }
            }
        }
        finally
        {
            // Successful publication clears the rollback log in Rust.
            while (PinPlan.fk_vm_pin_rollback(plan, out var page) != 0)
                ReleaseGuestPageLock(page);
        }
    }

    [DllImport(PinLib)] private static extern int fk_vm_pin_source(int file, nint privatePtr, nint window, nint shared, nint installed);
    [DllImport(PinLib)] private static extern int fk_vm_resident(int file, nint privatePtr, nint shared, nint installed);

    private bool IsPageResident(VmArea vma, ulong page)
    {
        var index = vma.GetPageIndex(page);
        PageMapping.TryGet(page, out var installed);
        return fk_vm_resident(vma.IsFileBacked ? 1 : 0, vma.VmAnonVma?.PeekPage(index) ?? 0,
            vma.IsFileBacked ? vma.VmMapping?.PeekPage(index) ?? 0 : 0, installed) != 0;
    }

    private bool TryResolveLockedPageEntry(VmArea vma, ulong page, out LockedGuestPageEntry entry)
    {
        var index = vma.GetPageIndex(page);
        var anon = vma.VmAnonVma?.PeekVmPage(index);
        var shared = vma.VmMapping?.PeekVmPage(index);
        PageMapping.TryGetBinding(page, out var installed);
        var inode = vma.IsFileBacked ? ResolveCurrentFileMappingBacking(vma.FileMapping) : null;
        var window = inode != null && inode.TryGetMappingPageRecord(index, out var record) &&
                     record.BackingKind == FilePageBackingKind.HostMappedWindow ? record.Ptr : 0;
        switch (fk_vm_pin_source(vma.IsFileBacked ? 1 : 0, anon?.Ptr ?? 0, window, shared?.Ptr ?? 0, installed?.Ptr ?? 0))
        {
            case 1:
                entry = new(anon!.Value.Ptr, null, 0, false, anon.Value.HostPage);
                return true;
            case 2:
                var host = shared?.Ptr == window ? shared.Value.HostPage :
                    MemoryContext.HostPages.TryLookup(window, out var resolved) ? resolved : default;
                entry = new(window, inode, index, true, host);
                return true;
            case 3:
                entry = new(shared!.Value.Ptr, null, 0, false, shared.Value.HostPage);
                return true;
            case 4:
                entry = new(installed!.Value.Ptr, null, 0, false, installed.Value.HostPage);
                return true;
            default:
                entry = default;
                return false;
        }
    }

    private bool EnsureGuestPageLocked(VmArea vma, ulong page) => AcquirePin(vma, page) >= 0;

    // The slot directory is changed only after the driver has a replacement
    // pin. Return 1 for a new pin, 0 for a retained/rebound one and -1 on error.
    private int AcquirePin(VmArea vma, ulong page)
    {
        if (!TryResolveLockedPageEntry(vma, page, out var next)) return 0;
        var previous = fk_vm_pin_slot(_vmas.Index, page, 0);
        if (previous >= 0 && _pinRoots[previous].Entry.Equals(next)) return 0;
        _pinRoots.EnsureCapacity(_pinRoots.Count + 1);
        if (next.HasPinnedHostPage && !next.PinnedHostPage.TryPin()) return -1;
        bool acquired = false;
        try
        {
            acquired = next.IsHostMappedWindow
                ? ((IHostMappedCacheDropper)next.FileBackingInode!).TryLockPageRange(next.FilePageIndex, 1, out _)
                : MemoryContext.HostLocks.TryAcquireRange(next.HostPtr, LinuxConstants.PageSize);
            if (!acquired) return -1;
        }
        finally
        {
            if (!acquired && next.HasPinnedHostPage) next.PinnedHostPage.Unpin();
        }

        var slot = fk_vm_pin_slot(_vmas.Index, page, 1);
        if (slot == _pinRoots.Count)
        {
            _pinRoots.Add((page, next));
            return 1;
        }
        var old = _pinRoots[slot].Entry;
        _pinRoots[slot] = (page, next);
        ReleaseLockEntry(old);
        return 0;
    }

    private void ReleaseHostMappedGuestLocksForInode(MappingBackedInode inode)
    {
        for (int i = _pinRoots.Count - 1; i >= 0; i--)
        {
            var (page, entry) = _pinRoots[i];
            if (entry.IsHostMappedWindow && ReferenceEquals(entry.FileBackingInode, inode))
                ReleaseGuestPageLock(page);
        }
    }

    private void ReleaseGuestPageLock(ulong page)
    {
        var slot = fk_vm_pin_slot(_vmas.Index, page, 2);
        if (slot < 0) return;
        var old = _pinRoots[slot].Entry;
        _pinRoots[slot] = _pinRoots[^1];
        _pinRoots.RemoveAt(_pinRoots.Count - 1);
        ReleaseLockEntry(old);
    }

    private void ReleaseGuestPageLocksInRange(ulong start, ulong end)
    {
        while (_pinRoots.Count != 0 && fk_vm_pin_first(_vmas.Index, start, end, out var page) != 0)
            ReleaseGuestPageLock(page);
    }

    private void ReleaseAllGuestPageLocks() => ReleaseGuestPageLocksInRange(0, ulong.MaxValue);
}
#endif
