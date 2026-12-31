package org.arcsec.viewer;

import java.io.*;
import java.net.*;
import java.nio.ByteBuffer;
import java.nio.channels.DatagramChannel;
import java.nio.charset.StandardCharsets;
import java.security.*;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import java.util.*;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.ForkJoinPool;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.TimeoutException;
import javax.net.ssl.*;
import javax.crypto.Mac;
import javax.crypto.spec.SecretKeySpec;

/** Wire-compatible with Core/Session.cs. */
final class LanSession implements Closeable {
    static final int PORT = 49321, MAX_FRAME = 4 * 1024 * 1024;
    // Keep the discovery protocol compatible with earlier hosts.
    static final byte[] FIND = ascii("LANSHARE-FIND/1");
    static final String NOTICE = "LANSHARE-PAIR/1 ";
    private static final int POINTER = 13, RECEIVED = 14, AVC = 17, TIMING = 25, HEVC420 = 26;
    private static final int TIMING_FLAG=0x0200_0000, HEVC_FLAG=0x0100_0000;
    boolean preferHevc,enableControl=true,tryDirectReceipts,tryDirectVideo,tryLanVideo,allowLocalVideo=true,requestFec=true;
    boolean virtualScreen;
    int height60,height120,targetHeight,targetFps;
    float displayHz;
    String decoderName;
    private volatile DirectVideo media;
    private static final int RESUME_RELAY=27, ACCEPT_XOR12=28, RESUME_UDP=29, ARRIVED=30;
    private volatile boolean onRelay;
    private int replayNext;
    private record Replay(int id,byte[] data,boolean tagged) {}
    private FutureTask<Replay> replay;
    private Diagnostics.Backup replayCopy;
    private boolean requestedUdp;
    private FutureTask<Void> draining;
    private static final int RETRY_CANDIDATE=31;
    private static final int RELAY_REPAIR=34, ACCEPT_RELAY_WINDOW=35, RELAY_REPAIR_FLAG=0x0080_0000;
    private static final int RELAY_CACHE=36, ACCEPT_RELAY_REFRESH=37;
    private static final int CACHED_PICTURE=-2, RELAY_REFRESH=-3;
    private static final int ACCEPT_PATH_TIMING=38, PATH_TIMING=0x1000_0000, RELAY_PULSE=-4;
    private static final int ACCEPT_DELIVERY_TIMING=39, DELIVERY_TIMING=0x0400_0000;
    private static final int ACCEPT_WAIT_REASON=40;
    private static final int TRACK_CARET=41, ANDROID_VIDEO=42, ANDROID_TARGET=43, CARET_FLAG=0x0800_0000;
    private static final int ACCEPT_ACTIVITY=44, ACTIVITY_FLAG=0x2000_0000, IDLE_PULSE=-5;
    volatile boolean followCaret;
    private boolean caretRequested;
    private boolean samplePaths;
    private boolean sourceTiming,wheelTiming;
    private FutureTask<ByteBuffer> idleRelay;
    private Diagnostics.Backup backup;
    private volatile long backupDelay;
    private long backupBackoff,nextBackupProbe;
    private final byte[][] copies=new byte[6][];
    private int copiesReady,copyId;
    private volatile boolean readingCopy;
    private volatile boolean replacingCopy;
    private IOException copyFailure;
    private volatile DirectVideo.Candidate retry;
    private CompletableFuture<Void> gathering;
    private CompletableFuture<Boolean> checking;
    private long retryAt;
    private int retrySeconds=2;
    private volatile DatagramChannel direct;
    private Mac receiptMac;
    private final ByteBuffer echo=ByteBuffer.allocate(36);
    private volatile long remoteGrant;
    private volatile long displayedGrant, displayedAt, lastInput;
    private long lastReceipt;
    private boolean paired;
    String internetCode;
    private static final byte[] NEARBY = ascii("LNS5");
    private static final String APPROVAL="Waiting for the PC to approve viewing";
    private final Socket socket = new Socket();
    private final byte[] feedback = new byte[13];
    private DataInputStream in;
    private OutputStream out;
    private int number;
    final Diagnostics log=new Diagnostics();
    private String tlsStep="Opening a secure connection to the PC";

    private void step(String stage){
        tlsStep=stage;
        log.event(stage);
    }

    String savedConnectionFailure(){
        if(!socket.isConnected())
            return "Couldn’t reach the saved PC. On the PC, open Share this PC and choose Start sharing. When it says Ready, tap Connect again.";
        if(APPROVAL.equals(tlsStep))
            return "The connection closed before viewing was approved. Tap Connect again and choose Allow viewing on the PC within 30 seconds.";
        return tlsStep+" failed. Check that the saved PC is sharing on this network and no other viewer is connected.";
    }

    String tlsFailure(SSLException error) {
        Throwable cause=error;
        while(cause.getCause()!=null && cause.getCause()!=cause)cause=cause.getCause();
        if(cause instanceof java.security.cert.CertificateExpiredException ||
                cause instanceof java.security.cert.CertificateNotYetValidException)
            return "The PC certificate is outside its valid dates. Check the clocks on both devices.";
        return tlsStep+" failed ("+cause.getClass().getSimpleName()+").";
    }

    interface Confirm { boolean matches(String digits) throws Exception; }
    static final class Picture {
        byte[] data = new byte[0];
        int size, id, x, y, fps, caretX=-1, caretY=-1;
        boolean avc,hevc;
        boolean udp;
        long permission;
        final byte[] timing = new byte[28];
        long arrived;
    }

    static Inet4Address privateIp(String text) throws IOException {
        Inet4Address address=ipv4(text);
        if(address!=null && address.isSiteLocalAddress())return address;
        throw new IOException("Enter the PC’s private IPv4 address.");
    }

