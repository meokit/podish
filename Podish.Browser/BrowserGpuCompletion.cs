using System.Runtime.Versioning;
using Fiberish.Core;
using Podish.Core.Graphics;

namespace Podish.Browser;

// Browser GPU textures are opaque WebGPU resources, not native mapped PGR1
// pages. Their actual queue completion uses the same virtual fence contract.
[SupportedOSPlatform("browser")]
internal static class BrowserGpuCompletion
{
    // Return the accepted fence, not a guest FD. The caller allocates and
    // publishes the FD together, without any intervening await.
    internal static async ValueTask<VirtualGpuFence?> SubmitAsync(FiberTask task, BrowserAngleSyncTransport transport,
        BrowserAngleSyncTransport.GuestAccess access, int op, int context, int draw, int read, int buffer = 0)
    {
        access.Check();
        var completion = new GpuSubmissionCompletion(task.CommonKernel);
        if (!await StartAsync(transport, completion, op, context, draw, read, buffer)) return null;
        access.Check();
        return completion.Fence;
    }

    private static async ValueTask<bool> StartAsync(BrowserAngleSyncTransport transport,
        GpuSubmissionCompletion completion, int op, int context, int draw, int read, int buffer)
    {
        int token = await transport.SubmitFenceAsync(op, context, draw, read, buffer);
        if (token <= 0) return false;
        completion.Advertise();
        // Host retirement is scheduler-owned, not a guest timer. Timers
        // stop on forced stop, but this Promise must still be drained.
        if (!transport.TrackFence(token, completion))
            throw new InvalidOperationException("GPU fence submitted outside its owned scheduler.");
        return true;
    }
}
