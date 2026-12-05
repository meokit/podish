using Fiberish.Core;
using Fiberish.VFS;
using Microsoft.Extensions.Logging;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class AngleDevice
{
    // One importer per guest slot, not per frame. The native VkBuffer and
    // VkDeviceMemory alias the shared allocation; no new pixel storage.
    private sealed class LinearImport(HostGlLibrary library, LinuxFile file, SharedGpuPrimeLease lease, nint native, uint pitch)
    {
        internal nint Native { get; } = native;
        internal uint Pitch { get; } = pitch;

        internal bool Retire()
        {
            // Retire the native import before releasing the producer lease
            // and pinned descriptor, even on driver wait failures.
            if (!library.DestroyDrawLinear(Native))
            {
                library.RetainUnretiredImport(this);
                return false;
            }
            lease.Dispose();
            file.Close();
            return true;
        }
    }

    private void ReleaseLinearImports(Surface surface)
    {
        if (surface.LinearImports is not { } imports) return;
        int retired = 0;
        foreach (var import in imports.Values)
        {
            if (import.Retire()) retired++;
            else _logger.LogError("Host GL shared GPU import failed to retire; retaining its mapping and driver until process exit.");
        }
        _logger.LogDebug("Host GL retired {Count} shared GPU slot imports", retired);
        surface.LinearImports = null;
    }

    private int PresentLinearWayland(Session session, FiberTask task, Surface surface, Binding binding, int fd, uint pitch)
    {
        uint width = (uint)surface.Width, height = (uint)surface.Height;
        if (pitch % 4 != 0 || pitch < (ulong)width * 4) return -0x300C;
        var file = task.Process.Syscalls.PinFD(fd, task);
        if (file == null) return -0x300C;
        try
        {
            ulong size = file.OpenedInode?.Size ?? 0;
            if ((ulong)pitch * height > size || size > 32UL << 20) return -0x300C;
            if (!Bind(session, binding)) return AngleError();

            var imports = surface.LinearImports ??= [];
            if (!imports.TryGetValue(file, out var import))
            {
                if (imports.Count >= 3) return -0x3003;
                var lease = SharedGpuPrime.AcquireDirect(file, size, _angle.LinearCopyAlignment);
                if (lease == null) return -0x300C;
                nint native = _angle.ImportDrawLinear(lease);
                if (native == 0)
                {
                    lease.Dispose();
                    return -0x3002;
                }
                try { import = new LinearImport(_angle, file, lease, native, pitch); }
                catch
                {
                    // The new import has never been submitted.
                    _angle.DestroyDrawLinear(native);
                    lease.Dispose();
                    throw;
                }
                var key = file;
                file = null; // ownership transferred to the import
                try { imports.Add(key, import); }
                catch
                {
                    if (!import.Retire())
                        _logger.LogError("Host GL shared GPU import failed to retire; retaining its mapping and driver until process exit.");
                    throw;
                }
                _logger.LogDebug("Host GL imported shared GPU slot {Width}x{Height}, {Size} bytes", width, height, size);
            }
            if (pitch != import.Pitch) return -0x300C;
            int result = _angle.CopyDrawLinear(import.Native, width, height, pitch, out uint fourcc);
            if (result != 0 || fourcc != DrmScanoutBuffer.Xrgb8888)
            {
                _logger.LogWarning("Host GL shared GPU transfer rejected ({Result}, format {Format:X8})", result, fourcc);
                return -0x3002;
            }
            if (_angle.SwapBuffers(_angle.Display, surface.Handle) == 0) return AngleError();
        }
        finally { file?.Close(); }

        // The native copy waited on the actual Zink batch fence. Guest slot
        // reuse follows the compositor's wl_buffer.release (GPU retirement).
        // This acquire sync-file is observational, not guest-signalable.
        int fence = VirtualGpuSyncFile.CreateFenceFd(task, null);
        if (fence < 0) return -0x3003;
        _logger.LogDebugDeferred("Host GL shared GPU transfer {Width}x{Height} pitch={Pitch}, acquire fence fd={Fd}",
            $"{width}{height}{pitch}{fence}");
        return fence;
    }
}