    private static Inet4Address ipv4(String text) throws IOException {
        String[] octets = text.trim().split("\\.", -1);
        if (octets.length == 4) {
            byte[] bytes = new byte[4];
            for (int i=0; i<4; ++i) {
                if (!octets[i].matches("0|[1-9][0-9]{0,2}") || Integer.parseInt(octets[i])>255)
                    return null;
                bytes[i] = (byte)Integer.parseInt(octets[i]);
            }
            return (Inet4Address)InetAddress.getByAddress(bytes);
        }
        return null;
    }

    static InetSocketAddress relayAddress(String text) throws IOException {
        String[] parts=text.trim().split(":",-1);
        if(parts.length==2 && parts[1].matches("[0-9]{4,5}")){
            Inet4Address ip=ipv4(parts[0]);
            int port=Integer.parseInt(parts[1]);
            if(ip!=null && port>1023 && port<=65535 && !ip.isSiteLocalAddress()
                    && !ip.isLoopbackAddress() && !ip.isLinkLocalAddress()
                    && (ip.getAddress()[0]&255)>0 && (ip.getAddress()[0]&255)<224)
                return new InetSocketAddress(ip,port);
        }
        throw new IOException("Invalid public video address.");
    }

    static String[] splitInternetInvitation(String text) throws IOException {
        String[] parts=text.trim().split("#",-1);
        if(parts.length!=2 || !parts[1].matches("[A-Za-z0-9_-]{64}"))
            throw new IOException("Paste the full Internet invitation from the PC, including both parts.");
        InternetPeer.decode(parts[0]);
        return parts;
    }

    static boolean sameLan(Inet4Address local, int prefix, InetAddress pc) {
        if (prefix<1 || prefix>32 || !(pc instanceof Inet4Address) || !pc.isSiteLocalAddress()
                || !local.isSiteLocalAddress() || pc.equals(local)) return false;
        int different=ByteBuffer.wrap(local.getAddress()).getInt() ^ ByteBuffer.wrap(pc.getAddress()).getInt();
        return (different >>> (32-prefix))==0;
    }

    private static byte[] ascii(String s) { return s.getBytes(StandardCharsets.US_ASCII); }
    private static byte[] hash(byte[]... fields) throws GeneralSecurityException {
        MessageDigest md=MessageDigest.getInstance("SHA-256");
        for(byte[] b:fields) md.update(b);
        return md.digest();
    }

    /** An invitation pins the host before sending its token. A new nearby pairing
     * binds both TLS certificates to a fresh comparison approved on both screens. */
    byte[] connect(Inet4Address local, Inet4Address host, int port, String invitation,
                   byte[] saved, X509KeyManager identity, Confirm confirm) throws Exception {
        if (!host.isSiteLocalAddress() || !local.isSiteLocalAddress()) throw new IOException("Use a private network.");
        return open(local,new InetSocketAddress(host,port),invitation,saved,identity,confirm,false);
    }

    byte[] connectInternet(String address,byte[] saved,X509KeyManager identity) throws Exception {
        if(saved==null || saved.length!=32 || identity==null)
            throw new IOException("Use an Internet invitation for a PC you haven't saved.");
        return open(null,InternetPeer.connect(address),null,saved,identity,null,true);
    }

    byte[] connectInternetInvitation(String address,String invitation) throws Exception {
        if(invitation==null)throw new IOException("An Internet invitation is required.");
        return open(null,InternetPeer.connect(address),invitation,null,null,null,true);
    }

