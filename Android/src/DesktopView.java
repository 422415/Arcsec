package org.arcsec.viewer;

import android.content.Context;
import android.graphics.*;
import android.view.*;
import android.widget.*;
import java.io.IOException;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import org.arcsec.viewer.DesktopGesture.KeyboardTap;
import static org.arcsec.viewer.DesktopGesture.Mode.*;
import static org.arcsec.viewer.Style.*;

final class DesktopView extends FrameLayout implements SurfaceHolder.Callback, Playback.Display {
    private final FrameLayout screen;
    private final SurfaceView surface;
    private final Cursor cursor;
    private final CountDownLatch created=new CountDownLatch(1);
    private final Runnable lost;
    private final HorizontalScrollView controls;
    private final TextView metrics,detail,waiting,hint;
    private final Button stats,keys,logs;
    private final LinearLayout shortcuts;
    private final RemoteKeyboard keyboard;
    private final boolean autoKeyboard,zoomTyping;
    private final DesktopGesture touch;
    private int secondPointer;
    private float lastTapU=-1,lastTapV;
    private volatile KeyboardTap keyboardTap;
    private final Runnable endTap=this::cancelKeyboardTap;
    // Store the center in desktop coordinates so the keyboard can resize in several steps.
    private static final class Viewport {
        float u=.5f,v=.5f,zoom=1;
    }
    private final Viewport desktop=new Viewport(),typing=new Viewport();
    private int typingWidth;
    private float zoomBase=1;
    final RemoteControls input;
    private final LanSession session;
    private int width=1920,height=1080;
    private boolean showStats,imeVisible;
    private long permission,lastDrag;
    private volatile boolean waitingForFrame=true;
    private volatile boolean closed;
    private volatile long lastFrame,refreshPeriod=16_666_667L;
    private volatile int pointerX=-1,pointerY=-1;
    private int previousCaretX=-1,previousCaretY=-1;
    private final Runnable hide=()->setControls(false);
    private final Runnable hold=this::holdTouch;
    private final Runnable check=new Runnable(){
        public void run(){
            if(closed)return;
            removeCallbacks(this);
            updatePermission();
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

    DesktopView(Context context,String host,LanSession session,android.content.SharedPreferences options,Runnable copyLogs,Runnable leave,Runnable lost){
        super(context);
        autoKeyboard=options.getBoolean("keyboard",true);
        zoomTyping=options.getBoolean("zoom",true);
        this.lost=lost;
        this.session=session;
        input=new RemoteControls(session);
        Style s=new Style(context);
        touch=new DesktopGesture(ViewConfiguration.get(context).getScaledTouchSlop(),s.dp(36));
        setBackgroundColor(Color.BLACK);
        setKeepScreenOn(true);
        LinearLayout column=s.column();
        addView(column,new LayoutParams(-1,-1));
        screen=new FrameLayout(context);
        column.addView(screen,new LinearLayout.LayoutParams(-1,0,1));
        keyboard=new RemoteKeyboard(context,input,this::dismissKeyboard);
        column.addView(keyboard,fill());
        setOnApplyWindowInsetsListener((v,i)->{
            boolean visible=i.isVisible(WindowInsets.Type.ime());
            if(imeVisible && !visible)dismissKeyboard();
            imeVisible=visible;
            setPadding(0,0,0,i.getInsets(WindowInsets.Type.ime()).bottom);
            android.graphics.Insets b=i.getInsets(WindowInsets.Type.systemBars()|WindowInsets.Type.displayCutout());
            keyboard.setPadding(b.left+s.dp(4),s.dp(4),b.right+s.dp(4),s.dp(4)+(visible?0:b.bottom));
            return i;
        });
        surface=new SurfaceView(context);
        surface.getHolder().setFixedSize(width,height);
        surface.getHolder().addCallback(this);
        screen.addView(surface,new LayoutParams(-1,-1,Gravity.CENTER));
        cursor=new Cursor(context);
        screen.addView(cursor,new LayoutParams(-1,-1));
        waiting=s.label("Opening desktop…",16,INK,true);
        waiting.setBackgroundColor(BG);
        waiting.setGravity(Gravity.CENTER);
        screen.addView(waiting,new LayoutParams(-1,-1));
        screen.addOnLayoutChangeListener((v,l,t,r,b,ol,ot,or,ob)->{
            if(r-l!=or-ol || b-t!=ob-ot)resize();
        });

        LinearLayout chrome=s.column();
        insets(chrome,s.dp(10));
        controls=new HorizontalScrollView(context);
        controls.setFillViewport(true);
        controls.setBackground(s.box(0xf2101d29,19));
        LinearLayout row=s.row();
        row.setPadding(s.dp(10),s.dp(6),s.dp(6),s.dp(6));
        controls.addView(row);
        TextView title=s.label(host,16,INK,true);title.setSingleLine();title.setMaxWidth(s.dp(160));
        title.setEllipsize(android.text.TextUtils.TruncateAt.END);
        row.addView(title,flex());s.space(row,6);
        keys=s.button("View only",false,this::openKeyboard);
        keys.setEnabled(false);
        row.addView(keys);s.space(row,5);
        row.addView(s.button("Fit",false,this::fit));s.space(row,5);
        stats=s.button("Show stats",false,this::toggleStats);
        row.addView(stats);s.space(row,5);
        logs=s.button("Copy logs",false,copyLogs);
        row.addView(logs);
        ((LinearLayout.LayoutParams)logs.getLayoutParams()).setMarginEnd(s.dp(5));
        row.addView(s.button("Disconnect",true,leave));s.space(row,5);
        row.addView(s.button("Hide",false,hide));
        chrome.addView(controls,fill());s.space(chrome,6);
        shortcuts=s.column();
        shortcuts.setAlpha(.85f);
        insets(shortcuts,s.dp(8));
        shortcuts.addView(s.iconButton(R.drawable.keyboard,"Keyboard",this::openKeyboard),s.dp(48),s.dp(48));
        s.space(shortcuts,4);
        ImageButton menu=s.iconButton(R.drawable.more,"Controls",this::performClick);
        shortcuts.addView(menu,s.dp(48),s.dp(48));
        LayoutParams edge=new LayoutParams(-2,-2,Gravity.END|Gravity.CENTER_VERTICAL);
        screen.addView(shortcuts,edge);
        menu.setOnLongClickListener(v->{
            boolean atEnd=(edge.gravity&Gravity.RELATIVE_HORIZONTAL_GRAVITY_MASK)==Gravity.END;
            edge.gravity=(atEnd?Gravity.START:Gravity.END)|Gravity.CENTER_VERTICAL;
            shortcuts.setLayoutParams(edge);
            return true;
        });
        hint=s.label("View only  ·  Pinch to zoom, drag to pan",13,TEAL,false);
        metrics=s.label("Waiting for video…",13,INK,true);
        detail=s.label("",13,DIM,false);
        for(TextView t:new TextView[]{hint,metrics,detail}){
            t.setBackground(s.box(0xd50b151f,11));t.setPadding(s.dp(11),s.dp(6),s.dp(11),s.dp(6));
            chrome.addView(t,-2,-2);s.space(chrome,4);
        }
        screen.addView(chrome,new LayoutParams(-1,-2,Gravity.TOP));
        setControls(false);
    }
    private void toggleStats(){
        showStats=!showStats;
        stats.setText(showStats?"Hide stats":"Show stats");
        setControls(true);
    }
    private void setControls(boolean visible){
        if(visible && controls.getVisibility()!=VISIBLE)controls.scrollTo(0,0);
        controls.setVisibility(visible?VISIBLE:GONE);
        logs.setVisibility(showStats?VISIBLE:GONE);
        hint.setVisibility(visible?VISIBLE:GONE);
        shortcuts.setVisibility(!visible && permission!=0 && !keyboard.showing()?VISIBLE:GONE);
        detail.setVisibility(visible && showStats?VISIBLE:GONE);
        metrics.setVisibility(showStats && !keyboard.showing()?VISIBLE:GONE);
        removeCallbacks(hide);
        if(visible)postDelayed(hide,4700);
    }

    private void updatePermission(){
        long current=session.inputGrant();
        if(current==permission)return;
        if(permission!=0)releaseInput();
        permission=current;
        lastTapU=-1;
        keys.setEnabled(current!=0);
        keys.setText(current==0?"View only":"Keyboard");
        hint.setText(current==0?"View only  ·  Pinch to zoom, drag to pan":
                "Tap to click  ·  Two-finger tap to right-click  ·  Hold to drag  ·  Pinch to zoom  ·  Swipe with two fingers to scroll");
        setControls(controls.getVisibility()==VISIBLE);
    }

    private boolean visiblePoint(float x,float y){
        return x>=0 && y>=0 && x>=u(0) && x<=u(screen.getWidth()) && y>=v(0) && y<=v(screen.getHeight());
    }
    private void cancelKeyboardTap(){
        if(keyboardTap==null)return;
        keyboardTap=null;
        removeCallbacks(endTap);
        session.followCaret=keyboard.showing();
    }
    private void openKeyboard(){
        cancelKeyboardTap();
        updatePermission();
        if(permission==0 || !hasWindowFocus() || keyboard.showing())return;
        cancelTouch();
        typingWidth=surface.getWidth();
        float x=lastTapU,y=lastTapV;
        if(!visiblePoint(x,y)){
            x=pointerX/65535f;y=pointerY/65535f;
        }
        if(!visiblePoint(x,y)){
            x=desktop.u;y=desktop.v;
        }
        typing.u=x;typing.v=y;typing.zoom=zoomTyping?Math.max(2,desktop.zoom):desktop.zoom;
        keyboard.open(permission);
        session.followCaret=true;
        setControls(false);
    }
    boolean dismissKeyboard(){
        cancelKeyboardTap();
        touch.wordTapUntil=-1;
        if(!keyboard.showing())return false;
        session.followCaret=false;
        keyboard.dismiss();
        input.release();
        setControls(false);
        return true;
    }
    private void releaseInput(){
        cancelTouch();
        if(!dismissKeyboard())input.release();
    }
    boolean key(KeyEvent event){
        if(event.getKeyCode()==KeyEvent.KEYCODE_F12){cancelTouch();dismissKeyboard();}
        return input.key(event);
    }

    private void updateRefresh(){
        Display screen=surface.getDisplay();
        float hz=screen==null?0:screen.getRefreshRate();
        if(hz>0)refreshPeriod=Math.round(1_000_000_000.0/hz);
    }
    @Override public long refreshPeriod(){return refreshPeriod;}
    @Override public void surfaceCreated(SurfaceHolder holder){
        Playback.preferRefresh(holder.getSurface(),session.displayHz);
        updateRefresh();
        created.countDown();
    }
    @Override public void surfaceChanged(SurfaceHolder holder,int format,int w,int h){
        Playback.preferRefresh(holder.getSurface(),session.displayHz);
    }
    @Override public void surfaceDestroyed(SurfaceHolder holder){if(!closed)lost.run();}
    Surface awaitSurface() throws Exception {
        if(!created.await(5,TimeUnit.SECONDS) || closed || !surface.getHolder().getSurface().isValid())
            throw new IOException("The display is unavailable.");
        return surface.getHolder().getSurface();
    }
    void finish(){
        cancelTouch();
        dismissKeyboard();
        input.close();
        closed=true;created.countDown();removeCallbacks(check);removeCallbacks(hide);
        setKeepScreenOn(false);
    }
    private void resize(){
        cancelTouch();
        int w=screen.getWidth(),h=screen.getHeight();
        if(w<1 || h<1)return;
        float k=Math.min((float)w/width,(float)h/height);
        int sw=Math.max(1,Math.round(width*k)),sh=Math.max(1,Math.round(height*k));
        Viewport view=keyboard.showing()?typing:desktop;
        // Keep the pre-keyboard pixel scale even if the IME leaves only a narrow strip.
        zoomBase=keyboard.showing()?Math.max(1,(float)typingWidth/sw):1;
        float z=Math.max(1,view.zoom*zoomBase);
        surface.setScaleX(z);surface.setScaleY(z);
        translate((.5f-view.u)*sw*z,(.5f-view.v)*sh*z,sw*z,sh*z);
        surface.setLayoutParams(new LayoutParams(sw,sh,Gravity.CENTER));
        cursor.invalidate();
    }
    private void fit(){
        desktop.u=desktop.v=.5f;desktop.zoom=1;
        resize();
    }
    @Override public void size(int w,int h,String decoder){
        post(()->{
            if(closed)return;
            if(width!=w || height!=h){
                width=w;height=h;surface.getHolder().setFixedSize(w,h);resize();
            }
            metrics.setText(w+" × "+h+"   ·   "+decoder);
        });
    }
    @Override public void picture(long arrived,int x,int y,int caretX,int caretY){
        lastFrame=arrived;
        if(waitingForFrame)post(check);
        if(pointerX!=x || pointerY!=y){
            pointerX=x;pointerY=y;cursor.postInvalidateOnAnimation();
        }
        boolean moved=caretX!=previousCaretX || caretY!=previousCaretY;
        previousCaretX=caretX;previousCaretY=caretY;
        KeyboardTap tap=keyboardTap;
        if(tap!=null){
            KeyboardTap.Result result=tap.picture(arrived,x,y,caretX,caretY);
            if(result!=KeyboardTap.Result.WAIT)post(()->{
                if(keyboardTap!=tap || closed || !hasWindowFocus() || tap.grant!=session.inputGrant())return;
                cancelKeyboardTap();
                if(result==KeyboardTap.Result.HIDE)dismissKeyboard();
                else if(keyboard.showing())followCaret(caretX/65535f,caretY/65535f);
                else{
                    lastTapU=caretX/65535f;lastTapV=caretY/65535f;
                    openKeyboard();
                }
            });
        }else if(moved && caretX>=0 && caretY>=0 && session.followCaret){
            post(()->followCaret(caretX/65535f,caretY/65535f));
        }
    }
    private void followCaret(float x,float y){
        if(closed || keyboardTap!=null || !keyboard.showing() || touch.mode!=IDLE || permission!=session.inputGrant())return;
        // Keep the line steady while typing. Recenter as the caret nears an
        // edge or jumps to a different field, keeping the user's zoom level.
        float w=screen.getWidth(),h=screen.getHeight();
        // A field at the top or bottom cannot be centered vertically. That
        // shouldn't cause horizontal movement on every letter.
        boolean moveX=x<u(w*.2f) || x>u(w*.8f),moveY=y<v(h*.25f) || y>v(h*.75f);
        if(!moveX && !moveY)return;
        if(moveX)typing.u=x;
        if(moveY)typing.v=y;
        float sw=surface.getWidth()*surface.getScaleX(),sh=surface.getHeight()*surface.getScaleY();
        translate((.5f-typing.u)*sw,(.5f-typing.v)*sh,sw,sh);
        cursor.invalidate();
    }
    @Override public void stats(String summary,String data){
        post(()->{
            if(closed)return;
            updateRefresh();
            long hz=Math.round(1e9/refreshPeriod);
            String requested=session.displayHz>0 && hz!=Math.round(session.displayHz)?" (120 requested)":"";
            metrics.setText(summary+"   ·   "+hz+" Hz display"+requested);
            detail.setText(data+"\nReceived frame to display queue   ·   "+
                    (session.inputGrant()==0?"View only":"Touch, keyboard and mouse on"));
        });
    }

    @Override public void onWindowFocusChanged(boolean focus){
        super.onWindowFocusChanged(focus);
        if(!focus)releaseInput();
    }
    private boolean mouse(MotionEvent e){
        if(!hasWindowFocus() || !input.mouse(e,surface,screen.getWidth(),screen.getHeight()))return false;
        if(e.getActionMasked()==MotionEvent.ACTION_DOWN){cancelKeyboardTap();touch.wordTapUntil=-1;lastTapU=-1;}
        return true;
    }
    @Override public boolean onGenericMotionEvent(MotionEvent e){
        return mouse(e) || super.onGenericMotionEvent(e);
    }
    @Override public boolean performClick(){
        super.performClick();
        if(!dismissKeyboard())setControls(controls.getVisibility()!=VISIBLE);
        return true;
    }

    private float u(float x){
        return RemoteControls.relative(x,screen.getWidth()/2f,surface.getTranslationX(),surface.getWidth()*surface.getScaleX());
    }
    private float v(float y){
        return RemoteControls.relative(y,screen.getHeight()/2f,surface.getTranslationY(),surface.getHeight()*surface.getScaleY());
    }
    private boolean inside(float x,float y){
        return u(x)>=0 && u(x)<=1 && v(y)>=0 && v(y)<=1;
    }
    private void holdTouch(){
        if(touch.mode==TAP && touch.grant!=0 && touch.grant==session.inputGrant()){
            touch.mode=HOLD;
            performHapticFeedback(HapticFeedbackConstants.LONG_PRESS);
        }
    }
    private void cancelTouch(){
        removeCallbacks(hold);
        if(touch.mode==DRAG)input.release();
        touch.mode=IDLE;
    }
    private void translate(float tx,float ty,float w,float h){
        float dx=Math.max(0,(w-screen.getWidth())/2);
        float dy=Math.max(0,(h-screen.getHeight())/2);
        surface.setTranslationX(Math.max(-dx,Math.min(dx,tx)));
        surface.setTranslationY(Math.max(-dy,Math.min(dy,ty)));
    }
    private void transform(float x,float y,float span){
        float old=surface.getScaleX();
        float z=touch.span>0 && span>0?Math.max(1,Math.min(6*zoomBase,old*span/touch.span)):old;
        float cx=screen.getWidth()/2f,cy=screen.getHeight()/2f;
        float tx=x-cx-(touch.x-cx-surface.getTranslationX())*z/old;
        float ty=y-cy-(touch.y-cy-surface.getTranslationY())*z/old;
        surface.setScaleX(z);surface.setScaleY(z);
        translate(tx,ty,surface.getWidth()*z,surface.getHeight()*z);
        Viewport view=keyboard.showing()?typing:desktop;
        view.zoom=z/zoomBase;view.u=u(cx);view.v=v(cy);
        touch.x=x;touch.y=y;touch.span=span;
        cursor.invalidate();
    }
    private void click(long grant,float x,float y,boolean right){
        keyboard.finishComposition();
        float px=u(x),py=v(y);
        if(right){input.click(grant,px,py,true,null);return;}
        updatePermission();
        if(grant==0 || grant!=permission)return;
        lastTapU=px;lastTapV=py;
        if(!autoKeyboard){input.click(grant,px,py,false,null);return;}
        KeyboardTap tap=new KeyboardTap(grant,px,py);
        keyboardTap=tap;
        input.click(grant,px,py,false,()->tap.sentAt=System.nanoTime());
        session.followCaret=true;
        postDelayed(endTap,850);
    }
    @Override public boolean onTouchEvent(MotionEvent e){
        if(mouse(e))return true;
        int action=e.getActionMasked();
        if(!hasWindowFocus() || action==MotionEvent.ACTION_CANCEL || e.getPointerCount()>2){
            cancelTouch();return true;
        }
        float x=e.getX(),y=e.getY(),span=0;
        if(action==MotionEvent.ACTION_DOWN){
            cancelKeyboardTap();
            cancelTouch();
            if(y>=screen.getHeight())return false;
            long grant=inside(x,y)?session.inputGrant():0;
            touch.beginTap(x,y,grant,e.getEventTime());
            if(grant!=0 && touch.mode==TAP)postDelayed(hold,ViewConfiguration.getLongPressTimeout());
            return true;
        }
        if(touch.mode==IDLE)return true;
        long grant=touch.grant;
        if(grant!=0 && grant!=session.inputGrant()){cancelTouch();return true;}
        DesktopGesture.Mode previous=touch.mode;
        if(e.getPointerCount()==2){
            if(action==MotionEvent.ACTION_POINTER_DOWN){
                removeCallbacks(hold);
                if(touch.mode==DRAG)cancelTouch();
                secondPointer=e.getPointerId(e.getActionIndex());
            }
            int b=e.findPointerIndex(secondPointer),a=1-b;
            if(b<0){cancelTouch();return true;}
            float ax=e.getX(a),ay=e.getY(a),bx=e.getX(b),by=e.getY(b);
            x=(ax+bx)/2;y=(ay+by)/2;
            if(action==MotionEvent.ACTION_POINTER_DOWN){
                touch.pair(ax,ay,bx,by,inside(x,y)?grant:0);
                return true;
            }
            if(touch.movePair(ax,ay,bx,by)==PINCH)span=(float)Math.hypot(ax-bx,ay-by);
            if(action==MotionEvent.ACTION_POINTER_UP){
                int i=1-e.getActionIndex();
                touch.lift(e.getX(i),e.getY(i));
                return true;
            }
        }else touch.move(x,y,surface.getScaleX()>1);
        boolean up=action==MotionEvent.ACTION_UP;
        switch(touch.mode){
            case TAP,HOLD -> {
                if(up){
                    if(grant==0)performClick();
                    else{
                        click(grant,touch.x,touch.y,touch.mode==HOLD);
                        if(touch.mode==TAP && keyboard.showing())
                            touch.wordTapUntil=e.getEventTime()+ViewConfiguration.getDoubleTapTimeout();
                    }
                }
            }
            case WORD_TAP -> {
                // The first click already went out. Repeat it at the same PC
                // point and keep the keyboard up if selection hides the caret.
                if(up)input.click(grant,lastTapU,lastTapV,false,null);
            }
            case RIGHT_TAP -> {
                if(up && e.getEventTime()-e.getDownTime()<=ViewConfiguration.getLongPressTimeout())
                    click(grant,touch.targetX,touch.targetY,true);
            }
            case DRAG -> {
                if(previous==WORD_TAP)input.pointer(grant,2,lastTapU,lastTapV);
                else if(previous!=DRAG)input.pointer(grant,2,u(touch.x),v(touch.y));
                if(up)input.pointer(grant,3,u(x),v(y));
                else if(e.getEventTime()-lastDrag>=16){
                    input.pointer(grant,1,u(x),v(y));lastDrag=e.getEventTime();
                }
            }
            case SCROLL -> {
                boolean stalled=session.log.scrollStalled;
                int delta=touch.wheel(y,stalled,up);
                if(delta!=0){
                    // Retarget after a full step of movement, so the new
                    // position is distinct from the start of the stroke.
                    boolean whole=stalled && delta%120==0;
                    if(whole)session.log.recoveryWheel(delta);
                    boolean retarget=whole && !touch.retargeted && inside(x,y);
                    if(retarget || !touch.targeted){
                        input.wheelAt(grant,u(retarget?x:touch.x),v(retarget?y:touch.y),delta);
                        touch.targeted=true;
                        touch.retargeted=retarget;
                    }else input.wheel(grant,delta);
                }
            }
            case PAN -> transform(x,y,0);
            case PINCH -> transform(x,y,span);
            default -> {}
        }
        if(up){removeCallbacks(hold);touch.mode=IDLE;}
        return true;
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
