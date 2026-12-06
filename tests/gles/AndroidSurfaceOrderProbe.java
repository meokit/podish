// Controlled normal Android view composition diagnostic, not a game fix.
package org.podish.tests.surfaceorder;

import android.app.Activity;
import android.graphics.Color;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.BlendMode;
import android.opengl.GLES20;
import android.opengl.GLSurfaceView;
import android.os.Bundle;
import android.util.Log;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.WindowManager;
import android.widget.Button;
import android.widget.LinearLayout;
import java.nio.ByteBuffer;
import javax.microedition.khronos.egl.EGLConfig;
import javax.microedition.khronos.opengles.GL10;

public final class AndroidSurfaceOrderProbe extends Activity {
    private static final String TAG="PodishSurfaceOrder";
    private GLSurfaceView below,above;
    private static void note(String text) { Log.i(TAG,text+" ns="+System.nanoTime()); }
    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        final boolean canvasClear=getIntent().getBooleanExtra("canvas_clear",false);
        LinearLayout root=new LinearLayout(this){
            @Override protected void dispatchDraw(Canvas canvas) {
                super.dispatchDraw(canvas);
                if(!canvasClear)return;
                Paint clear=new Paint();
                clear.setBlendMode(BlendMode.CLEAR);
                // Two explicit ordinary Canvas draws, away from the two
                // test SurfaceViews; do not punch a hole for either view.
                canvas.drawRect(12,150,42,190,clear);
                clear.setBlendMode(BlendMode.SRC);
                clear.setColor(Color.TRANSPARENT);
                canvas.drawRect(498,150,528,190,clear);
                int[] xy=new int[2];getLocationOnScreen(xy);
                note("CANVAS_CLEAR hw="+canvas.isHardwareAccelerated()+" root="+xy[0]+","+xy[1]+
                        " size="+getWidth()+","+getHeight());
            }
        };
        root.setOrientation(LinearLayout.VERTICAL);
        root.setGravity(Gravity.CENTER);
        root.setBackgroundColor(getIntent().getBooleanExtra("tag_background",false) ?
                Color.rgb(19,43,79) : Color.BLACK);
        Button button=new Button(this);
        button.setText("Touch probe");
        button.setOnTouchListener((v,e)-> {
            if(e.getActionMasked()==MotionEvent.ACTION_DOWN) note("BUTTON_DOWN");
            if(e.getActionMasked()==MotionEvent.ACTION_UP) note("BUTTON_UP");
            return false;
        });
        button.setOnClickListener(v->{button.setText("Touch received");note("BUTTON_CLICK");});
        button.addOnLayoutChangeListener((v,l,t,r,b,ol,ot,orr,ob)-> {
            int[] xy=new int[2];v.getLocationOnScreen(xy);
            note("BUTTON_TARGET x="+(xy[0]+v.getWidth()/2)+" y="+(xy[1]+v.getHeight()/2));
        });
        root.addView(button,new LinearLayout.LayoutParams(220,48));
        LinearLayout row=new LinearLayout(this);row.setGravity(Gravity.CENTER);
        below=createView("below",173,129,false,37,173,91);
        above=createView("above",181,131,true,220,56,144);
        LinearLayout.LayoutParams left=new LinearLayout.LayoutParams(173,129);left.setMargins(12,0,12,0);
        LinearLayout.LayoutParams right=new LinearLayout.LayoutParams(181,131);right.setMargins(12,0,12,0);
        row.addView(below,left);row.addView(above,right);
        root.addView(row);
        setContentView(root);
        note("LIFECYCLE CREATE");
    }
    private GLSurfaceView createView(String id,int w,int h,boolean top,int r,int g,int b) {
        GLSurfaceView view=new GLSurfaceView(this);
        // Ordinary public Android layer-order control, used ONLY to
        // distinguish the two synthetic views, never modify a real game.
        if(top)view.setZOrderOnTop(true);
        view.setEGLContextClientVersion(2);
        view.setEGLConfigChooser(8,8,8,8,16,0);
        view.setRenderer(new GLSurfaceView.Renderer(){
            @Override public void onSurfaceCreated(GL10 unused,EGLConfig config){
                note("RENDERER "+id+" "+GLES20.glGetString(GLES20.GL_RENDERER));
            }
            @Override public void onSurfaceChanged(GL10 unused,int width,int height){
                if(width!=w||height!=h)note("PROBE_FAIL "+id+" size="+width+","+height);
            }
            @Override public void onDrawFrame(GL10 unused){
                GLES20.glViewport(0,0,w,h);
                GLES20.glClearColor(r/255f,g/255f,b/255f,1);
                GLES20.glClear(GLES20.GL_COLOR_BUFFER_BIT);
                ByteBuffer p=ByteBuffer.allocateDirect(4);
                GLES20.glReadPixels(w/2,h/2,1,1,GLES20.GL_RGBA,GLES20.GL_UNSIGNED_BYTE,p);
                int pr=p.get(0)&255,pg=p.get(1)&255,pb=p.get(2)&255;
                if(GLES20.glGetError()!=0||Math.abs(pr-r)>1||Math.abs(pg-g)>1||Math.abs(pb-b)>1)
                    note("PROBE_FAIL "+id+" color="+pr+","+pg+","+pb);
                else note("VIEW_READY "+id+" rgb="+pr+","+pg+","+pb);
            }
        });
        view.setRenderMode(GLSurfaceView.RENDERMODE_WHEN_DIRTY);
        view.getHolder().setFixedSize(w,h);
        view.addOnLayoutChangeListener((v,l,t,rr,bb,ol,ot,orr,ob)-> {
            int[] xy=new int[2];v.getLocationOnScreen(xy);
            note("VIEW_GEOMETRY "+id+" x="+xy[0]+" y="+xy[1]+" w="+v.getWidth()+" h="+v.getHeight());
        });
        return view;
    }
    @Override protected void onResume(){super.onResume();below.onResume();above.onResume();note("LIFECYCLE RESUME");}
    @Override protected void onPause(){below.onPause();above.onPause();note("LIFECYCLE PAUSE");super.onPause();}
}
