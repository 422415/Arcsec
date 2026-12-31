package org.arcsec.viewer;

import java.io.*;
import java.net.*;
import java.nio.ByteBuffer;
import java.security.*;
import java.util.*;
import java.util.concurrent.Future;
import javax.crypto.*;
import javax.crypto.spec.*;

// LNI3 carries the normal frame record over authenticated UDP fragments.
// The session's TLS reader stays at the next relay record boundary.
final class DirectVideo implements Closeable {
    static final int WINDOW=24;
    private static final long HANDOFF_NS=320_000_000L;
    private static final int HEADER=12, TAG=16;
    private final int packetSize,payload;
    final boolean iroh;
    private static final int COOKIE=0x2112a442, STRIPE_SIZE=12;
    private static final int REFRESH_REQUEST=-3, BUFFERED_PICTURE=-4, RETURN_REQUEST=-5, HANDOFF_REPAIR=-6;
    private final DatagramSocket udp;
    private final byte[] buffer,plain;
    private final DatagramPacket packet;
    private final Map<Integer,Picture> pending=new HashMap<>();
    // Same 24-picture window as accept(). A slot belongs to one picture
    // until that picture is consumed, including when it arrives via TLS.
    private final long[] repairAfter=new long[WINDOW];
    private final int[] requested=new int[WINDOW];
    private int newest;
    private long batchAfter,wholeAfter;
    private final Mac feedback, repair;
    private final Cipher aes;
    private final SecretKeySpec videoKey;
    final String route;
    int repairs, recovered, receiptRepeats;
    boolean fastRepair,hevc,quickHandoff;
    private boolean returning;
    int wholeRequests,copyRequests,copyWins,copyDeferrals,aheadRequests,aheadReady;
    int selective,refreshRequests,restarts,abandoned,reused,handoffWins;
    private int restartAt;
    private long lastRefresh;
    private long framePeriod,roundTrip;
    private int socketTimeout=20;
    private long lastComplete, silenceDeadline;
    private boolean moving;
    private byte[] lastArrival;
    long datagramBytes, parityBytes;
    private KernelReceiver kernel;
    private long previousStamp,clockOffset;
    private long probeSent,probeAfter,restoredAt;
    private int restoredPictures;
    Diagnostics probes;
    private long sampleAfter,echoThrough;
    private boolean confirmed;
    private int replies;
    private int probeBoundary,returnBoundary,handoffArrival;
    private long lastValidUdp;
    private boolean waitingForUdp,awaitingVideo;
    private long replayUntil;
    long datagrams,stamped;
    Timing timing;

    // Numeric samples only. Keep the data buffer and the session keys out of the log.
    static final class Timing {
        final long started=System.nanoTime();
        int frame,parts,ahead,requests,recovered;
        boolean fromRelay;
        long gap,outside,wait,process,first,assembly,fragmentGap,queued;
        long kernelGap=-1,kernelAtWait=-1,kernelAge=-1,kernelGapEnd;
    }

    private static Mac mac(byte[] offer) throws GeneralSecurityException {
        Mac m=Mac.getInstance("HmacSHA256");
        m.init(new SecretKeySpec(offer,12,32,"HmacSHA256"));
        return m;
    }

    private DirectVideo(DatagramSocket udp,byte[] offer,int path) throws GeneralSecurityException {
        this.udp=udp;
        iroh=path==3;
        packetSize=iroh?1120:1200;
        payload=packetSize-HEADER-TAG;
        buffer=new byte[packetSize+1];
        plain=new byte[payload];
        packet=new DatagramPacket(buffer,buffer.length);
        feedback=mac(offer);
        repair=mac(offer);
        aes=Cipher.getInstance("AES/GCM/NoPadding");
        videoKey=new SecretKeySpec(offer,44,32,"AES");
        route=iroh?"iroh datagrams":path==1?"public mapping":"local network";
    }

    private static void put(ByteBuffer b,InetAddress address,int port){
        b.put(address.getAddress()).putShort((short)port);
    }

    private static InetSocketAddress endpoint(byte[] data,int off) throws IOException {
        InetAddress ip=InetAddress.getByAddress(Arrays.copyOfRange(data,off,off+4));
        int port=ByteBuffer.wrap(data).getShort(off+4)&65535;
        return new InetSocketAddress(ip,port);
    }

    // RFC 8489 Binding. Accept only the response to this socket's request.
    private static void discover(DatagramSocket socket,ByteBuffer candidates,boolean allowLocal) throws IOException {
        Inet4Address server=null;
        for(InetAddress ip:InetAddress.getAllByName("stun.cloudflare.com"))
            if(ip instanceof Inet4Address){server=(Inet4Address)ip;break;}
        if(server==null)throw new UnknownHostException();
        var target=new InetSocketAddress(server,3478);
        // Keep the bound video socket unconnected throughout discovery.
        // A disconnect after STUN can change its binding before the PC's
        // challenge arrives. Use a separate route lookup for the LAN IP.
        InetAddress local=null;
        if(allowLocal)try(var route=new DatagramSocket(null)){
            route.connect(target);
            local=route.getLocalAddress();
        }
        byte[] tx=new byte[12];new SecureRandom().nextBytes(tx);
        byte[] request=ByteBuffer.allocate(20).putInt(0x00010000).putInt(COOKIE).put(tx).array();
        var binding=new DatagramPacket(request,request.length,target);
        var response=new DatagramPacket(new byte[1024],1024);
        socket.setSoTimeout(400);
        socket.send(binding);
        try{socket.receive(response);}
        catch(SocketTimeoutException lost){
            socket.send(binding);
            socket.receive(response);
        }
        if(!target.equals(response.getSocketAddress()) || response.getLength()<20)return;
        ByteBuffer b=ByteBuffer.wrap(response.getData(),0,response.getLength());
        if(b.getShort()!=0x101 || (b.getShort()&65535)!=response.getLength()-20 || b.getInt()!=COOKIE)return;
        for(byte v:tx)if(b.get()!=v)return;
        while(b.remaining()>=4){
            int type=b.getShort()&65535, length=b.getShort()&65535, padded=(length+3)&~3;
            if(padded>b.remaining())return;
            if(type==32 && length==8 && b.getShort(b.position())==1){
                b.getShort();
                short port=(short)(b.getShort()^(COOKIE>>>16));
                candidates.putInt(b.getInt()^COOKIE).putShort(port);
                if(local instanceof Inet4Address && local.isSiteLocalAddress())
                    put(candidates,local,socket.getLocalPort());
                return;
            }
            b.position(b.position()+padded);
        }
    }

    static DirectVideo open(DataInputStream in,OutputStream out,boolean allowLocal,boolean tryIroh,Diagnostics log)
            throws IOException {
        try(var attempt=new Candidate()){
            attempt.gather(allowLocal);
            attempt.tryIrohNext=tryIroh;
            out.write(attempt.candidates.array());
            in.readFully(attempt.offer);
            if(attempt.offered()){
                boolean ready=attempt.verify();
                DirectVideo result=attempt.finish(in.readUnsignedByte(),ready);
                if(result!=null)return result;
            }
            log.directFailure(attempt.failure);
            return null;
        }
    }

