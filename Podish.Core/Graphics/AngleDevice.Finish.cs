using Fiberish.Core;
using Fiberish.Native;
using Microsoft.Extensions.Logging;

namespace Podish.Core.Graphics;

internal sealed partial class AngleDevice
{
    private sealed record PendingGpuFinish(Session Session, Binding Binding, Context Context,
        VirtualGpuFence Fence, bool ResumeWrite = false);

    private int PrepareGlFinish(Session session, FiberTask task, Binding binding, Context context, bool allowPending,
        out PendingGpuWrite? write, out PendingGpuFinish? finish)
    {
        write = null;
        finish = null;
        if (LinearWriter && context.LinearReader?.DirtyWriter is { Writer: { } writer })
        {
            // Don't block the display owner on a previous copy to this import.
            // Wait for its actual retirement before reserving another epoch.
            if (allowPending && writer.InFlight is { Ready: false } previous)
            {
                finish = new(session, binding, context, previous.Completion.Fence, ResumeWrite: true);
                return 0;
            }
            int result = PrepareImageWrite(session, task, binding, context, allowPending, out write,
                asyncFlush: allowPending, finishAfterWrite: allowPending);
            if (write != null) return result;
        }
        return PrepareQueueFinish(session, task, binding, context, allowPending, out finish);
    }

    private unsafe int PrepareQueueFinish(Session session, FiberTask task, Binding binding, Context context,
        bool allowPending, out PendingGpuFinish? finish)
    {
        finish = null;
        if (!Bind(session, binding)) return Flag(context, InvalidOperation);
        nint nativeFence = allowPending && _angle.SupportsAsyncFence ? _angle.SubmitFence() : 0;
        if (nativeFence == 0)
        {
            // Older native libraries use the actual GL synchronous path.
            ((delegate* unmanaged[Cdecl]<void>)Gl("glFinish"))();
            return DrainPublications(context) ? 0 : Flag(context, InvalidOperation);
        }
        var completion = new GpuSubmissionCompletion(task.CommonKernel);
        var publication = new NativePublication(completion, () => _angle.WaitFence(nativeFence), true,
            () => { }, _logger, () => _angle.RetainUnretiredImport(nativeFence),
            poll: _angle.SupportsPollFence ? () => _angle.PollFence(nativeFence) : null);
        TrackPublication(context, publication);
        var fence = MergeContextPublications(context, completion.Fence);
        _logger.LogDebug("Host GL submitted asynchronous glFinish queue fence");
        if (fence.Signaled) return fence.Failed ? Flag(context, InvalidOperation) : 0;
        finish = new(session, binding, context, fence);
        return 0;
    }

    private async ValueTask<int> FinishGpuFinishAsync(PendingGpuFinish finish, FiberTask task, ulong address)
    {
        // Guest glFinish is still synchronous. Only the calling FiberTask
        // sleeps; a signal or cancellation cannot signal a GPU fence.
        if (!await finish.Fence.WaitForRetirementAsync(task))
            return -(int)Errno.EINTR;

        PendingGpuWrite? write = null;
        PendingGpuFinish? next = null;
        int result;
        using (_angle.EnterDisplayLock())
        {
            if (_disposed || !_sessions.Contains(finish.Session) ||
                !finish.Session.Bindings.TryGetValue(task, out var binding) || binding != finish.Binding ||
                !ReferenceEquals(finish.Session.Contexts.GetValueOrDefault(binding.Context), finish.Context))
                return -(int)Errno.ENXIO;
            if (finish.Fence.Failed)
                result = Flag(finish.Context, InvalidOperation);
            else if (finish.ResumeWrite)
                result = Bind(finish.Session, binding)
                    ? PrepareGlFinish(finish.Session, task, binding, finish.Context, true, out write, out next)
                    : Flag(finish.Context, InvalidOperation);
            else
                result = 0;
        }
        if (write != null) return await FinishGpuWriteAsync(write, task, address);
        if (next != null) return await FinishGpuFinishAsync(next, task, address);
        return WriteIoctlResult(task, address, result, false);
    }
}
