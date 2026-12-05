// Real privileged diagnostic layer through Android's stock SurfaceControl
// and EGL14 APIs. Run with app_process inside the prepared Android graph;
// no fabricated window, compositor, service readiness or CPU frame source.
import android.graphics.PixelFormat;
import android.opengl.EGL14;
import android.opengl.EGLConfig;
import android.opengl.EGLContext;
import android.opengl.EGLDisplay;
import android.opengl.EGLSurface;
import android.opengl.GLES20;
import android.view.Surface;
import android.view.SurfaceControl;

public final class SurfaceFlingerProbe {
    private static final int W = 540, H = 320;
    private static void check(boolean ok, String what) {
        if (!ok) throw new AssertionError(what + ": EGL=0x" + Integer.toHexString(EGL14.eglGetError())
                + " GL=0x" + Integer.toHexString(GLES20.glGetError()));
    }

    public static void main(String[] args) throws Exception {
        SurfaceControl layer = new SurfaceControl.Builder().setName("PodishGpuSurfaceFlingerProbe")
                .setBufferSize(W, H).setFormat(PixelFormat.RGBA_8888).setOpaque(true).setHidden(false).build();
        Surface nativeWindow = new Surface(layer);
        check(nativeWindow.isValid(), "real SurfaceControl Surface");
        try (SurfaceControl.Transaction transaction = new SurfaceControl.Transaction()) {
            transaction.setLayer(layer, 10000).setPosition(layer, 0, 0).setVisibility(layer, true).apply();
        }
        EGLDisplay d = EGL14.eglGetDisplay(EGL14.EGL_DEFAULT_DISPLAY);
        int[] version = new int[2];
        check(EGL14.eglInitialize(d, version, 0, version, 1), "eglInitialize");
        EGLConfig[] configs = new EGLConfig[1];
        int[] count = new int[1];
        int[] attribs = {EGL14.EGL_SURFACE_TYPE, EGL14.EGL_WINDOW_BIT,
                EGL14.EGL_RENDERABLE_TYPE, EGL14.EGL_OPENGL_ES2_BIT,
                EGL14.EGL_RED_SIZE, 8, EGL14.EGL_GREEN_SIZE, 8, EGL14.EGL_BLUE_SIZE, 8, EGL14.EGL_ALPHA_SIZE, 8, EGL14.EGL_NONE};
        check(EGL14.eglChooseConfig(d, attribs, 0, configs, 0, 1, count, 0) && count[0] == 1, "eglChooseConfig");
        EGLContext c = EGL14.eglCreateContext(d, configs[0], EGL14.EGL_NO_CONTEXT,
                new int[] {EGL14.EGL_CONTEXT_CLIENT_VERSION, 2, EGL14.EGL_NONE}, 0);
        check(c != EGL14.EGL_NO_CONTEXT, "eglCreateContext");
        EGLSurface s = EGL14.eglCreateWindowSurface(d, configs[0], nativeWindow, new int[] {EGL14.EGL_NONE}, 0);
        check(s != EGL14.EGL_NO_SURFACE && EGL14.eglMakeCurrent(d, s, s, c), "eglCreateWindowSurface");
        System.out.println("PASS: actual SurfaceControl EGL window " + GLES20.glGetString(GLES20.GL_RENDERER));
        for (int i = 0; i < 8; ++i) {
            GLES20.glViewport(0, 0, W, H);
            GLES20.glClearColor((i & 1) == 0 ? 1 : 0, (i & 1) == 0 ? 0 : 1, .25f, 1);
            GLES20.glClear(GLES20.GL_COLOR_BUFFER_BIT);
            GLES20.glEnable(GLES20.GL_SCISSOR_TEST);
            GLES20.glScissor(0, 0, W / 2, H / 2);
            GLES20.glClearColor(0, .25f, 1, 1);
            GLES20.glClear(GLES20.GL_COLOR_BUFFER_BIT);
            GLES20.glDisable(GLES20.GL_SCISSOR_TEST);
            check(GLES20.glGetError() == GLES20.GL_NO_ERROR && EGL14.eglSwapBuffers(d, s), "actual SurfaceControl swap " + i);
            System.out.println("PASS: SurfaceControl GPU frame " + (i + 1));
            Thread.sleep(300);
        }
        Thread.sleep(5000); // Keep the last real frame visible for host screenshot diagnostics.
        check(EGL14.eglMakeCurrent(d, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_CONTEXT)
                && EGL14.eglDestroyContext(d, c) && EGL14.eglDestroySurface(d, s) && EGL14.eglTerminate(d), "EGL cleanup");
        nativeWindow.release();
        try (SurfaceControl.Transaction transaction = new SurfaceControl.Transaction()) {
            transaction.setVisibility(layer, false).apply();
        }
        layer.release();
        System.out.println("PASS: stock SurfaceControl GPU producer");
    }
}
