using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Fiberish.Core;
using Fiberish.Native;
using Podish.Core.Graphics;

namespace Podish.Browser;

// Browser GPU textures are opaque WebGPU resources, not native mapped PGR1
// pages. Their actual queue completion uses the same virtual fence contract.
[SupportedOSPlatform("browser")]
internal static partial class BrowserGpuCompletion
{
    internal static int Submit(FiberTask task, int op, int context, int draw, int read, int buffer = 0)
    {
        var completion = new GpuSubmissionCompletion(task.CommonKernel);
        int fd = VirtualGpuSyncFile.CreateFenceFd(task, completion.Fence);
        if (fd < 0) return fd;
        if (Start(task, completion, op, context, draw, read, buffer)) return fd;
        task.Process.Syscalls.TryFreeFD(fd, task);
        return -(int)Errno.EIO;
    }

    internal static VirtualGpuFence? SubmitFinish(FiberTask task, int context, int draw, int read)
    {
        var completion = new GpuSubmissionCompletion(task.CommonKernel);
        return Start(task, completion, PgOp.PG_CREATE_GPU_FENCE, context, draw, read, 0) ? completion.Fence : null;
    }

    // Return the accepted fence, not a guest FD. The caller allocates and
    // publishes the FD together, without any intervening await.
    internal static async ValueTask<VirtualGpuFence?> SubmitAsync(FiberTask task, BrowserAngleStaticTransport transport,
        BrowserAngleStaticTransport.GuestAccess access, int op, int context, int draw, int read, int buffer = 0)
    {
        access.Check();
        var completion = new GpuSubmissionCompletion(task.CommonKernel);
        if (!await StartAsync(transport, completion, op, context, draw, read, buffer)) return null;
        access.Check();
        return completion.Fence;
    }

    private static async ValueTask<bool> StartAsync(BrowserAngleStaticTransport transport,
        GpuSubmissionCompletion completion, int op, int context, int draw, int read, int buffer)
    {
        int token = await transport.SubmitFenceAsync(op, context, draw, read, buffer);
        if (token <= 0) return false;
        completion.Advertise();
        // Host retirement is scheduler-owned, not a guest timer. Timers
        // stop on forced stop, but this Promise must still be drained.
        if (!transport.TrackFence(token, completion))
            throw new InvalidOperationException("Static fence submitted outside its cooperative scheduler.");
        return true;
    }

    private static bool Start(FiberTask task, GpuSubmissionCompletion completion, int op, int context, int draw, int read, int buffer)
    {
        int token = SubmitAngleGpuFence(op, context, draw, read, buffer);
        if (token <= 0) return false;
        completion.Advertise();
        var scheduler = task.CommonKernel;
        void Observe()
        {
            int status = PollAngleGpuFence(token);
            if (status == 0)
                scheduler.ScheduleTimer(1, Observe);
            else
                completion.Complete(status == 1, retired: status == 1);
        }
        // Do not block the emulator worker waiting for the nested GPU worker.
        scheduler.ScheduleTimer(1, Observe);
        return true;
    }

    [JSImport("submitAngleGpuFence", "podish-worker.mjs")]
    private static partial int SubmitAngleGpuFence(int op, int context, int draw, int read, int buffer);

    [JSImport("pollAngleGpuFence", "podish-worker.mjs")]
    private static partial int PollAngleGpuFence(int token);
}
