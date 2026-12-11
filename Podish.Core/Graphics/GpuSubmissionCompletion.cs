using Fiberish.Core;

namespace Podish.Core.Graphics;

/// <summary>Common completion boundary for native GPU work or a WebGPU queue Promise.
/// No guest wait or FD ownership grants permission to publish an unfinished backing.</summary>
internal sealed class GpuSubmissionCompletion(KernelScheduler scheduler, SharedGpuEpochs.WriteEpoch? write = null)
{
    internal VirtualGpuFence Fence { get; } = new(scheduler);
    private int _completed;

    // Called after the native work was actually accepted by the GPU queue.
    internal void Advertise() => write?.Advertise(Fence);

    // GPU failure is not a successful publication. If retirement is not
    // established, the native import owner must retain the active epoch.
    internal void Complete(bool success, bool retired)
    {
        if (success && !retired) throw new ArgumentException("A GPU publication requires proven retirement.");
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        if (success)
        {
            try { write?.Publish(); }
            catch
            {
                // Native retirement was proven, but a broken ownership
                // invariant must never produce a successful fence.
                write?.Dispose();
                Fence.Fail();
                throw;
            }
            Fence.Signal();
        }
        else
        {
            if (retired) write?.Dispose();
            Fence.Fail();
        }
    }
}
