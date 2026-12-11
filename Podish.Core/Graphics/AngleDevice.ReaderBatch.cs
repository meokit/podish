using Fiberish.Core;
using Microsoft.Extensions.Logging;

namespace Podish.Core.Graphics;

internal sealed partial class AngleDevice
{
    // Exactly one unsubmitted batch for this device's currently bound
    // native context. Never switch bindings or export a fence with an open
    // batch. The scheduler deadline is essential: the caller may go idle
    // without glFlush while a producer (including Vulkan) needs the pages.
    private const int AliasBatchMaxDraws = 64;
    private const int AliasBatchMaxImages = 64;
    private const int AliasBatchDeadlineMs = 1;

    private sealed class AliasReaderBatch(Context context, KernelScheduler scheduler)
    {
        internal readonly Context Context = context;
        internal readonly KernelScheduler Scheduler = scheduler;
        internal readonly Dictionary<LinearImage, SharedGpuEpochs.ConsumerLease> Readers = [];
        internal int Draws;
        internal Fiberish.Core.Timer? Deadline;
    }

    private AliasReaderBatch? _aliasBatch;

    private void QueueAliasReaders(Context context, KernelScheduler scheduler,
        Dictionary<LinearImage, SharedGpuEpochs.ConsumerLease> readers)
    {
        // Bind flushes before changing native context. Keeping the image
        // alive also protects an orphaned/deleted texture's mapped pages.
        if (_aliasBatch == null)
        {
            var created = new AliasReaderBatch(context, scheduler);
            created.Deadline = scheduler.ScheduleTimer(AliasBatchDeadlineMs, () =>
            {
                using (_angle.EnterDisplayLock())
                    if (ReferenceEquals(_aliasBatch, created))
                        FlushAliasBatch("deadline");
            });
            _aliasBatch = created;
        }
        var batch = _aliasBatch;
        if (!ReferenceEquals(batch.Context, context) || !ReferenceEquals(batch.Scheduler, scheduler))
            throw new InvalidOperationException("Unflushed external image reads on a different native binding.");

        foreach (var (image, reader) in readers)
        {
            // A newly sampled image owns a fresh lease; repeated draws
            // instead re-admit against the existing lease in DispatchGl.
            // Defensively collapse any duplicate accepted lease.
            if (batch.Readers.TryAdd(image, reader)) image.Retain();
            else reader.Release();
        }
        readers.Clear();
        if (++batch.Draws >= AliasBatchMaxDraws || batch.Readers.Count >= AliasBatchMaxImages)
            FlushAliasBatch("limit");
    }

    private void FlushAliasBatch(string reason)
    {
        if (_aliasBatch is not { } batch) return;
        _aliasBatch = null;
        batch.Deadline?.Cancel();
        var readers = batch.Readers;
        var context = batch.Context;
        nint nativeFence = _angle.SubmitFence();
        if (nativeFence != 0)
        {
            var publication = new NativePublication(new GpuSubmissionCompletion(batch.Scheduler),
                () => _angle.WaitFence(nativeFence), true, () => { }, _logger,
                () => _angle.RetainUnretiredImport(nativeFence),
                result =>
                {
                    foreach (var (image, reader) in readers) image.RetireRead(reader, result);
                }, poll: _angle.SupportsPollFence ? () => _angle.PollFence(nativeFence) : null);
            foreach (var image in readers.Keys) image.TrackRead(publication);
            TrackPublication(context, publication);
            _logger.LogDebug("Host GL submitted asynchronous alias reader retirement draws={Draws} images={Images} boundary={Reason}",
                batch.Draws, readers.Count, reason);
        }
        else if (!_angle.RetireLinearReadBatch())
        {
            foreach (var (image, reader) in readers) image.Quarantine(reader);
            Flag(context, InvalidOperation);
        }
        else
        {
            foreach (var reader in readers.Values) reader.Release();
        }
        // The native publication now owns the reads; drop only the open
        // batch's image references, after installing its retirement record.
        foreach (var image in readers.Keys) image.Release();
    }
}
