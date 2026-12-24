package org.arcsec.viewer;

import android.view.InputDevice;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.View;
import java.io.IOException;
import java.util.Arrays;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.RejectedExecutionException;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;

/** Only the foreground viewer receives these events. The host checks each grant again. */
final class RemoteControls {
    private final LanSession session;
    private final ThreadPoolExecutor writer=new ThreadPoolExecutor(1,1,0,TimeUnit.MILLISECONDS,
            new ArrayBlockingQueue<>(64),r->new Thread(r,"Arcsec input"));
    private int buttons;
    private long lastMove;
    private volatile int generation;

    RemoteControls(LanSession session){this.session=session;}

    private void send(int kind,int a,int b){
        send(session.inputGrant(),kind,a,b);
    }

    private void send(long grant,int kind,int a,int b){
        if(grant!=0)enqueue(()->session.control(grant,kind,a,b));
    }
    private interface Command {void write() throws IOException,InterruptedException;}
    private void enqueue(Command command){
        if(writer.isShutdown())return;
        try{
            writer.execute(()->{
                try {command.write();}
                catch(InterruptedException e){Thread.currentThread().interrupt();}
                catch(IOException e){session.close();}
            });
        }catch(RejectedExecutionException full){
            // A lost key-up must not leave a key held on the host.
            session.close();
        }
    }

    void release(){
        buttons=0;
        generation++;
        writer.getQueue().clear();
        send(session.releaseGrant(),11,0,0);
    }
    void close(){writer.shutdownNow();}

    boolean key(KeyEvent e){
        if(session.inputGrant()==0 || e.getDeviceId()==-1 || e.getAction()==KeyEvent.ACTION_MULTIPLE)return false;
        if(e.getKeyCode()==KeyEvent.KEYCODE_F12){release();return true;}
        int vk=virtualKey(e.getKeyCode());
        if(vk==0)return false;
        send(e.getAction()==KeyEvent.ACTION_DOWN?9:10,vk,0);
        return true;
    }

    static int virtualKey(int k){
        int vk;
        if(k>=KeyEvent.KEYCODE_A && k<=KeyEvent.KEYCODE_Z)vk=0x41+k-KeyEvent.KEYCODE_A;
        else if(k>=KeyEvent.KEYCODE_0 && k<=KeyEvent.KEYCODE_9)vk=0x30+k-KeyEvent.KEYCODE_0;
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
        return vk;
    }

    // The modifier buttons latch locally. A whole chord belongs to the same displayed grant.
    static final int SHIFT=256,CTRL=512,ALT=1024;
    void keys(long grant,int... chords){
        if(grant==0 || grant!=session.inputGrant())return;
        int current=generation;
        enqueue(()->{
            for(int i=0;i<chords.length;i++){
                // Pace multi-character IME commits within the host's shared input/receipt budget.
                if(i>0)Thread.sleep(42);
                if(current!=generation || grant!=session.inputGrant())return;
                int chord=chords[i];
                if((chord&CTRL)!=0)session.control(grant,9,17,0);
                if((chord&ALT)!=0)session.control(grant,9,18,0);
                if((chord&SHIFT)!=0)session.control(grant,9,16,0);
                session.control(grant,9,chord&255,0);
                session.control(grant,10,chord&255,0);
                if((chord&SHIFT)!=0)session.control(grant,10,16,0);
                if((chord&ALT)!=0)session.control(grant,10,18,0);
                if((chord&CTRL)!=0)session.control(grant,10,17,0);
            }
        });
    }

    // An IME may send "h", "he", "hey", then commit "hey". Only change the
    // suffix already sent to the PC, and validate the replacement before erasing.
    static int[] compositionKeys(String previous,CharSequence text){
        int same=0;
        while(same<previous.length() && same<text.length() && previous.charAt(same)==text.charAt(same))same++;
        int erase=previous.length()-same;
        int[] keys=new int[erase+text.length()-same];
        Arrays.fill(keys,0,erase,8);
        for(int i=same;i<text.length();i++){
            int key=character(text.charAt(i));
            if(key==0)return null;
            keys[erase+i-same]=key;
        }
        return keys;
    }

    // Arcsec sends Windows virtual keys. The two punctuation rows follow a US PC layout.
    static int character(char c){
        if(c>='a' && c<='z')return c-'a'+'A';
        if(c>='A' && c<='Z')return SHIFT|c;
        if(c>='0' && c<='9' || c==' ' || c=='\t' || c=='\r' || c=='\b')return c;
        if(c=='\n')return 13;
        int digit=")!@#$%^&*(".indexOf(c);
        if(digit>=0)return SHIFT|('0'+digit);
        int i=";=,-./`[\\]'".indexOf(c);
        boolean shifted=i<0;
        if(shifted)i=":+<_>?~{|}\"".indexOf(c);
        if(i<0)return 0;
        return (shifted?SHIFT:0) | (i<7?0xba+i:0xdb+i-7);
    }

    static float relative(float value,float center,float offset,float size){
        return .5f+(value-center-offset)/size;
    }
    static int coordinate(float fraction){
        return Math.round(65535*Math.max(0,Math.min(1,fraction)));
    }
    void pointer(long grant,int kind,float u,float v){
        send(grant,kind,coordinate(u),coordinate(v));
    }
    void click(long grant,float u,float v,boolean right,Runnable sent){
        int x=coordinate(u),y=coordinate(v),down=right?4:2;
        enqueue(()->{
            session.control(grant,down,x,y);
            session.control(grant,down+1,x,y);
            if(sent!=null)sent.run();
        });
    }
    void wheel(long grant,int delta){
        if(delta!=0)send(grant,8,Math.max(-1200,Math.min(1200,delta)),0);
    }

    boolean mouse(MotionEvent e,View surface,int w,int h){
        if(!e.isFromSource(InputDevice.SOURCE_MOUSE) || session.inputGrant()==0)return false;
        int action=e.getActionMasked();
        if(action==MotionEvent.ACTION_CANCEL){release();return true;}
        float sw=surface.getWidth()*surface.getScaleX(),sh=surface.getHeight()*surface.getScaleY();
        if(sw<=0 || sh<=0)return false;
        float u=relative(e.getX(),w*.5f,surface.getTranslationX(),sw);
        float v=relative(e.getY(),h*.5f,surface.getTranslationY(),sh);
        if(buttons==0 && (u<0 || u>1 || v<0 || v>1))return false;
        int x=coordinate(u),y=coordinate(v);
        int next=action==MotionEvent.ACTION_UP?0:e.getButtonState()&7;
        for(int i=0;i<3;i++){
            int bit=1<<i;
            if(((buttons^next)&bit)!=0)send(2+2*i+((next&bit)==0?1:0),x,y);
        }
        buttons=next;
        if(action==MotionEvent.ACTION_SCROLL){
            int wheel=Math.round(e.getAxisValue(MotionEvent.AXIS_VSCROLL)*120);
            send(1,x,y);
            wheel(session.inputGrant(),wheel);
        }else if((action==MotionEvent.ACTION_MOVE || action==MotionEvent.ACTION_HOVER_MOVE)
                && e.getEventTime()-lastMove>=8){
            lastMove=e.getEventTime();
            send(1,x,y);
        }
        return true;
    }
}
