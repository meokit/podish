// Privileged test-only layer backed by a genuine Android Surface/BufferQueue.
// Vulkan rendering and stock WSI live in android-real-swapchain-probe.c.
import android.graphics.PixelFormat;
import android.view.Surface;
import android.view.SurfaceControl;

public final class VulkanSurfaceControlProbe {
    private static native int run(Surface surface);

    public static void main(String[] args) {
        System.load("/system/lib64/libpodish-vulkan-orientation.so");
        SurfaceControl layer = new SurfaceControl.Builder().setName("PodishVulkanOrientationProbe")
                .setBufferSize(32, 32).setFormat(PixelFormat.RGBA_8888).setOpaque(true).setHidden(false).build();
        Surface surface = new Surface(layer);
        if (!surface.isValid()) throw new AssertionError("real SurfaceControl Surface");
        try {
            try (SurfaceControl.Transaction transaction = new SurfaceControl.Transaction()) {
                transaction.setLayer(layer, 10000).setPosition(layer, 0, 0)
                        .setScale(layer, 540f / 32f, 320f / 32f).setVisibility(layer, true).apply();
            }
            if (run(surface) != 0) throw new AssertionError("Vulkan SurfaceControl swapchain");
        } finally {
            surface.release();
            try (SurfaceControl.Transaction transaction = new SurfaceControl.Transaction()) {
                transaction.setVisibility(layer, false).apply();
            }
            layer.release();
        }
    }
}