    static DirectVideo openIroh(DataInputStream in,OutputStream out,Socket tcp,Diagnostics log)
            throws IOException {
        try(var attempt=new Candidate()){
            var loopback=InetAddress.getByAddress(new byte[]{127,0,0,1});
            attempt.gatherLan(loopback,loopback);
            int port=attempt.closed?0:InternetPeer.media(tcp.getPort(),tcp.getLocalPort(),attempt.socket.getLocalPort());
            out.write(port>1023?1:0);
            if(port<=1023){log.event("Phone iroh datagrams unavailable");return null;}
            in.readFully(attempt.offer);
            if(attempt.offer[5]!=3){log.event("PC iroh datagrams unavailable");return null;}
            // Only the native bridge for this TLS stream can supply the port.
            put(ByteBuffer.wrap(attempt.offer),loopback,port);
            attempt.iroh=true;
            attempt.failure="no iroh challenge received";
            boolean ready=attempt.verify();
            DirectVideo result=attempt.finish(in.readUnsignedByte(),ready);
            if(result==null)log.event("iroh datagrams failed · "+attempt.failure);
            return result;
        }
    }

    // Initial setup and a fresh attempt during relay playback use the same
    // endpoint restrictions, challenge check and per-attempt session keys.
    static final class Candidate implements Closeable {
        private volatile DatagramSocket socket;
        private InetAddress lanHost;
        private boolean iroh;
        private boolean tryIrohNext;
        private volatile boolean closed;
        final byte[] offer=new byte[76];
        final ByteBuffer candidates=ByteBuffer.allocate(12);
        volatile String failure="phone UDP socket unavailable";

        // A saved LAN connection already knows both private addresses. Bind
        // to the same interface as TLS and offer only this socket, without STUN.
        void gatherLan(InetAddress local,InetAddress host){
            lanHost=host;
            try{
                var s=new DatagramSocket(new InetSocketAddress(local,0));
                socket=s;
                if(closed){s.close();return;}
                s.setReceiveBufferSize(1024*1024);
                put(candidates,local,s.getLocalPort());
            }catch(IOException | SecurityException unavailable){close();}
        }

        void gather(boolean allowLocal){
            try {
                var s=new DatagramSocket();
                socket=s;
                if(closed){s.close();return;}
                s.setReceiveBufferSize(1024*1024);
                failure="phone STUN socket error";
                discover(s,candidates,allowLocal);
                failure=candidates.getInt(0)==0?"phone STUN reply missing IPv4 mapping":"PC declined offer";
            }catch(UnknownHostException dns){failure="phone STUN IPv4 lookup failed";}
            catch(SocketTimeoutException timeout){failure="phone STUN timed out";}
            catch(IOException | SecurityException unavailable){Arrays.fill(candidates.array(),(byte)0);}
        }

        boolean offered() throws IOException {
            if(endpoint(offer,0).getPort()!=0){
                failure="phone saw no challenge";
                return true;
            }
            if(candidates.getInt(0)!=0 && lanHost==null){
                switch(offer[75]){
                    case 1: failure="PC STUN mapping unavailable";break;
                    case 2: failure="PC mapping is not public";break;
                    case 3: failure="phone mapping rejected by PC";break;
                    case 4: failure="PC video encryption unavailable";break;
                }
            }
            return false;
        }

        boolean verify(){
            try{
                boolean answered=socket!=null && check(socket,offer,candidates.array(),lanHost,this);
                if(answered)failure="challenge answered, PC did not confirm";
                return answered;
            }catch(IOException | GeneralSecurityException | SecurityException unavailable){
                if(!closed)failure="phone UDP verification error";
                return false;
            }
        }

        DirectVideo finish(int path,boolean ready) throws IOException {
            if((path&128)!=0){
                failure+=((path&1)==0?" · PC saw no valid knock":" · PC verified knock")+
                    ((path&2)!=0?" and learned new mapping":"")+
                    ((path&4)!=0?" · PC rejected packet":"")+((path&8)!=0?" · PC socket error":"");
                return null;
            }
            if(path==0)return null;
            if(!ready || closed || path>3 || (path==3)!=iroh)throw new IOException("Invalid UDP path decision.");
            try {
                DirectVideo result=new DirectVideo(socket,offer,lanHost==null || iroh?path:2);
                result.kernel=KernelReceiver.open(socket,result.buffer);
                socket=null;
                return result;
            }catch(GeneralSecurityException unavailable){throw new IOException("Video encryption unavailable.",unavailable);}
        }

        public void close(){
            closed=true;
            DatagramSocket s=socket;
            if(s!=null)s.close();
            Arrays.fill(offer,(byte)0);
        }
    }

    private static boolean check(DatagramSocket socket,byte[] offer,byte[] mine,InetAddress lanHost,Candidate attempt)
            throws IOException,GeneralSecurityException {
        var external=endpoint(offer,0);
        if(lanHost==null) LanSession.relayAddress(external.getAddress().getHostAddress()+":"+external.getPort());
        else if(!lanHost.equals(external.getAddress()) || external.getPort()<=1023)return false;
        var lan=endpoint(offer,6);
        boolean shared=lanHost==null && lan.getPort()>1023 && lan.getAddress().isSiteLocalAddress()
            && endpoint(mine,6).getAddress().isSiteLocalAddress()
            && external.getAddress().equals(endpoint(mine,0).getAddress())
            && ((ByteBuffer.wrap(mine).getInt(6)^ByteBuffer.wrap(offer).getInt(6))>>>8)==0;
        Mac m=mac(offer);
        byte[] knock=new byte[36];
        m.update(knock,0,4);m.doFinal(knock,4);
        byte[] challenge=new byte[49];
        var p=new DatagramPacket(challenge,challenge.length);
        // On a matching public mapping and private subnet the PC tries
        // LAN for 150 ms. Allow for the offer in flight, then use iroh.
        // Public-only paths and retries keep their full verification time.
        boolean quick=shared && attempt.tryIrohNext;
        socket.setSoTimeout(quick?40:130);
        long end=System.nanoTime()+(quick?280L:shared?1650L:950L)*1_000_000,knockAt=0;
        while(System.nanoTime()<end){
            long now=System.nanoTime();
            if(now>=knockAt){
                if(shared)socket.send(new DatagramPacket(knock,knock.length,lan));
                if(!quick)socket.send(new DatagramPacket(knock,knock.length,external));
                knockAt=now+(quick?35_000_000L:120_000_000L);
            }
            p.setLength(challenge.length);
            try{socket.receive(p);}catch(SocketTimeoutException timeout){continue;}
            // Some NATs assign a different source port for this peer.
            boolean fromPeer=lanHost!=null?external.equals(p.getSocketAddress()):
                p.getPort()>1023 && external.getAddress().equals(p.getAddress());
            if(p.getLength()!=48){attempt.failure="phone rejected challenge length";continue;}
            if(!fromPeer && !(shared && lan.equals(p.getSocketAddress()))){
                attempt.failure="phone rejected challenge source";continue;
            }
            m.update(challenge,0,16);
            if(!MessageDigest.isEqual(m.doFinal(),Arrays.copyOfRange(challenge,16,48))){
                attempt.failure="phone rejected challenge authentication";continue;
            }
            System.arraycopy(challenge,0,challenge,1,16);
            challenge[0]=1;
            m.update(challenge,0,17);m.doFinal(challenge,17);
            socket.connect(p.getSocketAddress());
            socket.setSoTimeout(20);
            socket.send(new DatagramPacket(challenge,challenge.length));
            return true;
        }
        return false;
    }