    private byte[] open(Inet4Address local,InetSocketAddress target,String invitation,
                        byte[] saved,X509KeyManager identity,Confirm confirm,boolean internet) throws Exception {
        boolean once=invitation!=null;
        boolean nearby=!once && saved==null;
        if (once && !invitation.matches("[A-Za-z0-9_-]{64}"))
            throw new IOException("Paste the 64-character invitation from the PC.");
        byte[] code=once?Base64.getUrlDecoder().decode(invitation):null;
        byte[] expected=once?Arrays.copyOfRange(code,16,48):saved;
        if (!once && identity==null) throw new IOException("A phone identity is required.");
        SSLContext context=SSLContext.getInstance("TLS");
        context.init(once?null:new KeyManager[]{identity},new TrustManager[]{new PinnedHost(expected,once)},null);
        if(!internet)socket.bind(new InetSocketAddress(local,0));
        socket.setTcpNoDelay(true);
        log.event(internet?"Opening the encrypted Internet stream":"Connecting to PC");
        socket.connect(target,internet?10000:5000);
        log.event(tlsStep);
        SSLSocket tls=(SSLSocket)context.getSocketFactory().createSocket(socket,target.getHostString(),target.getPort(),true);
        tls.setEnabledProtocols(internet?new String[]{"TLSv1.3"}:new String[]{"TLSv1.3","TLSv1.2"});
        // Hosts without these extensions keep the original handshake.
        if(internet && tryDirectVideo){
            SSLParameters parameters=tls.getSSLParameters();
            parameters.setApplicationProtocols(new String[]{"arcsec-media/3","arcsec-media/2","arcsec-media/1"});
            tls.setSSLParameters(parameters);
        }else if(!internet && saved!=null){
            SSLParameters parameters=tls.getSSLParameters();
            parameters.setApplicationProtocols(new String[]{"arcsec-saved/3","arcsec-saved/2","arcsec-saved/1"});
            tls.setSSLParameters(parameters);
        }
        tls.setSoTimeout(internet?10000:5500);
        tls.startHandshake();
        log.event("Connected using "+tls.getSession().getProtocol());
        step("Reading the pairing response");
        byte[] peer=hash(tls.getSession().getPeerCertificates()[0].getEncoded());
        java.security.cert.Certificate[] client=tls.getSession().getLocalCertificates();
        if (!once && (client==null || client.length==0))
            throw new IOException("PC did not request a device identity. Check the pairing mode.");
        in=new DataInputStream(new BufferedInputStream(tls.getInputStream(),65536));
        out=tls.getOutputStream();
        if(once) {
            String version=internet?(tryDirectVideo?"LNV3":"LNV1"):"LNS3";
            byte[] hello=ByteBuffer.allocate(20).put(ascii(version)).put(code,0,16).array();
            try { out.write(hello); }
            finally { Arrays.fill(hello,(byte)0); Arrays.fill(code,(byte)0); }
        } else if(nearby)out.write(NEARBY);
        else {
            // An older host must reject a virtual request before it can
            // share the physical screen. Keep the same transport negotiation.
            byte[] hello=ascii(internet?(tryDirectVideo?"LNI3":tryDirectReceipts?"LNI2":"LNI1"):"LNS4");
            if(virtualScreen){
                hello[0]='V';
                log.event("Requesting a temporary virtual screen");
            }
            out.write(hello);
        }
        if(nearby) {
            byte[] self=hash(client[0].getEncoded());
            byte[] commit=new byte[32], nonce=new byte[32], other=new byte[32];
            in.readFully(commit);
            new SecureRandom().nextBytes(nonce);
            out.write(nonce);
            in.readFully(other);
            if(!MessageDigest.isEqual(commit,hash(NEARBY,peer,self,other)))
                throw new IOException("Could not verify the pairing numbers.");
            long first=ByteBuffer.wrap(hash(NEARBY,peer,self,other,nonce)).getLong();
            long n=Long.remainderUnsigned(first,100_000_000L);
            tls.setSoTimeout(61000);
            step("Comparing pairing numbers");
            boolean ok=confirm.matches(String.format(Locale.ROOT,"%04d  %04d",n/10000,n%10000));
            out.write(ok?1:0);
            if(!ok || in.readUnsignedByte()!=1) throw new IOException("Pairing cancelled. Start pairing again.");
        }
        step(APPROVAL);
        tls.setSoTimeout(35000);
        if((virtualScreen?in.read():in.readUnsignedByte())!=1) throw new IOException(virtualScreen?
            "Virtual screen unavailable. Check the Windows host version, Parsec display adapter and automatic control.":
            "The PC declined the request.");
        if(virtualScreen)log.event("Temporary virtual screen active");
        String protocol=(internet?tryDirectVideo:saved!=null)?tls.getApplicationProtocol():null;
        wheelTiming="arcsec-media/3".equals(protocol) || "arcsec-saved/3".equals(protocol);
        sourceTiming=wheelTiming || "arcsec-media/2".equals(protocol) || "arcsec-saved/2".equals(protocol);
        if(!internet && saved!=null && (sourceTiming || "arcsec-saved/1".equals(protocol))){
            byte[] ticket=new byte[48];
            in.readFully(ticket);
            internetCode="ARC2."+Base64.getUrlEncoder().encodeToString(ticket);
        }
        if(internet && tryDirectVideo){
            step("Checking direct video route");
            tls.setSoTimeout(6500);
            boolean tryIroh=sourceTiming || "arcsec-media/1".equals(protocol);
            DirectVideo path=DirectVideo.open(in,out,allowLocalVideo,tryIroh,log);
            if(path==null && tryIroh){
                log.event("Checking iroh video datagrams");
                path=DirectVideo.openIroh(in,out,socket,log);
            }
            media=path;
            if(path==null)retryAt=System.nanoTime()+(preferHevc?0:1_000_000_000L);
            if(socket.isClosed() && path!=null)path.close();
            log.event(path==null?"Datagram video unavailable, using relay":
                path.iroh?"Encrypted video via iroh datagrams":"Encrypted UDP video via "+path.route);
        }else if(internet && !once && tryDirectReceipts)openDirectReceipts();
        step("Streaming the desktop");
        tls.setSoTimeout(6500);
        paired=!once;
        requestVideo(internet);
        return peer;
    }

    void requestVideo(boolean internet) throws IOException {
        if(internet?tryDirectVideo:tryLanVideo){
            if(requestFec){
                send(ACCEPT_XOR12,0);
                log.event("Requested UDP forward error correction");
            }
            send(ACCEPT_RELAY_WINDOW,0);
            send(ACCEPT_RELAY_REFRESH,0);
            send(RELAY_REPAIR,0);
            if(preferHevc){
                samplePaths=true;
                if(media!=null)media.probes=log;
                send(ACCEPT_PATH_TIMING,0);
                send(ACCEPT_DELIVERY_TIMING,0);
                send(ACCEPT_WAIT_REASON,0);
            }
        }
        // The codec selection can release the first capture on the host.
        if(targetHeight!=0 || targetFps!=0)send(ANDROID_TARGET,(targetHeight<<16)|targetFps);
        if(height60!=0)send(ANDROID_VIDEO,(height60<<16)|height120);
        send(preferHevc?HEVC420:AVC,0);
        send(TIMING,0);
        send(ACCEPT_ACTIVITY,0);
        send(POINTER,0);
        // Check UDP while the first TLS pictures are in flight.
        if(!internet && tryLanVideo){
            // Older hosts ignore the three offer records and keep streaming
            // on TLS. Never start public candidate discovery on a LAN.
            var attempt=new DirectVideo.Candidate();
            retry=attempt;
            if(socket.isClosed()){attempt.close();return;}
            attempt.gatherLan(socket.getLocalAddress(),socket.getInetAddress());
            offerCandidate();
        }else if(internet && samplePaths && media==null)retryDirect();
    }

    private void retryDirect() throws IOException {
        if(retry==null){
            if(System.nanoTime()<retryAt)return;
            var attempt=new DirectVideo.Candidate();
            retry=attempt;
            if(socket.isClosed()){attempt.close();return;}
            gathering=CompletableFuture.runAsync(()->attempt.gather(allowLocalVideo));
            return;
        }
        if(gathering==null || !gathering.isDone())return;
        gathering.join();
        gathering=null;
        offerCandidate();
    }

    private void offerCandidate() throws IOException {
        var addresses=retry.candidates;
        if(addresses.getInt(0)==0){finishRetry();return;}
        // Three ordinary permission-free input records carry the same 12
        // candidate bytes as the initial LNI3 handshake.
        synchronized(this){
            for(int i=0;i<3;i++)send(RETRY_CANDIDATE+i,addresses.getInt(i*4));
        }
        log.event(tryLanVideo?"Checking encrypted local UDP video":"Checking a fresh UDP route during relay playback");
    }

