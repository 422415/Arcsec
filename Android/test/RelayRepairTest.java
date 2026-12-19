package org.lanshare.viewer;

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

            // Picture 2812 paused during a 28-packet send. Silence alone
            // must not trigger retransmission of the entire unseen tail.
            byte[] large=new byte[32137];
            sendParts(host,udp,3,large,-1,0,4);
            var tail=new java.util.concurrent.FutureTask<Void>(()->{
                var feedback=new DatagramPacket(new byte[40],40);
                host.receive(feedback);
                var message=ByteBuffer.wrap(feedback.getData());
                if(message.getInt()!=3 || message.getInt()!=27)
                    throw new AssertionError("Expected a single probe for the final fragment");
                sendParts(host,udp,3,large,-1,4,28);
                return null;
            });
            new Thread(tail).start();
            frame=path.read(3,session);
            tail.get();
            if(frame==null || frame.length!=large.length+12 || path.timing.requests!=1)
                throw new AssertionError("Excess repair traffic during a paced picture");
        }
    }

    private static void blockedStripe() throws Exception {
        var local=InetAddress.getLoopbackAddress();
        try(var session=new LanSession();var host=new DatagramSocket(0,local);var udp=new DatagramSocket(0,local)){
            udp.connect(host.getLocalSocketAddress());
            udp.setSoTimeout(20);
            host.setSoTimeout(500);
            var ctor=DirectVideo.class.getDeclaredConstructor(DatagramSocket.class,byte[].class,int.class);
            ctor.setAccessible(true);
            DirectVideo path=ctor.newInstance(udp,new byte[76],1);
            path.fastRepair=true;
            path.feedback(60,44);
            if(!path.refreshFits(90_000_000L) || path.refreshFits(260_000_000L))
                throw new AssertionError("Direct refresh must have time to arrive before handoff");
            set(path,"lastRefresh",System.nanoTime()-900_000_000L);
            set(session,"backupDelay",800_000_000L);
            set(session,"nextBackupProbe",Long.MAX_VALUE);
            sendVideo(host,udp,2,new byte[8227],3);
            for(int id=3;id<=6;id++)sendVideo(host,udp,id,new byte[]{1});
            var feedback=new DatagramPacket(new byte[40],40);
            var sender=new java.util.concurrent.FutureTask<Void>(()->{
                int attempts=0;
                for(;;){
                    host.receive(feedback);
                    var message=ByteBuffer.wrap(feedback.getData());
                    if(message.getInt()!=2)continue;
                    int request=message.getInt();
                    if(request==3){attempts++;continue;}
                    if(request!=-3 || attempts!=2)throw new AssertionError("Expected two targeted retries then a refresh");
                    sendVideo(host,udp,7,java.util.HexFormat.of().parseHex(
                        "000000016742c02a95a01e0089f97016a020202800001f40000ea60078e1550000000168ce3c800000016588"));
                    return null;
                }
            });
            new Thread(sender).start();
            byte[] frame=path.read(2,session);
            sender.get();
            if(frame==null || !LanSession.independent(frame) || path.timing.frame!=7 || path.refreshRequests!=1)
                throw new AssertionError("Blocked chain did not resume at a complete IDR");
        }
    }

    // Withhold every TLS byte until a new HEVC IDR wins. Exercise both a
    // stalled first relay keyframe and a later stall during relay playback.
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
            set(session,"media",path);
            set(session,"number",first?4803:4809);
            set(session,"onRelay",true);
            if(first)set(session,"replayNext",4804);
            set(session,"in",new DataInputStream(in));
            set(session,"out",new ByteArrayOutputStream());
            path.startProbes();
            var p=new LanSession.Picture();
            var read=new java.util.concurrent.FutureTask<Void>(()->{session.read(p);return null;});
            new Thread(read).start();
            var mac=javax.crypto.Mac.getInstance("HmacSHA256");
            mac.init(new SecretKeySpec(new byte[32],"HmacSHA256"));
            for(int i=0;i<2;i++){
                var probe=new DatagramPacket(new byte[45],45);
                host.receive(probe);
                byte[] reply=probe.getData();
                if(probe.getLength()!=41 || reply[0]!=(first?4:2))throw new AssertionError("Premature return");
                reply[0]++;
                if(first)ByteBuffer.wrap(reply).putInt(9,4805);
                int n=first?13:9;
                mac.update(reply,0,n);
                mac.doFinal(reply,n);
                var response=new DatagramPacket(reply,n+32,udp.getLocalSocketAddress());
                host.send(response);
                if(i==0)host.send(response); // A replay cannot count as the second challenge.
            }
            if(first){
                var request=new DatagramPacket(new byte[40],40);
                host.receive(request);
                var bytes=ByteBuffer.wrap(request.getData());
                if(request.getLength()!=40 || bytes.getInt()!=4805 || bytes.getInt()!=-5)
                    throw new AssertionError("Wrong UDP return boundary");
            }
            int hevc=0x01000000;
            byte[] idr=java.util.HexFormat.of().parseHex(
                    "0000000140010c01ffff21600000030090000003000003007bac09"+
                    "0000000142010121600000030090000003000003007ba003c0801107cb96b4a421192e30142020202080000003008000001e04"+
                    "000000014401c1f7c0cc90000000012601af0a60fa");
            if(first)sendParts(host,udp,4810,new byte[]{0,0,1,2,1},-1,0,1,hevc);
            sendParts(host,udp,4811,idr,-1,0,1,hevc);
            read.get(2,java.util.concurrent.TimeUnit.SECONDS);
            if(!p.udp || !p.hevc || p.id!=4811)throw new AssertionError("Did not bypass the stalled relay");
            if(first){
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
            session.read(p);
            if(!p.udp || p.id!=2 || p.data[0]!=2)throw new AssertionError("Lost in-flight UDP");
            out.writeInt(2);out.writeInt(13);out.write(record);
            out.writeInt(1);out.writeLong(0);out.writeByte(3);out.flush();
            session.read(p);
            if(p.udp || p.id!=3 || p.data[0]!=3 || path.copyWins!=0)
                throw new AssertionError("Replayed the duplicate or broke relay framing");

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
            out.writeInt(0x80000000|idr.length);out.writeLong(0);out.write(idr);out.flush();
            session.read(p);
            if(p.id!=4 || p.udp)throw new AssertionError("Lost tagged repair");
            session.read(p);
            if(p.id!=12 || p.udp || path.abandoned!=7 || path.restarts!=1)
                throw new AssertionError("Incorrect relay restart sequence");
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
        staggeredLoss();
        blockedStripe();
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