    // An all-ones fragment asks for the missing picture in one round trip.
    private void request(int number,int fragment) throws IOException {
        byte[] bytes=new byte[40];
        ByteBuffer.wrap(bytes).putInt(number).putInt(fragment);
        repair.update(bytes,0,8);
        try{repair.doFinal(bytes,8);}catch(ShortBufferException error){throw new IOException(error);}
        udp.send(new DatagramPacket(bytes,bytes.length));
    }

    // The single picture reader sends these immediately after validating the
    // entire record. Decoder progress continues independently on pinned TLS.
    void arrived(int id,boolean shared) throws IOException {
        byte[] bytes=new byte[37];
        // A request for a slow tail can race the original packets. Signal
        // loss only for parity recovery or a repair with a successor in hand.
        boolean loss=timing.recovered>0 || (timing.requests>0 && newest>id);
        sendReceipt(bytes,id,(loss?1:0)|(shared?2:0));
    }

    void relayArrived(int id) throws IOException {
        sendReceipt(new byte[37],id,0);
    }

    // Before the first signed boundary, even an authentic late original
    // could acknowledge a picture ahead of the ordered RESUME_RELAY.
    void handoffArrived(int id) throws IOException {
        if(probeBoundary==0)handoffArrival=id;
        else if(id<=probeBoundary)relayArrived(id);
    }

    private void sendReceipt(byte[] bytes,int id,int flags) throws IOException {
        ByteBuffer.wrap(bytes).putInt(id).put((byte)flags);
        feedback.update(bytes,0,5);
        try{feedback.doFinal(bytes,5);}catch(ShortBufferException error){throw new IOException(error);}
        lastArrival=bytes;
        sendArrival();
    }

    private void sendArrival(){
        try{udp.send(new DatagramPacket(lastArrival,lastArrival.length));}
        catch(IOException unavailable){ /* The decoder also acknowledges on TLS. */ }
    }

    int cachedAfter(int next){
        // Advertise only complete records. Keep assembling in-flight packets
        // until the first usable relay picture arrives.
        int mask=0;
        for(var entry:pending.entrySet()){
            int offset=entry.getKey()-next;
            if(offset>0 && offset<WINDOW && entry.getValue().complete!=0)mask|=1<<offset;
        }
        return mask;
    }

    void startHandoff(int next,boolean settleIfSilent){
        startProbes();
        replayUntil=0;
        waitingForUdp=true;
        awaitingVideo=settleIfSilent;
        if(probes!=null)probes.handoffStarted(next,lastValidUdp);
    }

    // Before pause() sees the first regular relay picture we may already
    // be playing ordered repairs. Small replies alone can still beat video.
    void replayDelivered(long now){
        replayUntil=now+200_000_000L;
    }

    boolean playingRepairs(long now){
        return awaitingVideo && replayUntil!=0 && now<replayUntil;
    }

    private void validUdp(long now){
        lastValidUdp=now;
        if(!waitingForUdp)return;
        waitingForUdp=false;
        if(probes!=null)probes.handoffTraffic(now);
        // A challenge sent into the outage may never get a reply. Shorten
        // only its first retry. Traffic itself counts as neither proof.
        if(probeSent!=0 && probeBoundary==0 && !confirmed)
            probeAfter=Math.min(probeAfter,probeSent+75_000_000L);
    }

    private void startProbes(){
        probeSent=0;
        sampleAfter=echoThrough=0;
        confirmed=false;
        replies=probeBoundary=returnBoundary=handoffArrival=0;
        // Even on a repeat outage, race the first relay picture immediately.
        probeAfter=System.nanoTime();
    }

    void pause(int next){
        pending.entrySet().removeIf(e->e.getKey()<=next || (returnBoundary==0 && e.getValue().complete==0));
        Arrays.fill(repairAfter,0);
        Arrays.fill(requested,0);
        if(!earlyReturn())newest=restartAt=0;
        batchAfter=wholeAfter=0;
        silenceDeadline=lastComplete=0;
        framePeriod=roundTrip=0;
        moving=false;
        lastArrival=null;
        previousStamp=clockOffset=0;
        if(returnBoundary==0){
            startProbes();
            // Discourage rapid switching only once relay video is usable.
            if(restoredAt!=0 && probeAfter-restoredAt<5_000_000_000L)probeAfter+=3_000_000_000L;
            // Small UDP echoes can still get through while video is lost.
            // Keep playing a working relay before challenging the route.
            // nextProbeDelay releases this hold if relay pictures stall.
            else if(awaitingVideo)probeAfter+=350_000_000L;
        }
    }

    byte[] takeBuffered(int id) throws IOException {
        Picture p=pending.get(id);
        if(p==null || p.complete==0)throw new IOException("Missing buffered relay picture.");
        reused++;
        recovered+=p.recovered;
        return p.data;
    }

    // A tagged backup or an older host's full replay may supply a record
    // that was already cached. Release that copy even on a long relay leg.
    void replayed(int id){pending.remove(id);}

    private void challenge(long now,int type) throws IOException {
        byte[] query=new byte[41];
        ByteBuffer.wrap(query).put((byte)type).putLong(now);
        repair.update(query,0,9);
        try{repair.doFinal(query,9);}catch(ShortBufferException error){throw new IOException(error);}
        udp.send(new DatagramPacket(query,query.length));
        sampleAfter=now+50_000_000L;
    }

    private boolean authentic(int type,int length){
        if(packet.getLength()!=length+32 || buffer[0]!=type)return false;
        repair.update(buffer,0,length);
        return MessageDigest.isEqual(repair.doFinal(),Arrays.copyOfRange(buffer,length,length+32));
    }

    // Time the second challenge from the first send, allowing for its RTT.
    private void nextChallenge(long sent,long now){
        if(probes==null)return;
        long rtt=now-sent;
        if(rtt<=150_000_000L)probeAfter=sent+(rtt<=80_000_000L?75_000_000L:150_000_000L);
    }

    // A sample can prompt a retry but never count as a recovery challenge.
    private boolean echo(long now){
        if(!authentic(3,9))return false;
        long sent=ByteBuffer.wrap(buffer).getLong(1);
        if(now>=sent && now-sent<=700_000_000L){
            if(sent==probeSent && probeSent!=0){
                confirmed=true;
                if(replies==0)nextChallenge(sent,now);
                else if(probes!=null && now-sent<=150_000_000L)probeAfter=now;
            }else if(probeSent!=0 && sent>probeSent && !confirmed && replies==0 && now-sent<=80_000_000L){
                // The first challenge can reach Windows before RESUME_RELAY.
                probeAfter=Math.min(probeAfter,probeSent+150_000_000L);
            }
            if(probes!=null && sent>echoThrough){
                echoThrough=sent;
                validUdp(now);
                probes.udpPulse(now,now-sent);
            }
        }
        return true;
    }

