using Fiberish.Core;
using Microsoft.Extensions.Logging;

namespace Podish.Core.Graphics;

internal sealed partial class AngleDevice
{
    // Only the GPU wait runs on the worker. All GL/EGL calls, source
    // capture, submission and native import lifetime remain display-owned.
    // A worker never takes the host display lock, so teardown can drain
    // it before destroying native resources without a lock cycle.
    private sealed class NativePublication
    {
        internal GpuSubmissionCompletion Completion { get; }
        private readonly Task _retirement;

        internal NativePublication(HostGlLibrary library, nint imported, GpuSubmissionCompletion completion,
            bool publish, Action onSuccess, ILogger logger)
            : this(completion, () => library.WaitLinear(imported), publish, onSuccess, logger,
                poll: library.SupportsPollLinear ? () => library.PollLinear(imported) : null) { }

        internal NativePublication(GpuSubmissionCompletion completion, Func<int> wait,
            bool publish, Action onSuccess, ILogger logger, Action? uncertain = null, Action<int>? retire = null, Func<int>? poll = null)
        {
            Completion = completion;
            completion.Advertise();
            void Retire(int result)
            {
                bool success = publish && result == 0;
                try
                {
                    if (result is not (0 or -2)) uncertain?.Invoke();
                    // Release admitted readers before signaling their completion.
                    retire?.Invoke(result);
                    completion.Complete(success, result is 0 or -2);
                    if (success) onSuccess();
                    else logger.LogError("Host GL asynchronous GPU publication failed ({Result})", result);
                }
                catch (Exception ex)
                {
                    // Even a callback failure must wake fence waiters with
                    // an error rather than leave a permanently pending fence.
                    completion.Complete(false, result is 0 or -2);
                    logger.LogError(ex, "Host GL GPU publication ownership failure");
                }
            }
            void WaitAndRetire()
            {
                int result = -1;
                try { result = wait(); }
                catch (Exception ex) { logger.LogError(ex, "Native GPU completion failed"); }
                Retire(result);
            }

            try
            {
                _retirement = poll != null
                    ? NativeGpuRetirementPump.Shared.Enqueue(poll, Retire)
                    // Old native artifacts lacking the poll ABI keep their
                    // real retirement wait rather than pretend to complete.
                    : Task.Run(WaitAndRetire);
            }
            catch
            {
                // Submission already happened. Even if scheduling a
                // waiter fails, native retirement cannot be skipped.
                WaitAndRetire();
                _retirement = Task.CompletedTask;
            }
        }

        internal bool Ready => Completion.Fence.Signaled;
        internal bool Failed => Completion.Fence.Failed;
        internal bool Drain()
        {
            _retirement.GetAwaiter().GetResult();
            return !Failed;
        }
    }

    private static void TrackPublication(Context context, NativePublication publication)
    {
        context.Publications.RemoveAll(p => p.Ready && !p.Failed);
        context.Publications.Add(publication);
    }

    private static VirtualGpuFence MergeContextPublications(Context context, VirtualGpuFence fence)
    {
        foreach (var publication in context.Publications)
            fence = fence.Merge(publication.Completion.Fence);
        return fence;
    }

    private static bool DrainPublications(Context context)
    {
        bool success = true;
        foreach (var publication in context.Publications) success &= publication.Drain();
        context.Publications.Clear();
        return success;
    }
}