    private void finishRetry(){
        if(media==null){
            if(tryLanVideo)log.event("Local UDP unavailable, continuing on local TCP");
            else log.directFailure(retry.failure);
        }
        retry.close();
        retry=null;
        checking=null;
        retryAt=System.nanoTime()+retrySeconds*1_000_000_000L;
        retrySeconds=Math.min(15,retrySeconds*2);
    }

    private void retryReply(int marker) throws IOException {
        var attempt=retry;
        if(attempt==null || gathering!=null)throw new IOException("Unexpected UDP offer.");
        if(marker==-76 && checking==null){
            in.readFully(attempt.offer);
            if(!attempt.offered()){finishRetry();return;}
            checking=CompletableFuture.supplyAsync(attempt::verify);
        }else if(marker==-1 && checking!=null){
            int route=in.readUnsignedByte();
            var result=attempt.finish(route,route>0 && route<128 && checking.join());
            if(result!=null){
                if(samplePaths)result.probes=log;
                result.startHandoff(number+1,false);
                onRelay=true;
                media=result;
                if(socket.isClosed())result.close();
                log.event("Fresh UDP route verified via "+result.route);
            }
            finishRetry();
        }else throw new IOException("Unexpected UDP retry response.");
    }

    // After UDP has passed an entire stale batch, allow one newer request.
    // Never start a competing reader or queue unbounded work on a slow relay.
    boolean slowBackup(){
        return backupDelay>=250_000_000L || (backupBackoff>=24_000_000L && backupDelay>=160_000_000L);
    }

    boolean canRequestCopy(int id,long now){
        if(draining!=null)return false;
        // An unused, slow batch competes for the same mobile downlink.
        // Probe again after a pause. A real handoff never uses this gate.
        if(slowBackup() && (backup!=null || now<nextBackupProbe))return false;
        // Give the first reply its measured travel time plus a small margin.
        // A replacement must still be able to beat the 320 ms route switch.
        long stale=Math.max(100_000_000L,Math.min(160_000_000L,backupDelay+40_000_000L));
        return id>copyId && (backup==null || (!replacingCopy && id-copyId>=copies.length &&
                now-backup.started>=stale));
    }

    // A second UDP hint could overtake the original TLS request on the host.
    boolean canHintCopy(){return !replacingCopy;}

    boolean requestCopy(int id,long readStart) throws IOException {
        return requestCopy(id,readStart,-1,-1,readStart-1,false);
    }

    boolean requestCopy(int id,long readStart,long base,long backoff,long due,boolean trial) throws IOException {
        if(!canRequestCopy(id,System.nanoTime()))return false;
        var trace=log.backup(id,readStart,base,backoff,due-readStart,trial);
        boolean startReader;
        synchronized(copies){
            if(copyFailure!=null)throw copyFailure;
            backup=trace;
            copyId=id;
            copiesReady=0;
            startReader=!readingCopy;
            replacingCopy=readingCopy;
            readingCopy=true;
        }
        // Register the replacement before the existing reader can see its reply.
        send(RELAY_REPAIR,id);
        trace.write=trace.elapsed();
        if(startReader)CompletableFuture.runAsync(()->readCopies(trace));
        else log.event("Replacing late backup at picture "+id);
        return true;
    }

    // One owner of the ordered TLS stream. On direct video the idle reader
    // hands the first non-probe prefix to the copy or handoff reader intact.
    private ByteBuffer readPrefix(boolean copy) throws IOException {
        var prefix=ByteBuffer.allocate(8);
        for(;;){
            if(copy)readCopyBytes(prefix.array());
            else in.readFully(prefix.array());
            int marker=prefix.getInt(4);
            if(!samplePaths || prefix.getInt(0)!=0 || (marker!=RELAY_PULSE && marker!=IDLE_PULSE))return prefix;
            byte[] stamp=new byte[marker==IDLE_PULSE?8:4];
            if(copy)readCopyBytes(stamp);
            else in.readFully(stamp);
            var pulse=ByteBuffer.wrap(stamp);
            log.relayPulse(pulse.getInt(),System.nanoTime(),marker==IDLE_PULSE?pulse.getInt():0);
        }
    }

    private ByteBuffer nextPrefix(boolean copy) throws IOException {
        if(idleRelay==null)return readPrefix(copy);
        var prefix=result(idleRelay);
        idleRelay=null;
        return prefix;
    }

    private void watchRelay(){
        if(!samplePaths || draining!=null || readingCopy || idleRelay!=null)return;
        idleRelay=new FutureTask<>(()->readPrefix(true));
        new Thread(idleRelay,"Arcsec relay samples").start();
    }

    private void readCopies(Diagnostics.Backup trace){
        try{
            for(;;){
                int budget=65536;
                ByteBuffer header=nextPrefix(true);
                for(int i=0;;i++){
                    // A pulse is legal between records, never within a tagged batch.
                    if(i!=0)readCopyBytes(header.array());
                    int seq=header.getInt(0), length=header.getInt(4), size=Math.abs(length);
                    // A replacement can be the first reply if the older
                    // request went unanswered. Never switch inside a batch.
                    if(i==0 && seq!=trace.id){
                        synchronized(copies){
                            if(replacingCopy && seq==backup.id){
                                trace=backup;
                                replacingCopy=false;
                            }
                        }
                    }
                    if(seq!=trace.id+i || size>budget || (length<0 && i+1==copies.length) ||
                            (size!=0 && size<13))
                        throw new IOException("Unexpected relay repair.");
                    if(i==0)trace.tag=trace.elapsed();
                    byte[] data=null;
                    if(size!=0){
                        data=new byte[size];
                        readCopyBytes(data);
                        if(i==0)trace.data=trace.elapsed();
                        budget-=size;
                    }else if(i==0)trace.empty=true;
                    if(i==0){
                        // Count even an empty or superseded reply. It occupied
                        // this same ordered stream ahead of the next repair.
                        long sample=Math.min(1_500_000_000L,trace.elapsed());
                        backupDelay=backupDelay==0?sample:(3*backupDelay+sample)/4;
                    }
                    synchronized(copies){
                        if(trace==backup){
                            if(data!=null)copies[copiesReady++]=data;
                            if(length>=0)readingCopy=false;
                            copies.notifyAll();
                            if(!readingCopy)return;
                        }else if(length>=0){
                            // Finished draining the late prefix in wire order.
                            trace=backup;
                            replacingCopy=false;
                            break;
                        }
                    }
                }
            }
        }catch(IOException e){
            synchronized(copies){
                copyFailure=e;
                readingCopy=false;
                copies.notifyAll();
            }
        }
    }

