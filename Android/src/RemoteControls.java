package org.lanshare.viewer;

import android.view.InputDevice;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.View;
import java.io.IOException;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.RejectedExecutionException;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;

/** Only the foreground viewer receives these events. The host checks each grant again. */
final class RemoteControls {
    private final LanSession session;
    private final ThreadPoolExecutor writer=new ThreadPoolExecutor(1,1,0,TimeUnit.MILLISECONDS,
            new ArrayBlockingQueue<>(64),r->new Thread(r,"LAN Share input"));
    private int buttons;
    private long lastMove;

    RemoteControls(LanSession session){this.session=session;}

    private void send(int kind,int a,int b){
        long grant=kind==11?session.releaseGrant():session.inputGrant();
        if(grant==0 || writer.isShutdown())return;
        try{
            writer.execute(()->{
                try {session.control(grant,kind,a,b);}
                catch(IOException e){session.close();}
            });
        }catch(RejectedExecutionException full){
            // A lost key-up must not leave a key held on the host.
            session.close();
        }
    }

    void release(){
        buttons=0;
        writer.getQueue().clear();
        send(11,0,0);
    }
    void close(){writer.shutdownNow();}

    boolean key(KeyEvent e){
        if(session.inputGrant()==0 || e.getDeviceId()==-1 || e.getAction()==KeyEvent.ACTION_MULTIPLE)return false;
        int k=e.getKeyCode();
        int vk;
        if(k>=KeyEvent.KEYCODE_A && k<=KeyEvent.KEYCODE_Z)vk=0x41+k-KeyEvent.KEYCODE_A;
        else if(k>=KeyEvent.KEYCODE_0 && k<=KeyEvent.KEYCODE_9)vk=0x30+k-KeyEvent.KEYCODE_0;
        else if(k==KeyEvent.KEYCODE_F12){release();return true;}
        else if(k>=KeyEvent.KEYCODE_F1 && k<=KeyEvent.KEYCODE_F11)vk=0x70+k-KeyEvent.KEYCODE_F1;
        else vk=switch(k){
            case KeyEvent.KEYCODE_DEL -> 8;
            case KeyEvent.KEYCODE_TAB -> 9;
            case KeyEvent.KEYCODE_ENTER,KeyEvent.KEYCODE_NUMPAD_ENTER -> 13;
            case KeyEvent.KEYCODE_SHIFT_LEFT,KeyEvent.KEYCODE_SHIFT_RIGHT -> 16;
            case KeyEvent.KEYCODE_CTRL_LEFT,KeyEvent.KEYCODE_CTRL_RIGHT -> 17;
            case KeyEvent.KEYCODE_ALT_LEFT,KeyEvent.KEYCODE_ALT_RIGHT -> 18;
            case KeyEvent.KEYCODE_ESCAPE -> 27;
            case KeyEvent.KEYCODE_SPACE -> 32;
            case KeyEvent.KEYCODE_PAGE_UP -> 33;
            case KeyEvent.KEYCODE_PAGE_DOWN -> 34;
            case KeyEvent.KEYCODE_MOVE_END -> 35;
            case KeyEvent.KEYCODE_MOVE_HOME -> 36;
            case KeyEvent.KEYCODE_DPAD_LEFT -> 37;
            case KeyEvent.KEYCODE_DPAD_UP -> 38;
            case KeyEvent.KEYCODE_DPAD_RIGHT -> 39;
            case KeyEvent.KEYCODE_DPAD_DOWN -> 40;
            case KeyEvent.KEYCODE_INSERT -> 45;
            case KeyEvent.KEYCODE_FORWARD_DEL -> 46;
            case KeyEvent.KEYCODE_SEMICOLON -> 0xba;
            case KeyEvent.KEYCODE_EQUALS -> 0xbb;
            case KeyEvent.KEYCODE_COMMA -> 0xbc;
            case KeyEvent.KEYCODE_MINUS -> 0xbd;
            case KeyEvent.KEYCODE_PERIOD -> 0xbe;
            case KeyEvent.KEYCODE_SLASH -> 0xbf;
            case KeyEvent.KEYCODE_GRAVE -> 0xc0;
            case KeyEvent.KEYCODE_LEFT_BRACKET -> 0xdb;
            case KeyEvent.KEYCODE_BACKSLASH -> 0xdc;
            case KeyEvent.KEYCODE_RIGHT_BRACKET -> 0xdd;
            case KeyEvent.KEYCODE_APOSTROPHE -> 0xde;
            default -> 0;
        };
        if(vk==0)return false;
        send(e.getAction()==KeyEvent.ACTION_DOWN?9:10,vk,0);
        return true;
    }

    boolean mouse(MotionEvent e,View surface,int w,int h){
        if(!e.isFromSource(InputDevice.SOURCE_MOUSE) || session.inputGrant()==0)return false;
        int action=e.getActionMasked();
        if(action==MotionEvent.ACTION_CANCEL){release();return true;}
        float sw=surface.getWidth()*surface.getScaleX(),sh=surface.getHeight()*surface.getScaleY();
        if(sw<=0 || sh<=0)return false;
        float u=.5f+(e.getX()-w*.5f-surface.getTranslationX())/sw;
        float v=.5f+(e.getY()-h*.5f-surface.getTranslationY())/sh;
        if(buttons==0 && (u<0 || u>1 || v<0 || v>1))return false;
        int x=Math.round(65535*Math.max(0,Math.min(1,u))),y=Math.round(65535*Math.max(0,Math.min(1,v)));
        int next=action==MotionEvent.ACTION_UP?0:e.getButtonState()&7;
        for(int i=0;i<3;i++){
            int bit=1<<i;
            if(((buttons^next)&bit)!=0)send(2+2*i+((next&bit)==0?1:0),x,y);
        }
        buttons=next;
        if(action==MotionEvent.ACTION_SCROLL){
            int wheel=Math.round(e.getAxisValue(MotionEvent.AXIS_VSCROLL)*120);
            send(1,x,y);
            if(wheel!=0)send(8,Math.max(-1200,Math.min(1200,wheel)),0);
        }else if((action==MotionEvent.ACTION_MOVE || action==MotionEvent.ACTION_HOVER_MOVE)
                && e.getEventTime()-lastMove>=8){
            lastMove=e.getEventTime();
            send(1,x,y);
        }
        return true;
    }
}