    // Two different challenges must confirm the same frozen UDP sequence.
    // A late original can still win replay but cannot finish the return.
    private void handoffReply(int next,long now) throws IOException {
        if(probeSent==0 || now-probeSent>700_000_000L || !authentic(5,13) ||
                ByteBuffer.wrap(buffer).getLong(1)!=probeSent)return;
        if(probes!=null)probes.udpPulse(now,now-probeSent);
        long sent=probeSent;
        probeSent=0;
        int boundary=ByteBuffer.wrap(buffer).getInt(9);
        if(boundary<=0)return;
        validUdp(now);
        if(handoffArrival!=0){
            if(handoffArrival==next-1 && handoffArrival<=boundary)relayArrived(handoffArrival);
            handoffArrival=0;
        }
        if(boundary==probeBoundary && ++replies>=2){
            if(playingRepairs(now)){
                // A second challenge was already in flight. Require a fresh
                // reply once the relay stalls. Never hold up a relay read.
                replies=1;
                probeAfter=replayUntil;
                return;
            }
            request(boundary,RETURN_REQUEST);
            returnBoundary=boundary;
            replies=0;
        }else{
            // Only the first fresh boundary reply can request the missing
            // reference. A later buffered picture must actually need it.
            if(probeBoundary==0 && now-sent<=150_000_000L && next<boundary &&
                    restartAt<=next && bufferedAfter(next)>0){
                request(next,HANDOFF_REPAIR);
                wholeRequests++;
            }
            probeBoundary=boundary;
            replies=1;
            nextChallenge(sent,now);
        }
    }

    boolean earlyReturn(){return returnBoundary!=0;}
    boolean newDirectPicture(){return earlyReturn() && timing.frame>returnBoundary;}
    long nextProbeDelay(long waitingSince){
        // End the hold if playback on this relay also stalls. Keep the
        // normal spacing and both proofs once a challenge is outstanding.
        long now=System.nanoTime();
        long due=probes==null?probeAfter:Math.min(probeAfter,sampleAfter);
        if(probeSent==0 && replies==0){
            // Only shorten the initial hold when a full UDP round trip
            // fits inside this missing relay picture. Both challenges
            // still have to pass before the phone can request a return.
            boolean fresh=hevc && probes!=null && probes.freshUdpEcho(waitingSince,now);
            long limit=waitingSince+(fresh?85_000_000L:200_000_000L);
            due=Math.min(due,limit);
            if(now>=limit)probeAfter=Math.min(probeAfter,now);
        }
        return Math.max(0,due-now);
    }

    // Only the video reader touches this socket's receive queue and the repair MAC.
    boolean routeReady(){
        long now=System.nanoTime();
        if(now<probeAfter && (probes==null || now<sampleAfter))return false;
        try{
            if(probeSent!=0 || probes!=null){
                if(kernel==null)udp.setSoTimeout(1);
                try{
                    // Old video fragments may still be queued from the outage.
                    for(int i=0;i<64;i++){
                        if(kernel!=null){
                            int n=kernel.receive(0);
                            if(n<0)break;
                            packet.setLength(n);
                        }else{
                            packet.setLength(buffer.length);
                            udp.receive(packet);
                        }
                        echo(System.nanoTime());
                        if(probes==null && confirmed)break;
                    }
                }catch(SocketTimeoutException noReply){ /* Stay on the relay. */ }
                finally{if(kernel==null){udp.setSoTimeout(20);socketTimeout=20;}}
            }
            // Two distinct authenticated recovery challenges are still
            // required. Fast replies can shorten the wait between them.
            now=System.nanoTime();
            boolean evaluate=now>=probeAfter;
            if(evaluate)probeAfter=now+300_000_000L;
            if(evaluate && probeSent!=0){
                replies=confirmed?replies+1:0;
                confirmed=false;
                if(replies>=2){
                    replies=0;
                    probeSent=0;
                    probeAfter=now+2_500_000_000L;
                    return true;
                }
            }
            challenge(now,2);
            if(evaluate)probeSent=now;
        }catch(IOException unavailable){
            confirmed=false;
            replies=0;
            probeSent=0;
            sampleAfter=probeAfter=now+300_000_000L;
        }
        return false;
    }

    void beginReturn(){
        returning=true;
        if(!earlyReturn())pending.clear();
    }

    void resume(){
        // Keep fragments received while the ordered switch marker was in flight.
        if(earlyReturn())pending.keySet().removeIf(id->id<=returnBoundary);
        probeSent=0;
        probeBoundary=returnBoundary=replies=0;
        returning=false;
        restoredPictures=0;
        restoredAt=System.nanoTime();
    }

    // Once the restored path has actually delivered two seconds of 60 fps
    // video, a new outage can use the ordinary relay hold. Echoes and
    // backup pictures cannot retire the rapid-switch penalty.
    void directPicture(){
        if(restoredAt!=0 && ++restoredPictures==120)restoredAt=0;
    }

    private static final class Picture {
        final byte[] data;
        final BitSet have=new BitSet();
        final int count,stripes;
        byte[][] parity;
        int received,recovered;
        private long[] retryAt;
        private long lastRetry;

        // Parity follows the last data packet. Either that or a newer
        // picture proves the sender has already sent the tail.
        int sentThrough(boolean newer){
            return newer || parity!=null ? count : have.length();
        }

        // The host sends at most two repairs per fragment. Visit all the
        // holes in a large picture before spending another trip on the first.
        int nextRepair(int start,int limit,long now){
            for(int i=have.nextClearBit(start);i<limit;i=have.nextClearBit(i+1))
                if(retryAt==null || retryAt[i]==0 || now>=retryAt[i])return i;
            return limit;
        }

        void markRepair(int i,long now){
            if(retryAt==null)retryAt=new long[count];
            if(retryAt[i]==0)retryAt[i]=now+80_000_000L;
            else{
                retryAt[i]=Long.MAX_VALUE;
                lastRetry=now;
            }
        }

        boolean repairsExhausted(){
            return lastRetry!=0 && nextRepair(0,count,Long.MAX_VALUE-1)==count;
        }
        long firstFragment,lastFragment,maxGap,complete;
        Picture(int size,int count,int stripes){
            data=new byte[size];this.count=count;this.stripes=stripes;
        }

        void recover(int stripe,int payload){
            byte[] xor=parity[stripe];
            if(xor==null)return;
            int missing=-1;
            for(int j=stripe;j<count;j+=stripes){
                if(have.get(j))continue;
                if(missing!=-1)return;
                missing=j;
            }
            if(missing==-1)return;
            // Only authenticated data and parity from this picture reach here.
            for(int j=stripe;j<count;j+=stripes){
                if(j==missing)continue;
                int start=j*payload, n=Math.min(payload,data.length-start);
                for(int k=0;k<n;k++)xor[k]^=data[start+k];
            }
            int start=missing*payload;
            System.arraycopy(xor,0,data,start,Math.min(payload,data.length-start));
            have.set(missing);
            received++;
            recovered++;
        }
    }

