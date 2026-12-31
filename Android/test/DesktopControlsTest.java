package org.arcsec.viewer;

import java.io.ByteArrayOutputStream;
import java.io.ByteArrayInputStream;
import java.io.DataInputStream;
import java.nio.ByteBuffer;
import java.util.Arrays;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.TimeUnit;
import org.arcsec.viewer.DesktopGesture.KeyboardTap;
import static org.arcsec.viewer.DesktopGesture.KeyboardTap.Result.*;
import static org.arcsec.viewer.DesktopGesture.Mode.*;
import static org.arcsec.viewer.RemoteControls.*;

public final class DesktopControlsTest {
    private static void check(boolean ok){
        if(!ok)throw new AssertionError();
    }

    private static void gestures(){
        DesktopGesture g=new DesktopGesture(8,36);
        g.begin(100,200,0,7,TAP);
        check(g.move(103,198,false)==TAP);
        g.wordTapUntil=400;
        g.beginTap(110,204,7,245);
        check(g.move(110,204,true)==WORD_TAP);
        check(g.move(140,204,true)==DRAG);
        g.beginTap(110,204,7,300);
        check(g.mode==TAP);
        g.wordTapUntil=600;
        g.beginTap(145,204,7,440);
        check(g.mode==TAP);
        g.wordTapUntil=740;
        g.beginTap(145,204,7,800);
        check(g.mode==TAP);
        g.wordTapUntil=1100;
        g.beginTap(145,204,8,950);
        check(g.mode==TAP);
        g.begin(100,200,0,7,TAP);
        check(g.move(104,190,false)==SCROLL && g.wheel(190,false,false)==-33);
        check(g.wheel(190.5f,false,false)==1 && g.wheel(189,false,false)==-5 &&
            g.wheel(186,false,false)==-10 && g.wheel(156,false,false)==-100);
        check(g.wheel(127,false,false)==-96 && g.wheel(164,false,false)==123);
        g.pair(104,164,105,244,7);
        check(g.mode==SCROLL && g.wheel(204,false,false)==0 && g.wheel(240,false,false)==120);
        // A stalled page gets only new whole steps. Reverse immediately
        // and switch back to smooth motion without a burst of saved input.
        check(g.wheel(222,true,false)==0 && g.wheel(204,true,false)==-120);
        check(g.wheel(198,true,false)==0 && g.wheel(234,true,false)==120);
        check(g.wheel(240,true,false)==0 && g.wheel(243,false,false)==10);
        g.begin(100,200,0,7,TAP);
        check(g.wheel(188,true,false)==0 && g.wheel(188,true,true)==-40);
        g.begin(100,200,0,7,TAP);
        check(g.move(100,100,true)==PAN);
        g.begin(60,200,0,7,TAP);
        g.pair(60,200,140,200,7);
        g.movePair(62,199,138,201);
        g.lift(138,201);
        check(g.move(138,202,false)==RIGHT_TAP && g.targetX==60 && g.targetY==200 && g.grant==7);
        g.begin(60,200,0,7,TAP);
        g.pair(60,200,140,200,7);
        g.movePair(60,210,140,190);
        g.lift(60,210);
        check(g.mode==PAN && g.grant==0);
        g.begin(60,200,0,7,TAP);
        g.pair(60,200,140,200,7);
        check(g.movePair(59,155,141,155)==SCROLL);
        g.lift(59,155);
        check(g.mode==IDLE);
        // One finger leads, then both move up at different speeds. Spacing
        // drifts even more during the swipe and the trailing finger lifts.
        g.begin(100,120,0,7,TAP);
        g.pair(100,120,100,200,7);
        check(g.movePair(100,100,100,200)==TWO);
        check(g.movePair(100,84,100,192)==SCROLL);
        check(g.movePair(100,28,100,192)==SCROLL && g.wheel(110,false,false)==-167);
        g.lift(100,28);
        check(g.move(100,10,true)==IDLE);
        g.begin(60,200,0,7,TAP);
        g.pair(60,200,140,200,7);
        check(g.movePair(47,196,153,196)==PINCH);
        check(g.movePair(47,100,153,100)==PINCH);
        g.lift(47,100);
        check(g.mode==PAN);
        g.begin(60,200,0,7,TAP);
        g.pair(60,200,140,200,7);
        check(g.movePair(60,200,100,200)==PINCH);
        g.begin(100,200,0,7,HOLD);
        check(g.move(100,100,true)==DRAG);
        g.begin(100,200,0,0,TAP);
        check(g.move(100,100,false)==PAN);
        check(coordinate(relative(250,500,-100,1200))==24576);
    }

    private static java.lang.reflect.Field field(Object target,String name) throws Exception {
        var f=target.getClass().getDeclaredField(name);
        f.setAccessible(true);
        return f;
    }

