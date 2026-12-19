package org.lanshare.viewer;

import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Locale;

/** One attempt. Only local stage names, exception types and numeric measurements
 * belong here. Never record peer data, exception messages or video content. */
final class Diagnostics {
    private final long started=System.nanoTime();
    private final ArrayDeque<String> events=new ArrayDeque<>(), samples=new ArrayDeque<>();
    private long ended,lastReceive,lastSubmit,receiveGap,submitGap,worstReceive,worstSubmit;
    private int received,submitted,skipped;
    private long scheduledHold, maxHold;
    private int paced;
    private final int[] renderMs=new int[501];
    private int renders,renderStalls,renderLongStalls,at60,at120;
    private long firstRender,lastRender,lastPts,renderGap,refresh;
    private int udpPictures,repairRounds,recovered,receiptRepeats,gaps50,gaps100;
    private int wholeRequests,copyRequests,copyWins;
    private int aheadRequests,aheadReady;
    private int selective,refreshRequests,restarts,abandoned,reused,handoffWins;
    private long datagramBytes,parityBytes,datagrams,stamped;
    private final ArrayList<DirectVideo.Timing> slow=new ArrayList<>(6);
    private final ArrayDeque<DirectVideo.Timing> recoveries=new ArrayDeque<>(4);
    private final ArrayDeque<Backup> backups=new ArrayDeque<>();
    private final byte[] peakTiming=new byte[12];
    private int peakFrame;
    private String worstHost="";
    private boolean hasTimings;

    private double seconds(long time){return (time-started)*1e-9;}

    // One sample per request. The TLS worker publishes first-reply times,
    // the picture reader records the winner, and Copy logs can run mid-race.
    static final class Backup {
        final int id;
        final long started=System.nanoTime(),wait;
        volatile long write=-1,tag=-1,data=-1,udp=-1;
        volatile boolean empty;
        volatile int used,handoff;
        Backup(int id,long readStart){this.id=id;wait=started-readStart;}
        long elapsed(){return System.nanoTime()-started;}
    }

    synchronized Backup backup(int id,long readStart){
        if(backups.size()==128)backups.removeFirst();
        Backup b=new Backup(id,readStart);
        backups.addLast(b);
        return b;
    }

    synchronized void event(String stage){
        if(ended!=0)return;
        if(events.size()==24)events.removeFirst();
        events.addLast(String.format(Locale.US,"+%.3fs  %s\n",seconds(System.nanoTime()),stage));
    }

    synchronized void received(long now,byte[] timing,DirectVideo udp,boolean direct){
        if(ended!=0)return;
        if(udp!=null){
            repairRounds=udp.repairs;
            receiptRepeats=udp.receiptRepeats;
            wholeRequests=udp.wholeRequests;
            copyRequests=udp.copyRequests;
            copyWins=udp.copyWins;
            aheadRequests=udp.aheadRequests;
            aheadReady=udp.aheadReady;
            selective=udp.selective;
            refreshRequests=udp.refreshRequests;
            restarts=udp.restarts;
            abandoned=udp.abandoned;
            reused=udp.reused;
            handoffWins=udp.handoffWins;
            recovered=udp.recovered;
            datagramBytes=udp.datagramBytes;
            parityBytes=udp.parityBytes;
            datagrams=udp.datagrams;
            stamped=udp.stamped;
        }
        if(direct){
            udpPictures++;
            DirectVideo.Timing t=udp.timing;
            if(received!=0){
                t.gap=now-lastReceive;
                t.outside=t.started-lastReceive;
                if(t.gap>=50_000_000L)gaps50++;
                if(t.gap>=100_000_000L)gaps100++;
                int i=0;
                while(i<slow.size() && slow.get(i).gap>=t.gap)i++;
                if(i<6){
                    if(slow.size()==6)slow.remove(5);
                    slow.add(i,t);
                }
            }
            if(t.requests>0 || t.recovered>0){
                if(recoveries.size()==4)recoveries.removeFirst();
                recoveries.addLast(t);
            }
        }
        if(timing!=null)hasTimings=true;
        if(received++==0)event("First picture received");
        else if(now-lastReceive>receiveGap){
            receiveGap=now-lastReceive;
            peakFrame=timing==null?0:received+abandoned;
            if(timing!=null)System.arraycopy(timing,0,peakTiming,0,12);
        }
        lastReceive=now;
    }

    private double ms(int i){
        return (((peakTiming[i]&255)<<8)|(peakTiming[i+1]&255))*.1;
    }

    private String host(){
        if(peakFrame==0)return "";
        int rate=peakTiming[9]&255;
        double mbps=rate<128?rate:(rate&127)*0.25;
        return String.format(Locale.US,"  #%d %.1f %.1f %.1f %.1f %d %.2f %d %d",peakFrame,
                ms(4),ms(0),ms(2),ms(6),peakTiming[8]&255,mbps,peakTiming[10]&255,peakTiming[11]&255);
    }

