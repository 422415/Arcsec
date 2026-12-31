package org.arcsec.viewer;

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
    private final int[] skipReasons=new int[6];
    private long scheduledHold, maxHold;
    private int paced;
    private final int[] renderMs=new int[501];
    private int renders,renderStalls,renderLongStalls,at60,at120;
    private long firstRender,lastRender,lastPts,renderGap,refresh;
    private record Pause(long arrived,long duration) {}
    private final ArrayDeque<Pause> pauses=new ArrayDeque<>();
    private boolean hasActivity;
    private int idleIntervals,motionStalls,motionLongStalls;
    private long idleTime,motionGap;
    private boolean hasSource;
    private int wheels,arrivals,taken,emptyPolls,repeats,checks,changed,latePolls,sourcePictures,lastRenders;
    private double longestSend;
    private long swipeArrivals,swipeTaken,swipeChecks,swipeChanged,swipePictures;
    private double swipeMs;
    private long swipeBytes, movingPictures;
    private double movingMs, targetMegabits;
    private double active30Ms,active60Ms,active120Ms;
    private int wheelGaps,tailGaps,repeatGaps;
    private boolean scrolling;
    private int quietWheelMs,longestQuietWheelMs,quietWheelRuns,quietWheelEvents,quietSurfaces;
    private final int[] wheelTargets=new int[4];
    private long lastQuietWheel;
    private int freshWheelFrames,wholeSteps,quietResumes;
    volatile boolean scrollStalled;
    private int udpPictures,repairRounds,recovered,receiptRepeats,gaps50,gaps100;
    private int wholeRequests,copyRequests,copyWins,copyDeferrals;
    private int aheadRequests,aheadReady;
    private int selective,refreshRequests,restarts,abandoned,reused,handoffWins;
    private long datagramBytes,parityBytes,datagrams,stamped;
    private final ArrayList<DirectVideo.Timing> slow=new ArrayList<>(6);
    private final ArrayDeque<DirectVideo.Timing> recoveries=new ArrayDeque<>(4);
    private final ArrayDeque<Backup> backups=new ArrayDeque<>();
    private final ArrayDeque<Handoff> handoffs=new ArrayDeque<>();
    private static final class Handoff {
        int next,key;
        long previous,traffic,keyPts,firstRender=-1,keyRender=-1;
        boolean ended;
    }

    synchronized void handoffStarted(int next,long previous){
        var h=new Handoff();
        h.next=next;
        h.previous=previous;
        if(handoffs.size()==6)handoffs.removeFirst();
        handoffs.addLast(h);
    }

    synchronized void handoffTraffic(long now){
        handoffs.getLast().traffic=now;
    }

    private final byte[] peakTiming=new byte[12];
    private int peakFrame;
    private String worstHost="";
    private boolean hasTimings;

    // Compare elapsed times only. The two clocks have unrelated epochs.
    private int relaySamples,udpSamples,firstTick,lastTick,timelyRun;
    private int idlePicture;
    private long relayPulse,udpPulse,udpRtt=-1,minTransit,lastTimely;
    private long priorRelayPulse,priorUdpPulse,priorUdpRtt=-1;
    private long quietFrom,quietTo,udpQuietFrom,udpQuietTo;
    private boolean wasRelay;
    private static final int RECENT=16, WORST=6;
    private final ArrayList<Gap> pathGaps=new ArrayList<>(RECENT+WORST+1);
    private int gapsWithPulse,gapsWithoutPulse,gapsUnknown,sharedGaps;
    private static final class Gap {
        int id,keyBytes,skips;
        boolean relay,direct;
        byte[] host;
        long arrived,gap,age,after=-1,rtt,render=-1,idle;
    }

    void relayPulse(int tick,long now){relayPulse(tick,now,0);}

    synchronized void relayPulse(int tick,long now,int idleAfter){
        if(relaySamples++==0){firstTick=tick;minTransit=now;}
        long transit=now-(tick-firstTick)*1_000_000L;
        int spacing=tick-lastTick;
        boolean paced=relaySamples>1 && spacing>=20 && spacing<=80 &&
                now-relayPulse>=20_000_000L && now-relayPulse<=80_000_000L;
        // Let a sustained path change move the transit floor by up to
        // 2 ms per second of paced probes. Silence and flushed trains earn nothing.
        minTransit=Math.min(transit,minTransit+(paced?spacing*2_000L:0));
        idlePicture=transit-minTransit<=40_000_000L?idleAfter:0;
        // Require a probe actually delayed in flight. A host that simply
        // skipped probes while writing a copy provides no such evidence.
        if(relaySamples>1 && now-relayPulse>=100_000_000L && transit-minTransit>=75_000_000L){
            quietFrom=relayPulse;
            quietTo=now;
        }
        // A delayed train flushed together cannot establish a live alternative.
        if(paced && transit-minTransit<=25_000_000L){
            lastTimely=now;
            timelyRun++;
        }else{
            lastTimely=0;
            timelyRun=0;
        }
        lastTick=tick;
        priorRelayPulse=relayPulse;
        relayPulse=now;
        for(Gap g:pathGaps)if(!g.relay && g.after<0 && now>=g.arrived)g.after=now-g.arrived;
    }

    synchronized int idleThrough(long now){
        return now>=relayPulse && now-relayPulse<=80_000_000L?idlePicture:0;
    }

    synchronized void udpPulse(long now,long roundTrip){
        udpSamples++;
        priorUdpPulse=udpPulse;
        priorUdpRtt=udpRtt;
        udpPulse=now;
        udpRtt=roundTrip;
        for(Gap g:pathGaps)if(g.relay && g.after<0 && now>=g.arrived)g.after=now-g.arrived;
    }

    synchronized boolean liveRelay(long since,long now){
        return timelyRun>0 && lastTimely>since && lastTimely<=now && now-lastTimely<=65_000_000L;
    }

    synchronized boolean freshUdpEcho(long since,long now){
        return udpRtt>=0 && udpRtt<=80_000_000L && udpPulse-udpRtt>=since &&
                udpPulse<=now && now-udpPulse<=65_000_000L;
    }

    synchronized boolean recoveredRelay(long since,long now){
        return timelyRun>=3 && liveRelay(since,now);
    }

    synchronized boolean relayLagging(long since,long now,boolean confirmedHole){
        // A confirmed hole can be due before the next 50 ms probe. Accept
        // a timely pulse just before the gap, still subject to the 65 ms cap.
        return relaySamples>=3 && !liveRelay(confirmedHole?Long.MIN_VALUE:since,now);
    }

    synchronized boolean relayQuiet(long since,long now){
        // Two missing 50 ms pulses. An unmeasured or long-idle stream
        // cannot identify a pause shared with the active video route.
        return relaySamples>=3 && relayPulse>=since-300_000_000L && now-relayPulse>=100_000_000L;
    }

    synchronized boolean relayFellSilent(long since,long now){
        // Only use a previously active probe stream close to this video gap.
        // A missing probe by itself cannot distinguish a busy host from loss.
        return relaySamples>=3 && relayPulse>=since-100_000_000L && now-relayPulse>=160_000_000L;
    }

    synchronized boolean sharedPause(long now,DirectVideo.Timing t){
        if(wasRelay || lastReceive==0){
            udpQuietTo=0;
            return false;
        }
        // UDP can resume a few frames before the delayed TLS pulse. Save
        // the kernel interval briefly and flag the next receipt once, without
        // waiting for a probe or inferring a shared outage from silence alone.
        if(t.kernelGap-idleAt(now)>=100_000_000L){
            udpQuietFrom=Math.max(lastReceive,t.kernelGapEnd-t.kernelGap);
            udpQuietTo=t.kernelGapEnd;
        }else if(now-udpQuietTo>65_000_000L)return false;
        if(udpQuietTo==0 || quietTo==0 || quietTo>now || now-quietTo>65_000_000L ||
                Math.min(udpQuietTo,quietTo)-Math.max(quietFrom,udpQuietFrom)<90_000_000L)return false;
        udpQuietTo=0;
        sharedGaps++;
        return true;
    }

    synchronized void pathTiming(long now,int id,boolean direct,boolean relay,byte[] timing,int keyBytes,boolean delivery){
        var h=handoffs.peekLast();
        if(h!=null && !h.ended){
            // The host marks only independent pictures with codec configuration.
            if(h.traffic!=0 && h.key==0 && keyBytes>0){
                h.key=id;
                h.keyPts=now/1000;
            }
            if(!relay)h.ended=true;
        }
        long gap=lastReceive==0?0:now-lastReceive;
        long pulse=wasRelay?udpPulse:relayPulse;
        // The other reader can report a probe between receipt and this lock.
        long after=-1;
        if(pulse>now){
            after=pulse-now;
            pulse=wasRelay?priorUdpPulse:priorRelayPulse;
            if(pulse>now)pulse=0;
        }
        if(gap>=100_000_000L){
            if(pulse==0)gapsUnknown++;
            else if(pulse>lastReceive)gapsWithPulse++;
            else gapsWithoutPulse++;
        }
        long idle=idleAt(now);
        if(gap-idle>=50_000_000L || relay!=wasRelay || ms(timing,4)-idle*1e-6>=50 || ms(timing,12)>=50 ||
                ms(timing,14)>=10 || ms(timing,16)>0 || ms(timing,18)>=10){
            var g=new Gap();
            g.idle=idle;
            g.id=id;g.arrived=now;g.gap=gap;g.host=java.util.Arrays.copyOf(timing,delivery?28:20);g.keyBytes=keyBytes;
            g.direct=direct;g.relay=wasRelay;g.age=pulse==0?-1:now-pulse;
            g.after=after;
            g.rtt=wasRelay && pulse!=0?(after<0?udpRtt:priorUdpRtt):-1;
            pathGaps.add(g);
            // Keep one object per stall so late probes, renders and skips
            // still update the worst early pictures when the tail moves on.
            if(pathGaps.size()>RECENT+WORST){
                int smallest=0;
                for(int i=1;i<=WORST;i++)
                    if(pathGaps.get(i).gap-pathGaps.get(i).idle<pathGaps.get(smallest).gap-pathGaps.get(smallest).idle)smallest=i;
                pathGaps.remove(smallest);
            }
        }
        wasRelay=relay;
    }

    private void appendPaths(StringBuilder out){
        if(relaySamples+udpSamples==0 && pathGaps.isEmpty())return;
        out.append("Inactive probes TLS / UDP ").append(relaySamples).append(" / ").append(udpSamples)
            .append(", receive gaps >=100 ms with / without alternate arrival / unknown ")
            .append(gapsWithPulse).append(" / ").append(gapsWithoutPulse).append(" / ").append(gapsUnknown)
            .append(", overlapping UDP and delayed TLS gaps ").append(sharedGaps).append('\n');
        if(pathGaps.isEmpty())return;
        out.append("Worst 6 earlier and last 16 stalls or route changes (ms, skips in next 12 pictures)\n")
           .append("Room includes ACK-ended waits and wake delay. Staging overlaps room. Writer gate can overlap queue, switch or previous write.\n")
           .append("#frame sec video gap render probe age after udpRTT send room copy switch queued prevWrite keyBytes skips capture encode fps Mbps pending prevAck ackWait wake stage gate lastWake idleMs\n");
        for(Gap g:pathGaps){
            out.append(String.format(Locale.US,
                "#%d %.3f %s %.1f %s %s %s %s %s %.1f %.1f %.1f %.1f %.1f %.1f %d %d %.1f %.1f %d %.2f %d %d",
                g.id,seconds(g.arrived),g.direct?"UDP":"TLS",g.gap*1e-6,kernelMs(g.render),
                g.relay?"UDP":"TLS",kernelMs(g.age),kernelMs(g.after),kernelMs(g.rtt),
                ms(g.host,4),ms(g.host,12),ms(g.host,14),ms(g.host,16),ms(g.host,18),ms(g.host,6),g.keyBytes,g.skips,
                ms(g.host,0),ms(g.host,2),g.host[8]&255,mbps(g.host),g.host[10]&31,g.host[11]&255));
            if(g.host.length==28)out.append(String.format(Locale.US," %.1f %.1f %.1f %.1f %s",
                ms(g.host,20),ms(g.host,22),ms(g.host,24),ms(g.host,26),ROOM_EXIT[(g.host[10]&255)>>>5]));
            else out.append(" - - - - -");
            out.append(' ').append(Math.round(g.idle*1e-6)).append('\n');
        }
    }

    private static final String[] ROOM_EXIT={"-","ack","repair","buffered","refresh","route","probe","stall-probe"};

    private double seconds(long time){return (time-started)*1e-9;}

    // One sample per request. The TLS worker publishes first-reply times,
    // the picture reader records the winner, and Copy logs can run mid-race.
    static final class Backup {
        final int id;
        final long started=System.nanoTime(),wait,base,backoff,due,pulseAge;
        volatile long write=-1,tag=-1,data=-1,udp=-1;
        volatile boolean empty;
        final boolean trial;
        volatile int used,handoff;
        Backup(int id,long readStart,long base,long backoff,long due,long pulse,boolean trial){
            this.trial=trial;
            this.id=id;wait=started-readStart;
            this.base=base;this.backoff=backoff;this.due=due;pulseAge=pulse==0?-1:started-pulse;
        }
        long elapsed(){return System.nanoTime()-started;}
    }

    synchronized Backup backup(int id,long readStart,long base,long backoff,long due,boolean trial){
        if(backups.size()==128)backups.removeFirst();
        Backup b=new Backup(id,readStart,base,backoff,due,relayPulse,trial);
        backups.addLast(b);
        return b;
    }

    // Keep the failure breakdown even when retries displace startup events.
    private final java.util.Map<String,Integer> directFailures=new java.util.LinkedHashMap<>();
    synchronized void directFailure(String reason){
        directFailures.merge(reason,1,Integer::sum);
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
            copyDeferrals=udp.copyDeferrals;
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

    private static double ms(byte[] timing,int i){
        return (((timing[i]&255)<<8)|(timing[i+1]&255))*.1;
    }
    private double ms(int i){return ms(peakTiming,i);}

    private static double mbps(byte[] timing){
        int rate=timing[9]&255;
        return rate<128?rate:(rate&127)*0.25;
    }
    private String host(){
        if(peakFrame==0)return "";
        return String.format(Locale.US,"  #%d %.1f %.1f %.1f %.1f %d %.2f %d %d",peakFrame,
                ms(4),ms(0),ms(2),ms(6),peakTiming[8]&255,mbps(peakTiming),peakTiming[10]&31,peakTiming[11]&255);
    }

    synchronized void completed(long now,boolean draw,long hold,int id){
        if(ended!=0)return;
        if(!draw){
            skipped++;
            skipReasons[(int)-hold]++;
            var h=handoffs.peekLast();
            if(h!=null && h.key==id)h.key=0;
            for(Gap g:pathGaps)if(id>=g.id && id<g.id+12)g.skips++;
            return;
        }
        if(hold>0){
            paced++;
            scheduledHold+=hold;
            maxHold=Math.max(maxHold,hold);
        }
        if(submitted++==0)event("First picture submitted");
        else submitGap=Math.max(submitGap,now-lastSubmit);
        lastSubmit=now;
    }

    synchronized int renderCount(){return renders;}

    // Windows reports WGC callbacks, capture attempts and the existing
    // pixel comparisons. Only the sampled pairs have a known pixel result.
    synchronized void source(long counts,byte[] timing,int bytes){
        if(ended!=0)return;
        hasSource|=counts!=0;
        int arrived=(int)(counts>>>48)&255, picked=(int)(counts>>>40)&255;
        int sampled=(int)(counts>>>16)&255, different=(int)(counts>>>8)&255;
        wheels+=(int)(counts>>>56)&127;
        arrivals+=arrived;
        taken+=picked;
        emptyPolls+=(int)(counts>>>32)&255;
        repeats+=(int)(counts>>>24)&255;
        checks+=sampled;
        changed+=different;
        latePolls+=(int)counts&255;
        sourcePictures++;
        double interval=ms(timing,4);
        longestSend=Math.max(longestSend,interval);
        // Exclude the transition out of idle before the first wheel event.
        if(scrolling && counts<0 && interval>0){
            swipeMs+=interval;
            swipeArrivals+=arrived;
            swipeTaken+=picked;
            swipeChecks+=sampled;
            swipeChanged+=different;
            swipePictures++;
            // Match the host's active source intervals. Exclude idle repeats
            // and sum the time-weighted target across bitrate changes.
            if(arrived>0 && interval<=65){
                movingMs+=interval;
                swipeBytes+=bytes;
                movingPictures++;
                targetMegabits+=mbps(timing)*interval/1000;
                switch(timing[8]&127){
                    case 30 -> active30Ms+=interval;
                    case 60 -> active60Ms+=interval;
                    case 120 -> active120Ms+=interval;
                }
            }
        }
        scrolling=counts<0;
    }

    synchronized void recoveryWheel(int delta){
        wholeSteps+=Math.abs(delta)/120;
    }

    // A shorter run of repeats can be ordinary scrolling at a lower source
    // rate. Only remove sustained, confirmed pauses, never a long gap alone.
    synchronized void activity(long arrived,int skippedMs,byte[] timing,long counts,int wheelTarget){
        hasActivity=true;
        // A sparse desktop can also mean an app isn't responding to wheel
        // input. Count only actual wheel events, never the 300 ms tail.
        int wheel=(int)(counts>>>56)&127, surfaces=(int)(counts>>>48)&255;
        // The 300 ms scroll tail can contain a completely stationary page.
        // Attribute long gaps using the host clock, before any network delay.
        if(scrolling && counts<0 && ms(timing,4)>=100){
            if(wheel>0)wheelGaps++;
            else tailGaps++;
            if(skippedMs>=75)repeatGaps++;
        }
        // A pointer update or a brief finger lift between swipes can produce
        // one fresh picture even while the page is still stuck. Require a
        // short run of fresh pictures, or a real break in wheel input.
        if(quietWheelMs>0){
            if(surfaces>0 && skippedMs<75)freshWheelFrames++;
            else freshWheelFrames=0;
            if(freshWheelFrames>=3 || arrived-lastQuietWheel>550_000_000L){
                if(scrollStalled && freshWheelFrames>=3)quietResumes++;
                quietWheelMs=freshWheelFrames=0;
                scrollStalled=false;
            }
        }
        if(skippedMs>=75 && (wheel>=2 || (scrollStalled && wheel>0)) && surfaces<=2 && lastReceive!=0){
            quietWheelMs+=quietWheelMs==0?skippedMs:(int)((arrived-lastQuietWheel)/1_000_000L);
            lastQuietWheel=arrived;
            quietWheelEvents+=wheel;
            quietSurfaces+=surfaces;
            wheelTargets[wheelTarget<4?wheelTarget:0]++;
            if(quietWheelMs>=320){
                if(!scrollStalled)quietWheelRuns++;
                scrollStalled=true;
                longestQuietWheelMs=Math.max(longestQuietWheelMs,quietWheelMs);
            }
            return; // Keep unresponsive scrolling in the motion measurements.
        }
        if(skippedMs<75 || lastReceive==0)return;
        int fps=timing[8]&127;
        double expected=Math.min(ms(timing,4),Math.min(180,skippedMs)+1000.0/Math.max(30,fps));
        if(pauses.size()==32)pauses.removeFirst();
        pauses.addLast(new Pause(arrived,Math.round(expected*1e6)));
    }

    private long idleAt(long now){
        var p=pauses.peekLast();
        return p!=null && p.arrived==now?p.duration:0;
    }

    synchronized String motionStats(){
        if(!hasActivity)return "";
        int intervals=renders-1-idleIntervals;
        long active=lastRender-firstRender-idleTime;
        return intervals>0 && active>0
                ?String.format(Locale.US,"Motion %.2f fps · %d idle intervals",intervals*1e9/active,idleIntervals)
                :"Waiting for motion";
    }

    synchronized void rendered(long ptsUs,long ns,long refreshPeriod){
        if(ended!=0 || ptsUs==Long.MAX_VALUE || ns<ptsUs*1000 ||
                (renders>0 && (ptsUs<=lastPts || ns<lastRender)))return;
        var h=handoffs.peekLast();
        if(h!=null && h.traffic!=0 && ptsUs>=h.traffic/1000){
            if(h.firstRender<0)h.firstRender=ns-h.traffic;
            if(h.key!=0 && h.keyPts==ptsUs)h.keyRender=ns-h.traffic;
        }else if(h!=null){
            // A callback from a previous handoff can follow the next interruption.
            for(Handoff item:handoffs)
                if(item.key!=0 && item.keyPts==ptsUs)item.keyRender=ns-item.traffic;
        }
        // Match receipt timestamps to Surface callbacks, including skipped
        // output and callbacks delivered after the next picture was received.
        long pause=0;
        while(!pauses.isEmpty() && pauses.peekFirst().arrived/1000<=ptsUs)
            pause+=pauses.removeFirst().duration;
        if(renders==0)firstRender=ns;
        else{
            long gap=ns-lastRender;
            if(gap>=50_000_000L)for(Gap g:pathGaps)if(g.arrived/1000==ptsUs)g.render=gap;
            if(gap>=50_000_000L)renderStalls++;
            if(gap>=100_000_000L)renderLongStalls++;
            renderGap=Math.max(renderGap,gap);
            if(pause>0){
                idleIntervals++;
                // A late heartbeat can still contain a real stall. Keep its
                // excess time when it crosses the 50 ms stall threshold.
                long excess=gap-pause;
                if(excess<50_000_000L)excess=0;
                idleTime+=gap-excess;
                gap=excess;
            }
            if(gap>=50_000_000L)motionStalls++;
            if(gap>=100_000_000L)motionLongStalls++;
            motionGap=Math.max(motionGap,gap);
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
        String source=hasSource?String.format(Locale.US," | %d %d %d %d %d %d/%d %d %.1f %d %d",
                wheels,arrivals,taken,emptyPolls,repeats,changed,checks,latePolls,longestSend,sourcePictures,renders-lastRenders):"";
        samples.addLast(String.format(Locale.US,"%.1f  %.1f  %.2f  %.2f  %.2f  %.2f  %.1f  %.1f  %d%s%s\n",
                seconds(now),fps,mbps,p50,p95,p99,receiveGap*1e-6,submitGap*1e-6,late,host,source));
        wheels=arrivals=taken=emptyPolls=repeats=checks=changed=latePolls=sourcePictures=0;
        longestSend=0;
        lastRenders=renders;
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
            .append("#frame wait write tag data udp empty used handoff base backoff due tlsAge trial\n");
        for(Backup b:slowest)out.append(String.format(Locale.US,"#%d %.1f %s %s %s %s %d %d %d %s %s %s %s %d\n",
            b.id,b.wait*1e-6,kernelMs(b.write),kernelMs(b.tag),kernelMs(b.data),kernelMs(b.udp),
            b.empty?1:0,b.used,b.handoff,kernelMs(b.base),kernelMs(b.backoff),kernelMs(b.due),kernelMs(b.pulseAge),b.trial?1:0));
    }

    synchronized String report(){
        long now=ended==0?System.nanoTime():ended;
        StringBuilder out=new StringBuilder();
        out.append(String.format(Locale.US,"%s at %.2fs\n",ended==0?"Active":"Ended",seconds(now)));
        for(String line:events)out.append(line);
        directFailures.forEach((reason,n)->out.append("Direct UDP failed (").append(n).append(") ").append(reason).append('\n'));
        if(received>0){
            out.append(String.format(Locale.US,
                    "Received %d, submitted %d, skipped %d\nMax gaps ms (receive / submit) %.1f / %.1f\n",
                    received,submitted,skipped,Math.max(worstReceive,receiveGap)*1e-6,Math.max(worstSubmit,submitGap)*1e-6));
            out.append(String.format(Locale.US,"Last receive %.1f ms ago",(now-lastReceive)*1e-6));
            if(submitted>0)out.append(String.format(Locale.US,", last submit %.1f ms ago",(now-lastSubmit)*1e-6));
            out.append('\n');
        }
        if(skipped>0)out.append(String.format(Locale.US,
                "Skipped by age / interactive or low rate / matched display / no slot / empty output %d / %d / %d / %d / %d\n",
                skipReasons[1],skipReasons[2],skipReasons[3],skipReasons[4],skipReasons[5]));
        if(paced>0)out.append(String.format(Locale.US,
            "Paced %d, requested hold ms (mean across submissions / max) %.2f / %.2f\n",
            paced,scheduledHold*1e-6/submitted,maxHold*1e-6));
        if(renders>0)out.append(String.format(Locale.US,
            "MediaCodec Surface callbacks %d, %.2f fps, last display %.1f Hz, gaps >=50 / >=100 ms %d / %d, max %.1f ms\n"+
            "Receipt to Surface render p50 / p95 ms %s / %s (callbacks may be delayed or missing)\n",
            renders,lastRender>firstRender?(renders-1)*1e9/(lastRender-firstRender):0,
            1e9/refresh,renderStalls,renderLongStalls,renderGap*1e-6,renderPercentile(50),renderPercentile(95)));
        if(hasActivity && renders>0)out.append(motionStats()).append(String.format(Locale.US,
            ", %.2f s excluded, motion gaps >=50 / >=100 ms %d / %d, max %.1f ms\n",
            idleTime*1e-9,motionStalls,motionLongStalls,motionGap*1e-6));
        if(swipeMs>0)out.append(String.format(Locale.US,
            "Scrolling incl. 300 ms tail (%.2f s) · Windows surfaces / captured / sent per second %.1f / %.1f / %.1f · pixel pairs changed %d/%d sampled\n",
            swipeMs/1000,swipeArrivals*1000.0/swipeMs,swipeTaken*1000.0/swipeMs,swipePictures*1000.0/swipeMs,swipeChanged,swipeChecks));
        if(movingPictures>0)out.append(String.format(Locale.US,
            "Active scroll video (%.2f s) · payload / target %.2f / %.2f Mb/s · %.1f kB per picture\n",
            movingMs/1000,swipeBytes*.008/movingMs,targetMegabits*1000/movingMs,swipeBytes*.001/movingPictures));
        if(active120Ms+active60Ms+active30Ms>0)out.append(String.format(Locale.US,
            "Active scroll seconds at 30 / 60 / 120 fps cap %.2f / %.2f / %.2f\n",
            active30Ms/1000,active60Ms/1000,active120Ms/1000));
        if(swipeMs>0)out.append(String.format(Locale.US,
            "Host scroll gaps >=100 ms with wheel input / tail only %d / %d · %d included >=75 ms of suppressed repeats\n",
            wheelGaps,tailGaps,repeatGaps));
        if(quietWheelEvents>0)out.append(String.format(Locale.US,
            "Wheel input with few desktop updates (including page edges) · %d events, %d Windows surfaces, sustained pauses %d, longest %d ms\n"+
            "Wheel target samples (foreground / other window / mouse captured / unknown) %d / %d / %d / %d\n",
            quietWheelEvents,quietSurfaces,quietWheelRuns,longestQuietWheelMs,
            wheelTargets[1],wheelTargets[2],wheelTargets[3],wheelTargets[0]));
        if(quietWheelRuns>0)out.append(String.format(Locale.US,
            "Scroll recovery · whole steps requested %d, pauses followed by fresh frames %d\n",wholeSteps,quietResumes));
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
                .append(copyRequests).append(", backup pictures used ").append(copyWins)
                .append(", backups deferred for stale TLS probes ").append(copyDeferrals).append('\n');
            if(handoffWins>0)out.append("UDP pictures delivered during handoff ").append(handoffWins).append('\n');
            appendBackups(out);
        }
        if(!handoffs.isEmpty()){
            out.append("Handoffs (ms, UDP silence then time from first valid UDP to Surface)\n")
                .append("#frame udpQuiet toRender keyFrame toKeyRender\n");
            for(Handoff h:handoffs)out.append('#').append(h.next).append(' ')
                .append(kernelMs(h.previous==0 || h.traffic==0?-1:h.traffic-h.previous)).append(' ')
                .append(kernelMs(h.firstRender)).append(' ').append(h.key==0?"-":h.key).append(' ')
                .append(kernelMs(h.keyRender)).append('\n');
        }
        appendPaths(out);
        if(udpPictures>0){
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
            if(hasTimings)out.append("  host");
            if(hasSource)out.append(" | wheel WGC taken empty repeats changed/sampled lateEncoder maxSend_ms received rendered");
            out.append('\n');
            for(String line:samples)out.append(line);
        }
        return out.toString();
    }
}