    private static void input() throws Exception {
        check(character('a')=='A' && character('A')==(SHIFT|'A'));
        check(character('?')==(SHIFT|0xbf) && character('@')==(SHIFT|'2'));
        check(Arrays.equals(compositionKeys("","h"),new int[]{'H'}));
        check(Arrays.equals(compositionKeys("h","he"),new int[]{'E'}));
        check(Arrays.equals(compositionKeys("he","hi"),new int[]{8,'I'}));
        check(Arrays.equals(compositionKeys("hi","h"),new int[]{8}));
        check(compositionKeys("h","h").length==0);
        try(var session=new LanSession()){
            var bytes=new ByteArrayOutputStream(){
                int writes;
                @Override public synchronized void write(byte[] data,int start,int length){
                    writes++;
                    super.write(data,start,length);
                }
            };
            field(session,"out").set(session,bytes);
            RemoteControls input=new RemoteControls(session);
            try{
                var writer=(ExecutorService)field(input,"writer").get(input);
                field(session,"remoteGrant").setLong(session,7);
                session.submitted(7,System.nanoTime());
                input.keys(7,ALT|9);
                input.wheel(7,-30);
                input.wheelAt(7,0,1,-40);
                writer.submit(()->{}).get(2,TimeUnit.SECONDS);
                check(bytes.writes==3); // Chord, wheel, targeted wheel.
                session.submitted(7,System.nanoTime()-1_000_000_000L);
                input.wheelAt(7,1,0,120);
                input.keys(7,CTRL|'C');
                input.pointer(7,2,.5f,.5f);
                writer.submit(()->{}).get(2,TimeUnit.SECONDS);
                ByteBuffer b=ByteBuffer.wrap(bytes.toByteArray());
                for(int code:new int[]{18,9,-9,-18}){
                    check(b.getLong()==7 && b.get()==(code>0?9:10) && b.getInt()==Math.abs(code)<<16);
                }
                check(b.getLong()==7 && b.get()==8 && b.getInt()==(-30<<16));
                check(b.getLong()==7 && b.get()==1 && b.getInt()==65535);
                check(b.getLong()==7 && b.get()==8 && b.getInt()==(-40<<16));
                check(!b.hasRemaining());
                session.receipt(3);
                field(session,"lastReceipt").setLong(session,System.nanoTime()-180_000_000L);
                session.receipt(4);
                b=ByteBuffer.wrap(bytes.toByteArray(),b.limit(),26);
                for(int id:new int[]{3,4})check(b.getLong()==0 && b.get()==14 && b.getInt()==id);
            }finally{input.close();}
        }
    }

    private static void caret() throws Exception {
        KeyboardTap tap=new KeyboardTap(7,.5f,.5f);
        tap.sentAt=10_000_000L;
        check(tap.picture(5_000_000L,32768,32768,1234,32768)==WAIT);
        check(tap.picture(80_000_000L,9000,32768,1234,32768)==WAIT);
        check(tap.picture(100_000_000L,32768,32768,-1,-1)==WAIT);
        check(tap.picture(190_000_000L,32768,32768,1234,32768)==SHOW);
        KeyboardTap outside=new KeyboardTap(7,.5f,.8f);
        outside.sentAt=10_000_000L;
        check(outside.picture(110_000_000L,-1,-1,1234,32768)==WAIT);
        check(outside.picture(200_000_000L,-1,-1,-1,-1)==WAIT);
        check(outside.picture(380_000_000L,-1,-1,-1,-1)==HIDE);
        try(var session=new LanSession()){
            var out=new ByteArrayOutputStream();
            field(session,"out").set(session,out);
            field(session,"paired").setBoolean(session,true);
            // A timed picture with pointer and caret, then an ordinary picture
            // using the same buffer. Neither optional point should survive it.
            byte[] timing=new byte[12];timing[8]=120;
            byte[] frames=ByteBuffer.allocate(46).putInt(0x4b000001).putLong(7)
                .putInt(0x00050006).putInt(0xfffe0001).put(timing).put((byte)17)
                .putInt(1).putLong(7).put((byte)23).array();
            field(session,"in").set(session,new DataInputStream(new ByteArrayInputStream(frames)));
            var picture=new LanSession.Picture();
            session.read(picture);
            check(picture.fps==120);
            check(picture.caretX==65534 && picture.caretY==1 && picture.x==5 && picture.y==6 && picture.data[0]==17);
            session.submitted(picture.permission,System.nanoTime());
            session.followCaret=true;
            session.receipt(2);
            session.read(picture);
            check(picture.fps==0);
            check(picture.caretX==-1 && picture.caretY==-1 && picture.x==-1 && picture.data[0]==23);
            session.followCaret=false;
            session.receipt(4);
            var b=ByteBuffer.wrap(out.toByteArray());
            check(b.getLong()==0 && b.get()==41 && b.getInt()==(1<<16));
            // The first displayed picture is acknowledged even when it is #2.
            check(b.getLong()==0 && b.get()==14 && b.getInt()==2);
            check(b.getLong()==0 && b.get()==41 && b.getInt()==0);
            check(!b.hasRemaining());
        }
    }

    public static void main(String[] args) throws Exception {
        gestures();
        input();
        caret();
        System.out.println("Desktop controls passed");
    }
}
