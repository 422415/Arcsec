package org.arcsec.viewer;

import java.io.*;
import java.net.*;
import java.nio.ByteBuffer;
import javax.crypto.Cipher;
import javax.crypto.spec.*;

/** Exercise the relay reader with the next record deliberately withheld. */
public final class RelayRepairTest {
    private static void set(Object target,String name,Object value) throws Exception {
        var field=target.getClass().getDeclaredField(name);
        field.setAccessible(true);
        field.set(target,value);
    }

    private static void picture(DataOutputStream out,int id,boolean more) throws IOException {
        out.writeInt(id);
        out.writeInt(more?-13:13);
        out.writeInt(1);
        out.writeLong(0);
        out.writeByte(id);
        out.flush();
    }

    private static void expect(LanSession session,int id) throws IOException {
        byte[] record=session.takeCopy(id,true);
        if(record==null || (record[12]&255)!=(id&255))throw new AssertionError("Missing backup "+id);
    }

    private static void sendVideo(DatagramSocket host,DatagramSocket udp,int id,byte[] video) throws Exception {
        sendVideo(host,udp,id,video,-1);
    }

    private static void sendVideo(DatagramSocket host,DatagramSocket udp,int id,byte[] video,int omit) throws Exception {
        sendParts(host,udp,id,video,omit,0,Integer.MAX_VALUE);
    }

    private static void sendParts(DatagramSocket host,DatagramSocket udp,int id,byte[] video,int omit,int first,int end) throws Exception {
        sendParts(host,udp,id,video,omit,first,end,0x80000000);
    }