    private int accept(int next,long arrived) throws IOException {
        int n=packet.getLength();
        if(n<=HEADER+TAG || n>packetSize)return 0;
        ByteBuffer b=ByteBuffer.wrap(buffer);
        int id=b.getInt(), size=b.getInt(), i=b.getInt();
        if(size<13 || size>LanSession.MAX_FRAME+57)return 0;
        int count=(size+payload-1)/payload, stripes=(count+STRIPE_SIZE-1)/STRIPE_SIZE;
        boolean fec=i<0;
        if(fec ? count<2 || ~i>=stripes || n!=packetSize :
                i>=count || n!=HEADER+TAG+Math.min(payload,size-i*payload))return 0;
        // Socket traffic includes late parity for pictures already released.
        datagramBytes+=n;
        if(fec)parityBytes+=n;
        if(id<next || id-next>=WINDOW)return 0;
        Picture picture=pending.get(id);
        if(picture!=null && (picture.data.length!=size || picture.received==count ||
           (fec ? picture.parity!=null && picture.parity[~i]!=null : picture.have.get(i))))return 0;
        try{
            aes.init(Cipher.DECRYPT_MODE,videoKey,new GCMParameterSpec(128,buffer,0,HEADER));
            aes.updateAAD(buffer,0,HEADER);
            int bytes=aes.doFinal(buffer,HEADER,n-HEADER,plain,0);
            if(picture==null){
                picture=new Picture(size,count,stripes);
                picture.firstFragment=arrived;
                pending.put(id,picture);
            }else picture.maxGap=Math.max(picture.maxGap,arrived-picture.lastFragment);
            picture.lastFragment=arrived;
            if(fec){
                if(picture.parity==null)picture.parity=new byte[stripes][];
                picture.parity[~i]=plain.clone();
            }else{
                System.arraycopy(plain,0,picture.data,i*payload,bytes);
                picture.have.set(i);
                picture.received++;
            }
            if(picture.parity!=null)picture.recover(fec?~i:i%stripes,payload);
            if(picture.received==count)picture.complete=System.nanoTime();
            return id;
        }catch(AEADBadTagException invalid){return 0;}
        catch(GeneralSecurityException error){throw new IOException("Could not decrypt video.",error);}
    }

    void recordArrival(long arrived,long wait,long stamp,long wall){
        datagrams++;
        long gap=-1;
        if(stamp!=0){
            stamped++;
            // SO_TIMESTAMPNS is realtime. Only compare adjacent kernel times
            // and use wall time for age. Discard pairs across clock changes.
            long offset=wall-arrived;
            if(clockOffset==0 || Math.abs(offset-clockOffset)<5_000_000L){
                long age=wall-stamp;
                if(age>=-1_000_000L && age<3_000_000_000L)
                    timing.kernelAge=Math.max(timing.kernelAge,Math.max(0,age));
                if(previousStamp!=0 && stamp>=previousStamp)gap=stamp-previousStamp;
            }
            clockOffset=offset;
        }
        previousStamp=stamp;
        if(gap>timing.kernelGap){
            timing.kernelGap=gap;
            timing.kernelGapEnd=arrived-Math.max(0,wall-stamp);
        }
        if(wait>timing.wait){
            timing.wait=wait;
            timing.kernelAtWait=gap;
        }
    }

    // The host sends its last receipt delay and rate in the authenticated
    // picture header. Zero means no measurement yet. Smooth occasional spikes.
    void feedback(int fps,int ackMs){
        framePeriod=fps>0?1_000_000_000L/fps:0;
        if(ackMs==0)return;
        long sample=Math.min(ackMs,160)*1_000_000L;
        roundTrip=roundTrip==0?sample:(7*roundTrip+sample)/8;
    }

    private long backupWait(boolean later,boolean partial){
        if(!later && !partial && !moving)return 210_000_000L;
        if(roundTrip==0 || framePeriod==0)return later?40_000_000L:partial?80_000_000L:60_000_000L;
        if(later)return Math.max(24_000_000L,Math.min(40_000_000L,roundTrip*2/3));
        long wait=2*framePeriod+roundTrip/3;
        return Math.max(45_000_000L,Math.min(partial?80_000_000L:60_000_000L,wait));
    }

    // Silence alone is weak evidence of a lost picture on mobile links.
    // Give a healthy burst time to arrive. A later picture proves a hole
    // and bypasses both the silence delay and the unused-reply penalty.
    long backupWait(boolean later,boolean partial,long backoff,long delay){
        long wait=backupWait(later,partial);
        // Avoid queueing stale video on a relay that usually loses the
        // race. Recheck on a real stall, so it can earn its way back.
        if(slowRoute(delay))
            return Math.max(wait,later?90_000_000L:160_000_000L);
        if(later || (!moving && !partial))return wait;
        if(moving && framePeriod<=20_000_000L){
            if(!partial)wait=Math.max(wait,70_000_000L);
            return Math.min(wait+backoff,partial?76_000_000L:90_000_000L);
        }
        return wait+backoff;
    }

    private boolean slowRoute(long delay){
        return delay>=Math.max(160_000_000L,roundTrip*3);
    }

    // Use the inactive path only as evidence about an unconfirmed gap.
    // A simultaneous radio pause can release old TLS probes in a burst.
    long pairedWait(boolean partial,long wait,long backoff,long delay,long since,long now){
        if(backoff>=24_000_000L && !probes.liveRelay(since,now))return Math.max(wait,160_000_000L);
        if(!partial && backoff==0 && delay>0 && delay<=80_000_000L &&
                framePeriod<=20_000_000L && probes.recoveredRelay(since,now))
            return backupWait(false,false);
        return wait;
    }

    // Keep several repairs in flight on the same socket, but only read()
    // releases pictures to the decoder, strictly in reference order.
    private void repairGaps(int next,long now,long headAdvance,int lookahead) throws IOException {
        if(now<batchAfter || newest<next)return;
        int budget=8;
        for(int offset=0;offset<=Math.min(lookahead,newest-next) && budget>0;offset++){
            int id=next+offset,slot=id%WINDOW;
            Picture p=pending.get(id);
            if(p!=null && p.received==p.count)continue;
            // Allow reordering and parity to fill the hole first. Spend only
            // one round on a future picture until it reaches the head.
            if(repairAfter[slot]==0)
                repairAfter[slot]=(p==null?now:p.firstFragment)+(id<newest?6_000_000L:12_000_000L);
            // A second hole can appear while a previous fragment is being
            // retried. Don't let that retry's 80 ms timer block a first NACK.
            if(fastRepair && offset==0 && p!=null){
                int sentThrough=p.sentThrough(id<newest);
                if(sentThrough>p.received && p.nextRepair(0,sentThrough,Long.MIN_VALUE)<sentThrough)
                    repairAfter[slot]=Math.min(repairAfter[slot],p.firstFragment+6_000_000L);
            }
            // The PC can be sending at 30 Hz on a 120 Hz session. With just
            // the final packet absent, waiting for the next picture or a full
            // RTT before asking adds another frame of delay. Allow two slots
            // of quiet first. New data or parity cancels this early request.
            boolean shortTail=offset==0 && fastRepair && hevc && moving && id==newest &&
                    requested[slot]==0 && framePeriod>0 && framePeriod<=9_000_000L &&
                    roundTrip>=25_000_000L && roundTrip<=90_000_000L && p!=null &&
                    p.count<=8 && p.received==p.count-1 && !p.have.get(p.count-1);
            if(shortTail)repairAfter[slot]=p.lastFragment+2*framePeriod;
            // Only advance the retry clock for the confirmed blocking
            // fragment. The two-request limit and global batch budget stand.
            long due=offset==0?now+headAdvance:now;
            if(due<repairAfter[slot] || (offset>0 && requested[slot]>0))continue;
            int sent=0;
            boolean more=false;
            if(p==null){
                if(requested[slot]>=2)continue;
                // A higher authenticated id proves the entire picture is absent.
                if(fastRepair && requested[slot]==0){
                    if(budget<8 || (offset>0 && now<wholeAfter))continue;
                    request(id,-1);
                    wholeRequests++;
                    wholeAfter=now+40_000_000L;
                    budget=0;
                }else{
                    request(id,0);
                    budget--;
                }
                sent=1;
            }else{
                long quiet=roundTrip==0?80_000_000L:Math.max(28_000_000L,Math.min(80_000_000L,roundTrip));
                int limit=p.sentThrough(id<newest);
                boolean paused=shortTail || now-p.lastFragment>=quiet;
                if(paused && !fastRepair)limit=p.count;
                int allowance=offset==0?budget:Math.min(4,budget);
                int i=p.nextRepair(0,limit,due);
                while(i<limit && sent<allowance){
                    request(id,i);
                    p.markRepair(i,now);
                    sent++;
                    i=p.nextRepair(i+1,limit,due);
                }
                more=i<limit;
                // Silence can be pacing even within one stripe. Probe just
                // the last packet until the sender's progress is confirmed.
                if(paused && limit<p.count && sent<allowance && p.nextRepair(p.count-1,p.count,due)<p.count){
                    request(id,p.count-1);
                    p.markRepair(p.count-1,now);
                    sent++;
                }
                budget-=sent;
            }
            if(sent>0){
                if(offset>0)aheadRequests++;
                requested[slot]+=sent;
                repairAfter[slot]=now+(more?8_000_000L:80_000_000L);
            }
        }
        if(budget<8){
            repairs++;
            batchAfter=now+8_000_000L;
        }
    }

