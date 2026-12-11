// Ordinary Android Activity + GLSurfaceView lifecycle/producer regression.
// No custom compositor, privileged layer APIs, software renderer, or game assets.
package org.podish.tests.frameprobe;

import android.app.Activity;
import android.graphics.Color;
import android.opengl.GLES20;
import android.opengl.GLSurfaceView;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.util.Log;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.WindowManager;
import android.widget.FrameLayout;
import java.nio.ByteBuffer;
import javax.microedition.khronos.egl.EGLConfig;
import javax.microedition.khronos.opengles.GL10;

public final class AndroidFrameLifecycleProbe extends Activity implements GLSurfaceView.Renderer {
    private static final String TAG = "PodishFrameProbe";
    private static final int W = 257, H = 193;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private GLSurfaceView gl;
    private volatile int phase = 1;
    private volatile boolean active, phaseDone;
    private boolean backgrounded;
    private int previousPhase, seq, width, height, surfaceGeneration;
    private final ByteBuffer pixel = ByteBuffer.allocateDirect(4);

    private static void note(String message) {
        Log.i(TAG, message + " ns=" + System.nanoTime());
    }
    private void fail(String text) {
        active = false;
        note("PROBE_FAIL " + text);
    }

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        // Normal foreground Activity power contract. Does not alter the
        // device's global sleep timeout; the screen may sleep in background.
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        FrameLayout root = new FrameLayout(this);
        root.setBackgroundColor(Color.BLACK);
        gl = new GLSurfaceView(this);
        gl.setEGLContextClientVersion(2);
        gl.setEGLConfigChooser(8, 8, 8, 8, 16, 0);
        gl.setRenderer(this);
        gl.setRenderMode(GLSurfaceView.RENDERMODE_WHEN_DIRTY);
        gl.setPreserveEGLContextOnPause(false);
        root.addView(gl, new FrameLayout.LayoutParams(W, H, Gravity.CENTER));
        gl.getHolder().setFixedSize(W, H);
        gl.setOnTouchListener((view,event) -> {
            if (event.getActionMasked() == MotionEvent.ACTION_DOWN) {
                note("TOUCH_DOWN x=" + (int)event.getX() + " y=" + (int)event.getY());
                return true;
            }
            if (event.getActionMasked() == MotionEvent.ACTION_UP) {
                note("TOUCH_UP x=" + (int)event.getX() + " y=" + (int)event.getY());
                if (phase == 1 && phaseDone && active) {
                    phaseDone = false;
                    phase = 2;
                    gl.requestRender();
                }
                return true;
            }
            return true;
        });
        setContentView(root);
        gl.addOnLayoutChangeListener((v,l,t,r,b,ol,ot,orr,ob) -> {
            if (v.getWidth() != W || v.getHeight() != H) return;
            int[] xy = new int[2];
            v.getLocationOnScreen(xy);
            note("TOUCH_TARGET x=" + (xy[0]+W/2) + " y=" + (xy[1]+H/2)
                    + " view=" + xy[0] + "," + xy[1] + "," + W + "," + H);
        });
        note("LIFECYCLE CREATE");
    }
    @Override protected void onResume() {
        super.onResume();
        if (backgrounded && phase == 2 && phaseDone) {
            phaseDone = false;
            phase = 3;
        }
        active = true;
        gl.onResume();
        gl.requestRender();
        note("LIFECYCLE RESUME phase=" + phase);
    }
    @Override protected void onPause() {
        active = false;
        note("LIFECYCLE PAUSE_BEGIN phase=" + phase);
        gl.onPause();
        backgrounded = true;
        note("LIFECYCLE PAUSED phase=" + phase);
        super.onPause();
    }
    @Override protected void onStop() {
        super.onStop();
        note("LIFECYCLE STOP phase=" + phase);
    }
    @Override protected void onDestroy() {
        note("LIFECYCLE DESTROY phase=" + phase);
        super.onDestroy();
    }
    @Override public void onBackPressed() {
        note("BACK_EXIT");
        finish();
    }

    @Override public void onSurfaceCreated(GL10 unused, EGLConfig config) {
        ++surfaceGeneration;
        note("SURFACE_CREATED generation=" + surfaceGeneration + " renderer=" + GLES20.glGetString(GLES20.GL_RENDERER));
    }
    @Override public void onSurfaceChanged(GL10 unused, int w, int h) {
        width = w; height = h;
        note("SURFACE_CHANGED width=" + w + " height=" + h);
        if (w != W || h != H) fail("unexpected surface geometry");
    }
    @Override public void onDrawFrame(GL10 unused) {
        int p = phase;
        if (!active || phaseDone || width != W || height != H) return;
        if (previousPhase != p) { previousPhase = p; seq = 0; }
        int n = ++seq, limit = p == 2 ? 1 : 60;
        if (n > limit) return;
        int red = (64+3*n+11*p)%256;
        int green = (19+7*n+37*p)%256;
        int blue = (83+5*n+53*p)%256;
        GLES20.glViewport(0,0,W,H);
        GLES20.glDisable(GLES20.GL_SCISSOR_TEST);
        GLES20.glClearColor(red/255f, green/255f, blue/255f, 1f);
        GLES20.glClear(GLES20.GL_COLOR_BUFFER_BIT);
        // Distinct visible binary frame number strip near GL bottom. The
        // center readback still samples the unique frame background.
        GLES20.glEnable(GLES20.GL_SCISSOR_TEST);
        for (int bit = 0; bit < 6; ++bit) {
            GLES20.glScissor(8+bit*18, 8, 15, 20);
            float v = (n & (1<<bit)) == 0 ? 0 : 1;
            GLES20.glClearColor(v,v,v,1f);
            GLES20.glClear(GLES20.GL_COLOR_BUFFER_BIT);
        }
        GLES20.glDisable(GLES20.GL_SCISSOR_TEST);
        pixel.position(0);
        GLES20.glReadPixels(W/2,H/2,1,1,GLES20.GL_RGBA,GLES20.GL_UNSIGNED_BYTE,pixel);
        int r = pixel.get(0)&255, g = pixel.get(1)&255, b = pixel.get(2)&255;
        int error = GLES20.glGetError();
        if (error != 0 || Math.abs(r-red)>1 || Math.abs(g-green)>1 || Math.abs(b-blue)>1) {
            fail("readback mismatch phase="+p+" seq="+n+" rgb="+r+","+g+","+b+" error="+error);
            return;
        }
        // Actual GPU readback completion; GLSurfaceView's swap follows
        // this callback, so this timestamp is NOT presentation.
        note("FRAME phase="+p+" seq="+n+" rgb="+r+","+g+","+b+" expected="+red+","+green+","+blue);
        if (n == limit) {
            phaseDone = true;
            note("PHASE_READY phase="+p+" frames="+limit);
        } else {
            ui.postDelayed(() -> { if (active && phase == p && !phaseDone) gl.requestRender(); }, 50);
        }
    }
}