    private static void sendParts(DatagramSocket host,DatagramSocket udp,int id,byte[] video,int omit,int first,int end,int codec) throws Exception {
        int length=12+video.length;
        byte[] record=ByteBuffer.allocate(length).putInt(codec|video.length).putLong(0).put(video).array();
        for(int part=first;part<end && part*1172<length;part++){
            if(part==omit)continue;
            int n=Math.min(1172,length-part*1172);
            byte[] bytes=ByteBuffer.allocate(12+n+16).putInt(id).putInt(length).putInt(part).array();
            var cipher=Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.ENCRYPT_MODE,new SecretKeySpec(new byte[32],"AES"),new GCMParameterSpec(128,bytes,0,12));
            cipher.updateAAD(bytes,0,12);
            cipher.doFinal(record,part*1172,n,bytes,12);
            host.send(new DatagramPacket(bytes,bytes.length,udp.getLocalSocketAddress()));
        }
    }

    private static final byte[] HEVC_IDR=java.util.HexFormat.of().parseHex(
            "0000000140010c01ffff21600000030090000003000003007bac09"+
            "0000000142010121600000030090000003000003007ba003c0801107cb96b4a421192e30142020202080000003008000001e04"+
            "000000014401c1f7c0cc90000000012601af0a60fa");

    private static void staggeredLoss() throws Exception {
        var local=InetAddress.getLoopbackAddress();
        try(var session=new LanSession();var host=new DatagramSocket(0,local);var udp=new DatagramSocket(0,local)){
            udp.connect(host.getLocalSocketAddress());
            host.setSoTimeout(500);
            var ctor=DirectVideo.class.getDeclaredConstructor(DatagramSocket.class,byte[].class,int.class);
            ctor.setAccessible(true);
            DirectVideo path=ctor.newInstance(udp,new byte[76],1);
            path.fastRepair=true;
            path.feedback(60,45);
            set(session,"backupDelay",800_000_000L);
            set(session,"nextBackupProbe",Long.MAX_VALUE);
            byte[] video=new byte[19103];
            sendParts(host,udp,2,video,3,0,8);
            var sender=new java.util.concurrent.FutureTask<Void>(()->{
                var feedback=new DatagramPacket(new byte[40],40);
                for(int missing:new int[]{3,10}){
                    host.receive(feedback);
                    var message=ByteBuffer.wrap(feedback.getData());
                    if(message.getInt()!=2 || message.getInt()!=missing)
                        throw new AssertionError("A new gap waited behind an older retry");
                    if(missing==3)sendParts(host,udp,2,video,10,8,17);
                }
                for(int missing:new int[]{3,10})sendParts(host,udp,2,video,-1,missing,missing+1);
                return null;
            });
            new Thread(sender).start();
            byte[] frame=path.read(2,session);
            sender.get();
            if(frame==null || frame.length!=video.length+12 || path.timing.requests!=2)
                throw new AssertionError("Incomplete multi-stripe repair");

            // Both a multi-stripe refresh and an 11-packet picture can
            // pause mid-send. Neither proves the unseen tail was lost.
            for(int id:new int[]{3,4}){
                int parts=id==3?28:11, prefix=id==3?4:2;
                byte[] paused=new byte[parts*1172-12];
                sendParts(host,udp,id,paused,-1,0,prefix);
                var tail=new java.util.concurrent.FutureTask<Void>(()->{
                    var feedback=new DatagramPacket(new byte[40],40);
                    host.receive(feedback);
                    var message=ByteBuffer.wrap(feedback.getData());
                    if(message.getInt()!=id || message.getInt()!=parts-1)
                        throw new AssertionError("Expected a single probe for the final fragment");
                    sendParts(host,udp,id,paused,-1,prefix,parts);
                    return null;
                });
                new Thread(tail).start();
                frame=path.read(id,session);
                tail.get();
                if(frame==null || frame.length!=paused.length+12 || path.timing.requests!=1)
                    throw new AssertionError("Excess repair traffic during a paced picture");
            }

            // A partial reference first arrives while the relay record
            // and the host's signed boundary are both outstanding.
            byte[] head=new byte[1600];
            sendVideo(host,udp,5,head,0);
            sendVideo(host,udp,6,new byte[]{1});
            var repair=new java.util.concurrent.FutureTask<Void>(()->{
                var reply=new DatagramPacket(new byte[41],41);
                do{host.receive(reply);}while(reply.getLength()==41);
                var message=ByteBuffer.wrap(reply.getData());
                if(message.getInt()!=5 || message.getInt()!=0)
                    throw new AssertionError("Expected only the missing fragment during handoff");
                sendVideo(host,udp,5,head,1);
                return null;
            });
            new Thread(repair).start();
            var relay=new java.util.concurrent.CompletableFuture<Void>();
            frame=path.raceReplay(5,relay.completeOnTimeout(null,1,java.util.concurrent.TimeUnit.SECONDS),true);
            repair.get();
            if(frame==null || frame.length!=head.length+12 || path.timing.requests!=1)
                throw new AssertionError("A direct repair failed to beat stalled relay playback");

            // Drop the ACK for 6 and stop mid-picture until the same ACK
            // returns. The fragment for 7 cannot advance the watermark.
            path.read(6,session);
            set(path,"moving",true);
            path.arrived(6,false);
            var original=new DatagramPacket(new byte[40],40);
            host.receive(original);
            sendParts(host,udp,7,head,-1,0,1);
            var resume=new java.util.concurrent.FutureTask<Void>(()->{
                var reply=new DatagramPacket(new byte[40],40);
                do{host.receive(reply);}while(reply.getLength()==40);
                if(reply.getLength()!=37 || ByteBuffer.wrap(reply.getData()).getInt()!=6 ||
                        !java.util.Arrays.equals(original.getData(),0,37,reply.getData(),0,37))
                    throw new AssertionError("Invalid cumulative ACK during partial delivery");
                sendParts(host,udp,7,head,-1,1,2);
                return null;
            });
            new Thread(resume).start();
            frame=path.read(7,session);
            resume.get();
            if(frame==null || path.timing.frame!=7 || path.receiptRepeats!=1)
                throw new AssertionError("Stalled partial picture failed to recover");

            // A delayed reference follows a ready HEVC restart by one packet.
            set(path,"moving",true);
            set(path,"lastComplete",System.nanoTime()-120_000_000L);
            sendParts(host,udp,9,HEVC_IDR,-1,0,1,0x01000000);
            sendParts(host,udp,8,new byte[]{0,0,1,2,1},-1,0,1,0x01000000);
            frame=path.read(8,session);
            if(frame==null || !LanSession.independent(frame) || path.timing.frame!=9 || path.abandoned!=1)
                throw new AssertionError("Stale reference delayed a complete HEVC restart");
            System.out.println("PASS cumulative ACK recovery and fresh HEVC restart after a stall");

            // No successor arrives to reveal the missing final packet.
            path.hevc=true;
            set(path,"moving",true);
            set(path,"roundTrip",0L);
            path.feedback(120,90);
            byte[] small=new byte[3000];
            sendVideo(host,udp,10,small,2);
            var missingTail=new java.util.concurrent.FutureTask<Void>(()->{
                var reply=new DatagramPacket(new byte[41],41);
                var message=ByteBuffer.wrap(reply.getData());
                // The IDR jump can leave feedback for the abandoned reference.
                do{host.receive(reply);}while(reply.getLength()!=40 || message.getInt(0)<10);
                if(message.getInt()!=10 || message.getInt()!=2)throw new AssertionError("Expected final fragment only");
                sendParts(host,udp,10,small,-1,2,3);
                return null;
            });
            new Thread(missingTail).start();
            frame=path.read(10,session);
            missingTail.get();
            if(frame==null || path.timing.requests!=1 || path.timing.assembly>=75_000_000L)
                throw new AssertionError("Cellular tail repair waited for a full RTT");
        }
    }

    private static void relayFirst() throws Exception {
        try(var local=new LanSession()){
            var controls=new ByteArrayOutputStream();
            set(local,"out",controls);
            local.height60=1080;
            local.requestVideo(false);
            if(controls.toByteArray()[8]!=42)throw new AssertionError("PC defaults must keep the original negotiation");
            controls.reset();
            local.targetHeight=720;
            local.requestVideo(false);
            var sent=ByteBuffer.wrap(controls.toByteArray());
            if(sent.get(8)!=43 || sent.getInt(9)!=(720<<16) || sent.get(21)!=42)
                throw new AssertionError("Missing local resolution request before decoder limits");
            controls.reset();
            local.tryLanVideo=true;
            var frames=ByteBuffer.allocate(26).putInt(0x80000001).putLong(0).put((byte)1)
                    .putInt(0x01000001).putLong(0).put((byte)2);
            set(local,"in",new DataInputStream(new ByteArrayInputStream(frames.array())));
            var picture=new LanSession.Picture();
            local.read(picture); // Retire the AVC decoder without an output.
            set(local,"checking",new java.util.concurrent.CompletableFuture<Boolean>());
            local.read(picture);
            local.receipt(picture.id);
            var acks=ByteBuffer.wrap(controls.toByteArray());
            if(acks.remaining()!=26 || acks.get(8)!=30 || acks.getInt(9)!=2 || acks.get(21)!=14 || acks.getInt(22)!=2)
                throw new AssertionError("Missing LAN arrival or first playback receipt for picture two");
        }
        try(var session=new LanSession()){
            session.tryDirectVideo=session.preferHevc=true;
            var controls=new ByteArrayOutputStream();
            set(session,"out",controls);
            // Simulate discovery completing before the first relay frame.
            var candidate=new DirectVideo.Candidate();
            candidate.candidates.putInt(0,1);
            set(session,"retry",candidate);
            set(session,"gathering",java.util.concurrent.CompletableFuture.completedFuture(null));
            session.height60=2160;
            session.height120=1440;
            session.targetHeight=1440;
            session.targetFps=120;
            session.requestVideo(true);
            byte[] sent=controls.toByteArray();
            int codec=8;
            while(codec<sent.length && sent[codec]!=26)codec+=13;
            if(codec>=sent.length || codec<13 || sent[codec-13]!=42 ||
                    ByteBuffer.wrap(sent).getInt(codec-12)!=((2160<<16)|1440))
                throw new AssertionError("Missing Android video limits before HEVC selection");
            if(codec<26 || sent[codec-26]!=43 || ByteBuffer.wrap(sent).getInt(codec-25)!=((1440<<16)|120))
                throw new AssertionError("Missing Internet quality request before decoder limits");
            if(sent[sent.length-13+8]!=33)throw new AssertionError("Delayed UDP retry until first picture");
            byte[] record=ByteBuffer.allocate(42).putInt(0x37000001).putLong(0)
                .put(20,(byte)(128+30)).put(40,(byte)167).put(41,(byte)1).array();
            // A declined retry has no decision byte. The next bytes are
            // the ordinary HEVC frame, even when the PC supplies a reason.
            byte[] refusal=ByteBuffer.allocate(8+76+record.length).putInt(0).putInt(-76)
                .position(8+75).put((byte)1).put(record).array();
            set(session,"in",new DataInputStream(new ByteArrayInputStream(refusal)));
            var p=new LanSession.Picture();
            session.read(p);
            if(!session.log.report().contains("PC STUN mapping unavailable"))
                throw new AssertionError("Missing UDP refusal diagnostic");
            if(p.udp || !p.hevc || p.fps!=30 || p.data[0]!=1 || !session.log.report().contains("Inactive probes TLS / UDP"))
                throw new AssertionError("Missing relay-first HEVC timing");
        }
    }

    private static void blockedStripe(boolean twoHoles) throws Exception {
        var local=InetAddress.getLoopbackAddress();
        try(var session=new LanSession();var host=new DatagramSocket(0,local);var udp=new DatagramSocket(0,local)){
            udp.connect(host.getLocalSocketAddress());
            udp.setSoTimeout(20);
            host.setSoTimeout(500);
            var ctor=DirectVideo.class.getDeclaredConstructor(DatagramSocket.class,byte[].class,int.class);
            ctor.setAccessible(true);
            DirectVideo path=ctor.newInstance(udp,new byte[76],1);
            path.fastRepair=true;
            path.hevc=twoHoles;
            path.feedback(60,44);
            if((path.refreshWait(2)<=50_000_000L)!=path.hevc || (path.refreshWait(4)<45_000_000L)!=path.hevc)
                throw new AssertionError("Expected earlier recovery only for blocked HEVC motion");
            if(!path.refreshFits(90_000_000L) || path.refreshFits(260_000_000L))
                throw new AssertionError("Direct refresh must have time to arrive before handoff");
            set(path,"lastRefresh",System.nanoTime()-900_000_000L);
            set(path,"moving",true);
            path.probes=session.log;
            set(session,"backupBackoff",48_000_000L);
            long t=System.nanoTime()-90_000_000L;
            for(int i=2;i>=0;i--)session.log.relayPulse(200-50*i,t-50_000_000L*i);
            if(twoHoles){
                byte[] video=new byte[4000];
                sendParts(host,udp,2,video,-1,0,1);
                sendParts(host,udp,2,video,-1,3,4);
            }else sendVideo(host,udp,2,new byte[8227],3);
            for(int id=3;id<=6;id++)sendVideo(host,udp,id,new byte[]{1});
            var feedback=new DatagramPacket(new byte[40],40);
            var sender=new java.util.concurrent.FutureTask<Void>(()->{
                int[] attempts=new int[4];
                for(;;){
                    host.receive(feedback);
                    var message=ByteBuffer.wrap(feedback.getData());
                    if(message.getInt()!=2)continue;
                    int request=message.getInt();
                    if(request>=0 && request<4){attempts[request]++;continue;}
                    int[] expected=twoHoles?new int[]{0,2,2,0}:new int[]{0,0,0,2};
                    if(request!=-3 || !java.util.Arrays.equals(attempts,expected))
                        throw new AssertionError("Expected two targeted retries per hole then a refresh, got "+
                                java.util.Arrays.toString(attempts)+" then "+request);
                    if(path.hevc)sendParts(host,udp,7,HEVC_IDR,-1,0,1,0x01000000);
                    else sendVideo(host,udp,7,java.util.HexFormat.of().parseHex(
                        "000000016742c02a95a01e0089f97016a020202800001f40000ea60078e1550000000168ce3c800000016588"));
                    return null;
                }
            });
            new Thread(sender).start();
            byte[] frame=path.read(2,session);
            sender.get();
            if(frame==null || !LanSession.independent(frame) || path.timing.frame!=7 || path.refreshRequests!=1 ||
                    path.copyRequests!=0)
                throw new AssertionError("Blocked chain did not resume at a complete IDR");
        }
    }

    // Withhold every TLS byte until a new HEVC IDR wins. Exercise both a
    // stalled first relay keyframe and a later stall during relay playback.
    private static void pairedPaths() throws Exception {
        long ms=1_000_000L, t=System.nanoTime();
        var gap=new DirectVideo.Timing();
        gap.kernelGap=200*ms;
        gap.kernelGapEnd=t+249*ms;
        for(String scenario:new String[]{"UDP only","shared","busy writer"}){
            var d=new Diagnostics();
            d.relayPulse(100,t);
            d.relayPulse(150,t+50*ms);
            d.received(t+55*ms,null,null,false);
            if(scenario.equals("UDP only")){
                for(int i=100;i<=250;i+=50)d.relayPulse(100+i,t+i*ms);
            }else if(scenario.equals("shared")){
                d.relayPulse(200,t+245*ms);
                d.relayPulse(250,t+246*ms);
            }else d.relayPulse(345,t+245*ms);
            if(d.liveRelay(t+55*ms,t+250*ms)!=scenario.equals("UDP only") ||
                    d.recoveredRelay(t+55*ms,t+250*ms)!=scenario.equals("UDP only") ||
                    d.sharedPause(t+250*ms,gap)!=scenario.equals("shared"))
                throw new AssertionError("Misclassified pause: "+scenario);
        }
        var late=new Diagnostics();
        late.relayPulse(100,t);
        late.relayPulse(150,t+50*ms);
        late.received(t+55*ms,null,null,false);
        if(late.sharedPause(t+250*ms,gap))throw new AssertionError("Silence alone is not evidence");
        late.received(t+250*ms,null,null,false);
        late.relayPulse(200,t+260*ms);
        if(!late.sharedPause(t+267*ms,new DirectVideo.Timing()) ||
                late.sharedPause(t+284*ms,new DirectVideo.Timing()))
            throw new AssertionError("A delayed TLS pulse must confirm the preceding UDP gap exactly once");
        var probes=new Diagnostics();
        for(int i=0;i<=3;i++)probes.relayPulse(100+50*i,t+50*i*ms);
        if(probes.recoveredRelay(t+150*ms,t+151*ms) || probes.recoveredRelay(t,t+220*ms))
            throw new AssertionError("Recovered from an old probe");
        probes.relayPulse(300,t+151*ms);
        if(probes.recoveredRelay(t,t+152*ms))throw new AssertionError("Recovered from a flushed probe");
        var shifted=new Diagnostics();
        shifted.relayPulse(100,t);
        // A lasting 40 ms increase must first look late, then become eligible
        // again without waiting for a new session or the old route to return.
        for(int i=1;i<=200;i++){
            long arrival=t+(50L*i+40)*ms;
            shifted.relayPulse(100+50*i,arrival);
            if(i==10 && shifted.liveRelay(t,arrival))
                throw new AssertionError("Accepted a transient relay delay");
        }
        if(!shifted.recoveredRelay(t+10_000*ms,t+10_045*ms) ||
                !shifted.relayLagging(t+10_000*ms,t+10_110*ms,false))
            throw new AssertionError("Relay must recover at steady spacing and expire during silence");
        try(var udp=new DatagramSocket()){
            var ctor=DirectVideo.class.getDeclaredConstructor(DatagramSocket.class,byte[].class,int.class);
            ctor.setAccessible(true);
            DirectVideo path=ctor.newInstance(udp,new byte[76],1);
            set(path,"moving",true);
            path.feedback(60,50);
            long base=path.backupWait(false,true,0,0);
            if(path.backupWait(false,true,12*ms,0)!=base+12*ms ||
                    path.backupWait(false,false,0,0)!=70*ms ||
                    path.backupWait(false,true,48*ms,0)!=76*ms ||
                    path.backupWait(false,false,48*ms,0)!=90*ms ||
                    path.backupWait(false,false,48*ms,200*ms)!=160*ms ||
                    path.backupWait(true,true,48*ms,0)!=50*ms*2/3 ||
                    path.backupWait(true,true,48*ms,200*ms)!=90*ms)
                throw new AssertionError("Incorrect backup wait or penalty");

            path.probes=new Diagnostics();
            for(int i=0;i<=3;i++)path.probes.relayPulse(100+50*i,t+50*i*ms);
            if(path.probes.relayLagging(t+160*ms,t+190*ms,true) ||
                    !path.probes.relayLagging(t+160*ms,t+190*ms,false) ||
                    !path.probes.relayLagging(t+240*ms,t+281*ms,true))
                throw new AssertionError("A fast confirmed hole needs a recent timely relay pulse");
            if(path.pairedWait(false,70*ms,0,55*ms,t+100*ms,t+155*ms)!=base ||
                    path.pairedWait(false,90*ms,24*ms,110*ms,t+160*ms,t+250*ms)!=160*ms ||
                    path.pairedWait(false,70*ms,0,55*ms,t+160*ms,t+250*ms)!=70*ms)
                throw new AssertionError("Relay timing did not follow the measured paths");

            var history=new Diagnostics();
            history.received(t,null,null,false);
            // A TLS pulse just after receipt acquires the diagnostics lock first.
            history.relayPulse(100,t+405*ms);
            history.relayPulse(150,t+455*ms);
            var header=ByteBuffer.allocate(28);
            header.put(10,(byte)((7<<5)|10));
            header.putShort(4,(short)3521).putShort(20,(short)2900).putShort(26,(short)35);
            long now=t+454*ms;
            for(int i=826;i<=850;i++){
                path.timing=new DirectVideo.Timing();
                path.timing.frame=i;
                history.pathTiming(now,i,true,false,header.array(),0,true);
                history.received(now,header.array(),path,true);
                header.putShort(4,(short)166).putShort(20,(short)0);
                now+=60*ms;
            }
            String rows=history.report().split("Selective ACKs",2)[0];
            if(!rows.contains("UDP 454.0 - TLS 49.00 1.00 - 352.1") || !rows.contains("10 0 290.0 0.0 0.0 3.5 stall-probe") ||
                    rows.contains("#827 ") || !rows.contains("#850 "))
                throw new AssertionError("Lost early host timing, late pulse or recent tail");

            // Old UDP pictures rendered before the return IDR in both outages.
            for(int[] outage:new int[][]{{35148,1048,35164},{35556,2000,35573}}){
                history.handoffStarted(outage[0],now);
                now+=outage[1]*ms;
                history.handoffTraffic(now);
                history.pathTiming(now+ms,outage[0],true,true,header.array(),0,true);
                history.rendered((now+ms)/1000,now+9*ms,8*ms);
                history.pathTiming(now+80*ms,outage[2],true,false,header.array(),16000,true);
                history.rendered((now+80*ms)/1000,now+88*ms,8*ms);
                if(!history.report().contains("#"+outage[0]+" "+outage[1]+".00 9.00 "+outage[2]+" 88.00"))
                    throw new AssertionError("UDP silence counted as recovery time");
                now+=100*ms;
            }
        }
        System.out.println("PASS UDP-only, shared flush and skipped probe, single penalty and 76/90 ms caps");
    }

    // The host has no copy yet. Withhold all UDP and compare a silent TLS
    // leg with one still sending timed pulses after its empty reply.
    private static long silentUdp(boolean live,boolean previouslyActive) throws Exception {
        var local=InetAddress.getLoopbackAddress();
        try(var session=new LanSession();var in=new PipedInputStream();
            var out=new DataOutputStream(new PipedOutputStream(in));
            var host=new DatagramSocket(0,local);var udp=new DatagramSocket(0,local)){
            udp.connect(host.getLocalSocketAddress());
            var ctor=DirectVideo.class.getDeclaredConstructor(DatagramSocket.class,byte[].class,int.class);
            ctor.setAccessible(true);
            DirectVideo path=ctor.newInstance(udp,new byte[76],1);
            path.fastRepair=true;
            path.probes=session.log;
            udp.setSoTimeout(20);
            path.feedback(60,50);
            set(path,"moving",true);
            path.relayArrived(1);
            set(session,"samplePaths",true);
            set(session,"in",new DataInputStream(in));
            set(session,"backupDelay",300_000_000L);
            set(session,"backupBackoff",36_000_000L);
            set(session,"nextBackupProbe",System.nanoTime()+2_000_000_000L);
            if(session.canRequestCopy(2,System.nanoTime()))throw new AssertionError("Ignored slow route cooldown");
            set(session,"nextBackupProbe",0L);
            long[] requested={0};
            set(session,"out",new ByteArrayOutputStream(){
                @Override public void write(byte[] control){
                    if(control[8]==34)requested[0]=(System.nanoTime()-path.timing.started)/1_000_000L;
                }
            });
            boolean shared=previouslyActive && !live;
            if(!shared){out.writeInt(2);out.writeInt(0);out.flush();}
            if(previouslyActive){
                long t=System.nanoTime();
                for(int i=2;i>=0;i--)session.log.relayPulse((int)(t/1_000_000L)-50*i,t-50_000_000L*i);
            }
            var read=new java.util.concurrent.FutureTask<Long>(()->{
                if(path.read(2,session)!=null || path.copyRequests!=(shared?0:1))
                    throw new AssertionError("Unexpected copy count: "+path.copyRequests);
                return (System.nanoTime()-path.timing.started)/1_000_000L;
            });
            new Thread(read).start();
            for(int i=0;live && i<9 && !read.isDone();i++){
                Thread.sleep(50);
                if(i==0){
                    long t=System.nanoTime();
                    session.log.relayPulse((int)(t/1_000_000L),t);
                    continue;
                }
                out.writeInt(0);out.writeInt(-4);out.writeInt((int)(System.nanoTime()/1_000_000L));out.flush();
            }
            long elapsed=read.get(2,java.util.concurrent.TimeUnit.SECONDS);
            if(path.wholeRequests!=(shared?0:1))
                throw new AssertionError("Wrong speculative UDP repair count: "+path.wholeRequests);
            if(previouslyActive && !live && path.receiptRepeats!=5)
                throw new AssertionError("Expected five spaced receipts during shared silence");
            if(live ? requested[0]<70 || requested[0]>=150 : shared ? requested[0]!=0 : requested[0]<160)
                throw new AssertionError("Unexpected backup request time: "+requested[0]);
            System.out.println("Backup after slow route, live="+live+": "+requested[0]+" ms");
            return elapsed;
        }
    }

    private static void stalledRelay(boolean first) throws Exception {
        var local=InetAddress.getLoopbackAddress();
        try(var session=new LanSession();var in=new PipedInputStream();
            var out=new DataOutputStream(new PipedOutputStream(in));
            var host=new DatagramSocket(0,local);var udp=new DatagramSocket(0,local)){
            udp.connect(host.getLocalSocketAddress());
            host.setSoTimeout(2000);
            udp.setSoTimeout(20);
            var ctor=DirectVideo.class.getDeclaredConstructor(DatagramSocket.class,byte[].class,int.class);
            ctor.setAccessible(true);
            DirectVideo path=ctor.newInstance(udp,new byte[76],1);
            path.fastRepair=session.tryDirectVideo=session.preferHevc=true;
            if(first)path.probes=session.log;
            set(session,"media",path);
            set(session,"number",first?4802:4809);
            set(session,"onRelay",true);
            if(first)set(session,"replayNext",4803);
            set(session,"in",new DataInputStream(in));
            set(session,"out",new ByteArrayOutputStream());
            // A second failure follows immediately after UDP resumed. The
            // previous TLS marker is still behind a blocked relay read.
            path.resume();
            var previous=new java.util.concurrent.FutureTask<Void>(()->null);
            var p=new LanSession.Picture();
            if(first){
                set(session,"draining",previous);
                path.startHandoff(4803,false);
                // The first challenge is lost. A late original beats TLS but
                // cannot send a fast receipt until Windows proves the switch.
                sendParts(host,udp,4803,new byte[]{0,0,1,2,1},-1,0,1,0x01000000);
                session.read(p);
                if(!p.udp || p.id!=4803)throw new AssertionError("Lost original during replay");
                sendParts(host,udp,4805,new byte[]{0,0,1,2,1},-1,0,1,0x01000000);
            }else path.pause(4809);
            var read=new java.util.concurrent.FutureTask<Void>(()->{session.read(p);return null;});
            new Thread(read).start();
            var mac=javax.crypto.Mac.getInstance("HmacSHA256");
            mac.init(new SecretKeySpec(new byte[32],"HmacSHA256"));
            int samples=0,repairs=0,receipts=0;
            long firstChallenge=0,lost=0;
            for(int i=0;i<2;){
                var probe=new DatagramPacket(new byte[45],45);
                host.receive(probe);
                byte[] reply=probe.getData();
                if(first && probe.getLength()==37){
                    mac.update(reply,0,5);
                    if(i!=1 || ByteBuffer.wrap(reply).getInt()!=4803 || ++receipts!=1 ||
                            !java.util.Arrays.equals(mac.doFinal(),java.util.Arrays.copyOfRange(reply,5,37)))
                        throw new AssertionError("Unconfirmed or incorrect cumulative UDP receipt");
                    continue;
                }
                if(first && probe.getLength()==40){
                    var repair=ByteBuffer.wrap(reply);
                    if(i!=1 || repair.getInt()!=4804 || repair.getInt()!=-6 || ++repairs!=1)
                        throw new AssertionError("Unexpected handoff repair");
                    continue;
                }
                boolean sample=first && reply[0]==2;
                if(probe.getLength()!=41 || (!sample && reply[0]!=(first?4:2)))throw new AssertionError("Premature return");
                if(first && !sample && lost==0){lost=ByteBuffer.wrap(reply).getLong(1);continue;}
                reply[0]++;
                if(first && !sample)ByteBuffer.wrap(reply).putInt(9,4805);
                int n=first && !sample?13:9;
                mac.update(reply,0,n);
                mac.doFinal(reply,n);
                var response=new DatagramPacket(reply,n+32,udp.getLocalSocketAddress());
                host.send(response);
                if(sample){samples++;continue;}
                long sent=ByteBuffer.wrap(reply).getLong(1);
                if(i==0)firstChallenge=sent;
                else if(first && (sent-firstChallenge<75_000_000L || sent-firstChallenge>=150_000_000L))
                    throw new AssertionError("Fast handoff did not use two spaced challenges");
                if(i==0)host.send(response); // A replay cannot count as the second challenge.
                i++;
            }
            if(first){
                if(firstChallenge-lost<75_000_000L || firstChallenge-lost>=240_000_000L)
                    throw new AssertionError("Late UDP traffic did not expedite the lost challenge");
                if(samples<1 || repairs!=1 || receipts!=1)throw new AssertionError("Missing UDP sample, receipt or handoff repair");
                var request=new DatagramPacket(new byte[40],40);
                host.receive(request);
                var bytes=ByteBuffer.wrap(request.getData());
                if(request.getLength()!=40 || bytes.getInt()!=4805 || bytes.getInt()!=-5)
                    throw new AssertionError("Wrong UDP return boundary");
            }
            int hevc=0x01000000;
            byte[] idr=HEVC_IDR;
            if(first)sendParts(host,udp,4810,new byte[]{0,0,1,2,1},-1,0,1,hevc);
            sendParts(host,udp,4811,idr,-1,0,1,hevc);
            read.get(2,java.util.concurrent.TimeUnit.SECONDS);
            if(!p.udp || !p.hevc || p.id!=4811)throw new AssertionError("Did not bypass the stalled relay");
            if(first){
                previous.run();
                out.writeInt(0);out.writeInt(-3);out.writeInt(4806);
                out.writeInt(hevc|idr.length);out.writeLong(0);out.write(idr);
            }
            for(int i=first?4807:4810;i<=4810;i++){
                out.writeInt(1);out.writeLong(123);out.writeByte(i);
            }
            out.writeInt(0);out.writeInt(4811);out.flush();
            var drain=LanSession.class.getDeclaredField("draining");
            drain.setAccessible(true);
            ((java.util.concurrent.FutureTask<?>)drain.get(session)).get(2,java.util.concurrent.TimeUnit.SECONDS);
            sendParts(host,udp,4812,new byte[]{0,0,1,2,1},-1,0,1,hevc);
            session.read(p);
            if(p.id!=4812 || !p.udp || p.permission!=0)throw new AssertionError("Replayed stale relay video");
        }
    }

    private static void lateUdpWins() throws Exception {
        var local=InetAddress.getLoopbackAddress();
        try(var session=new LanSession();var in=new PipedInputStream();
            var out=new DataOutputStream(new PipedOutputStream(in));
            var host=new DatagramSocket(0,local);var udp=new DatagramSocket(0,local)){
            udp.connect(host.getLocalSocketAddress());
            udp.setSoTimeout(20);
            var ctor=DirectVideo.class.getDeclaredConstructor(DatagramSocket.class,byte[].class,int.class);
            ctor.setAccessible(true);
            DirectVideo path=ctor.newInstance(udp,new byte[76],1);
            path.fastRepair=true;
            session.tryDirectVideo=true;
            set(session,"media",path);
            set(session,"number",1);
            set(session,"in",new DataInputStream(in));
            byte[] bytes=ByteBuffer.allocate(12+13+16).putInt(2).putInt(13).putInt(0).array();
            var cipher=Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.ENCRYPT_MODE,new SecretKeySpec(new byte[32],"AES"),new GCMParameterSpec(128,bytes,0,12));
            cipher.updateAAD(bytes,0,12);
            byte[] record=ByteBuffer.allocate(13).putInt(1).putLong(0).put((byte)2).array();
            cipher.doFinal(record,0,13,bytes,12);
            set(session,"out",new OutputStream(){
                @Override public void write(int value){throw new AssertionError();}
                @Override public void write(byte[] control) throws IOException {
                    // The original arrives after the switch request, before the backup.
                    if(control[8]==27)host.send(new DatagramPacket(bytes,bytes.length,udp.getLocalSocketAddress()));
                }
            });
            var p=new LanSession.Picture();
            set(session,"samplePaths",true);
            // A single idle pulse must expire if the host goes silent.
            out.writeInt(0);out.writeInt(-5);out.writeInt(50);out.writeInt(1);out.flush();
            session.read(p);
            if(!p.udp || p.id!=2 || p.data[0]!=2)throw new AssertionError("Lost in-flight UDP");
            out.writeInt(2);out.writeInt(13);out.write(record);
            out.writeInt(0x13000001);out.writeLong(0);
            byte[] timing=new byte[20];timing[8]=(byte)(128+60);
            out.write(timing);out.writeByte(3);out.flush();
            session.read(p);
            if(p.udp || p.id!=3 || p.data[0]!=3 || path.copyWins!=0 || p.fps!=60)
                throw new AssertionError("Replayed the duplicate or broke relay framing");
            if(!session.log.report().contains("Inactive probes TLS / UDP 1 / 0"))
                throw new AssertionError("Lost relay pulse before handoff");

            // The final tagged repair can be followed by a restart instead
            // of the next dependent picture. Only a configured IDR can jump.
            // The unused duplicate was slow enough to trigger the pause.
            // Simulate a new request after the probe interval has elapsed.
            set(session,"nextBackupProbe",0L);
            set(session,"replayNext",4);
            if(!session.requestCopy(4,System.nanoTime()))throw new AssertionError();
            picture(out,4,false);
            byte[] idr=java.util.HexFormat.of().parseHex(
                "000000016742c02a95a01e0089f97016a020202800001f40000ea60078e1550000000168ce3c800000016588");
            out.writeInt(0);out.writeInt(-3);out.writeInt(12);
            set(session,"sourceTiming",true);
            set(session,"wheelTiming",true);
            out.writeInt(0xb6000000|idr.length);out.writeLong(0);
            byte[] delivery=new byte[28];delivery[8]=(byte)(128+60);delivery[27]=42;
            out.write(delivery);out.writeByte(0);out.writeLong(0x8203010200010100L);out.writeByte(1);out.write(idr);out.flush();
            session.read(p);
            if(p.id!=4 || p.udp)throw new AssertionError("Lost tagged repair");
            session.read(p);
            if(p.id!=12 || p.udp || path.abandoned!=7 || path.restarts!=1 || p.fps!=60 || p.timing[27]!=42)
                throw new AssertionError("Incorrect relay restart sequence");
            session.log.sample(System.nanoTime(),60,3,0,0,0,0);
            if(!session.log.report().contains("| 2 3 1 2 0 1/1 0 "))
                throw new AssertionError("Lost source counts or misread the replay body");
            // Leave picture 13 and the switch marker on a stalled relay.
            // A dependent 14 cannot skip it. A self-contained 15 can.
            path.beginReturn();
            set(session,"requestedUdp",true);
            sendVideo(host,udp,14,new byte[]{0,0,1,0x41,1});
            sendVideo(host,udp,15,idr);
            var resumed=new java.util.concurrent.FutureTask<Void>(()->{session.read(p);return null;});
            new Thread(resumed).start();
            resumed.get(2,java.util.concurrent.TimeUnit.SECONDS);
            if(!p.udp || p.id!=15 || path.abandoned!=9 || path.restarts!=2 ||
                    session.canRequestCopy(16,System.nanoTime()))
                throw new AssertionError("Did not resume safely before the marker");
            out.writeInt(1);out.writeLong(123);out.writeByte(13);
            out.writeInt(0);out.writeInt(14);out.flush();
            var drain=LanSession.class.getDeclaredField("draining");
            drain.setAccessible(true);
            ((java.util.concurrent.FutureTask<?>)drain.get(session)).get(2,java.util.concurrent.TimeUnit.SECONDS);
            set(session,"onRelay",true);
            set(session,"replayNext",16);
            out.writeInt(0);out.writeInt(-3);out.writeInt(20);
            out.writeInt(0x80000005);out.writeLong(0);out.write(new byte[]{0,0,1,0x41,1});out.flush();
            try{
                session.read(p);
                throw new AssertionError("Skipped to a dependent picture");
            }catch(IOException expected){
                if(!expected.getMessage().contains("Incomplete relay restart"))throw expected;
            }
        }
    }

    private static void idleCopy() throws Exception {
        var local=InetAddress.getLoopbackAddress();
        try(var session=new LanSession();var host=new DatagramSocket(0,local);var udp=new DatagramSocket(0,local)){
            udp.connect(host.getLocalSocketAddress());
            udp.setSoTimeout(20);
            var ctor=DirectVideo.class.getDeclaredConstructor(DatagramSocket.class,byte[].class,int.class);
            ctor.setAccessible(true);
            var path=ctor.newInstance(udp,new byte[76],3);
            path.fastRepair=true;
            path.probes=session.log;
            path.feedback(120,42);
            var reply=new ByteArrayOutputStream();
            picture(new DataOutputStream(reply),2,false);
            set(session,"in",new DataInputStream(new ByteArrayInputStream(reply.toByteArray())));
            set(session,"out",new ByteArrayOutputStream());
            // Windows went idle after 2 but the phone has only seen 1.
            session.log.relayPulse(100,System.nanoTime(),2);
            byte[] copy=path.read(2,session);
            if(copy==null || copy[12]!=2 || path.copyWins!=1 || System.nanoTime()-path.timing.started>=180_000_000L)
                throw new AssertionError("Announced frame waited for the idle refresh");
        }
    }

    private static void desktopActivity(){
        long ms=1_000_000L,t=System.nanoTime();
        var d=new Diagnostics();
        d.relayPulse(100,t,7);
        if(d.idleThrough(t+30*ms)!=7 || d.idleThrough(t+100*ms)!=0)
            throw new AssertionError("Idle hint must identify the last sent picture and expire");
        d.relayPulse(150,t+50*ms);
        if(d.idleThrough(t+51*ms)!=0)throw new AssertionError("Active pulse did not clear idle hint");
        byte[] timing=ByteBuffer.allocate(12).putShort(4,(short)1800).put(8,(byte)100).array();
        for(int offset:new int[]{0,10,190,200,480,490}){
            long now=t+offset*ms;
            d.activity(now,offset==190 || offset==480?170:0,timing,0,0);
            d.received(now,timing,null,false);
            d.rendered(now/1000,now+ms,10*ms);
            if(offset==200 && !d.motionStats().contains("100.00 fps"))
                throw new AssertionError("Idle refresh affected active fps");
        }
        String report=d.report();
        if(!report.contains("gaps >=50 / >=100 ms 2 / 2, max 280.0") ||
                !report.contains("motion gaps >=50 / >=100 ms 1 / 1, max 100.0"))
            throw new AssertionError("Late idle refresh hid a real stall: "+report);
        for(int offset:new int[]{670,850,1030}){
            long now=t+offset*ms;
            d.activity(now,170,timing,offset==1030?0x8000000000000000L:0x8901010000000000L,2);
            d.received(now,timing,null,false);
            d.rendered(now/1000,now+ms,10*ms);
            if(d.scrollStalled!=(offset>=850))throw new AssertionError("Incorrect wheel stall state");
        }
        if(!d.report().contains("sustained pauses 1, longest 350 ms") ||
                !d.report().contains("mouse captured / unknown) 0 / 2 / 0 / 0") ||
                !d.report().contains("motion gaps >=50 / >=100 ms 3 / 3"))
            throw new AssertionError("Scrolling without movement was counted as idle");
        // One cursor update and a short finger lift must not split a pause.
        d.activity(t+1040*ms,0,timing,0x8001010000000000L,0);
        d.activity(t+1210*ms,170,timing,0x8100000000000000L,1);
        if(!d.scrollStalled || !d.report().contains("sustained pauses 1, longest 710 ms"))
            throw new AssertionError("Cursor update cleared the scroll stall");
        for(int i=1;i<=3;i++)d.activity(t+(1210+10*i)*ms,0,timing,0x8001010000000000L,0);
        if(d.scrollStalled)throw new AssertionError("Fresh frames did not clear scroll recovery");
        for(int i=1;i<=2;i++)d.activity(t+(1240+180*i)*ms,170,timing,0x8900000000000000L,1);
        d.activity(t+2200*ms,170,timing,0,0);
        if(d.scrollStalled)throw new AssertionError("An idle page kept scroll recovery active");

        var swipe=new Diagnostics();
        long wheel=0x8103010000000000L;
        swipe.source(wheel,timing,0);
        for(int fps:new int[]{30,60,120}){
            byte[] header=ByteBuffer.allocate(12).putShort(4,(short)(10000/fps)).put(8,(byte)fps).array();
            swipe.source(wheel,header,3800);
        }
        swipe.activity(t+2400*ms,150,timing,wheel,1);
        swipe.source(wheel,timing,100);
        swipe.activity(t+2580*ms,0,timing,Long.MIN_VALUE,0);
        swipe.source(Long.MIN_VALUE,timing,100);
        String swipes=swipe.report();
        if(!swipes.contains("30 / 60 / 120 fps cap 0.03 / 0.02 / 0.01") ||
            !swipes.contains("wheel input / tail only 1 / 1 · 1 included"))
            throw new AssertionError("Scroll gaps and active caps were mixed: "+swipes);
    }

    private static void activeRoute(boolean singleHole) throws Exception {
        var local=InetAddress.getLoopbackAddress();
        try(var session=new LanSession();var host=new DatagramSocket(0,local);var udp=new DatagramSocket(0,local)){
            udp.connect(host.getLocalSocketAddress());
            var ctor=DirectVideo.class.getDeclaredConstructor(DatagramSocket.class,byte[].class,int.class);
            ctor.setAccessible(true);
            DirectVideo path=ctor.newInstance(udp,new byte[76],1);
            path.fastRepair=true;
            set(session,"backupDelay",800_000_000L);
            set(session,"nextBackupProbe",Long.MAX_VALUE);
            if(singleHole){
                // A partial picture overrides even a fresh matching idle notice.
                path.probes=session.log;
                session.log.relayPulse(100,System.nanoTime(),1);
            }else{
                path.feedback(60,44);
                set(path,"moving",true);
                path.probes=session.log;
                long t=System.nanoTime();
                for(int i=2;i>=0;i--)session.log.relayPulse(200-50*i,t-50_000_000L*i);
            }
            // Block two complete successors behind either a missing
            // reference or one missing fragment of a small reference.
            var packets=new DatagramPacket[singleHole?4:3];
            for(int i=0;i<packets.length;i++){
                int id=new int[]{3,4,2,2}[i];
                int size=singleHole && id==2?1173:13;
                int part=i==3?1:0;
                int length=Math.min(1172,size-part*1172);
                var bytes=ByteBuffer.allocate(12+length+16).putInt(id).putInt(size).putInt(part).array();
                var cipher=Cipher.getInstance("AES/GCM/NoPadding");
                cipher.init(Cipher.ENCRYPT_MODE,new SecretKeySpec(new byte[32],"AES"),new GCMParameterSpec(128,bytes,0,12));
                cipher.updateAAD(bytes,0,12);
                byte[] plain=part==1?new byte[1]:ByteBuffer.allocate(length).putInt(size-12).putLong(0).put((byte)id).array();
                cipher.doFinal(plain,0,length,bytes,12);
                packets[i]=new DatagramPacket(bytes,bytes.length,udp.getLocalSocketAddress());
            }
            var sender=new java.util.concurrent.FutureTask<Void>(()->{
                if(singleHole)host.send(packets[3]);
                else Thread.sleep(280);
                host.send(packets[0]);
                host.send(packets[1]);
                if(singleHole){
                    host.setSoTimeout(500);
                    var feedback=new DatagramPacket(new byte[40],40);
                    int attempts=0;
                    while(attempts<2){
                        host.receive(feedback);
                        var message=ByteBuffer.wrap(feedback.getData());
                        if(message.getInt()!=2)continue;
                        if(message.getInt()!=0)throw new AssertionError("Asked for IDR before retrying the fragment");
                        attempts++;
                    }
                }else Thread.sleep(70);
                host.send(packets[2]);
                return null;
            });
            new Thread(sender).start();
            byte[] head=path.read(2,session);
            sender.get();
            if(!singleHole && path.refreshRequests!=1)
                throw new AssertionError("Late UDP progress on a quiet relay should allow a single refresh");
            if(head==null || head[12]!=2 || path.read(3,session)[12]!=3 || path.read(4,session)[12]!=4)
                throw new AssertionError("Switched away from a progressing UDP repair");
        }
    }

    private static void lateHead() throws Exception {
        var local=InetAddress.getLoopbackAddress();
        try(var session=new LanSession();var in=new PipedInputStream();var stalled=new PipedOutputStream(in);
            var host=new DatagramSocket(0,local);var udp=new DatagramSocket(0,local)){
            udp.connect(host.getLocalSocketAddress());
            var ctor=DirectVideo.class.getDeclaredConstructor(DatagramSocket.class,byte[].class,int.class);
            ctor.setAccessible(true);
            DirectVideo path=ctor.newInstance(udp,new byte[76],1);
            path.fastRepair=true;
            path.feedback(60,150);
            set(session,"in",new DataInputStream(in));
            set(session,"out",new ByteArrayOutputStream());
            set(session,"backupDelay",800_000_000L);
            // A stalled relay and no successors. The first fragment arrives
            // just before the old 320 + 180 ms deadline, the last just after.
            var sender=new java.util.concurrent.FutureTask<Void>(()->{
                byte[] video=new byte[1600];
                Thread.sleep(445);
                sendVideo(host,udp,2,video,1);
                Thread.sleep(105);
                sendVideo(host,udp,2,video,0);
                return null;
            });
            new Thread(sender).start();
            byte[] head=path.read(2,session);
            sender.get();
            if(head==null || head.length!=1612 || path.copyWins!=0)
                throw new AssertionError("Switched away from the recovering UDP picture");
        }
    }

    private static void longHole() throws Exception {
        var local=InetAddress.getLoopbackAddress();
        try(var session=new LanSession(); var host=new DatagramSocket(0,local); var udp=new DatagramSocket(0,local)){
            udp.connect(host.getLocalSocketAddress());
            udp.setSoTimeout(20);
            host.setSoTimeout(100);
            var ctor=DirectVideo.class.getDeclaredConstructor(DatagramSocket.class,byte[].class,int.class);
            ctor.setAccessible(true);
            DirectVideo path=ctor.newInstance(udp,new byte[76],1);
            // Deliver only the last fragment. The first eight holes used to
            // consume every round, even after their retry limits ran out.
            byte[] bytes=ByteBuffer.allocate(12+1+16).putInt(2).putInt(10*1172+1).putInt(10).array();
            var cipher=Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.ENCRYPT_MODE,new SecretKeySpec(new byte[32],"AES"),new GCMParameterSpec(128,bytes,0,12));
            cipher.updateAAD(bytes,0,12);
            cipher.doFinal(new byte[1],0,1,bytes,12);
            host.send(new DatagramPacket(bytes,bytes.length,udp.getLocalSocketAddress()));
            if(path.read(2,session)!=null)throw new AssertionError("Incomplete picture released");
            var feedback=new DatagramPacket(new byte[40],40);
            for(int i=0;i<20;i++){
                host.receive(feedback);
                if(ByteBuffer.wrap(feedback.getData()).getInt(4)!=i%10)
                    throw new AssertionError("Repair round starved a missing fragment");
            }
        }
    }

    public static void main(String[] args) throws Exception {
        String code="aB0_9-12".repeat(8);
        String route="ARC2."+code;
        String[] invite=LanSession.splitInternetInvitation(" "+route+"#"+code+"\n");
        if(!invite[0].equals(route) || !invite[1].equals(code) || InternetPeer.decode(route).length!=48)
            throw new AssertionError("Invitation split");
        for(String invalid:new String[]{route,route+"#"+code+"!", "127.0.0.1:4567#"+code, "ARC1."+code+"#"+code}){
            try {LanSession.splitInternetInvitation(invalid);throw new AssertionError("Accepted invalid Internet invitation");}
            catch(IOException expected){}
        }
        System.out.println("PASS Internet invitations require a desktop route and complete code");
        byte[] info=ByteBuffer.allocate(40).put(new byte[32]).putInt(0xc0a80102).put("PC-1".getBytes(java.nio.charset.StandardCharsets.US_ASCII)).array();
        info[0]=42;
        var encoder=java.util.Base64.getUrlEncoder().withoutPadding();
        String addCode=route+"."+encoder.encodeToString(info);
        var setup=InternetPeer.parseSetup(addCode);
        if(!setup.route().equals(route) || setup.pin().length!=32 || setup.pin()[0]!=42 ||
           !setup.host().getHostAddress().equals("192.168.1.2") || !setup.name().equals("PC-1"))
            throw new AssertionError("PC identity or route changed during import");
        info[32]=127;
        for(String invalid:new String[]{route,route+"#"+code,route+"."+encoder.encodeToString(info)}){
            try {InternetPeer.parseSetup(invalid);throw new AssertionError("Accepted invalid add code");}
            catch(IOException expected){}
        }
        System.out.println("PASS adding a PC requires a pinned route and private LAN address");
        relayFirst();
        desktopActivity();
        idleCopy();
        pairedPaths();
        long live=silentUdp(true,true), quiet=silentUdp(false,false), shared=silentUdp(false,true);
        if(live<320 || quiet<420 || live>=quiet || shared<560 || shared>=700)
            throw new AssertionError("Handoff waits: "+live+" / "+quiet+" / "+shared);
        System.out.println("PASS silent UDP with live / unknown / stalled TLS after "+live+" / "+quiet+" / "+shared+" ms");
        staggeredLoss();
        blockedStripe(false);
        blockedStripe(true);
        longHole();
        activeRoute(false);
        activeRoute(true);
        lateHead();
        lateUdpWins();
        stalledRelay(true);
        stalledRelay(false);
        try(var session=new LanSession(); var in=new PipedInputStream();
            var out=new DataOutputStream(new PipedOutputStream(in))){
            set(session,"in",new DataInputStream(in));
            set(session,"out",new ByteArrayOutputStream());
            if(!session.requestCopy(24,System.nanoTime()))throw new AssertionError();
            out.writeInt(24); // Only half the header arrives before UDP moves on.
            out.flush();
            Thread.sleep(175);
            if(session.canRequestCopy(29,System.nanoTime()) || !session.requestCopy(32,System.nanoTime()) ||
                    session.canHintCopy())
                throw new AssertionError("Failed to replace a stale request");
            out.writeInt(13);
            out.write(new byte[13]);
            picture(out,32,false);
            expect(session,32);
            if(session.awaitingCopy())throw new AssertionError("Reader still busy");

            // When the first request never started on the host, only the
            // replacement reply arrives. An additional gap must not pile up.
            if(!session.requestCopy(120,System.nanoTime()))throw new AssertionError();
            Thread.sleep(175);
            if(!session.requestCopy(240,System.nanoTime()) ||
                    session.canRequestCopy(300,System.nanoTime()+1_000_000_000L))
                throw new AssertionError("Incorrect replacement limit");
            picture(out,240,false);
            expect(session,240);

            if(!session.requestCopy(1668,System.nanoTime()))throw new AssertionError();
            set(session,"onRelay",true);
            picture(out,1668,true);
            expect(session,1668); // The sender won't provide the tail until this returns.
            picture(out,1669,false);
            expect(session,1669);
            if(session.awaitingCopy())throw new AssertionError("Undrained batch");

            set(session,"onRelay",false);
            // expect() read the records directly. In a real handoff replay
            // also clears the unused-batch history when it displays them.
            set(session,"backupBackoff",0L);
            if(!session.requestCopy(1700,System.nanoTime()))throw new AssertionError();
            set(session,"backupDelay",800_000_000L);
            picture(out,1700,false);
            session.takeCopy(1701,true); // UDP already won this race.
            long now=System.nanoTime();
            if(session.canRequestCopy(1710,now) || !session.canRequestCopy(1800,now+6_000_000_000L))
                throw new AssertionError("Slow unused batches must pause and then allow a new probe");
            set(session,"nextBackupProbe",0L);
            if(!session.requestCopy(1800,System.nanoTime()))throw new AssertionError();
            picture(out,1800,false);
            session.takeCopy(1801,true);
            now=System.nanoTime();
            if(session.canRequestCopy(1900,now+6_000_000_000L) || !session.canRequestCopy(1900,now+11_000_000_000L))
                throw new AssertionError("Repeated late batches must extend the pause");
            System.out.println("PASS late UDP, duplicate suppression, stale replacement, tagged handoff and early UDP restart before relay drain");
        }
    }
}
