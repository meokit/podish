using Fiberish.Core;

namespace Podish.Core.Graphics;

/// <summary>Per-backing arbitration for native GPU producers and display consumers.</summary>
internal sealed class SharedGpuEpochs
{
    private readonly object _gate = new();
    private ulong _published, _sequence;
    private int _readers;
    private WriteEpoch? _writer;

    // A ticket is sampled before an external acquire-fence wait. An intervening
    // write invalidates it, even if that write has already published again.
    internal ulong? SnapshotPublished()
    {
        lock (_gate)
            return _writer != null || _published == 0 ? null : _published;
    }

    internal bool TryRead(ulong ticket, out ConsumerLease? reader)
    {
        lock (_gate)
        {
            reader = null;
            if (_writer != null || ticket != _published || ticket == 0) return false;
            reader = new ConsumerLease(this);
            _readers = checked(_readers + 1);
            return true;
        }
    }

    // The producer import is independently exclusive. Reservation prevents
    // late readers from starving a waiting writer; existing readers must drain.
    internal WriteEpoch? ReserveWrite(KernelScheduler scheduler)
    {
        lock (_gate)
        {
            if (_writer != null) return null;
            return _writer = new WriteEpoch(this, new VirtualGpuFence(scheduler, signaled: _readers == 0), _published);
        }
    }

    internal sealed class ConsumerLease(SharedGpuEpochs owner)
    {
        private bool _disposed;

        // Transfer an already accepted read to another independent holder
        // (queued frame, imported texture). This is not a late new read.
        internal ConsumerLease Fork()
        {
            lock (owner._gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var fork = new ConsumerLease(owner);
                owner._readers = checked(owner._readers + 1);
                return fork;
            }
        }

        internal void Release()
        {
            VirtualGpuFence? notify = null;
            lock (owner._gate)
            {
                if (_disposed) return;
                _disposed = true;
                if (--owner._readers == 0) notify = owner._writer?.Ready;
            }
            notify?.Signal();
        }
    }

    internal sealed class WriteEpoch(SharedGpuEpochs owner, VirtualGpuFence ready, ulong priorPublished) : IDisposable
    {
        private bool _active;
        internal VirtualGpuFence Ready { get; } = ready;
        // Immutable publication captured at reservation; only the active
        // producer may read those bytes after all existing readers retire.
        internal ulong PriorPublished { get; } = priorPublished;

        internal bool TryBegin()
        {
            lock (owner._gate)
            {
                if (!ReferenceEquals(owner._writer, this) || _active || owner._readers != 0) return false;
                _active = true;
                return true;
            }
        }

        // Call only after the native GPU has actually completed all writes.
        internal void Publish()
        {
            lock (owner._gate)
            {
                if (!ReferenceEquals(owner._writer, this) || !_active)
                    throw new InvalidOperationException("No active GPU write epoch.");
                owner._published = checked(++owner._sequence);
                owner._writer = null;
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (!ReferenceEquals(owner._writer, this)) return;
                // Canceled active writes may have changed the backing. Do not
                // permit readers until a new successful publication.
                if (_active) owner._published = 0;
                owner._writer = null;
            }
            Ready.Signal();
        }
    }
}