    synchronized void completed(long now,boolean draw,long hold){
        if(ended!=0)return;
        if(!draw){skipped++;return;}
        if(hold>0){
            paced++;
            scheduledHold+=hold;
            maxHold=Math.max(maxHold,hold);
        }
        if(submitted++==0)event("First picture submitted");
        else submitGap=Math.max(submitGap,now-lastSubmit);
        lastSubmit=now;
    }

    synchronized void rendered(long ptsUs,long ns,long refreshPeriod){
        if(ended!=0 || ptsUs==Long.MAX_VALUE || ns<ptsUs*1000 ||
                (renders>0 && (ptsUs<=lastPts || ns<lastRender)))return;
        if(renders==0)firstRender=ns;
        else{
            long gap=ns-lastRender;
            if(gap>=50_000_000L)renderStalls++;
            if(gap>=100_000_000L)renderLongStalls++;
            renderGap=Math.max(renderGap,gap);
        }
        renders++;
        lastPts=ptsUs;
        lastRender=ns;
        refresh=refreshPeriod;
        if(Math.abs(refresh-16_666_667L)<500_000L)at60++;
        else if(Math.abs(refresh-8_333_333L)<100_000L)at120++;
        renderMs[(int)Math.min(500,(ns-ptsUs*1000+500_000L)/1_000_000L)]++;
    }

    private String renderPercentile(int percent){
        int count=0;
        for(int ms=0;ms<500;ms++){
            count+=renderMs[ms];
            if(count*100>=renders*percent)return Integer.toString(ms);
        }
        return "500+";
    }

    // Reuse the overlay's sorted timing window, keeping one line per interval.
    synchronized void sample(long now,double fps,double mbps,double p50,double p95,double p99,int late){
        if(ended!=0)return;
        if(samples.size()==30)samples.removeFirst();
        String host=host();
        samples.addLast(String.format(Locale.US,"%.1f  %.1f  %.2f  %.2f  %.2f  %.2f  %.1f  %.1f  %d%s\n",
                seconds(now),fps,mbps,p50,p95,p99,receiveGap*1e-6,submitGap*1e-6,late,host));
        if(receiveGap>worstReceive)worstHost=host;
        worstReceive=Math.max(worstReceive,receiveGap);
        worstSubmit=Math.max(worstSubmit,submitGap);
        receiveGap=submitGap=0;
        peakFrame=0;
    }

    synchronized void failure(Throwable error){
        StringBuilder line=new StringBuilder("Error");
        for(int i=0;error!=null && i<4;i++,error=error.getCause())
            line.append(i==0?" ":" / ").append(error.getClass().getSimpleName());
        event(line.toString());
    }

    synchronized void finish(String status){
        if(ended!=0)return;
        event(status);
        ended=System.nanoTime();
    }

    private static void appendTrace(StringBuilder out, DirectVideo.Timing t){
        out.append(String.format(Locale.US,"#%d %.1f %.1f %.1f %.1f %.2f %.1f %.1f %.1f %d %d %d %d %s %s %s\n",
            t.frame,t.gap*1e-6,t.outside*1e-6,t.first*1e-6,t.wait*1e-6,t.process*1e-6,t.assembly*1e-6,
            t.fragmentGap*1e-6,t.queued*1e-6,t.parts,t.ahead,t.recovered,t.requests,
            kernelMs(t.kernelGap),kernelMs(t.kernelAtWait),kernelMs(t.kernelAge)));
    }

    private static String kernelMs(long nanos){
        return nanos<0?"-":String.format(Locale.US,"%.2f",nanos*1e-6);
    }

    private void appendBackups(StringBuilder out){
        if(backups.isEmpty())return;
        int empty=0,late=0,used=0,handoff=0;
        var times=new ArrayList<Long>();
        var slowest=new ArrayList<Backup>();
        for(Backup b:backups){
            if(b.empty)empty++;
            if(b.data>=0){
                times.add(b.data);
                if(b.udp>=0 && b.udp<b.data)late++;
            }
            used+=b.used;
            handoff+=b.handoff;
            int i=0;
            while(i<slowest.size() && slowest.get(i).tag>=b.tag)i++;
            if(i<4){
                slowest.add(i,b);
                if(slowest.size()>4)slowest.remove(4);
            }
        }
        times.sort(null);
        int n=times.size();
        out.append(String.format(Locale.US,
            "Last %d backup requests. Empty %d, data %d, first data after UDP %d, pictures used before / during handoff %d / %d\n",
            backups.size(),empty,n,late,used,handoff));
        if(n>0)out.append(String.format(Locale.US,"Request to first complete backup p50 / p95 ms %.1f / %.1f\n",
            times.get((n-1)/2)*1e-6,times.get((95*n-1)/100)*1e-6));
        out.append("Slowest backup headers (ms from request, wait before request)\n")
            .append("#frame wait write tag data udp empty used handoff\n");
        for(Backup b:slowest)out.append(String.format(Locale.US,"#%d %.1f %s %s %s %s %d %d %d\n",
            b.id,b.wait*1e-6,kernelMs(b.write),kernelMs(b.tag),kernelMs(b.data),kernelMs(b.udp),
            b.empty?1:0,b.used,b.handoff));
    }

