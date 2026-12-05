using Fiberish.Core;
using Fiberish.VFS;

namespace Podish.Core.Graphics;

internal sealed partial class AngleDevice
{
    private sealed record AndroidAcquisition(LinuxFile File, uint Pitch, uint Fourcc);

    private static void ReleaseAndroidAcquisition(Surface surface)
    {
        var acquisition = surface.AndroidBuffer;
        surface.AndroidBuffer = null;
        acquisition?.File.Close();
    }

    private int AcquireAndroidBuffer(Session session, FiberTask task, GlesArgs a)
    {
        if (!session.Surfaces.TryGetValue(a[0], out var surface) || surface.Kind != AndroidWindow || surface.Deleted)
            return -0x300D;
        if (surface.AndroidBuffer != null || surface.PendingPresent != null) return -0x3002;
        uint width = a[2], height = a[3], pitch = a[4], format = a[5], size = a[6];
        // PGR1: fixed 256-byte rows, zero offset and host-page allocation.
        // No guest pointers or guest host-fd values reach the driver.
        if (width is 0 or > 4096 || height is 0 or > 4096 ||
            format != _angle.LinearAndroidFormat || pitch != ((width * 4 + 255) & ~255u))
            return -0x300C;
        ulong page = (uint)Environment.SystemPageSize;
        if (size == 0 || size > 32u << 20 || size != (((ulong)pitch * height + page - 1) & ~(page - 1)))
            return -0x300C;
        var file = task.Process.Syscalls.PinFD((int)a[1], task);
        if (file == null) return -0x300C;
        try
        {
            if ((file.Flags & FileFlags.O_ACCMODE) != FileFlags.O_RDWR || !SharedGpuPrime.IsLinearPrimeFile(file) ||
                file.OpenedInode?.Size != size) return -0x300C;
            int resized = ResizeSurface(session, task, a[0], (int)width, (int)height);
            if (resized < 0) return resized;
            surface.AndroidBuffer = new AndroidAcquisition(file, pitch, DrmScanoutBuffer.Argb8888);
            file = null;
            return 0;
        }
        finally { file?.Close(); }
    }

    private int PrepareAndroidPresent(Session session, FiberTask task, uint id, bool allowPending,
        out PendingLinearPresent? pending)
    {
        pending = null;
        if (!session.Surfaces.TryGetValue(id, out var surface) || surface.Kind != AndroidWindow ||
            !session.Bindings.TryGetValue(task, out var binding) || binding.Draw != id ||
            surface.AndroidBuffer is not { } acquired)
            return -0x300D;
        // The native-window adapter has already waited for the dequeue
        // fence. Retain the exact typed open description across fd recycling.
        acquired.File.Get();
        return PrepareLinearPresent(session, task, surface, binding, acquired.File, acquired.Pitch, acquired.Fourcc,
            allowPending, out pending);
    }
}