    private void consume(int id){
        pending.remove(id);
        int slot=id%WINDOW;
        timing.requests=requested[slot];
        requested[slot]=0;
        repairAfter[slot]=0;
    }

    private int bufferedAfter(int next){
        int held=0;
        for(int id=next+1;id<=newest;id++){
            Picture p=pending.get(id);
            if(p!=null && p.complete!=0 && ++held==4)break;
        }
        return held;
    }

    // Only complete successors count. At HEVC 60 fps, ask after three
    // frame periods, or two if a burst has already blocked four pictures.
    long refreshWait(int held){
        long normal=held>=4?45_000_000L:Math.max(55_000_000L,Math.min(90_000_000L,roundTrip+12_000_000L));
        return hevc && framePeriod>0 && framePeriod<=20_000_000L
                ?Math.min(normal,(held>=4?2:3)*framePeriod):normal;
    }

    private long refreshBudget(){
        return Math.min(160_000_000L,roundTrip+80_000_000L);
    }

    // Leave time for the request and the paced IDR to arrive.
    boolean refreshFits(long waited){
        return framePeriod==0 || framePeriod>20_000_000L || roundTrip==0 ||
                waited+refreshBudget()<HANDOFF_NS;
    }

    private byte[] complete(int next,Picture picture){
        consume(next);
        if(timing.requests>0 && picture.complete<=timing.started)aheadReady++;
        timing.parts=picture.count;
        timing.recovered=picture.recovered;
        recovered+=picture.recovered;
        timing.first=picture.firstFragment-timing.started;
        timing.assembly=picture.complete-picture.firstFragment;
        timing.fragmentGap=picture.maxGap;
        timing.queued=System.nanoTime()-picture.complete;
        moving=lastComplete!=0 && picture.complete-lastComplete<80_000_000L;
        lastComplete=picture.complete;
        return picture.data;
    }

    private int receive(int next,int timeout,long waitingSince) throws IOException {
        if(kernel!=null){
            int n=kernel.receive(timeout);
            if(n<0)return -1;
            packet.setLength(n);
        }else{
            if(timeout!=socketTimeout){udp.setSoTimeout(timeout);socketTimeout=timeout;}
            packet.setLength(buffer.length);
            try{udp.receive(packet);}catch(SocketTimeoutException wait){return -1;}
        }
        long arrived=System.nanoTime();
        if(probes!=null && echo(arrived))return -1;
        if(packet.getLength()==45 && buffer[0]==5 && !returning && probeSent!=0){
            handoffReply(next,arrived);
            return -1;
        }
        recordArrival(arrived,arrived-waitingSince,kernel==null?0:kernel.timestamp,
                System.currentTimeMillis()*1_000_000L);
        int id=accept(next,arrived);
        if(id>0){
            awaitingVideo=false;
            validUdp(arrived);
        }
        if(id>newest)newest=id;
        if((returning || fastRepair) && id>next && id>restartAt){
            Picture later=pending.get(id);
            if(later.complete!=0 && LanSession.independent(later.data))restartAt=id;
        }
        timing.ahead=Math.max(timing.ahead,id-next);
        timing.process=Math.max(timing.process,System.nanoTime()-arrived);
        return id;
    }

    private int jump(int next){
        abandoned+=restartAt-next;
        restarts++;
        while(next<restartAt)consume(next++);
        timing.frame=next;
        return next;
    }

    // A short reordered chain is usually worth keeping. After a stall even
    // one old reference can cost a repair round or a burst of stale decodes.
    // receive() only promotes complete IDRs with their own configuration.
    private boolean staleChain(int next,Picture head,long now){
        return restartAt>next && (restartAt-next>=3 ||
                (head!=null && now-head.firstFragment>=80_000_000L) ||
                (moving && lastComplete!=0 && now-lastComplete>=80_000_000L));
    }

    // Race a single ordered record in either direction. Only an authenticated
    // IDR with its parameter sets may jump over an older relay reference.
    byte[] raceReplay(int next,Future<?> relay,boolean probe) throws IOException {
        if(timing==null || timing.frame!=next){
            timing=new Timing();
            timing.frame=next;
        }
        long since=System.nanoTime();
        while(!relay.isDone()){
            long now=System.nanoTime();
            if(probe && now>=probeAfter && (probeBoundary==0 || !playingRepairs(now))){
                if(probeSent!=0)replies=0;
                challenge(now,4);
                probeSent=now;
                probeAfter=now+300_000_000L;
            }else if(probes!=null && !returning && now>=sampleAfter){
                challenge(now,2);
            }
            Picture p=pending.get(next);
            if(restartAt>next && (p==null || p.complete==0 || staleChain(next,p,now))){
                next=jump(next);
                p=pending.get(next);
            }
            if(p!=null && p.complete!=0 && (!earlyReturn() || next<=returnBoundary || LanSession.independent(p.data))){
                handoffWins++;
                return complete(next,p);
            }
            // Until the host confirms its frozen sequence, a delayed relay
            // record can still lose to a targeted repair of the UDP head.
            if(probe && probeBoundary==0 && p!=null && newest>next)repairGaps(next,now,0,0);
            if(receive(next,3,since)>=0)since=System.nanoTime();
        }
        return null;
    }

    // At 60 fps a 50 ms ACK takes three frames. Allow one more in flight.
    // A deeper queue can mean the PC is waiting for receipts on both routes.
    static boolean lightBacklog(byte[] timing){
        int ack=timing[11]&255;
        return ack>0 && ack<=50 && (timing[10]&31)<=4;
    }