    synchronized String report(){
        long now=ended==0?System.nanoTime():ended;
        StringBuilder out=new StringBuilder();
        out.append(String.format(Locale.US,"%s at %.2fs\n",ended==0?"Active":"Ended",seconds(now)));
        for(String line:events)out.append(line);
        if(received>0){
            out.append(String.format(Locale.US,
                    "Received %d, submitted %d, skipped %d\nMax gaps ms (receive / submit) %.1f / %.1f\n",
                    received,submitted,skipped,Math.max(worstReceive,receiveGap)*1e-6,Math.max(worstSubmit,submitGap)*1e-6));
            out.append(String.format(Locale.US,"Last receive %.1f ms ago",(now-lastReceive)*1e-6));
            if(submitted>0)out.append(String.format(Locale.US,", last submit %.1f ms ago",(now-lastSubmit)*1e-6));
            out.append('\n');
        }
        if(paced>0)out.append(String.format(Locale.US,
            "Paced %d, requested hold ms (mean across submissions / max) %.2f / %.2f\n",
            paced,scheduledHold*1e-6/submitted,maxHold*1e-6));
        if(renders>0)out.append(String.format(Locale.US,
            "MediaCodec Surface callbacks %d, %.2f fps, last display %.1f Hz, gaps >=50 / >=100 ms %d / %d, max %.1f ms\n"+
            "Receipt to Surface render p50 / p95 ms %s / %s (callbacks may be delayed or missing)\n",
            renders,lastRender>firstRender?(renders-1)*1e9/(lastRender-firstRender):0,
            1e9/refresh,renderStalls,renderLongStalls,renderGap*1e-6,renderPercentile(50),renderPercentile(95)));
        if(renders>0)out.append("Callbacks by reported display rate (60 / 120 / other Hz) ")
            .append(at60).append(" / ").append(at120).append(" / ").append(renders-at60-at120).append('\n');
        if(hasTimings){
            out.append("Host at longest receive gap in each interval (ms)\n");
            out.append("#frame sendGap capture encode prevWrite capFPS targetMbps prevPending prevAck\n");
            String worst=receiveGap>worstReceive?host():worstHost;
            if(!worst.isEmpty())out.append("Session peak").append(worst).append('\n');
        }
        if(udpPictures>0){
            out.append("UDP pictures ").append(udpPictures).append(", relay pictures ")
                .append(received-udpPictures-reused).append(", buffered pictures reused ").append(reused)
                .append(", repeated arrival ACKs ").append(receiptRepeats)
                .append(", repair rounds ").append(repairRounds)
                .append(", FEC recovered fragments ").append(recovered).append('\n');
            out.append("Whole picture requests ").append(wholeRequests).append(", relay batches requested ")
                .append(copyRequests).append(", backup pictures used ").append(copyWins).append('\n');
            if(handoffWins>0)out.append("UDP pictures delivered during handoff ").append(handoffWins).append('\n');
            appendBackups(out);
            out.append("Selective ACKs ").append(selective).append(", refresh requests ").append(refreshRequests)
                .append(", IDR jumps ").append(restarts).append(", missing or bypassed pictures ").append(abandoned).append('\n');
            out.append("Parallel repairs requested / ready before decode turn ")
                .append(aheadRequests).append(" / ").append(aheadReady).append('\n');
            out.append("UDP bytes ").append(datagramBytes).append(" including parity ").append(parityBytes)
                .append(", receive gaps >=50 / >=100 ms ").append(gaps50).append(" / ").append(gaps100).append('\n');
            out.append("Kernel timestamps ").append(stamped).append('/').append(datagrams)
                .append(" datagrams, - = unavailable, age approximate\n");
            out.append("Longest UDP receive gaps (ms, first relative to read start)\n")
                .append("#frame gap outsideRead first maxWait maxProcess assembly maxFragGap readyWait parts ahead fec requests maxKernelGap kernelAtWait maxAge\n");
            for(var t:slow)appendTrace(out,t);
            if(!recoveries.isEmpty()){
                out.append("Recent recoveries or requests\n");
                for(var t:recoveries)appendTrace(out,t);
            }
        }
        if(!samples.isEmpty()){
            out.append("Recent intervals. FPS counts submissions. Viewer ms from full picture receipt to display queue.\n");
            out.append("end_s  fps  Mb/s  p50  p95  p99  maxRxGap_ms  maxSubmitGap_ms  skipped");
            out.append(hasTimings?"  host\n":"\n");
            for(String line:samples)out.append(line);
        }
        return out.toString();
    }
}
