#if FIBER_AARCH64_SMP
using Fiberish.Cpu.Native;
using Fiberish.Memory;
using Fiberish.Native;

namespace Fiberish.Core;

public partial class Engine
{
#if FIBER_GUEST_I386
    private Action? _mixedGuestQuiescence;

    internal void SetMixedGuestQuiescence(Action? quiesce) => _mixedGuestQuiescence = quiesce;
#endif

    internal void QuiesceMixedGuestPeers()
    {
#if FIBER_GUEST_I386
        _mixedGuestQuiescence?.Invoke();
#endif
    }

    internal bool CanCopyFromParallelGuest(ulong address, int length) =>
        IsAArch64 && length >= 0 && AArch64Native.CanCopyGuestMemoryNoFault(State, address, (nuint)length, 0) != 0;

    internal bool CanCopyToParallelGuest(ulong address, int length)
    {
        if (!IsAArch64 || length < 0 ||
            AArch64Native.CanCopyGuestMemoryNoFault(State, address, (nuint)length, 1) == 0)
            return false;

        if (length == 0) return true;
        if (Owner is not FiberTask task) return false;
        // Native permissions cover writes within the current MMU. A shared
        // MM can also publish new private bindings during live fault service.
        var memory = task.Process.Mem;
        if (_parallelFaultMode == ParallelFaultMode.Shared)
        {
            lock (memory.ParallelFaultGate) return CanWriteParallelGuestBindings(memory, address, length);
        }
        return CanWriteParallelGuestBindings(memory, address, length);
    }

    private static bool CanWriteParallelGuestBindings(VMAManager memory, ulong address, int length)
    {
        var mappings = memory.PageMapping;
        var end = address + (uint)length;
        for (var page = address & LinuxConstants.PageMask64; page < end; page += LinuxConstants.PageSize)
        {
            if (!mappings.TryGetBinding(page, out var binding) || binding?.Page is not { } resident ||
                !resident.HostPage.IsPooledWithoutExecAliasesWhileMapped())
                return false;
        }
        return true;
    }

    internal unsafe bool TryCopyFromParallelGuest(ulong address, Span<byte> data)
    {
        if (!IsAArch64) return false;
        fixed (byte* buffer = data)
            return AArch64Native.TryReadGuestMemoryNoFault(State, address, buffer, (nuint)data.Length) != 0;
    }

    internal unsafe bool TryCopyToParallelGuest(ulong address, ReadOnlySpan<byte> data)
    {
        if (!CanCopyToParallelGuest(address, data.Length)) return false;
        fixed (byte* buffer = data)
            return AArch64Native.TryWriteGuestMemoryNoFault(State, address, buffer, (nuint)data.Length) != 0;
    }
}
#endif