    // An optional reply can time out long after UDP delivered its picture.
    // Keep the same TLS reader and byte offset, even across a partial header.
    private void readCopyBytes(byte[] data) throws IOException {
        boolean reported=false;
        for(int offset=0;offset<data.length;){
            try{
                int n=in.read(data,offset,data.length-offset);
                if(n<0)throw new EOFException("Incomplete relay repair.");
                offset+=n;
            }catch(SocketTimeoutException timeout){
                // A read started on UDP can time out just as the handoff
                // begins. The consumer owns the deadline for that picture.
                if(socket.isClosed() || (onRelay && !readingCopy))throw timeout;
                if(!reported && readingCopy && !onRelay)log.event("Relay repair delayed, continuing UDP video");
                reported=true;
            }
        }
    }

    boolean awaitingCopy(){return backup!=null;}
    boolean copyCovers(int id){return backup!=null && id-copyId<copies.length;}

    // Learn from late replies too, even if UDP won. A single outage should
    // not change the next few refresh decisions by hundreds of milliseconds.
    long backupDelay(){return backupDelay;}
    long backupBackoff(){return backupBackoff;}

    byte[] takeCopy(int next,boolean wait) throws IOException {
        if(backup==null || (!wait && draining!=null))return null;
        int index=next-copyId;
        synchronized(copies){
            // Wait only for the next reference, even during a route switch.
            long until=wait?System.nanoTime()+1_500_000_000L:0;
            while(index>=copiesReady && readingCopy){
                if(!wait)return null;
                long left=until-System.nanoTime();
                if(left<=0)throw new SocketTimeoutException("Relay repair stalled during handoff.");
                try{TimeUnit.NANOSECONDS.timedWait(copies,left);}
                catch(InterruptedException e){
                    Thread.currentThread().interrupt();
                    throw new InterruptedIOException("Relay handoff interrupted.");
                }
            }
            byte[] data=index<copiesReady?copies[index]:null;
            if(data==null && copyFailure!=null)throw copyFailure;
            if(data!=null && !wait)backup.used++;
            if(!readingCopy && copyFailure==null && index+1>=copiesReady){
                boolean useful=backup.used>0 || backup.handoff>0;
                backupBackoff=useful?0:Math.min(48_000_000L,backupBackoff+12_000_000L);
                // A succession of late batches wastes downlink capacity.
                // Retry after 5, 10, then 20 seconds. Any win clears the pause.
                long pause=backupBackoff>=36_000_000L?20:backupBackoff>=24_000_000L?10:5;
                nextBackupProbe=!useful && slowBackup()?System.nanoTime()+pause*1_000_000_000L:0;
                backup=null;
                if(!wait && !onRelay)watchRelay();
            }
            return data;
        }
    }

    private static int dataOffset(int header,int activityBytes){
        return 12+((header&0x4000_0000)!=0?4:0)+((header&CARET_FLAG)!=0?4:0)+((header&TIMING_FLAG)!=0?12:0)+
            ((header&PATH_TIMING)!=0?8:0)+((header&DELIVERY_TIMING)!=0?8:0)+((header&ACTIVITY_FLAG)!=0?activityBytes:0);
    }

    private static int videoSize(int header){
        return header&0x3fff_ffff&~(TIMING_FLAG|HEVC_FLAG|RELAY_REPAIR_FLAG|PATH_TIMING|DELIVERY_TIMING|CARET_FLAG|ACTIVITY_FLAG);
    }

    static boolean independent(byte[] record){
        int header=ByteBuffer.wrap(record).getInt();
        boolean hevc=(header&HEVC_FLAG)!=0;
        if((header<0)==hevc)return false;
        // A fully assembled datagram record has an exact length. The
        // activity field is one byte in v1, nine in v2 and ten in v3.
        int offset=dataOffset(header,1);
        int extra=record.length-offset-videoSize(header);
        if((header&ACTIVITY_FLAG)!=0 && (extra==8 || extra==9))offset+=extra;
        return videoSize(header)==record.length-offset && VideoConfig.independent(record,offset,hevc);
    }

    // During a switch the host replays the original sequence, including
    // records that may still arrive by UDP. Read one complete record ahead.
    // The tagged reader must release TLS before we touch an ordinary header.
    private Replay readReplay(int id) throws IOException {
        byte[] data=takeCopy(id,true);
        if(data!=null)return new Replay(id,data,true);
        return readRelayRecord(id,false);
    }

    private Replay readRelayRecord(int id,boolean returning) throws IOException {
        ByteBuffer prefix=nextPrefix(false);
        int header=prefix.getInt(0);
        int target=id;
        if(header==0){
            int marker=prefix.getInt(4);
            if(returning || marker>0){
                if(marker!=id)throw new IOException("Unexpected UDP recovery picture.");
                return new Replay(id,null,false);
            }
            if(marker==CACHED_PICTURE)return new Replay(id,new byte[0],false);
            if(marker!=RELAY_REFRESH)throw new IOException("Unexpected relay replay marker.");
            target=in.readInt();
            if(target<=id || target-id>DirectVideo.WINDOW)throw new IOException("Invalid relay restart number.");
            in.readFully(prefix.array());
            header=prefix.getInt(0);
        }
        int size=videoSize(header);
        if(size<1 || size>MAX_FRAME)throw new IOException("Invalid relay replay size.");
        int length=dataOffset(header,wheelTiming?10:sourceTiming?9:1)+size;
        byte[] record=new byte[length];
        System.arraycopy(prefix.array(),0,record,0,8);
        in.readFully(record,8,length-8);
        if(target!=id && !independent(record))throw new IOException("Incomplete relay restart picture.");
        return new Replay(target,record,false);
    }

