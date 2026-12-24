package org.arcsec.viewer;

import java.io.ByteArrayOutputStream;
import java.nio.ByteBuffer;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.TimeUnit;
import static org.arcsec.viewer.DesktopGesture.Mode.*;
import static org.arcsec.viewer.RemoteControls.*;

public final class DesktopControlsTest {
    private static void check(boolean ok){
        if(!ok)throw new AssertionError();
    }

    private static void gestures(){
        DesktopGesture g=new DesktopGesture(8,36);
        g.begin(100,200,0,7,TAP);
        check(g.move(103,198,0,false)==TAP);
        check(g.move(104,156,0,false)==SCROLL && g.wheel(156)==-120);
        check(g.wheel(127)==-120 && g.wheel(164)==120);
        g.begin(100,200,0,7,TAP);
        check(g.move(100,100,0,true)==PAN);
        g.begin(60,200,0,7,TAP);
        g.pair(60,200,140,200,7);
        g.trackPair(62,199,138,201);
        g.lift(138,201);
        check(g.move(138,202,0,false)==RIGHT_TAP && g.targetX==60 && g.targetY==200 && g.grant==7);
        g.begin(60,200,0,7,TAP);
        g.pair(60,200,140,200,7);
        g.trackPair(60,210,140,190);
        g.lift(60,210);
        check(g.mode==PAN && g.grant==0);
        g.begin(60,200,0,7,TAP);
        g.pair(60,200,140,200,7);
        check(g.move(100,155,82,true)==SCROLL);
        g.lift(59,155);
        check(g.mode==PAN);
        g.begin(60,200,0,7,TAP);
        g.pair(60,200,140,200,7);
        check(g.move(100,196,106,false)==PINCH);
        check(g.move(100,100,106,true)==PINCH);
        g.lift(47,100);
        check(g.mode==PAN);
        g.begin(100,200,0,7,HOLD);
        check(g.move(100,100,0,true)==DRAG);
        g.begin(100,200,0,0,TAP);
        check(g.move(100,100,0,false)==PAN);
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
        try(var session=new LanSession()){
            var bytes=new ByteArrayOutputStream();
            field(session,"out").set(session,bytes);
            RemoteControls input=new RemoteControls(session);
            try{
                var writer=(ExecutorService)field(input,"writer").get(input);
                field(session,"remoteGrant").setLong(session,7);
                session.submitted(7,System.nanoTime());
                input.keys(7,ALT|9);
                input.wheel(7,-120);
                writer.submit(()->{}).get(2,TimeUnit.SECONDS);
                session.submitted(7,System.nanoTime()-1_000_000_000L);
                input.keys(7,CTRL|'C');
                input.pointer(7,2,.5f,.5f);
                writer.submit(()->{}).get(2,TimeUnit.SECONDS);
                ByteBuffer b=ByteBuffer.wrap(bytes.toByteArray());
                for(int code:new int[]{18,9,-9,-18}){
                    check(b.getLong()==7 && b.get()==(code>0?9:10) && b.getInt()==Math.abs(code)<<16);
                }
                check(b.getLong()==7 && b.get()==8 && b.getInt()==(-120<<16));
                check(!b.hasRemaining());
            }finally{input.close();}
        }
    }

    public static void main(String[] args) throws Exception {
        gestures();
        input();
        System.out.println("Desktop controls passed");
    }
}
