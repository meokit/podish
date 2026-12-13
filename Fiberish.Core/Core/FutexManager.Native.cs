#if FIBER_NATIVE_KERNEL
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Native;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

internal sealed partial class NativeFutex : SafeHandleZeroOrMinusOneIsInvalid
{
    // The identity follows reference equality across compaction. A queue's waiter
    // keeps its owner alive. Neither Rust nor a pending ticket roots the CLR heap.
    private sealed class Owner
    {
        private static long _next;
        public readonly ulong Id = (ulong)Interlocked.Increment(ref _next);
    }

    private static readonly ConditionalWeakTable<object, Owner> Owners = new();

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Key(ulong OwnerId, ulong Page, uint Offset, uint Kind)
    {
        public static Key Of(FutexKey key) =>
            new(Owners.GetValue(key.Identity, static _ => new Owner()).Id,
                key.PageValue, key.OffsetWithinPage, (uint)key.Kind);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Batch(int Count, int Drained, int Created);

    internal NativeFutex() : base(true) => SetHandle(Create());

    protected override bool ReleaseHandle()
    {
        Free(handle);
        return true;
    }

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_new")]
    private static partial nint Create();

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_free")]
    private static partial void Free(nint table);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_wake_op")]
    internal static partial int WakeOp(uint encoded, uint oldValue, out uint newValue);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_wait")]
    internal static partial int Enqueue(NativeFutex table, Key key, ulong ticket, uint mask);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_remove")]
    internal static partial int Remove(NativeFutex table, Key key, ulong ticket);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_has_match")]
    internal static partial int HasMatch(NativeFutex table, Key key, uint mask);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_count")]
    internal static partial int Count(NativeFutex table, Key key);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_ordinal")]
    internal static partial int Ordinal(NativeFutex table, Key key, ulong ticket);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_next")]
    internal static partial ulong Next(NativeFutex table, Key key, ulong previous);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_select")]
    internal static unsafe partial Batch Select(NativeFutex table, Key key, Key target, uint mask,
        ulong* tickets, int capacity);
}

public partial class FutexManager
{
    // Single writer: the scheduler performs all mutations, including guest-word
    // comparison before enqueue. SMP lanes may only probe the Rust table. The
    // dictionary resolves callbacks, it never determines queue order/membership.
    private readonly NativeFutex _table = new();
    private readonly Dictionary<ulong, Waiter> _pending = [];
    private ulong _ticket;

#if FIBER_AARCH64_SMP
    internal bool CanCompleteEmptyPrivateWake(FutexKey key, int count, uint bitsetMask) =>
        count <= 0 || NativeFutex.HasMatch(_table, NativeFutex.Key.Of(key), bitsetMask) == 0;
#endif

    internal Waiter PrepareWait(FutexKey key, uint bitsetMask = LinuxConstants.FUTEX_BITSET_MATCH_ANY)
    {
        var waiter = new Waiter(key) { BitsetMask = bitsetMask, Ticket = checked(++_ticket) };
        _pending.Add(waiter.Ticket, waiter);
        if (NativeFutex.Enqueue(_table, NativeFutex.Key.Of(key), waiter.Ticket, bitsetMask) == 1)
            key.AcquireRef();
        return waiter;
    }

    internal Waiter? NextPiOwner(FutexKey key)
    {
        var native = NativeFutex.Key.Of(key);
        Waiter? best = null;
        for (ulong id = 0; (id = NativeFutex.Next(_table, native, id)) != 0;)
        {
            var w = _pending[id];
            if (w.PiTask is { Exited: false } t && (best == null || t.EffectiveRank > best.PiTask!.EffectiveRank))
                best = w;
        }
        return best;
    }

    private static void Withdraw(Waiter waiter)
    {
        if (waiter.PiTask is not { } task) return;
        task.PiBlockedOn = null;
        task.CommonKernel.WithdrawPriority(waiter);
    }

    private bool Remove(Waiter waiter)
    {
        if (!_pending.TryGetValue(waiter.Ticket, out var current) || current != waiter) return false;
        var drained = NativeFutex.Remove(_table, NativeFutex.Key.Of(waiter.Key), waiter.Ticket);
        if (drained < 0) return false; // A wake already claimed this ticket.
        _pending.Remove(waiter.Ticket);
        Withdraw(waiter);
        if (drained != 0) waiter.Key.ReleaseRef();
        return true;
    }

    internal void TransferPi(Waiter next)
    {
        var owner = next.PiTask!;
        if (!Remove(next)) throw new InvalidOperationException("Missing PI owner.");
        var key = NativeFutex.Key.Of(next.Key);
        for (ulong id = 0; (id = NativeFutex.Next(_table, key, id)) != 0;)
        {
            var w = _pending[id];
            if (w.PiTask is { } t)
            {
                t.PiBlockedOn = owner;
                owner.CommonKernel.DonatePriority(w, t, owner);
            }
        }
        next.AcquiredPi = true;
        next.TryComplete();
    }

    private void CancelWait(Waiter waiter)
    {
        if (Remove(waiter)) waiter.TryCancel();
    }

    internal int Wake(FutexKey key, int count, uint bitsetMask = LinuxConstants.FUTEX_BITSET_MATCH_ANY) =>
        Select(key, null, count, bitsetMask);

    internal int Requeue(FutexKey sourceKey, FutexKey targetKey, int count) =>
        Select(sourceKey, targetKey, count, 0);

    private unsafe int Select(FutexKey key, FutexKey? target, int count, uint mask)
    {
        if (count <= 0) return 0;
        var source = NativeFutex.Key.Of(key);
        var dest = target.HasValue ? NativeFutex.Key.Of(target.Value) : default;
        const int capacity = 64;
        ulong* tickets = stackalloc ulong[capacity];
        var total = 0;
        while (total < count)
        {
            var limit = Math.Min(count - total, capacity);
            var batch = NativeFutex.Select(_table, source, dest, mask, tickets, limit);
            if (batch.Created != 0) target!.Value.AcquireRef();
            if (batch.Drained != 0) key.ReleaseRef();
            for (var i = 0; i < batch.Count; i++)
            {
                var ticket = tickets[i];
                var waiter = _pending[ticket];
                Withdraw(waiter);
                if (target.HasValue)
                    waiter.Key = target.Value;
                else
                {
                    _pending.Remove(ticket);
                    waiter.TryComplete();
                }
            }
            total += batch.Count;
            if (batch.Count < limit || batch.Drained != 0) break;
        }
        return total;
    }

    internal int CheckpointTotalWaiterCount => _pending.Count;

    internal int CheckpointOrdinal(Waiter waiter)
    {
        if (!waiter.IsCompleted && _pending.TryGetValue(waiter.Ticket, out var current) && current == waiter)
        {
            var ordinal = NativeFutex.Ordinal(_table, NativeFutex.Key.Of(waiter.Key), waiter.Ticket);
            if (ordinal >= 0) return ordinal;
        }
        throw new CheckpointNotQuiescentException("Futex waiter is missing from its queue.");
    }

    internal int GetWaiterCount(FutexKey key) => NativeFutex.Count(_table, NativeFutex.Key.Of(key));
}
#endif
