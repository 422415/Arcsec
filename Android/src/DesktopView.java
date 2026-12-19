package org.lanshare.viewer;

import android.content.Context;
import android.graphics.*;
import android.view.*;
import android.widget.*;
import java.io.IOException;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import static org.lanshare.viewer.Style.*;

final class DesktopView extends FrameLayout implements SurfaceHolder.Callback, Playback.Display {
    private final SurfaceView surface;
    private final Cursor cursor;
    private final CountDownLatch created=new CountDownLatch(1);
    private final Runnable lost;
    private final LinearLayout controls;
    private final TextView metrics,detail,waiting;
    private final Button stats;
    final RemoteControls input;
    private final LanSession session;
    private int width=1920,height=1080;
    private float lastX,lastY,lastGap,downX,downY;
    private boolean tap,showStats=true;
    private volatile boolean waitingForFrame=true;
    private volatile boolean closed;
    private volatile long lastFrame,refreshPeriod=16_666_667L;
    private volatile int pointerX=-1,pointerY=-1;
    private final Runnable hide=()->setControls(false);
    private final Runnable check=new Runnable(){
        public void run(){
            if(closed)return;
            removeCallbacks(this);
            waitingForFrame=System.nanoTime()-lastFrame>1_500_000_000L;
            waiting.setVisibility(waitingForFrame?VISIBLE:GONE);
            if(waitingForFrame){
                waiting.setText("Waiting for video…");
                metrics.setText("Stream paused");
                detail.setText("No new pictures received.");
            }
            postDelayed(this,400);
        }
    };

    DesktopView(Context context,String host,LanSession session,Runnable copyLogs,Runnable leave,Runnable lost){
        super(context);
        this.lost=lost;
        this.session=session;
        input=new RemoteControls(session);
        Style s=new Style(context);
        setBackgroundColor(Color.BLACK);
        setKeepScreenOn(true);
        surface=new SurfaceView(context);
        surface.getHolder().setFixedSize(width,height);
        surface.getHolder().addCallback(this);
        addView(surface,new LayoutParams(-1,-1,Gravity.CENTER));
        cursor=new Cursor(context);
        addView(cursor,new LayoutParams(-1,-1));
        waiting=s.label("Opening desktop…",16,INK,true);
        waiting.setBackgroundColor(BG);
        waiting.setGravity(Gravity.CENTER);
        addView(waiting,new LayoutParams(-1,-1));

        LinearLayout chrome=s.column();
        insets(chrome,s.dp(10));
        controls=s.row();controls.setBackground(s.box(0xf2101d29,19));
        controls.setPadding(s.dp(10),s.dp(6),s.dp(6),s.dp(6));
        TextView title=s.label(host,16,INK,true);title.setSingleLine();
        controls.addView(title,flex());s.space(controls,6);
        controls.addView(s.button("Fit",false,this::fit));s.space(controls,5);
        stats=s.button("Stats on",false,this::toggleStats);
        controls.addView(stats);s.space(controls,5);
        controls.addView(s.button("Copy logs",false,copyLogs));s.space(controls,5);
        controls.addView(s.button("Disconnect",true,leave));
        chrome.addView(controls,fill());s.space(chrome,6);
        metrics=s.label("Waiting for video…",13,INK,true);
        detail=s.label("Pinch to zoom. Drag to pan. Tap to show controls.",13,DIM,false);
        for(TextView t:new TextView[]{metrics,detail}){
            t.setBackground(s.box(0xd50b151f,11));t.setPadding(s.dp(11),s.dp(6),s.dp(11),s.dp(6));
            chrome.addView(t,-2,-2);s.space(chrome,4);
        }
        addView(chrome,new LayoutParams(-1,-2,Gravity.TOP));
        setControls(true);
    }
    private void toggleStats(){
        showStats=!showStats;
        stats.setText(showStats?"Stats on":"Stats off");
        setControls(true);
    }
    private void setControls(boolean visible){
        controls.setVisibility(visible?VISIBLE:GONE);
        detail.setVisibility(visible && showStats?VISIBLE:GONE);
        metrics.setVisibility(showStats?VISIBLE:GONE);
        removeCallbacks(hide);
        if(visible)postDelayed(hide,4700);
    }

