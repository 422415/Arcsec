package org.lanshare.viewer;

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
    private static final int PACKET=1200, HEADER=12, TAG=16, PAYLOAD=PACKET-HEADER-TAG;
    private static final int COOKIE=0x2112a442, STRIPE_SIZE=12;
    private static final int REFRESH_REQUEST=-3, BUFFERED_PICTURE=-4, RETURN_REQUEST=-5;
    private final DatagramSocket udp;
    private final byte[] buffer=new byte[PACKET+1], plain=new byte[PAYLOAD];
    private final DatagramPacket packet=new DatagramPacket(buffer,buffer.length);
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
    boolean fastRepair;
    private boolean returning;
    int wholeRequests,copyRequests,copyWins,aheadRequests,aheadReady;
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
    private int replies;
    private int probeBoundary,returnBoundary;
    long datagrams,stamped;
    Timing timing;

    // Numeric samples only. Keep the data buffer and the session keys out of the log.
    static final class Timing {
        final long started=System.nanoTime();
        int frame,parts,ahead,requests,recovered;
        boolean fromRelay;
        long gap,outside,wait,process,first,assembly,fragmentGap,queued;
        long kernelGap=-1,kernelAtWait=-1,kernelAge=-1;
    }

    private static Mac mac(byte[] offer) throws GeneralSecurityException {
        Mac m=Mac.getInstance("HmacSHA256");
        m.init(new SecretKeySpec(offer,12,32,"HmacSHA256"));
        return m;
    }

    private DirectVideo(DatagramSocket udp,byte[] offer,int path) throws GeneralSecurityException {
        this.udp=udp;
        feedback=mac(offer);
        repair=mac(offer);
        aes=Cipher.getInstance("AES/GCM/NoPadding");
        videoKey=new SecretKeySpec(offer,44,32,"AES");
        route=path==1?"public mapping":"local network";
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
    private static void discover(DatagramSocket socket,ByteBuffer candidates) throws IOException {
        Inet4Address server=null;
        for(InetAddress ip:InetAddress.getAllByName("stun.cloudflare.com"))
            if(ip instanceof Inet4Address){server=(Inet4Address)ip;break;}
        if(server==null)return;
        var target=new InetSocketAddress(server,3478);
        byte[] tx=new byte[12];new SecureRandom().nextBytes(tx);
        byte[] request=ByteBuffer.allocate(20).putInt(0x00010000).putInt(COOKIE).put(tx).array();
        socket.send(new DatagramPacket(request,request.length,target));
        var response=new DatagramPacket(new byte[1024],1024);
        socket.setSoTimeout(800);
        socket.receive(response);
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
                return;
            }
            b.position(b.position()+padded);
        }
    }

    static DirectVideo open(DataInputStream in,OutputStream out,InetAddress local,boolean allowLocal)
            throws IOException {
        try(var attempt=new Candidate()){
            attempt.gather(local,allowLocal);
            out.write(attempt.candidates.array());
            in.readFully(attempt.offer);
            if(!attempt.offered())return null;
            boolean ready=attempt.verify();
            return attempt.finish(in.readUnsignedByte(),ready);
        }
    }

    // Initial setup and a fresh attempt during relay playback use the same
    // endpoint restrictions, challenge check and per-attempt session keys.
    static final class Candidate implements Closeable {
        private volatile DatagramSocket socket;
        private volatile boolean closed;
        final byte[] offer=new byte[76];
        final ByteBuffer candidates=ByteBuffer.allocate(12);

        void gather(InetAddress local,boolean allowLocal){
            try {
                var s=new DatagramSocket();
                socket=s;
                if(closed){s.close();return;}
                s.setReceiveBufferSize(1024*1024);
                discover(s,candidates);
                if(candidates.position()==6 && allowLocal && local instanceof Inet4Address && local.isSiteLocalAddress())
                    put(candidates,local,s.getLocalPort());
            }catch(IOException | SecurityException unavailable){Arrays.fill(candidates.array(),(byte)0);}
        }

        boolean offered() throws IOException {return endpoint(offer,0).getPort()!=0;}

        boolean verify(){
            try{return socket!=null && check(socket,offer,candidates.array());}
            catch(IOException | GeneralSecurityException | SecurityException unavailable){return false;}
        }

        DirectVideo finish(int path,boolean ready) throws IOException {
            if(path==0)return null;
            if(!ready || closed || path>2)throw new IOException("Invalid UDP path decision.");
            try {
                DirectVideo result=new DirectVideo(socket,offer,path);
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

    private static boolean check(DatagramSocket socket,byte[] offer,byte[] mine)
            throws IOException,GeneralSecurityException {
        var external=endpoint(offer,0);
        LanSession.relayAddress(external.getAddress().getHostAddress()+":"+external.getPort());
        var lan=endpoint(offer,6);
        boolean shared=lan.getPort()>1023 && lan.getAddress().isSiteLocalAddress()
            && endpoint(mine,6).getAddress().isSiteLocalAddress()
            && external.getAddress().equals(endpoint(mine,0).getAddress())
            && ((ByteBuffer.wrap(mine).getInt(6)^ByteBuffer.wrap(offer).getInt(6))>>>8)==0;
        Mac m=mac(offer);
        byte[] knock=new byte[36];
        m.update(knock,0,4);m.doFinal(knock,4);
        byte[] challenge=new byte[49];
        var p=new DatagramPacket(challenge,challenge.length);
        socket.setSoTimeout(130);
        long end=System.nanoTime()+(shared?1650L:950L)*1_000_000,knockAt=0;
        while(System.nanoTime()<end){
            long now=System.nanoTime();
            if(now>=knockAt){
                socket.send(new DatagramPacket(knock,knock.length,external));
                if(shared)socket.send(new DatagramPacket(knock,knock.length,lan));
                knockAt=now+120_000_000L;
            }
            p.setLength(challenge.length);
            try{socket.receive(p);}catch(SocketTimeoutException timeout){continue;}
            // Some NATs assign a different source port for this peer.
            boolean fromPublic=p.getPort()>1023 && external.getAddress().equals(p.getAddress());
            if(p.getLength()!=48 || (!fromPublic && !(shared && lan.equals(p.getSocketAddress()))))continue;
            m.update(challenge,0,16);
            if(!MessageDigest.isEqual(m.doFinal(),Arrays.copyOfRange(challenge,16,48)))continue;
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
    void arrived(int id) throws IOException {
        byte[] bytes=new byte[37];
        // A request for a slow tail can race the original packets. Signal
        // loss only for parity recovery or a repair with a successor in hand.
        boolean loss=timing.recovered>0 || (timing.requests>0 && newest>id);
        sendReceipt(bytes,id,loss);
    }

    void relayArrived(int id) throws IOException {
        sendReceipt(new byte[37],id,false);
    }

    private void sendReceipt(byte[] bytes,int id,boolean loss) throws IOException {
        ByteBuffer.wrap(bytes).putInt(id).put((byte)(loss?1:0));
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

    void startProbes(){
        probeSent=0;
        replies=probeBoundary=returnBoundary=0;
        long now=System.nanoTime();
        // Do not flap between transports if only short bursts get through.
        probeAfter=now+(restoredAt!=0 && now-restoredAt<5_000_000_000L?3_000_000_000L:0);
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
        if(returnBoundary==0)startProbes();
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
        probeSent=now;
    }

    private boolean verifiedReply(int type,int length,long now){
        if(packet.getLength()!=length+32 || buffer[0]!=type || probeSent==0 ||
                ByteBuffer.wrap(buffer).getLong(1)!=probeSent || now-probeSent>700_000_000L)return false;
        repair.update(buffer,0,length);
        return MessageDigest.isEqual(repair.doFinal(),Arrays.copyOfRange(buffer,length,length+32));
    }

    // Two different challenges must confirm the same frozen UDP sequence.
    // A late original can still win replay but cannot finish the return.
    private void handoffReply(long now) throws IOException {
        if(!verifiedReply(5,13,now))return;
        probeSent=0;
        int boundary=ByteBuffer.wrap(buffer).getInt(9);
        if(boundary<=0)return;
        if(boundary==probeBoundary && ++replies>=2){
            request(boundary,RETURN_REQUEST);
            returnBoundary=boundary;
            replies=0;
        }else{
            probeBoundary=boundary;
            replies=1;
        }
    }

    boolean earlyReturn(){return returnBoundary!=0;}
    boolean newDirectPicture(){return earlyReturn() && timing.frame>returnBoundary;}
    long nextProbeDelay(){return Math.max(0,probeAfter-System.nanoTime());}

    // Only the video reader touches this socket's receive queue and the repair MAC.
    boolean routeReady(){
        long now=System.nanoTime();
        if(now<probeAfter)return false;
        probeAfter=now+300_000_000L;
        try{
            if(probeSent!=0){
                boolean valid=false;
                udp.setSoTimeout(1);
                try{
                    // Old video fragments may still be queued from the outage.
                    for(int i=0;i<64;i++){
                        packet.setLength(buffer.length);
                        udp.receive(packet);
                        if(verifiedReply(3,9,now)){
                            valid=true;
                            break;
                        }
                    }
                }catch(SocketTimeoutException noReply){ /* Stay on the relay. */ }
                finally{udp.setSoTimeout(20);socketTimeout=20;}
                replies=valid?replies+1:0;
                if(replies>=2){
                    replies=0;
                    probeSent=0;
                    probeAfter=now+2_500_000_000L;
                    return true;
                }
            }
            challenge(now,2);
        }catch(IOException unavailable){
            replies=0;
            probeSent=0;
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
        restoredAt=System.nanoTime();
    }

    private static final class Picture {
        final byte[] data;
        final BitSet have=new BitSet();
        final int count,stripes;
        byte[][] parity;
        int received,recovered;
        private long[] retryAt;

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
            retryAt[i]=retryAt[i]==0?now+80_000_000L:Long.MAX_VALUE;
        }
        long firstFragment,lastFragment,maxGap,complete;
        Picture(int size,int count,int stripes){
            data=new byte[size];this.count=count;this.stripes=stripes;
        }

        void recover(int stripe){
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
                int start=j*PAYLOAD, n=Math.min(PAYLOAD,data.length-start);
                for(int k=0;k<n;k++)xor[k]^=data[start+k];
            }
            int start=missing*PAYLOAD;
            System.arraycopy(xor,0,data,start,Math.min(PAYLOAD,data.length-start));
            have.set(missing);
            received++;
            recovered++;
        }
    }

    private int accept(int next,long arrived) throws IOException {
        int n=packet.getLength();
        if(n<=HEADER+TAG || n>PACKET)return 0;
        ByteBuffer b=ByteBuffer.wrap(buffer);
        int id=b.getInt(), size=b.getInt(), i=b.getInt();
        if(size<13 || size>LanSession.MAX_FRAME+28)return 0;
        int count=(size+PAYLOAD-1)/PAYLOAD, stripes=(count+STRIPE_SIZE-1)/STRIPE_SIZE;
        boolean fec=i<0;
        if(fec ? count<2 || ~i>=stripes || n!=PACKET :
                i>=count || n!=HEADER+TAG+Math.min(PAYLOAD,size-i*PAYLOAD))return 0;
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
                System.arraycopy(plain,0,picture.data,i*PAYLOAD,bytes);
                picture.have.set(i);
                picture.received++;
            }
            if(picture.parity!=null)picture.recover(fec?~i:i%stripes);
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
        timing.kernelGap=Math.max(timing.kernelGap,gap);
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
        if(delay>=Math.max(160_000_000L,roundTrip*3))
            return Math.max(wait,later?90_000_000L:160_000_000L);
        if(later || (!moving && !partial))return wait;
        if(moving && framePeriod>0 && framePeriod<=20_000_000L){
            if(!partial)wait=Math.max(wait,70_000_000L);
            // Back off only after unused replies. A relay that takes longer
            // than two frames rarely wins a race against a short radio pause.
            long penalty=Math.min(backoff,Math.max(0,delay-2*framePeriod));
            return Math.min(wait+backoff,partial?76_000_000L:90_000_000L)+penalty;
        }
        return wait+backoff;
    }

    // Keep several repairs in flight on the same socket, but only read()
    // releases pictures to the decoder, strictly in reference order.
    private void repairGaps(int next,long now,long headAdvance) throws IOException {
        if(now<batchAfter || newest<next)return;
        int budget=8;
        for(int offset=0;offset<=Math.min(7,newest-next) && budget>0;offset++){
            int id=next+offset,slot=id%WINDOW;
            Picture p=pending.get(id);
            if(p!=null && p.received==p.count)continue;
            // Allow reordering and parity to fill the hole first. Spend only
            // one round on a future picture until it reaches the head.
            if(repairAfter[slot]==0)
                repairAfter[slot]=(p==null?now:p.firstFragment)+(id<newest?6_000_000L:12_000_000L);
            // A second hole can appear while a previous fragment is being
            // retried. Don't let that retry's 80 ms timer block a first NACK.
            if(fastRepair && offset==0 && p!=null && p.count>=6){
                int sentThrough=p.sentThrough(id<newest);
                if(sentThrough>p.received && p.nextRepair(0,sentThrough,Long.MIN_VALUE)<sentThrough)
                    repairAfter[slot]=Math.min(repairAfter[slot],p.firstFragment+6_000_000L);
            }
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
                boolean paused=now-p.lastFragment>=quiet;
                if(paused && (!fastRepair || p.count<=STRIPE_SIZE))limit=p.count;
                int allowance=offset==0?budget:Math.min(4,budget);
                int i=p.nextRepair(0,limit,due);
                while(i<limit && sent<allowance){
                    request(id,i);
                    p.markRepair(i,now);
                    sent++;
                    i=p.nextRepair(i+1,limit,due);
                }
                more=i<limit;
                // A pause mid-refresh can be pacing. Probe only the last
                // packet until it, parity or a successor proves the tail was sent.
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

    // A confirmed hole gets one direct repair round before a refresh.
    // The host independently checks the two buffered receipts and rate limit.
    private long refreshWait(){
        return Math.max(55_000_000L,Math.min(90_000_000L,roundTrip+12_000_000L));
    }

    // A late burst can expose the missing picture just as we switch
    // routes. Leave time for the request and the paced IDR to arrive.
    boolean refreshFits(long waited){
        return framePeriod==0 || framePeriod>20_000_000L || roundTrip==0 ||
                waited+Math.min(160_000_000L,roundTrip+80_000_000L)<HANDOFF_NS;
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
        if(packet.getLength()==45 && buffer[0]==5 && !returning && probeSent!=0){
            handoffReply(arrived);
            return -1;
        }
        recordArrival(arrived,arrived-waitingSince,kernel==null?0:kernel.timestamp,
                System.currentTimeMillis()*1_000_000L);
        int id=accept(next,arrived);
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
            if(probe && now>=probeAfter){
                if(probeSent!=0)replies=0;
                challenge(now,4);
                probeAfter=now+300_000_000L;
            }
            Picture p=pending.get(next);
            if(restartAt>next && (p==null || p.complete==0 || restartAt-next>=3)){
                next=jump(next);
                p=pending.get(next);
            }
            if(p!=null && p.complete!=0 && (!earlyReturn() || next<=returnBoundary || LanSession.independent(p.data))){
                handoffWins++;
                return complete(next,p);
            }
            if(receive(next,3,since)>=0)since=System.nanoTime();
        }
        return null;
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
        long directUntil=0,lastProgress=0,confirmedAt=0;
        long repeatAt=timing.started+50_000_000L;
        int repeated=0;
        long waitingSince=timing.started;
        for(;;){
            Picture picture=pending.get(next);
            // Once a stall releases a burst, don't feed a stale dependency
            // chain to the decoder if a newer validated IDR is already here.
            if(restartAt-next>=3){
                next=jump(next);
                continue;
            }
            if(picture!=null && picture.complete!=0)return complete(next,picture);
            long now=System.nanoTime();
            long wake=deadline,headAdvance=0;
            if(fastRepair){
                // Advance past an unrecoverable reference only when a complete
                // authenticated IDR carries its own decoder configuration.
                long waiting=now-timing.started;
                if(restartAt>next && (waiting>=45_000_000L || now-pending.get(restartAt).complete>=45_000_000L)){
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
                // During a radio pause even the next frame number can be
                // missing. Give UDP one bounded repair before changing routes.
                if(moving && picture==null && newest<next && requested[next%WINDOW]==0 &&
                        waiting>=Math.max(115_000_000L,roundTrip*2) && now>=wholeAfter){
                    request(next,-1);
                    requested[next%WINDOW]=1;
                    wholeRequests++;
                    wholeAfter=now+40_000_000L;
                }
                // An ongoing keyframe can span many packets. Leave it alone
                // while data is still flowing and no successor has arrived.
                if(!askedRelay && previousDeadline==0 && session.canRequestCopy(next,now)){
                    long due=timing.started+backupWait(newest>next,picture!=null,
                            session.backupBackoff(),session.backupDelay());
                    // When a successor first reveals a missing picture, allow
                    // 6 ms for reordering and 6 ms for a fast UDP repair.
                    if(newest>next && directUntil==0 && requested[next%WINDOW]==0)
                        directUntil=now+12_000_000L;
                    due=Math.max(due,directUntil);
                    if(picture!=null && newest<=next)due=Math.max(due,picture.lastFragment+12_000_000L);
                    if(now<due)wake=Math.min(wake,due);
                    else if(now<deadline && session.requestCopy(next,timing.started)){
                        askedRelay=true;
                        copyRequests++;
                        // TLS always carries the same id if the UDP hint is lost.
                        if(session.canHintCopy()){
                            try{request(next,-2);}
                            catch(IOException unavailable){ /* TLS request already sent. */ }
                        }
                    }
                }
                int held=newest>next?bufferedAfter(next):0;
                boolean single=held>0 && picture!=null && picture.received==picture.count-1;
                boolean blocked=picture!=null && picture.count>=6 && picture.count-picture.received<=2 &&
                        picture.sentThrough(newest>next)==picture.count && requested[next%WINDOW]>0;
                long retry=0;
                if(single || blocked){
                    if(single && confirmedAt==0)confirmedAt=now;
                    // The tail has arrived or been passed. Even a multi-stripe
                    // refresh can now need only one or two targeted repairs.
                    retry=roundTrip==0?40_000_000L:Math.max(24_000_000L,Math.min(50_000_000L,roundTrip*3/4));
                    headAdvance=80_000_000L-retry;
                }
                if(held>=2 && !askedRefresh && now<deadline && refreshFits(waiting)){
                    long after=held>=4?45_000_000L:refreshWait();
                    long refreshAt=timing.started+after;
                    // Give both direct attempts a chance. Shorten the wait if
                    // four complete pictures are already blocked behind us.
                    if(single){
                        long allowance=held>=4?retry+12_000_000L:2*retry+12_000_000L;
                        refreshAt=Math.min(timing.started+(held>=4?90_000_000L:150_000_000L),
                                Math.max(refreshAt,confirmedAt+allowance));
                    }
                    // Reevaluate when the fourth successor arrives. Leave some
                    // margin above the host's 500 ms severe-stall rate limit.
                    if(lastRefresh!=0)refreshAt=Math.max(refreshAt,lastRefresh+(held>=4?600_000_000L:2_000_000_000L));
                    if(now<refreshAt)wake=Math.min(wake,refreshAt);
                    else{
                        request(next,REFRESH_REQUEST);
                        lastRefresh=now;
                        askedRefresh=true;
                        refreshRequests++;
                        deadline=Math.max(deadline,now+Math.min(110_000_000L,after+20_000_000L));
                    }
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
                    // is waiting for feedback before encoding this picture.
                    deadline=now+100_000_000L;
                }else{
                    // A post-stall keyframe can still be arriving with no
                    // successor. Only new authenticated fragments advance
                    // lastFragment. Silence and duplicates earn no extra time.
                    long progress=bufferedAfter(next)>=2?lastProgress:0;
                    if(picture!=null && picture.received>0)
                        progress=Math.max(progress,picture.lastFragment);
                    if(progress==0)return null;
                    long grace=Math.max(100_000_000L,Math.min(180_000_000L,roundTrip+40_000_000L));
                    deadline=Math.min(timing.started+800_000_000L,progress+grace);
                    if(deadline<=now)return null;
                }
                checkedRelay=true;
                wake=deadline;
            }
            // Silence can mean our last feedback went missing. Repeat the same
            // authenticated high-water mark without advancing the frame number.
            if(lastArrival!=null && repeated<3 && now>=repeatAt && pending.isEmpty()){
                sendArrival();
                receiptRepeats++;
                repeated++;
                repeatAt=now+80_000_000L;
            }
            repairGaps(next,now,headAdvance);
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