    // A tagged backup can fill several decode slots without any new UDP.
    // Measure silence across those copies, but only switch to a relay that
    // kept delivering paced pulses during the gap.
    boolean relayReadyAfterSilence(long lastUdp,long now){
        if(lastUdp==0 || framePeriod==0 || framePeriod>20_000_000L || roundTrip==0 ||
                probes==null)return false;
        // On a proven relay, wait for two 50 ms probe periods or two UDP
        // round trips and a frame, whichever is longer. Every new
        // authenticated fragment starts that wait again.
        long grace=Math.max(100_000_000L,2*roundTrip+framePeriod);
        if(quickHandoff && roundTrip<=50_000_000L)
            grace=Math.max(80_000_000L,2*roundTrip);
        return now-lastUdp>=grace && probes.recoveredRelay(lastUdp,now);
    }

    byte[] read(int next,LanSession session) throws IOException {
        // Initial codec selection also crosses the relay. This timeout is
        // only for complete silence, including the 180 ms idle refresh.
        timing=new Timing();
        timing.frame=next;
        long deadline=timing.started+(next==1?2_500_000_000L:HANDOFF_NS);
        // An emergency copy alone is no proof the UDP route recovered.
        // Preserve the original outage deadline across the backup pictures.
        long previousDeadline=silenceDeadline;
        silenceDeadline=0;
        if(previousDeadline!=0)deadline=previousDeadline;
        boolean seenFragment=false,askedRelay=false,checkedRelay=false,askedRefresh=false;
        boolean deferredCopy=false,retriedRefresh=false;
        long directUntil=0,lastProgress=0,confirmedAt=0;
        boolean directMotion=moving && fastRepair && previousDeadline==0 && next>1;
        int repeatLimit=directMotion?5:3;
        boolean fastFeedback=directMotion && framePeriod>0 && framePeriod<=20_000_000L &&
                roundTrip>0 && roundTrip<=80_000_000L;
        long repeatAt=timing.started+(fastFeedback?40_000_000L:50_000_000L);
        int repeated=0;
        long waitingSince=timing.started;
        for(;;){
            Picture picture=pending.get(next);
            // Once a stall releases a burst, don't feed a stale dependency
            // chain to the decoder if a newer validated IDR is already here.
            long now=System.nanoTime();
            if(staleChain(next,picture,now)){
                next=jump(next);
                continue;
            }
            if(picture!=null && picture.complete!=0)return complete(next,picture);
            long wake=deadline,headAdvance=0;
            boolean confirmedIdle=false;
            if(fastRepair){
                // Advance past an unrecoverable reference only when a complete
                // authenticated IDR carries its own decoder configuration.
                long waiting=now-timing.started;
                int held=newest>next?bufferedAfter(next):0;
                if(restartAt>next && (waiting>=45_000_000L || now-pending.get(restartAt).complete>=45_000_000L ||
                        (held>=4 && waiting>=refreshWait(held)))){
                    next=jump(next);
                    continue;
                }
                byte[] copy=session.takeCopy(next,false);
                if(copy!=null){
                    consume(next);
                    // A complete tagged picture proves the relay can carry
                    // video. Allow a fast fallback if direct traffic stays
                    // silent, but never restart the clock for each copy.
                    if(newest<=next){
                        silenceDeadline=deadline;
                        if(previousDeadline==0 && next!=1)
                            silenceDeadline=Math.min(deadline,timing.started+
                                    (waiting<180_000_000L?240_000_000L:320_000_000L));
                    }
                    timing.fromRelay=true;
                    copyWins++;
                    return copy;
                }
                // A matching host pulse buys at most one 180 ms refresh plus
                // jitter. Any fragment or successor resumes normal repair.
                int idleThrough=newest<next && probes!=null?probes.idleThrough(now):0;
                confirmedIdle=idleThrough>0 && idleThrough==next-1 && waiting<210_000_000L;
                // A fresh pulse beyond our last picture proves Windows already
                // sent the missing update, even if the desktop is now still.
                boolean announced=iroh && idleThrough>=next;
                boolean idle=confirmedIdle || (session.tryLanVideo && newest<next && waiting<200_000_000L);
                // A lone unfinished head can be stranded by a route outage.
                // Later pictures still take the ordered repair path.
                if(!idle && next>1 && moving && hevc &&
                        (pending.isEmpty() || (picture!=null && pending.size()==1)) &&
                        relayReadyAfterSilence(lastValidUdp,now))
                    return null;
                // Do not add a speculative retransmission when both routes
                // are quiet. Keep sending receipts and repairing known holes.
                boolean quiet=moving && newest<next && probes!=null && waiting>=70_000_000L &&
                        probes.relayQuiet(timing.started,now);
                if(!idle && moving && !quiet && picture==null && newest<next && requested[next%WINDOW]==0){
                    // On iroh, sustained timely stream pulses during a datagram
                    // gap justify one earlier retry. Don't race a pending copy.
                    boolean early=iroh && fastFeedback && !askedRelay && probes!=null &&
                            probes.recoveredRelay(timing.started,now);
                    long retry=early?Math.max(70_000_000L,roundTrip+20_000_000L):Math.max(115_000_000L,roundTrip*2);
                    long due=Math.max(wholeAfter,timing.started+retry);
                    if(now<due)wake=Math.min(wake,due);
                    else{
                        request(next,-1);
                        requested[next%WINDOW]=1;
                        wholeRequests++;
                        wholeAfter=now+40_000_000L;
                    }
                }
                // An ongoing keyframe can span many packets. Leave it alone
                // while data is still flowing and no successor has arrived.
                if(!idle && !askedRelay && previousDeadline==0 && session.canRequestCopy(next,now)){
                    long backoff=session.backupBackoff(),delay=session.backupDelay();
                    // Probe spacing can recover well before the copy EWMA.
                    // Try normal timing once the cooldown has expired. Never
                    // overlap a batch.
                    boolean later=newest>next || announced;
                    boolean paired=moving && !later && probes!=null && !session.awaitingCopy();
                    boolean recovered=paired && (backoff!=0 || slowRoute(delay)) &&
                            probes.recoveredRelay(timing.started,now);
                    boolean trial=recovered && slowRoute(delay);
                    if(trial)delay=0;
                    if(recovered)backoff=0;
                    long wait=backupWait(later,picture!=null,backoff,delay);
                    if(paired)wait=pairedWait(picture!=null,wait,backoff,delay,timing.started,now);
                    long due=timing.started+wait;
                    // When a successor first reveals a missing picture, allow
                    // 6 ms for reordering and 6 ms for a fast UDP repair.
                    if(later && directUntil==0 && requested[next%WINDOW]==0)
                        directUntil=now+12_000_000L;
                    due=Math.max(due,directUntil);
                    if(picture!=null && !later)due=Math.max(due,picture.lastFragment+12_000_000L);
                    // Check even the 24–40 ms hole timer after three unused
                    // replies. Recheck on each poll without extending the wait.
                    if(now<due)wake=Math.min(wake,due);
                    else if(now<deadline && !quiet && backoff>=36_000_000L && (paired || later) &&
                            probes!=null && probes.relayLagging(timing.started,now,later)){
                        if(!deferredCopy)copyDeferrals++;
                        deferredCopy=true;
                    }else if(now<deadline && !quiet && session.requestCopy(next,timing.started,
                            backupWait(later,picture!=null,0,delay),backoff,due,trial)){
                        askedRelay=true;
                        copyRequests++;
                        // TLS always carries the same id if the UDP hint is lost.
                        if(session.canHintCopy()){
                            try{request(next,-2);}
                            catch(IOException unavailable){ /* TLS request already sent. */ }
                        }
                    }
                }
                boolean tail=held>0 && picture!=null && picture.count-picture.received<=2;
                boolean blocked=picture!=null && picture.count>=6 && picture.count-picture.received<=2 &&
                        picture.sentThrough(newest>next)==picture.count && requested[next%WINDOW]>0;
                long retry=0;
                if(tail || blocked){
                    if(tail && confirmedAt==0)confirmedAt=now;
                    // Two complete successors justify an earlier second
                    // attempt. Preserve reordering time for the first one.
                    if(held>=2)retry=roundTrip==0?30_000_000L:Math.max(18_000_000L,Math.min(35_000_000L,roundTrip/2));
                    else retry=roundTrip==0?40_000_000L:Math.max(24_000_000L,Math.min(50_000_000L,roundTrip*3/4));
                    if(requested[next%WINDOW]>0)headAdvance=80_000_000L-retry;
                }
                if(held>=2 && !askedRefresh && now<deadline){
                    boolean late=!refreshFits(waiting);
                    long after=refreshWait(held);
                    long refreshAt=timing.started+after;
                    // A late socket wake can cross both deadlines. Give a due
                    // retry its normal chance before requesting an entire IDR.
                    if(tail && now>=refreshAt && !picture.repairsExhausted())
                        repairGaps(next,now,headAdvance,0);
                    // Give both direct attempts a chance. Shorten the wait if
                    // four complete pictures are already blocked behind us.
                    if(tail && picture.repairsExhausted()){
                        // Time the last chance for a repair from the actual
                        // retry, even if the hole became clear much later.
                        refreshAt=Math.max(refreshAt,picture.lastRetry+Math.max(12_000_000L,retry/2));
                    }else if(tail){
                        long allowance=held>=4?retry+12_000_000L:2*retry+12_000_000L;
                        refreshAt=Math.min(timing.started+(held>=4?90_000_000L:150_000_000L),
                                Math.max(refreshAt,confirmedAt+allowance));
                    }
                    if(lastRefresh!=0)refreshAt=Math.max(refreshAt,lastRefresh+(held>=4?600_000_000L:2_000_000_000L));
                    if(now<refreshAt)wake=Math.min(wake,refreshAt);
                    // A late burst of complete pictures can prove that UDP
                    // has recovered while the relay is still silent. Allow
                    // one refresh inside the existing progress deadline.
                    else if(!late || (moving && lastProgress!=0 && now-lastProgress<=60_000_000L &&
                            waiting+refreshBudget()<=800_000_000L && probes!=null &&
                            probes.relayQuiet(timing.started,now))){
                        request(next,REFRESH_REQUEST);
                        lastRefresh=now;
                        askedRefresh=true;
                        refreshRequests++;
                        if(late)checkedRelay=true; // Do not stack another relay grace period.
                        deadline=Math.max(deadline,now+(late?refreshBudget():Math.min(110_000_000L,after+20_000_000L)));
                    }
                }else if(askedRefresh && !retriedRefresh && hevc && held>=4 && tail &&
                        restartAt<=next && lastProgress>lastRefresh &&
                        lastProgress-lastRefresh>=Math.max(80_000_000L,roundTrip) &&
                        waiting+refreshBudget()<HANDOFF_NS && now<deadline && picture.repairsExhausted()){
                    // The first UDP hint can be lost or precede the buffered
                    // receipts. Retry once on fresh progress, without extending
                    // the handoff or sending more fragment requests.
                    request(next,REFRESH_REQUEST);
                    lastRefresh=now;
                    retriedRefresh=true;
                    refreshRequests++;
                }
            }
            if(!seenFragment && !pending.isEmpty()){
                if(next==1)deadline=now+600_000_000L;
                else if(!fastRepair || previousDeadline!=0)deadline=now+320_000_000L;
                seenFragment=true;
            }
            if(now>=deadline){
                if(!fastRepair || previousDeadline!=0 || next==1)return null;
                if(!checkedRelay && (session.awaitingCopy() || (!askedRelay && picture!=null))){
                    // A slow optional copy must not extend the direct repair
                    // deadline by the observed delay of a congested relay.
                    long grace=session.slowBackup()?180_000_000L:Math.max(180_000_000L,session.backupDelay()+80_000_000L);
                    deadline=now+grace;
                }else if(!checkedRelay && askedRelay && !seenFragment && pending.isEmpty()){
                    // An empty reply with no video at all can mean the host
                    // is waiting for feedback. Skip the extra grace only if
                    // moving video stopped and TLS is still arriving on time.
                    if(moving && probes!=null && probes.liveRelay(timing.started,now))return null;
                    deadline=now+100_000_000L;
                }else{
                    // A post-stall keyframe can still be arriving with no
                    // successor. Only new authenticated fragments advance
                    // lastFragment.
                    long progress=bufferedAfter(next)>=2?lastProgress:0;
                    if(picture!=null && picture.received>0)
                        progress=Math.max(progress,picture.lastFragment);
                    long grace=Math.max(100_000_000L,Math.min(180_000_000L,roundTrip+40_000_000L));
                    deadline=progress==0?now:Math.min(timing.started+800_000_000L,progress+grace);
                    if(deadline<=now){
                        // When both paths went quiet, let direct recovery race
                        // the relay a little longer. Recheck every socket poll
                        // and never move the cap forward on an empty reply.
                        long limit=timing.started+560_000_000L;
                        if(!moving || probes==null || now>=limit || !probes.relayFellSilent(timing.started,now))
                            return null;
                        deadline=Math.min(limit,now+20_000_000L);
                    }
                }
                checkedRelay=true;
                wake=deadline;
            }
            // A half-received picture can stall with the same lost ACK as
            // an empty window. Wait for a quiet gap between fragments and
            // repeat only the last authenticated cumulative receipt.
            if(!confirmedIdle && lastArrival!=null && repeated<repeatLimit && (pending.isEmpty() || fastFeedback)){
                long due=pending.isEmpty()?repeatAt:Math.max(repeatAt,waitingSince+50_000_000L);
                if(now>=due){
                    sendArrival();
                    receiptRepeats++;
                    repeated++;
                    repeatAt=now+(fastFeedback && repeated==1?60_000_000L:
                            repeated<3?80_000_000L:repeated==3?100_000_000L:120_000_000L);
                    due=repeatAt;
                }
                if(repeated<repeatLimit)wake=Math.min(wake,due);
            }
            repairGaps(next,now,headAdvance,7);
            // Do not round a repair or backup deadline up to another 20 ms poll.
            long repairAt=repairAfter[next%WINDOW]-headAdvance;
            if(repairAt>now)wake=Math.min(wake,repairAt);
            else if(newest>=next && batchAfter>now)wake=Math.min(wake,batchAfter);
            int timeout=(int)Math.min(session.copyCovers(next)?3:20,Math.max(1,(wake-now+999_999L)/1_000_000L));
            int id=receive(next,timeout,waitingSince);
            if(id<0)continue;
            if(fastRepair && id>next){
                Picture later=pending.get(id);
                if(later.received==later.count){
                    lastProgress=later.complete;
                    // This marks only this picture as buffered. The ordered
                    // arrival and decoder receipts still follow read().
                    request(id,BUFFERED_PICTURE);
                    selective++;
                }
            }
            waitingSince=System.nanoTime();
        }
    }

    public void close(){
        udp.close();
        if(kernel!=null)kernel.close();
    }
}
