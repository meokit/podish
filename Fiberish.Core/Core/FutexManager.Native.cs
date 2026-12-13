#if FIBER_NATIVE_KERNEL
using System.Buffers;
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
    internal readonly record struct Request(Key Source, Key Target, uint Mask, int Wake, int Second, int Requeue);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Batch(int First, int Second, int Drained, int TargetCreated, int TargetDrained,
        int Required);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Completion(ulong Ticket, ulong Drained);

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

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_register")]
    internal static partial int Enqueue(NativeFutex table, Key key, uint mask, int ownerOnly,
        ulong epoch, out ulong ticket);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_epoch")]
    internal static partial ulong Epoch(NativeFutex table, Key key);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_wake_parallel")]
    internal static partial int WakeParallel(NativeFutex table, Key key, uint mask, int count);

    [LibraryImport(NativeKernel.Library, EntryPoint = "fk_futex_drain")]
    internal static unsafe partial int Drain(NativeFutex table, Key key, Completion* output, int capacity);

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
    internal static unsafe partial Batch Select(NativeFutex table, Request request,
        ulong* tickets, int capacity);
}

public partial class FutexManager
{
    // Only the scheduler touches callback roots. Lanes use unique tickets
    // and keep new waits rooted on their own engine until the join.
    private readonly NativeFutex _table = new();
    private readonly Dictionary<ulong, Waiter> _pending = [];

#if FIBER_AARCH64_SMP
    internal NativeFutex NativeTable => _table;
    internal bool HasPendingWaiters => _pending.Count != 0;

    internal bool CanCompleteEmptyPrivateWake(FutexKey key, int count, uint bitsetMask) =>
        count <= 0 || NativeFutex.HasMatch(_table, NativeFutex.Key.Of(key), bitsetMask) == 0;

    internal ulong ReadEpoch(FutexKey key) => NativeFutex.Epoch(_table, NativeFutex.Key.Of(key));

    internal Waiter? TryParkParallel(FutexKey key, uint mask, ulong epoch) =>
        TryEnqueue(key, mask, false, NativeFutex.Key.Of(key), epoch);

    internal void PublishWait(Waiter waiter) => _pending.Add(waiter.Ticket, waiter);

    internal int WakeParallel(FutexKey key, int count, uint mask) =>
        NativeFutex.WakeParallel(_table, NativeFutex.Key.Of(key), mask, count);

    internal unsafe void DrainParallel(FutexKey key)
    {
        const int capacity = 64;
        NativeFutex.Completion* ready = stackalloc NativeFutex.Completion[capacity];
        var bucket = NativeFutex.Key.Of(key);
        int count;
        do
        {
            count = NativeFutex.Drain(_table, bucket, ready, capacity);
            for (var i = 0; i < count; i++)
            {
                var completion = ready[i];
                var waiter = _pending[completion.Ticket];
                if (completion.Drained != 0) waiter.Key.ReleaseRef();
                Complete(waiter);
            }
        } while (count == capacity);
    }
#endif

    private Waiter? TryEnqueue(FutexKey key, uint mask, bool ownerOnly, NativeFutex.Key native, ulong epoch)
    {
        var status = NativeFutex.Enqueue(_table, native, mask, ownerOnly ? 1 : 0, epoch, out var ticket);
        return status == -2 ? null : AdoptTicket(key, mask, ticket, status);
    }

    internal static Waiter AdoptTicket(FutexKey key, uint mask, ulong ticket, int created)
    {
        if (created is not (0 or 1) || ticket == 0)
            throw new InvalidOperationException("Invalid futex ticket or mask.");
        if (created == 1) key.AcquireRef();
        return new Waiter(key) { BitsetMask = mask, Ticket = ticket };
    }

    internal Waiter PrepareWait(FutexKey key, uint bitsetMask = LinuxConstants.FUTEX_BITSET_MATCH_ANY,
        bool ownerOnly = false)
    {
        // Guest lanes are quiescent during owner dispatch and checkpoint restore.
        var native = NativeFutex.Key.Of(key);
        var waiter = TryEnqueue(key, bitsetMask, ownerOnly, native, NativeFutex.Epoch(_table, native))
            ?? throw new InvalidOperationException("Concurrent wake during owner dispatch.");
        _pending.Add(waiter.Ticket, waiter);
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

    private void Complete(Waiter waiter)
    {
        _pending.Remove(waiter.Ticket);
        Withdraw(waiter);
        waiter.TryComplete();
    }

    internal int Wake(FutexKey key, int count, uint bitsetMask = LinuxConstants.FUTEX_BITSET_MATCH_ANY) =>
        count <= 0 ? 0 : Select(key, key, bitsetMask, count, 0, false).First;

    internal int Requeue(FutexKey sourceKey, FutexKey targetKey, int count) =>
        count <= 0 ? 0 : Select(sourceKey, targetKey, uint.MaxValue, 0, count, true).Second;

    internal NativeFutex.Batch Select(FutexKey key, FutexKey target, uint mask, int wake, int second, bool requeue)
    {
        var source = NativeFutex.Key.Of(key);
        var dest = second == 0 ? source : NativeFutex.Key.Of(target);
        var request = new NativeFutex.Request(source, dest, mask, wake, second, requeue ? 1 : 0);
        Span<ulong> local = stackalloc ulong[64];
        var batch = Apply(key, target, request, local);
        if (batch.Required == 0) return batch;
        // Only the quiescent owner runs compound operations, so the upper
        // bound returned by Rust cannot grow between calls.
        var buffer = ArrayPool<ulong>.Shared.Rent(batch.Required);
        try
        {
            batch = Apply(key, target, request, buffer);
            if (batch.Required != 0) throw new InvalidOperationException("Futex queue grew during owner dispatch.");
            return batch;
        }
        finally { ArrayPool<ulong>.Shared.Return(buffer); }
    }

    private unsafe NativeFutex.Batch Apply(FutexKey key, FutexKey target, NativeFutex.Request request,
        Span<ulong> tickets)
    {
        NativeFutex.Batch batch;
        fixed (ulong* output = tickets)
            batch = NativeFutex.Select(_table, request, output, tickets.Length);
        if (batch.TargetCreated != 0) target.AcquireRef();
        if (batch.Drained != 0) key.ReleaseRef();
        if (batch.TargetDrained != 0) target.ReleaseRef();

        // A callback may cancel or wake a moved waiter through its new key.
        var count = batch.First + batch.Second;
        if (request.Requeue != 0)
        {
            for (var i = batch.First; i < count; i++)
            {
                var waiter = _pending[tickets[i]];
                Withdraw(waiter);
                waiter.Key = target;
            }
            count = batch.First;
        }
        for (var i = 0; i < count; i++) Complete(_pending[tickets[i]]);
        return batch;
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