    private static <T> T result(FutureTask<T> task) throws IOException {
        try{return task.get();}
        catch(ExecutionException e){
            if(e.getCause() instanceof IOException io)throw io;
            throw new IOException(e.getCause());
        }catch(InterruptedException e){
            Thread.currentThread().interrupt();
            throw new InterruptedIOException("Relay handoff interrupted.");
        }
    }

    private byte[] race(DirectVideo path,FutureTask<Replay> reader) throws IOException {
        try{return path.raceReplay(number+1,reader,!requestedUdp && preferHevc && path.fastRepair);}
        catch(IOException unavailable){
            if(socket.isClosed())throw unavailable;
            return null;
        }
    }

    private void requestDirect(DirectVideo path) throws IOException {
        path.beginReturn();
        send(RESUME_UDP,number);
        requestedUdp=true;
        log.event("UDP probes passed, requesting direct video");
    }

    // Keep one ordered TLS read in flight. A quiet relay must not stop the
    // video reader from checking a challenge or receiving a fresh UDP IDR.
    private void awaitRelay(DirectVideo path) throws IOException {
        long waitingSince=System.nanoTime();
        while(!replay.isDone()){
            long delay=path.nextProbeDelay(waitingSince);
            try{replay.get(delay,TimeUnit.NANOSECONDS);return;}
            catch(TimeoutException due){
                if(path.routeReady()){requestDirect(path);return;}
            }catch(ExecutionException failed){
                return; // result() reports the read failure.
            }catch(InterruptedException interrupted){
                Thread.currentThread().interrupt();
                throw new InterruptedIOException("Relay read interrupted.");
            }
        }
    }

    private void finishReturn(DirectVideo path,Picture picture,FutureTask<Replay> reader) throws IOException {
        if(reader!=null){
            int first=path.timing.frame;
            boolean early=path.earlyReturn();
            // One TLS reader owns every stale record through the marker.
            // Never apply those records' grants or acknowledge them as displayed.
            draining=new FutureTask<>(()->{
                Replay old=result(reader);
                while(old.data()!=null){
                    if(old.id()>=first)throw new IOException("Overlapping relay and UDP pictures.");
                    old=early?readReplay(old.id()+1):readRelayRecord(old.id()+1,true);
                }
                return null;
            });
            ForkJoinPool.commonPool().execute(draining);
            picture.udp=true;
        }
        replay=null;
        replayNext=0;
        requestedUdp=onRelay=false;
        path.resume();
        log.event((tryLanVideo?"Encrypted local UDP video active at picture ":"Direct UDP video restored at picture ")
                +(picture.udp?path.timing.frame:number+1)+(picture.udp && !tryLanVideo?" before relay marker":""));
    }

    private byte[] handoff(DirectVideo path,Picture picture) throws IOException {
        for(;;){
            int expected=replayNext!=0?replayNext:number+1;
            if(replay==null){
                replayCopy=backup;
                boolean initial=replayNext!=0;
                boolean returning=requestedUdp;
                // A second outage may beat the previous TLS marker. Serialize
                // the two TLS reads without blocking UDP challenges or video.
                FutureTask<Void> prior=draining;
                draining=null;
                replay=new FutureTask<>(()->{
                    if(prior!=null)result(prior);
                    return initial?readReplay(expected):readRelayRecord(expected,returning);
                });
                ForkJoinPool.commonPool().execute(replay);
            }
            if(replayNext==0 && !requestedUdp)awaitRelay(path);
            byte[] direct=replayNext!=0 || requestedUdp?race(path,replay):null;
            if(direct!=null){
                if(requestedUdp || path.newDirectPicture())finishReturn(path,picture,replay);
                else picture.udp=true;
                return direct;
            }
            Replay result=result(replay);
            replay=null;
            int id=result.id();
            if(result.data()==null){
                if(!requestedUdp && !path.earlyReturn())throw new IOException("Unrequested UDP return.");
                finishReturn(path,picture,null);
                return null;
            }
            if(id!=expected){
                if(id<=number)throw new IOException("Out-of-order relay restart.");
                path.abandoned+=id-number-1;
                path.restarts++;
                number=id-1;
                log.event("Resumed on a fresh "+(tryLanVideo?"local TCP":"relay")+" keyframe at picture "+id);
            }
            if(id<=number){
                // UDP won or a self-contained IDR bypassed this reference.
                // Drain its duplicate without applying its grant or decoding twice.
                path.replayed(id);
                replayNext++;
                continue;
            }
            if(result.tagged()){
                replayCopy.handoff++;
                backupBackoff=nextBackupProbe=0;
                path.copyWins++;
            }
            byte[] record=result.data();
            if(record.length==0)record=path.takeBuffered(id);
            // A restart marker can follow even the last tagged repair.
            if(result.tagged() || (replayNext!=0 && preferHevc &&
                    (ByteBuffer.wrap(record).getInt()&RELAY_REPAIR_FLAG)!=0))replayNext=id+1;
            else if(replayNext!=0){
                path.pause(id);
                replayNext=0;
            }
            return record;
        }
    }

