using Fiberish.Core;

namespace Podish.Core.Graphics;

/// <summary>Per-backing arbitration. Only participating producers promise GPU completion.
/// Legacy producers remain outside the write protocol; their display readers are
/// nevertheless counted so a subsequent participating import cannot race them.</summary>
internal sealed class SharedGpuEpochs
{
    private readonly object _gate = new();
    private ulong _published, _sequence;
    private bool _managed;
    private int _readers;
    private WriteEpoch? _writer;

    // A ticket is sampled before an external acquire-fence wait. An intervening
    // write invalidates it, even if that write has already published again.
    internal ulong? SnapshotPublished()
    {
        lock (_gate)
            return _writer != null || (_managed && _published == 0) ? null : _published;
    }

    internal bool TryRead(ulong ticket, out ConsumerLease? reader)
    {
        lock (_gate)
        {
            reader = null;
            if (_writer != null || ticket != _published || (_managed && ticket == 0)) return false;
            _readers++;
            reader = new ConsumerLease(this);
            return true;
        }
    }

    // Called once under the backing's exclusive producer import claim.
    // A legacy producer must not enter a backing that has opted in.
    internal bool SelectProducerMode(bool managed)
    {
        lock (_gate)
        {
            if (!managed) return !_managed;
            _managed = true;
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
            if (!_managed) return null;
            return _writer = new WriteEpoch(this, new VirtualGpuFence(scheduler, signaled: _readers == 0));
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
                owner._readers = checked(owner._readers + 1);
                return new ConsumerLease(owner);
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

    internal sealed class WriteEpoch(SharedGpuEpochs owner, VirtualGpuFence ready) : IDisposable
    {
        private bool _active;
        internal VirtualGpuFence Ready { get; } = ready;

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
