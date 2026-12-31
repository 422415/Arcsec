package org.arcsec.viewer;

// Plain JVM test. Times are relative to the first complete picture.
public final class FramePacerTest {
    private static final long MS=1_000_000L, SLOW=16_666_667L, FAST=8_333_333L;
    public static void main(String[] args){
        var p=new FramePacer();
        p.hold(9*MS,0,60,FAST,0,false);
        long hold=p.hold(13*MS,4*MS,60,FAST,2,false);
        if(hold!=FAST-4*MS)throw new AssertionError("Missed 120 Hz slot");
        if(p.hold(15*MS,6*MS,60,SLOW,3,false)>=0)throw new AssertionError("Overfilled a 60 Hz display");
        if(p.hold(17*MS,8*MS,60,SLOW,0,true)!=0)throw new AssertionError("Held input response");
        if(p.hold(260*MS,251*MS,60,SLOW,0,false)!=0)throw new AssertionError("Held first picture after outage");
        for(int i=1;i<=90;i++){
            long at=251*MS+i*SLOW;
            if(p.hold(at+9*MS,at,60,SLOW,0,false)!=0)throw new AssertionError("Held stable stream");
        }
        if(p.hold(1900*MS,1800*MS,18,SLOW,2,false)>=0)throw new AssertionError("Kept stale frame");
        if(p.hold(1901*MS,1801*MS,18,SLOW,0,false)!=0)throw new AssertionError("Lost final frame");

        p.hold(2009*MS,2000*MS,60,SLOW,0,false);
        if(p.hold(2069*MS,2060*MS,60,SLOW,2,false)!=0)throw new AssertionError("Delayed burst onset");
        long next=p.hold(2073*MS,2061*MS,60,SLOW,1,false);
        long last=p.hold(2077*MS,2062*MS,60,SLOW,0,false);
        if(next<0 || last<=10*MS || last>11*MS || last+4*MS<=next)
            throw new AssertionError("Failed to spread the burst within the receipt budget");
        for(int i=1;i<=11;i++){
            long at=2062*MS+i*SLOW;
            hold=p.hold(at+9*MS,at,60,SLOW,0,false);
        }
        if(hold>MS)throw new AssertionError("Kept buffering after arrivals settled");
        if(p.hold(2259*MS,2250*MS,60,SLOW,0,true)!=0)throw new AssertionError("Held control after a burst");
        if(p.hold(2400*MS,2391*MS,60,SLOW,0,false)!=0)throw new AssertionError("Buffered across a long pause");

        var scroll=new FramePacer();
        scroll.hold(8*MS,0,120,FAST,0,true);
        if(scroll.hold(14*MS,6*MS,120,FAST,2,true)!=FAST-6*MS)
            throw new AssertionError("Lost a usable interactive refresh");
        if(scroll.hold(15*MS,7*MS,120,FAST,2,true)!=FramePacer.BUSY ||
           scroll.hold(23*MS,14*MS,120,FAST,3,true)!=FramePacer.BUSY ||
           scroll.hold(24*MS,16*MS,120,FAST,0,true)!=0)
            throw new AssertionError("Queued behind a scroll burst");

        var burst=new FramePacer();
        burst.hold(8*MS,0,120,FAST,0,true);
        if(burst.hold(11*MS,3*MS,120,FAST,2,true)!=FAST-3*MS ||
           burst.hold(12*MS,4*MS,120,FAST,0,true)!=FAST-4*MS)
            throw new AssertionError("Lost or reversed the next high-refresh slot");
        if(burst.hold(19*MS,6*MS,120,FAST,2,true)!=FramePacer.BUSY)
            throw new AssertionError("Delayed an aging scroll frame");

        var highBitrate=new FramePacer();
        highBitrate.hold(20*MS,6*MS,120,FAST,0,true);
        if(highBitrate.hold(27*MS,11*MS,120,FAST,2,true)!=FAST-7*MS ||
           highBitrate.hold(28*MS,12*MS,120,FAST,2,true)!=FramePacer.BUSY ||
           highBitrate.hold(36*MS,22*MS,120,FAST,3,true)!=2*FAST-16*MS)
            throw new AssertionError("Failed to use just the imminent high-rate refresh");

        var mobile=new FramePacer();
        mobile.hold(8*MS,0,60,FAST,0,false);
        if(mobile.hold(38*MS,30*MS,60,FAST,0,false)!=0)throw new AssertionError("Held a late picture");
        long cushion=mobile.hold(55*MS,47*MS,60,FAST,0,false);
        if(cushion<=0 || cushion>4*MS)throw new AssertionError("Missing or excessive 120 Hz recovery hold");
        if(mobile.hold(71*MS,63*MS,60,FAST,0,true)!=0)throw new AssertionError("Buffered interactive playback");
        // A small late arrival with no backlog must use the next refresh
        // immediately. Only a missed slot warrants a new cushion.
        if(mobile.hold(92*MS,84*MS,60,FAST,0,false)!=0)throw new AssertionError("Added steady latency");
        long early=mobile.hold(100*MS,92*MS,60,FAST,0,false);
        if(early<=0 || early>6*MS)throw new AssertionError("Unbounded fast display target");

        // Two 30 ms gaps miss refresh slots without reaching the larger
        // stall threshold. Make room for the next miss, then spend it.
        var shortGaps=new FramePacer();
        for(long at:new long[]{0,30*MS,60*MS})
            if(shortGaps.hold(at+8*MS,at,60,FAST,0,false)!=0)
                throw new AssertionError("Buffered a late picture");
        long atLast=60*MS+3*SLOW;
        for(int i=1;i<=3;i++){
            long at=60*MS+i*SLOW;
            hold=shortGaps.hold(at+8*MS,at,60,FAST,0,false);
        }
        long after=shortGaps.hold(atLast+61*MS,atLast+53*MS,60,FAST,0,false);
        if(hold>FAST/2 || after!=0 || 53*MS+after-hold>=50*MS)
            throw new AssertionError("Failed to smooth a short cluster within half a refresh");

        var mild=new FramePacer();
        for(long at:new long[]{0,36*MS,72*MS,72*MS+SLOW,72*MS+2*SLOW,72*MS+3*SLOW,72*MS+4*SLOW})
            hold=mild.hold(at+8*MS,at,60,FAST,0,false);
        if(hold<=0 || hold>FAST/2)throw new AssertionError("Wrong reserve after modest jitter");

        var isolated=new FramePacer();
        isolated.hold(8*MS,0,60,FAST,0,false);
        if(isolated.hold(78*MS,70*MS,60,FAST,0,false)!=0)
            throw new AssertionError("Held the first frame after a stall");
        for(int i=1;i<=8;i++){
            long at=70*MS+i*SLOW;
            hold=isolated.hold(at+8*MS,at,60,FAST,0,false);
            if(hold>FAST/2)throw new AssertionError("Too much reserve after one stall");
        }
        long second=70*MS+8*SLOW+53*MS;
        if(isolated.hold(second+8*MS,second,60,FAST,0,false)!=0 || 53*MS-hold>=50*MS)
            throw new AssertionError("Missed the second stall after a brief steady stretch");

        var clusters=new FramePacer();
        clusters.hold(8*MS,0,60,FAST,0,false);
        clusters.hold(68*MS,60*MS,60,FAST,0,false);
        if(clusters.hold(128*MS,120*MS,60,FAST,0,false)!=0)
            throw new AssertionError("Delayed a late arrival");
        for(int i=1;i<=4;i++){
            long at=120*MS+i*SLOW;
            hold=clusters.hold(at+8*MS,at,60,FAST,0,false);
        }
        if(hold<6*MS || hold>8*MS)throw new AssertionError("Missing or excessive reserve after repeated stalls");
        if(clusters.hold(245*MS,237*MS,60,FAST,0,false)!=0)
            throw new AssertionError("Did not spend the reserve on a short stall");
        if(clusters.hold(262*MS,254*MS,60,FAST,0,true)!=0 ||
           clusters.hold(279*MS,271*MS,60,FAST,0,false)!=0)
            throw new AssertionError("Carried a playback reserve across input");

        // Jitter persists after two short stalls. A third gap comes after
        // the usual 220 ms reserve has expired.
        var uneven=new FramePacer();
        uneven.hold(8*MS,0,60,FAST,0,false);
        uneven.hold(68*MS,60*MS,60,FAST,0,false);
        uneven.hold(128*MS,120*MS,60,FAST,0,false);
        long arrivalTime=120*MS;
        for(int i=1;i<=16;i++){
            arrivalTime+=i%2==1?20*MS:13*MS;
            hold=uneven.hold(arrivalTime+8*MS,arrivalTime,60,FAST,0,false);
            if(hold<0 || hold>8*MS)throw new AssertionError("Exceeded the 16 ms receipt budget");
        }
        if(hold<=3*MS || hold>FAST/2 || uneven.hold(arrivalTime+61*MS,arrivalTime+53*MS,60,FAST,0,false)!=0)
            throw new AssertionError("Failed to smooth the third gap within half a refresh");

        var bursts=new FramePacer();
        bursts.hold(8*MS,0,60,FAST,0,false);
        for(long at:new long[]{60*MS,120*MS}){
            if(bursts.hold(at+8*MS,at,60,FAST,3,false)!=0)throw new AssertionError("Delayed late picture");
            bursts.hold(at+11*MS,at+MS,60,FAST,2,false);
            next=bursts.hold(at+14*MS,at+2*MS,60,FAST,1,false);
            last=bursts.hold(at+17*MS,at+3*MS,60,FAST,0,false);
        }
        if(next<0 || last<0 || last+3*MS<=next || last+14*MS>23*MS)
            throw new AssertionError("Late or reversed burst targets");
        var tight=new FramePacer();
        tight.hold(8*MS,0,60,FAST,0,false);
        long prev=0;
        for(int i=0;i<4;i++){
            long arrival=90*MS+i*MS,now=98*MS+3*i*MS;
            long delay=tight.hold(now,arrival,60,FAST,3-i,false);
            long target=now+delay;
            if(delay<0 || target-prev<FAST/2 || target-arrival>23*MS)
                throw new AssertionError("Compressed a short burst onto the same display target");
            prev=target;
        }
        var flush=new FramePacer();
        flush.hold(8*MS,0,60,FAST,0,false);
        prev=0;
        for(int i=0;i<5;i++){
            long arrival=110*MS+i*MS,now=118*MS+3*i*MS;
            long delay=flush.hold(now,arrival,60,FAST,4-i,false);
            long target=now+delay;
            if(delay<0 || (i==0 && delay!=0) || target-prev<FAST/2 || target-arrival>23*MS+FAST/3)
                throw new AssertionError("Lost a catch-up target or exceeded its budget");
            prev=target;
        }
        if(flush.hold(150*MS,142*MS,60,FAST,0,true)!=0)
            throw new AssertionError("Held input after a flush");
        // The first decode completed with only one successor visible.
        // The remaining pictures arrived before the second decode finished.
        var growing=new FramePacer();
        growing.hold(8*MS,0,60,FAST,0,false);
        prev=0;
        for(int i=0;i<5;i++){
            long arrival=110*MS+i*MS,now=118*MS+2*i*MS;
            long delay=growing.hold(now,arrival,60,FAST,i==0?1:4-i,false);
            long target=now+delay;
            if(delay<0 || (i==0 && delay!=0) || target-prev<FAST/2 || target-arrival>23*MS)
                throw new AssertionError("Lost a growing burst or extended its deadline");
            prev=target;
        }
        for(int i=1;i<=11;i++){
            long at=123*MS+i*SLOW;
            hold=bursts.hold(at+8*MS,at,60,FAST,0,false);
            if(hold<0 || hold+8*MS>16*MS)throw new AssertionError("Carried burst latency into steady motion");
        }
        if(hold!=0)throw new AssertionError("Kept recovery latency on a clear route");
    }
}