    void read(Picture picture) throws IOException {
        DirectVideo path;
        DataInputStream source;
        int header;
        for(;;){
            path=media;
            byte[] record=null;
            picture.udp=false;
            if(draining!=null && draining.isDone()){
                result(draining);
                draining=null;
            }
            if(path!=null && !onRelay){
                watchRelay();
                try{record=path.read(number+1,this);}catch(IOException interrupted){if(socket.isClosed())throw interrupted;}
                if(record!=null){
                    picture.udp=!path.timing.fromRelay;
                    if(path.hevc && picture.udp)path.directPicture();
                }
                else{
                    onRelay=true;
                    replayNext=number+1;
                    path.startHandoff(replayNext,path.hevc);
                    int cache=path.cachedAfter(replayNext);
                    synchronized(this){
                        if(cache!=0)send(RELAY_CACHE,cache);
                        send(RESUME_RELAY,number+1);
                    }
                    log.event("UDP video interrupted, resuming on "+(tryLanVideo?"local TCP":"relay")+" at picture "+(number+1));
                }
            }
            if(onRelay && path!=null){
                record=handoff(path,picture);
                if(record==null)continue;
            }
            source=record!=null?new DataInputStream(new ByteArrayInputStream(record)):in;
            header=source.readInt();
            if(header!=0 || record!=null)break;
            int marker=in.readInt();
            if(marker<0){retryReply(marker);continue;}
            throw new IOException("Unexpected UDP recovery picture.");
        }
        long grant=source.readLong();
        picture.permission=remoteGrant=paired && enableControl?grant:0;
        boolean originalUdp=(header&RELAY_REPAIR_FLAG)!=0;
        if(path!=null && originalUdp){
            path.fastRepair=true;
            header&=~RELAY_REPAIR_FLAG;
        }
        boolean extended=(header&PATH_TIMING)!=0,delivery=(header&DELIVERY_TIMING)!=0;
        if((delivery && !extended) || (extended && (!samplePaths || (header&TIMING_FLAG)==0)))
            throw new IOException("Unexpected path timing.");
        boolean activity=(header&ACTIVITY_FLAG)!=0;
        if(activity && (header&TIMING_FLAG)==0)throw new IOException("Missing activity timing.");
        int size=header&0x3fff_ffff&~(TIMING_FLAG|HEVC_FLAG|PATH_TIMING|DELIVERY_TIMING|CARET_FLAG|ACTIVITY_FLAG);
        if(size<1 || size>MAX_FRAME) throw new IOException("Unexpected Arcsec frame type or size.");
        picture.avc=header<0;
        picture.hevc=(header&HEVC_FLAG)!=0;
        if(picture.avc && picture.hevc)throw new IOException("Invalid video codec flags.");
        picture.size=size;
        if((header&0x4000_0000)!=0) {
            picture.x=source.readUnsignedShort();
            picture.y=source.readUnsignedShort();
        } else picture.x=picture.y=-1;
        if((header&CARET_FLAG)!=0){
            picture.caretX=source.readUnsignedShort();
            picture.caretY=source.readUnsignedShort();
        }else picture.caretX=picture.caretY=-1;
        boolean timing=(header&TIMING_FLAG)!=0;
        if(timing)source.readFully(picture.timing,0,delivery?28:extended?20:12);
        int idleMs=activity?source.readUnsignedByte():-1;
        long sourceCounts=activity && sourceTiming?source.readLong():0;
        int wheelTarget=activity && wheelTiming?source.readUnsignedByte():0;
        boolean key=extended && picture.timing[8]<0;
        if(extended)picture.timing[8]&=127;
        // The host supplies its rate on local TLS frames too. Both the
        // decoder operating rate and Surface pacing depend on this value.
        picture.fps=timing ? picture.timing[8]&255 : 0;
        if(source!=in && source.available()!=size)throw new IOException("Invalid repaired or UDP picture size.");
        if (picture.data.length<size) picture.data=new byte[Math.max(size,64*1024)];
        source.readFully(picture.data,0,size);
        picture.arrived=System.nanoTime();
        if(activity)log.activity(picture.arrived,idleMs,picture.timing,sourceCounts,wheelTarget);
        if(activity && sourceTiming)log.source(sourceCounts,picture.timing,size);
        boolean orderedUdp=picture.udp && path.timing.frame==number+1;
        if(picture.udp)number=path.timing.frame-1;
        picture.id=++number;
        if(onRelay)path.replayed(number);
        if(picture.udp){
            Diagnostics.Backup trace=onRelay?replayCopy:backup;
            if(trace!=null && number==trace.id)trace.udp=picture.arrived-trace.started;
        }
        if(picture.udp && !onRelay){
            path.hevc=picture.hevc;
            path.quickHandoff=timing && DirectVideo.lightBacklog(picture.timing);
            if(timing)path.feedback(picture.fps,picture.timing[11]&255);
            path.arrived(number,extended && log.sharedPause(picture.arrived,path.timing));
        }
        else if(tryDirectVideo || (tryLanVideo && (checking!=null || path!=null))){
            // The PC can attach UDP before we read its verdict. Credit the
            // TCP pictures between the offer and verdict even during decoder setup.
            // Keep the ordered TLS receipt. During replay the signed boundary
            // also lets an in-order original free space via the UDP uplink.
            if(onRelay && path!=null){
                if(replayNext==0)path.relayArrived(number);
                else if(!picture.udp && picture.hevc)path.replayDelivered(picture.arrived);
                else if(orderedUdp)path.handoffArrived(number);
            }
            send(ARRIVED,number);
        }
        if(extended)log.pathTiming(picture.arrived,number,picture.udp,onRelay || path==null,picture.timing,key?size:0,delivery);
        log.received(picture.arrived,timing?picture.timing:null,path,picture.udp);
        if(tryDirectVideo && path==null)retryDirect();
        // A normal relay record follows all cached references. Any new
        // authenticated UDP picture beyond this point belongs to the return.
        if(onRelay && replayNext==0 && !requestedUdp && !originalUdp && (path.earlyReturn() || path.routeReady()))
            requestDirect(path);
    }

    String videoRoute(){
        DirectVideo path=media;
        return path!=null && !onRelay?(path.iroh?path.route:"UDP · "+path.route):
                tryLanVideo?"TCP · local network":tryDirectVideo?"Relay":"";
    }

    void submitted(long grant,long time) {
        displayedAt=time;
        displayedGrant=grant;
    }

