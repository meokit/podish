// Normal Android Bitmap/Canvas glyph and GLES2 atlas update diagnostic.
package org.podish.tests.glyph;

import android.app.Activity;
import android.os.Bundle;
import android.util.Log;
import android.widget.TextView;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.Typeface;
import android.opengl.EGL14;
import android.opengl.EGLConfig;
import android.opengl.EGLContext;
import android.opengl.EGLDisplay;
import android.opengl.EGLSurface;
import android.opengl.GLES20;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.FloatBuffer;

public final class AndroidBitmapGlyphProbe extends Activity {
    private static final String TAG = "PodishGlyphProbe";
    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        TextView view = new TextView(this);
        view.setText("Android glyph probe");
        setContentView(view);
        new Thread(() -> {
            try { runProbe(); }
            catch (Exception | AssertionError ex) { Log.e(TAG, "PROBE_FAIL", ex); }
        }, "GlyphProbe").start();
    }
    private static final int W = 64;
    private static void check(boolean ok, String what) {
        if (!ok) throw new AssertionError(what);
    }
    private static int shader(int type, String source) {
        int shader = GLES20.glCreateShader(type);
        GLES20.glShaderSource(shader, source);
        GLES20.glCompileShader(shader);
        int[] status = new int[1];
        GLES20.glGetShaderiv(shader, GLES20.GL_COMPILE_STATUS, status, 0);
        check(status[0] == 1, GLES20.glGetShaderInfoLog(shader));
        return shader;
    }
    private static void runProbe() {
        Bitmap bitmap = Bitmap.createBitmap(W, W, Bitmap.Config.ARGB_8888);
        Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        paint.setTypeface(Typeface.DEFAULT);
        paint.setARGB(255, 255, 255, 255);
        paint.setTextSize(48);
        Canvas canvas = new Canvas(bitmap);
        canvas.drawText("A", 4, 48, paint);
        int[] argb = new int[W * W];
        bitmap.getPixels(argb, 0, W, 0, 0, W, W);
        bitmap.recycle();
        int covered = 0, clear = 0;
        for (int i = 0; i < argb.length; ++i) {
            int alpha = argb[i] >>> 24;
            if (alpha > 32) ++covered;
            if (alpha == 0) ++clear;
            argb[i] = alpha == 0 ? 0xffffff00 : Integer.rotateLeft(argb[i], 8);
        }
        Log.i(TAG, "Bitmap glyph pixels covered=" + covered + " clear=" + clear);
        check(covered > 100 && clear > 100, "Android Canvas produced no glyph");
        ByteBuffer rgba = ByteBuffer.allocateDirect(W * W * 4);
        rgba.duplicate().order(ByteOrder.BIG_ENDIAN).asIntBuffer().put(argb);
        int visible = 0;
        for (int i = 0; i < W * W; ++i) if ((rgba.get(4*i+3) & 255) > 32) ++visible;
        check(covered == visible, "RGBA ByteBuffer glyph coverage conversion");
        Log.i(TAG, "PASS: Android Canvas glyph and RGBA bulk conversion");

        EGLDisplay d = EGL14.eglGetDisplay(EGL14.EGL_DEFAULT_DISPLAY);
        int[] versions = new int[2];
        check(EGL14.eglInitialize(d, versions, 0, versions, 1), "eglInitialize");
        EGLConfig[] configs = new EGLConfig[1];
        int[] count = new int[1];
        int[] choose = {EGL14.EGL_SURFACE_TYPE, EGL14.EGL_PBUFFER_BIT,
                EGL14.EGL_RENDERABLE_TYPE, EGL14.EGL_OPENGL_ES2_BIT,
                EGL14.EGL_RED_SIZE, 8, EGL14.EGL_GREEN_SIZE, 8, EGL14.EGL_BLUE_SIZE, 8,
                EGL14.EGL_ALPHA_SIZE, 8, EGL14.EGL_NONE};
        check(EGL14.eglChooseConfig(d, choose, 0, configs, 0, 1, count, 0) && count[0] == 1, "choose config");
        EGLContext c = EGL14.eglCreateContext(d, configs[0], EGL14.EGL_NO_CONTEXT,
                new int[] {EGL14.EGL_CONTEXT_CLIENT_VERSION, 2, EGL14.EGL_NONE}, 0);
        EGLSurface surface = EGL14.eglCreatePbufferSurface(d, configs[0],
                new int[] {EGL14.EGL_WIDTH,W,EGL14.EGL_HEIGHT,W,EGL14.EGL_NONE}, 0);
        check(EGL14.eglMakeCurrent(d, surface, surface, c), "pbuffer context");
        Log.i(TAG, "Glyph renderer: " + GLES20.glGetString(GLES20.GL_RENDERER));

        int program = GLES20.glCreateProgram();
        GLES20.glAttachShader(program, shader(GLES20.GL_VERTEX_SHADER,
                "attribute vec2 p; varying vec2 uv; void main(){gl_Position=vec4(p,0.,1.);uv=(p+1.)*.5;}"));
        GLES20.glAttachShader(program, shader(GLES20.GL_FRAGMENT_SHADER,
                "precision mediump float; varying vec2 uv; uniform sampler2D glyph;uniform float bias[2];void main(){gl_FragColor=vec4(vec3(texture2D(glyph,uv,bias[0]).a),1.);}"));
        GLES20.glBindAttribLocation(program, 0, "p");
        GLES20.glLinkProgram(program);
        int[] linked = new int[1];
        GLES20.glGetProgramiv(program, GLES20.GL_LINK_STATUS, linked, 0);
        check(linked[0] == 1, GLES20.glGetProgramInfoLog(program));
        GLES20.glUseProgram(program);
        GLES20.glUniform1i(GLES20.glGetUniformLocation(program,"glyph"), 0);
        GLES20.glUniform1fv(GLES20.glGetUniformLocation(program,"bias[0]"), 1, new float[]{-.5f}, 0);
        FloatBuffer vertices = ByteBuffer.allocateDirect(6*4).order(ByteOrder.nativeOrder()).asFloatBuffer();
        vertices.put(new float[]{-1,-1,3,-1,-1,3}).position(0);
        GLES20.glVertexAttribPointer(0,2,GLES20.GL_FLOAT,false,0,vertices);
        GLES20.glEnableVertexAttribArray(0);
        int[] names = new int[1];
        GLES20.glGenTextures(1,names,0);
        GLES20.glBindTexture(GLES20.GL_TEXTURE_2D,names[0]);
        GLES20.glTexParameteri(GLES20.GL_TEXTURE_2D,GLES20.GL_TEXTURE_MIN_FILTER,GLES20.GL_LINEAR_MIPMAP_LINEAR);
        GLES20.glTexParameteri(GLES20.GL_TEXTURE_2D,GLES20.GL_TEXTURE_MAG_FILTER,GLES20.GL_LINEAR);
        GLES20.glTexParameteri(GLES20.GL_TEXTURE_2D,GLES20.GL_TEXTURE_WRAP_S,GLES20.GL_CLAMP_TO_EDGE);
        GLES20.glTexParameteri(GLES20.GL_TEXTURE_2D,GLES20.GL_TEXTURE_WRAP_T,GLES20.GL_CLAMP_TO_EDGE);
        GLES20.glTexImage2D(GLES20.GL_TEXTURE_2D,0,GLES20.GL_RGBA,W,W,0,GLES20.GL_RGBA,GLES20.GL_UNSIGNED_BYTE,null);
        GLES20.glGenerateMipmap(GLES20.GL_TEXTURE_2D);
        GLES20.glTexSubImage2D(GLES20.GL_TEXTURE_2D,0,0,0,W,W,GLES20.GL_RGBA,GLES20.GL_UNSIGNED_BYTE,rgba);
        GLES20.glGenerateMipmap(GLES20.GL_TEXTURE_2D);
        GLES20.glViewport(0,0,W,W);
        GLES20.glDrawArrays(GLES20.GL_TRIANGLES,0,3);
        ByteBuffer readback = ByteBuffer.allocateDirect(W*W*4);
        GLES20.glReadPixels(0,0,W,W,GLES20.GL_RGBA,GLES20.GL_UNSIGNED_BYTE,readback);
        int drawn = 0;
        for (int i=0; i<W*W; ++i) if ((readback.get(4*i)&255)>32) ++drawn;
        Log.i(TAG, "GLES glyph pixels covered=" + drawn);
        check(GLES20.glGetError()==GLES20.GL_NO_ERROR, "GLES glyph upload/draw error");
        check(drawn>100 && drawn<W*W-100, "GLES bitmap glyph disappeared");
        EGL14.eglMakeCurrent(d,EGL14.EGL_NO_SURFACE,EGL14.EGL_NO_SURFACE,EGL14.EGL_NO_CONTEXT);
        EGL14.eglDestroySurface(d,surface);
        EGL14.eglDestroyContext(d,c);
        EGL14.eglTerminate(d);
        Log.i(TAG, "PROBE_PASS: actual Android bitmap glyph GLES2 mipmapped upload and draw");
    }
}
