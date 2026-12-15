using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

/// <summary>
///     Coordinates guest-execution reader epochs with deferred backing-page
///     reclamation. The Rust state owns guard ordering, retirement epochs and
///     address-space invalidation acknowledgements; this wrapper owns the
///     managed backing handles and releases them outside every lock.
/// </summary>
internal sealed class MemoryLifetime : IDisposable
{
    [ThreadStatic] private static MemoryLifetime? s_scopeLifetime;
    [ThreadStatic] private static VMAManager? s_scopeManager;
    [ThreadStatic] private static ulong s_refreshedSpace;
    [ThreadStatic] private static ulong s_refreshedSequence;

    private readonly Handle _handle = new();
    private readonly ConcurrentDictionary<ulong, BackingPageHandle> _pending = new();
    private readonly ConcurrentQueue<BackingPageHandle> _rejected = new();
    private long _nextToken;
    private int _pendingCount;
    private int _rejectedCount;
    private int _activeGuards;
    private long _totalRetired;
    private int _disposed;
    private int _draining;
    private int _drainRequested;

    internal bool HasPendingDeferredReleases =>
        Volatile.Read(ref _pendingCount) != 0 || Volatile.Read(ref _rejectedCount) != 0;
    internal int DeferredReleaseCount => Volatile.Read(ref _pendingCount) + Volatile.Read(ref _rejectedCount);
    internal long TotalDeferredReleaseCount => Interlocked.Read(ref _totalRetired);
    internal int ReadyDeferredReleaseCount => checked((int)_handle.ReadyCount());
    internal ulong ActiveGuardCount => (ulong)Math.Max(0, Volatile.Read(ref _activeGuards));
    internal long ReleasedDeferredReleaseCount => (long)_handle.Released();
    internal long RetiredDeferredReleaseCount => (long)_handle.Retired();
    internal int AddressSpaceAckCount => checked((int)_handle.SpaceCount());

    internal readonly struct RetirementScope : IDisposable
    {
        private readonly MemoryLifetime? _previousLifetime;
        private readonly VMAManager? _previousManager;
        private readonly ulong _previousRefreshedSpace;
        private readonly ulong _previousRefreshedSequence;

        internal RetirementScope(MemoryLifetime? previousLifetime, VMAManager? previousManager,
            ulong previousRefreshedSpace, ulong previousRefreshedSequence)
        {
            _previousLifetime = previousLifetime;
            _previousManager = previousManager;
            _previousRefreshedSpace = previousRefreshedSpace;
            _previousRefreshedSequence = previousRefreshedSequence;
        }

        public void Dispose()
        {
            var currentLifetime = s_scopeLifetime;
            var currentManager = s_scopeManager;
            var currentSpace = s_refreshedSpace;
            var currentSequence = s_refreshedSequence;
            var sameContext = ReferenceEquals(_previousLifetime, currentLifetime) &&
                              ReferenceEquals(_previousManager, currentManager);
            s_scopeLifetime = _previousLifetime;
            s_scopeManager = _previousManager;
            if (sameContext && currentSpace != 0)
            {
                s_refreshedSpace = currentSpace;
                s_refreshedSequence = currentSequence;
            }
            else
            {
                s_refreshedSpace = _previousRefreshedSpace;
                s_refreshedSequence = _previousRefreshedSequence;
            }
        }
    }

    internal RetirementScope EnterRetirementScope(VMAManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        var sameContext = ReferenceEquals(s_scopeLifetime, this) && ReferenceEquals(s_scopeManager, manager);
        var scope = new RetirementScope(s_scopeLifetime, s_scopeManager, s_refreshedSpace, s_refreshedSequence);
        s_scopeLifetime = this;
        s_scopeManager = manager;
        if (!sameContext)
        {
            s_refreshedSpace = 0;
            s_refreshedSequence = 0;
        }
        return scope;
    }

    private bool TryGetRetirementContext(out ulong space, out ulong sequence, out VMAManager? manager)
    {
        manager = s_scopeManager;
        if (manager != null && ReferenceEquals(s_scopeLifetime, this))
        {
            space = manager.MappingOwnerId;
            var current = manager.CurrentCodeCacheSequence;
            sequence = current > 0 ? (ulong)current : 0;
            return true;
        }

        space = 0;
        sequence = 0;
        manager = null;
        return false;
    }

