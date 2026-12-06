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
        int token = SubmitAngleGpuFence(op, context, draw, read, buffer);
        if (token <= 0)
        {
            task.Process.Syscalls.TryFreeFD(fd, task);
            return -(int)Errno.EIO;
        }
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
        return fd;
    }

    [JSImport("submitAngleGpuFence", "podish-worker.mjs")]
    private static partial int SubmitAngleGpuFence(int op, int context, int draw, int read, int buffer);

    [JSImport("pollAngleGpuFence", "podish-worker.mjs")]
    private static partial int PollAngleGpuFence(int token);
}