    private void updateRefresh(){
        Display screen=surface.getDisplay();
        float hz=screen==null?0:screen.getRefreshRate();
        if(hz>0)refreshPeriod=Math.round(1_000_000_000.0/hz);
    }
    @Override public long refreshPeriod(){return refreshPeriod;}
    @Override public void surfaceCreated(SurfaceHolder holder){updateRefresh();created.countDown();}
    @Override public void surfaceChanged(SurfaceHolder holder,int format,int w,int h){}
    @Override public void surfaceDestroyed(SurfaceHolder holder){if(!closed)lost.run();}
    Surface awaitSurface() throws Exception {
        if(!created.await(5,TimeUnit.SECONDS) || closed || !surface.getHolder().getSurface().isValid())
            throw new IOException("The display is unavailable.");
        return surface.getHolder().getSurface();
    }
    void finish(){
        input.close();
        closed=true;created.countDown();removeCallbacks(check);removeCallbacks(hide);
        setKeepScreenOn(false);
    }
    @Override protected void onSizeChanged(int w,int h,int oldW,int oldH){fit();}
    private void fit(){
        int w=getWidth(),h=getHeight();
        if(w<1 || h<1)return;
        float k=Math.min((float)w/width,(float)h/height);
        surface.setLayoutParams(new LayoutParams(Math.round(width*k),Math.round(height*k),Gravity.CENTER));
        surface.setScaleX(1);surface.setScaleY(1);
        surface.setTranslationX(0);surface.setTranslationY(0);cursor.invalidate();
    }
    @Override public void size(int w,int h,String decoder){
        post(()->{
            if(closed)return;
            if(width!=w || height!=h){
                width=w;height=h;surface.getHolder().setFixedSize(w,h);fit();
            }
            metrics.setText(w+" × "+h+"   ·   "+decoder);
        });
    }
    @Override public void picture(long arrived,int x,int y){
        lastFrame=arrived;
        if(waitingForFrame)post(check);
        if(pointerX!=x || pointerY!=y){
            pointerX=x;pointerY=y;cursor.postInvalidateOnAnimation();
        }
    }
    @Override public void stats(String summary,String data){
        post(()->{if(!closed){updateRefresh();metrics.setText(summary+"   ·   "+Math.round(1e9/refreshPeriod)+" Hz");detail.setText(data+"\nReceived frame to display queue   ·   "+
                (session.inputGrant()==0?"View only":"Mouse and keyboard on"));}});
    }

    @Override public void onWindowFocusChanged(boolean focus){
        super.onWindowFocusChanged(focus);
        if(!focus)input.release();
    }
    @Override public boolean onGenericMotionEvent(MotionEvent e){
        return (hasWindowFocus() && input.mouse(e,surface,getWidth(),getHeight())) || super.onGenericMotionEvent(e);
    }
    @Override public boolean performClick(){super.performClick();setControls(controls.getVisibility()!=VISIBLE);return true;}
    @Override public boolean onTouchEvent(MotionEvent e){
        if(hasWindowFocus() && input.mouse(e,surface,getWidth(),getHeight()))return true;
        float x=e.getX(),y=e.getY(),span=0;
        int action=e.getActionMasked();
        if(action==MotionEvent.ACTION_DOWN){tap=true;downX=x;downY=y;}
        if(e.getPointerCount()>1){
            tap=false;
            span=(float)Math.hypot(x-e.getX(1),y-e.getY(1));
            x=(x+e.getX(1))/2;y=(y+e.getY(1))/2;
        }
        if(action==MotionEvent.ACTION_POINTER_UP){
            int i=e.getActionIndex()==0?1:0;
            x=e.getX(i);y=e.getY(i);span=0;
        }
        if(action==MotionEvent.ACTION_MOVE){
            if(Math.hypot(x-downX,y-downY)>ViewConfiguration.get(getContext()).getScaledTouchSlop())tap=false;
            float z0=surface.getScaleX();
            float z=Math.max(1,Math.min(6,lastGap>0 && span>0?z0*span/lastGap:z0));
            // Same focal-point transform as yosh-engine reader::pan_about.
            float cx=getWidth()/2f,cy=getHeight()/2f;
            float tx=x-cx-(lastX-cx-surface.getTranslationX())*z/z0;
            float ty=y-cy-(lastY-cy-surface.getTranslationY())*z/z0;
            float dx=Math.max(0,(surface.getWidth()*z-getWidth())/2);
            float dy=Math.max(0,(surface.getHeight()*z-getHeight())/2);
            surface.setScaleX(z);surface.setScaleY(z);
            surface.setTranslationX(Math.max(-dx,Math.min(dx,tx)));
            surface.setTranslationY(Math.max(-dy,Math.min(dy,ty)));
            cursor.invalidate();
        }
        if(action==MotionEvent.ACTION_UP && tap)performClick();
        lastX=x;lastY=y;lastGap=span;return true;
    }

    private final class Cursor extends View {
        private final Paint paint=new Paint(Paint.ANTI_ALIAS_FLAG);
        Cursor(Context ctx){super(ctx);}
        @Override protected void onDraw(Canvas c){
            int x=pointerX,y=pointerY;if(x<0 || y<0)return;
            float zoom=surface.getScaleX();
            float px=getWidth()/2f+surface.getTranslationX()+(x/65535f-.5f)*surface.getWidth()*zoom;
            float py=getHeight()/2f+surface.getTranslationY()+(y/65535f-.5f)*surface.getHeight()*zoom;
            float unit=getResources().getDisplayMetrics().density;
            paint.setColor(0xdd07151f);c.drawCircle(px,py,5*unit,paint);
            paint.setColor(TEAL);c.drawCircle(px,py,3.5f*unit,paint);
        }
    }
}