    internal MemoryLifetimeGuard EnterGuestExecution()
    {
        var guard = EnterGuard();
        if (guard == 0)
            throw new InvalidOperationException("Could not acquire a guest execution lifetime guard.");
        return new MemoryLifetimeGuard(this, guard);
    }

    internal MemoryLifetimeGuard EnterRetirementGuard()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(MemoryLifetime));
        var guard = EnterGuard();
        if (guard == 0)
            throw new InvalidOperationException("Could not acquire a retirement lifetime guard.");
        return new MemoryLifetimeGuard(this, guard);
    }

    internal ulong EnterGuard()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(MemoryLifetime));
        var guard = _handle.Enter();
        if (guard != 0) Interlocked.Increment(ref _activeGuards);
        return guard;
    }

    internal bool LeaveGuard(ulong guard)
    {
        if (!_handle.Leave(guard)) return false;
        Interlocked.Decrement(ref _activeGuards);
        return true;
    }

    internal void PublishInvalidation(ulong space, ulong sequence)
    {
        if (space == 0 || sequence == 0) return;
        _handle.Publish(space, sequence);
    }

    internal void AcknowledgeInvalidation(ulong space, ulong sequence)
    {
        if (space == 0) return;
        _handle.Acknowledge(space, sequence);
        DrainReady();
    }

    internal void ForgetSpace(ulong space)
    {
        if (space == 0) return;
        _handle.ForgetSpace(space);
    }

    internal bool TryClose() =>
        Volatile.Read(ref _disposed) != 0 || _handle.TryCloseLifetime() != 0;

    // Transfer ownership of one backing handle. When no reader guard is live
    // the Rust side can confirm an allocation-free immediate release; otherwise
    // the handle and its backing memory stay alive until older guards leave and
    // the relevant address-space invalidation has been acknowledged.
    internal void ReleaseOrDeferBacking(ref BackingPageHandle handle)
    {
        if (!handle.IsValid) return;
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(MemoryLifetime));

        var local = handle;
        handle = default;
        TryGetRetirementContext(out var space, out var sequence, out var manager);
        // Keep nonzero (space, sequence) requirements intact across both the
        // immediate and deferred paths. A scoped retirement guard makes the
        // backing pending until that scope exits (after any publication on the
        // same thread); without a guard the allocation-free immediate path is
        // still available when readers are absent and the sequence is already
        // acknowledged.
        var activeGuards = Volatile.Read(ref _activeGuards);
        if (activeGuards == 0 && _handle.TryImmediate(space, sequence) != 0)
        {
            Interlocked.Increment(ref _totalRetired);
            BackingPageHandle.Release(ref local);
            return;
        }
        if (space != 0 && manager != null &&
            (s_refreshedSpace != space || s_refreshedSequence != sequence))
        {
            // Record the current acknowledgement once per (space, sequence) in
            // this retirement scope. Large unmaps therefore do not grab the
            // registry lock once per retired page, while a stale engine still
            // blocks immediate release even with zero guards.
            manager.RefreshInvalidationAcknowledgment();
            s_refreshedSpace = space;
            s_refreshedSequence = sequence;
            if (Volatile.Read(ref _activeGuards) == 0 && _handle.TryImmediate(space, sequence) != 0)
            {
                Interlocked.Increment(ref _totalRetired);
                BackingPageHandle.Release(ref local);
                return;
            }
        }

        var token = unchecked((ulong)Interlocked.Increment(ref _nextToken));
        if (token == 0) token = unchecked((ulong)Interlocked.Increment(ref _nextToken));
        if (!_pending.TryAdd(token, local))
        {
            BackingPageHandle.Release(ref local);
            return;
        }
        Interlocked.Increment(ref _pendingCount);
        if (!_handle.Retire(token, space, sequence))
        {
            if (_pending.TryRemove(token, out var rejectedHandle))
            {
                Interlocked.Decrement(ref _pendingCount);
                // A rejected retirement must never recycle backing that an
                // active reader can still reach. Keep it in the conservative
                // fallback queue until all guards leave.
                if (Volatile.Read(ref _activeGuards) > 0)
                {
                    _rejected.Enqueue(rejectedHandle);
                    Interlocked.Increment(ref _rejectedCount);
                }
                else
                {
                    BackingPageHandle.Release(ref rejectedHandle);
                }
            }
            return;
        }

        Interlocked.Increment(ref _totalRetired);
        if (Volatile.Read(ref _activeGuards) == 0)
            DrainReady();
    }

    internal int DrainReady()
    {
        if (Volatile.Read(ref _pendingCount) == 0 && Volatile.Read(ref _rejectedCount) == 0)
            return 0;
        var released = 0;
        while (true)
        {
            // Publish the request before trying to become the owner. If
            // another owner observes the empty queue and clears _draining
            // before our CAS, either our CAS succeeds (we become owner) or
            // the owner sees this request after clearing _draining and loops.
            Interlocked.Exchange(ref _drainRequested, 1);
            if (Interlocked.CompareExchange(ref _draining, 1, 0) != 0)
                return released;
            Interlocked.Exchange(ref _drainRequested, 0);
            try
            {
                released += DrainReadyChunks();
            }
            finally
            {
                // Full fence: pair the drain release with the producer's
                // request-before-CAS publication so store-load reordering
                // cannot hide a request that arrived during the last take.
                Interlocked.Exchange(ref _draining, 0);
            }
            if (Volatile.Read(ref _drainRequested) == 0)
                return released;
        }
    }

    private int DrainReadyChunks()
    {
        var released = 0;
        Span<ulong> tokens = stackalloc ulong[64];
        while (true)
        {
            nuint count;
            unsafe
            {
                fixed (ulong* output = tokens)
                    count = _handle.TryTake(output, (nuint)tokens.Length);
            }
            if (count == 0) break;
            if (count <= (nuint)tokens.Length)
            {
                for (var i = 0; i < (int)count; ++i)
                    if (ReleaseToken(tokens[i])) ++released;
                continue;
            }

            // The Rust call reports the current ready count without consuming
            // anything when capacity is insufficient. Grow and retry until the
            // count fits; never interpret an oversized result as taken tokens.
            var capacity = checked((int)count);
            while (true)
            {
                var rented = ArrayPool<ulong>.Shared.Rent(capacity);
                try
                {
                    nuint taken;
                    unsafe
                    {
                        fixed (ulong* output = rented)
                            taken = _handle.TryTake(output, (nuint)rented.Length);
                    }
                    if (taken > (nuint)rented.Length)
                    {
                        capacity = checked((int)taken);
                        continue;
                    }
                    for (var i = 0; i < (int)taken; ++i)
                        if (ReleaseToken(rented[i])) ++released;
                    break;
                }
                finally
                {
                    ArrayPool<ulong>.Shared.Return(rented);
                }
            }
        }

        if (Volatile.Read(ref _activeGuards) == 0)
        {
            while (_rejected.TryDequeue(out var handle))
            {
                Interlocked.Decrement(ref _rejectedCount);
                BackingPageHandle.Release(ref handle);
                ++released;
            }
        }
        return released;
    }

    private bool ReleaseToken(ulong token)
    {
        if (!_pending.TryRemove(token, out var handle))
            throw new InvalidOperationException("Deferred backing release was published twice.");
        Interlocked.Decrement(ref _pendingCount);
        BackingPageHandle.Release(ref handle);
        return true;
    }

    private void ReleaseAllPending()
    {
        foreach (var token in _pending.Keys)
            if (_pending.TryRemove(token, out var handle))
            {
                Interlocked.Decrement(ref _pendingCount);
                BackingPageHandle.Release(ref handle);
            }
        Interlocked.Exchange(ref _pendingCount, 0);
        while (_rejected.TryDequeue(out var handle))
        {
            Interlocked.Decrement(ref _rejectedCount);
            BackingPageHandle.Release(ref handle);
        }
        Interlocked.Exchange(ref _rejectedCount, 0);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_handle.TryCloseLifetime() == 0)
        {
            Interlocked.Exchange(ref _disposed, 0);
            throw new InvalidOperationException(
                $"Cannot dispose memory lifetime while {ActiveGuardCount} guest execution guard(s) remain active.");
        }

        try
        {
            ReleaseAllPending();
        }
        finally
        {
            _handle.Dispose();
        }
    }

    internal struct MemoryLifetimeGuard : IDisposable
    {
        private MemoryLifetime? _lifetime;
        private ulong _token;

        internal MemoryLifetimeGuard(MemoryLifetime lifetime, ulong token)
        {
            _lifetime = lifetime;
            _token = token;
        }

        internal readonly bool IsActive => _token != 0;
        internal readonly ulong Token => _token;

        public void Dispose()
        {
            var lifetime = _lifetime;
            var token = _token;
            if (token == 0) return;
            _lifetime = null;
            _token = 0;
            if (lifetime != null && lifetime.LeaveGuard(token))
                lifetime.DrainReady();
        }
    }

    private sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal Handle() : base(true) => SetHandle(fk_mm_lifetime_new());
        internal ulong Enter() => fk_mm_lifetime_enter(this);
        internal bool Leave(ulong guard) => fk_mm_lifetime_leave(this, guard) != 0;
        internal bool Retire(ulong token, ulong space, ulong sequence) =>
            fk_mm_lifetime_retire(this, token, space, sequence) != 0;
        internal int TryImmediate(ulong space, ulong sequence) =>
            fk_mm_lifetime_try_immediate(this, space, sequence);
        internal int TryCloseLifetime() => fk_mm_lifetime_close(this);
        internal nuint SpaceCount() => fk_mm_lifetime_spaces(this);
        internal void ForgetSpace(ulong space) => fk_mm_lifetime_forget_space(this, space);
        internal void Publish(ulong space, ulong sequence) => fk_mm_lifetime_publish(this, space, sequence);
        internal void Acknowledge(ulong space, ulong sequence) => fk_mm_lifetime_ack(this, space, sequence);
        internal unsafe nuint TryTake(ulong* output, nuint capacity) => fk_mm_lifetime_try_take(this, output, capacity);
        internal nuint ReadyCount() => fk_mm_lifetime_ready(this);
        internal nuint PendingCount() => fk_mm_lifetime_pending(this);
        internal ulong ActiveGuards() => fk_mm_lifetime_active(this);
        internal ulong Retired() => fk_mm_lifetime_retired(this);
        internal ulong Released() => fk_mm_lifetime_released(this);
        protected override bool ReleaseHandle()
        {
            fk_mm_lifetime_drop(handle);
            return true;
        }

        [DllImport(NativeKernel.Library)] private static extern nint fk_mm_lifetime_new();
        [DllImport(NativeKernel.Library)] private static extern void fk_mm_lifetime_drop(nint lifetime);
        [DllImport(NativeKernel.Library)] private static extern ulong fk_mm_lifetime_enter(Handle lifetime);
        [DllImport(NativeKernel.Library)] private static extern int fk_mm_lifetime_leave(Handle lifetime, ulong guard);
        [DllImport(NativeKernel.Library)]
        private static extern int fk_mm_lifetime_retire(Handle lifetime, ulong token, ulong space, ulong sequence);
        [DllImport(NativeKernel.Library)]
        private static extern int fk_mm_lifetime_try_immediate(Handle lifetime, ulong space, ulong sequence);
        [DllImport(NativeKernel.Library)] private static extern int fk_mm_lifetime_close(Handle lifetime);
        [DllImport(NativeKernel.Library)] private static extern void fk_mm_lifetime_forget_space(Handle lifetime, ulong space);
        [DllImport(NativeKernel.Library)] private static extern nuint fk_mm_lifetime_spaces(Handle lifetime);
        [DllImport(NativeKernel.Library)]
        private static extern void fk_mm_lifetime_publish(Handle lifetime, ulong space, ulong sequence);
        [DllImport(NativeKernel.Library)]
        private static extern void fk_mm_lifetime_ack(Handle lifetime, ulong space, ulong sequence);
        [DllImport(NativeKernel.Library)]
        private static extern unsafe nuint fk_mm_lifetime_try_take(Handle lifetime, ulong* output, nuint capacity);
        [DllImport(NativeKernel.Library)] private static extern nuint fk_mm_lifetime_ready(Handle lifetime);
        [DllImport(NativeKernel.Library)] private static extern nuint fk_mm_lifetime_pending(Handle lifetime);
        [DllImport(NativeKernel.Library)] private static extern ulong fk_mm_lifetime_active(Handle lifetime);
        [DllImport(NativeKernel.Library)] private static extern ulong fk_mm_lifetime_retired(Handle lifetime);
        [DllImport(NativeKernel.Library)] private static extern ulong fk_mm_lifetime_released(Handle lifetime);
    }
}
