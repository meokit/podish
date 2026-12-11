using Fiberish.Core;
using Fiberish.VFS;
using static Podish.Core.Graphics.GlToken;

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

    private int AcquireAndroidBuffer(Session session, FiberTask task, GlesArgs a, GuestMemory guest)
    {
        if (!session.Surfaces.TryGetValue(a[0], out var surface) || surface.Kind != AndroidWindow || surface.Deleted)
            return -EGL_BAD_SURFACE;
        if (surface.AndroidBuffer != null || surface.PendingPresent != null) return -EGL_BAD_ACCESS;
        Span<byte> handle = stackalloc byte[Pgr1Layout.NativeHandleSize];
        guest.Read(a.Pointer(1), handle);
        if (!Pgr1Layout.TryParse(handle, out var metadata) ||
            !TryAndroidProducerCopyFormat(surface.Opaque, _angle.LinearAndroidFormat, metadata.Format, out uint copyFormat) ||
            metadata.Width != a[2] || metadata.Height != a[3] || metadata.PixelStride != a[4] || metadata.Format != a[5])
            return -EGL_BAD_PARAMETER;
        var file = task.Process.Syscalls.PinFD(metadata.Fd, task);
        if (file == null) return -EGL_BAD_PARAMETER;
        try
        {
            if ((file.Flags & FileFlags.O_ACCMODE) != FileFlags.O_RDWR || !SharedGpuPrime.IsLinearPrimeFile(file) ||
                file.OpenedInode?.Size != metadata.Size) return -EGL_BAD_PARAMETER;
            int resized = ResizeSurface(session, task, a[0], (int)metadata.Width, (int)metadata.Height);
            if (resized < 0) return resized;
            surface.AndroidBuffer = new AndroidAcquisition(file, metadata.Pitch, copyFormat);
            file = null;
            return 0;
        }
        finally { file?.Close(); }
    }

    internal static bool TryAndroidProducerCopyFormat(bool opaque, uint rgbaVisual, uint pgr1Format,
        out uint copyFormat)
    {
        // Never accept an alpha-bearing PGR1 handle on an opaque surface.
        // The opaque native framebuffer's proven GPU conversion writes
        // R/G/B/255 into the RGBX allocation. PGR1 metadata stays RGBX
        // (the consumer ignores X); the copy ABI's ABGR selects R/G/B byte
        // order, not the framebuffer or consumer's alpha semantics.
        copyFormat = 0;
        if (opaque)
        {
            if (rgbaVisual != Pgr1Layout.Rgba8888 || pgr1Format != Pgr1Layout.Rgbx8888) return false;
            copyFormat = DrmScanoutBuffer.Abgr8888;
        }
        else
        {
            if (pgr1Format != rgbaVisual) return false;
            copyFormat = pgr1Format switch
            {
                Pgr1Layout.Rgba8888 => DrmScanoutBuffer.Abgr8888,
                Pgr1Layout.Bgra8888 => DrmScanoutBuffer.Argb8888,
                _ => 0
            };
        }
        return copyFormat != 0;
    }

    private int PrepareAndroidPresent(Session session, FiberTask task, uint id, bool allowPending,
        out PendingGpuWrite? pending)
    {
        pending = null;
        if (!session.Surfaces.TryGetValue(id, out var surface) || surface.Kind != AndroidWindow ||
            !session.Bindings.TryGetValue(task, out var binding) || binding.Draw != id ||
            surface.AndroidBuffer is not { } acquired)
            return -EGL_BAD_SURFACE;
        // The native-window adapter has already waited for the dequeue
        // fence. Retain the exact typed open description across fd recycling.
        acquired.File.Get();
        return PrepareLinearPresent(session, task, surface, binding, acquired.File, acquired.Pitch, acquired.Fourcc,
            allowPending, out pending);
    }
}