    long inputGrant(){
        return System.nanoTime()-displayedAt<750_000_000L ? releaseGrant() : 0;
    }

    // A stalled picture may still need to release held keys when focus changes.
    long releaseGrant(){
        long grant=displayedGrant;
        return grant==remoteGrant ? grant : 0;
    }

    void control(long grant,int kind,int a,int b) throws IOException {
        if(grant!=0 && grant==remoteGrant && (kind==11 || inputGrant()==grant)){
            lastInput=System.nanoTime();
            write(grant,kind,(a<<16)|(b&65535));
        }
    }

    // Position and first wheel delta share one grant check and stream write.
    synchronized void wheelAt(long grant,int x,int y,int delta) throws IOException {
        if(grant==0 || grant!=inputGrant())return;
        lastInput=System.nanoTime();
        out.write(ByteBuffer.allocate(2*feedback.length)
            .putLong(grant).put((byte)1).putInt((x<<16)|y)
            .putLong(grant).put((byte)8).putInt(delta<<16).array());
    }

    // Keep one soft-keyboard action together, including modifier releases.
    // The PC still validates each ordinary 13-byte record independently.
    synchronized void keyStroke(long grant,int[] keys,int count) throws IOException {
        if(grant==0 || grant!=inputGrant())return;
        ByteBuffer stroke=ByteBuffer.allocate(2*count*feedback.length);
        for(int i=0;i<count;i++)stroke.putLong(grant).put((byte)9).putInt(keys[i]<<16);
        for(int i=count-1;i>=0;i--)stroke.putLong(grant).put((byte)10).putInt(keys[i]<<16);
        lastInput=System.nanoTime();
        out.write(stroke.array());
    }

    boolean interacting(long now){
        long input=lastInput;
        return input!=0 && now-input<200_000_000L;
    }

    private void openDirectReceipts() throws IOException {
        byte[] ip=new byte[4];
        in.readFully(ip);
        int port=in.readUnsignedShort();
        if(port!=0){
            byte[] key=new byte[32];
            in.readFully(key);
            try {
                InetSocketAddress peer=relayAddress(InetAddress.getByAddress(ip).getHostAddress()+":"+port);
                receiptMac=Mac.getInstance("HmacSHA256");
                receiptMac.init(new SecretKeySpec(key,"HmacSHA256"));
                DatagramChannel path=DatagramChannel.open();
                direct=path;
                path.configureBlocking(false);
                path.connect(peer);
                echoReceipt(0);
            }catch(IOException | GeneralSecurityException | SecurityException unavailable){
                closeDirect();
            }finally{Arrays.fill(key,(byte)0);}
            if(in.readUnsignedByte()!=1)closeDirect();
        }
        log.event(direct==null?"Direct feedback unavailable, using relay":"Direct UDP feedback with relay backup");
    }

    private void echoReceipt(int id){
        DatagramChannel path=direct;
        if(path==null)return;
        try {
            echo.clear();
            echo.putInt(id);
            receiptMac.update(echo.array(),0,4);
            echo.put(receiptMac.doFinal()).flip();
            path.write(echo);
        }catch(IOException error){
            closeDirect();
            log.event("Continuing frame feedback through relay");
        }
    }

    private void closeDirect(){
        DatagramChannel path=direct;
        direct=null;
        if(path!=null)try{path.close();}catch(IOException ignored){}
    }

    void receipt(int id) throws IOException {
        // Send the preference on the playback thread, never on the UI thread.
        boolean wanted=followCaret && inputGrant()!=0;
        if(wanted!=caretRequested){
            send(TRACK_CARET,wanted?1<<16:0);
            caretRequested=wanted;
        }
        // On a still desktop the host can send just one picture every 180 ms.
        // Confirm those promptly so one delayed idle frame cannot expire input.
        long now=System.nanoTime();
        // A codec switch can retire picture one before it produces output.
        if (lastReceipt==0 || id%3==0 || now-lastReceipt>=100_000_000L){
            if(direct!=null)echoReceipt(id);
            send(RECEIVED,id);
            lastReceipt=now;
        }
    }

    private void send(int kind,int count) throws IOException {
        write(0,kind,count);
    }

    private synchronized void write(long permission,int kind,int count) throws IOException {
        for(int i=7;i>=0;--i){feedback[i]=(byte)permission;permission>>>=8;}
        feedback[8]=(byte)kind;
        feedback[9]=(byte)(count>>>24); feedback[10]=(byte)(count>>>16);
        feedback[11]=(byte)(count>>>8); feedback[12]=(byte)count;
        out.write(feedback);
    }

    @Override public void close() {
        try {socket.close();} catch(IOException ignored) {}
        var attempt=retry;
        if(attempt!=null)attempt.close();
        DirectVideo path=media;
        if(path!=null)path.close();
        closeDirect();
    }

    private final class PinnedHost implements X509TrustManager {
        private final byte[] pin;
        private final boolean once;
        PinnedHost(byte[] pin,boolean once) {this.pin=pin;this.once=once;}
        public void checkServerTrusted(X509Certificate[] chain,String type) throws CertificateException {
            step(once?"Verifying the invitation certificate":
                    pin==null?"Verifying the PC certificate":"Verifying the saved PC certificate");
            if(chain==null || chain.length==0)throw new CertificateException("Missing host certificate");
            X509Certificate leaf=chain[0];
            leaf.checkValidity();
            try {
                if(pin==null) leaf.verify(leaf.getPublicKey()); // LNS5 comparison still required.
                else if(!MessageDigest.isEqual(pin,hash(leaf.getEncoded())))
                    throw new CertificateException("The saved PC certificate does not match.");
            } catch(GeneralSecurityException e){throw new CertificateException("Cannot verify this PC.",e);}
            step(once?"Completing the secure connection":"Authenticating this phone to the PC");
        }
        public void checkClientTrusted(X509Certificate[] c,String t) throws CertificateException {throw new CertificateException();}
        public X509Certificate[] getAcceptedIssuers(){return new X509Certificate[0];}
    }
}
