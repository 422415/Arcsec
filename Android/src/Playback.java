package org.arcsec.viewer;

import android.graphics.*;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import android.media.MediaFormat;
import android.os.Handler;
import android.os.Looper;
import android.view.Surface;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.util.*;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.TimeUnit;

/** One socket reader and one decoder. Pool ownership ends only after a picture
 * has been copied into a codec input buffer. The transport can restart at a
 * verified IDR, but this queue always decodes its input in order. */
final class Playback {
    interface Display {
        long refreshPeriod();
        void size(int width,int height,String decoder);
        void picture(long arrived,int x,int y,int caretX,int caretY);
        void stats(String summary,String detail);
    }
    private final LanSession session;
    private final Surface surface;
    private final Display display;
    private final ArrayBlockingQueue<LanSession.Picture> free=new ArrayBlockingQueue<>(4);
    private final ArrayBlockingQueue<LanSession.Picture> ready=new ArrayBlockingQueue<>(4);
    private final Map<Long,Frame> decoding=new LinkedHashMap<>();
    private final MediaCodec.BufferInfo info=new MediaCodec.BufferInfo();
    private FramePacer pacer;
    private final long[] durations=new long[240];
    private long measured,bytes,started,receivedPts;
    private int shown,late,renderStart;
    private volatile Exception failure;
    private MediaCodec codec;
    private boolean highRateHevc;
    private VideoConfig config;
    private int adaptiveWidth,adaptiveHeight;
    private String description;
    private int width,height;
    private final Paint paint=new Paint(Paint.FILTER_BITMAP_FLAG);

    private static final class Frame {
        final long time,permission;
        final int id,x,y,caretX,caretY,bytes,fps;
        final VideoConfig format;
        Frame(LanSession.Picture p,VideoConfig format){
            time=p.arrived;permission=p.permission;id=p.id;x=p.x;y=p.y;bytes=p.size;fps=p.fps;
            caretX=p.caretX;caretY=p.caretY;
            this.format=format;
        }
    }

    static void chooseDecoder(LanSession session){
        String mime=session.preferHevc?MediaFormat.MIMETYPE_VIDEO_HEVC:MediaFormat.MIMETYPE_VIDEO_AVC;
        session.height60=1080;
        for(MediaCodecInfo info:new MediaCodecList(MediaCodecList.REGULAR_CODECS).getCodecInfos()){
            if(info.isEncoder() || !info.isHardwareAccelerated() ||
                    !Arrays.asList(info.getSupportedTypes()).contains(mime))continue;
            var video=info.getCapabilitiesForType(mime).getVideoCapabilities();
            if(!video.isSizeSupported(1920,1080))continue;
            session.decoderName=info.getName();
            for(int h:new int[]{720,1080,1440,2160}){
                if(h>1080 && !session.preferHevc)break;
                int w=h*16/9;
                if(h>1080 && video.areSizeAndRateSupported(w,h,60))session.height60=h;
                if(h<=session.height60 && video.areSizeAndRateSupported(w,h,120))session.height120=h;
            }
            break;
        }
        session.log.event("Decoder limits at 60 / 120 fps (height) "+session.height60+" / "+session.height120);
    }

    static void preferRefresh(Surface surface,float hz){
        if(hz>0 && surface.isValid())surface.setFrameRate(hz,Surface.FRAME_RATE_COMPATIBILITY_FIXED_SOURCE,
                Surface.CHANGE_FRAME_RATE_ONLY_IF_SEAMLESS);
    }

    Playback(LanSession session,Surface target,Display display) {
        this.session=session;surface=target;this.display=display;
        for(int i=0;i<4;i++)free.add(new LanSession.Picture());
    }

    void run() throws Exception {
        Thread decoder=new Thread(()->{
            try { decode(); }
            catch(InterruptedException stopping){Thread.currentThread().interrupt();}
            catch(Exception e){failure=e;session.close();}
            finally { release(); }
        },"Arcsec decoder");
        decoder.start();
        try {
            while(true){
                LanSession.Picture p=free.poll(6,TimeUnit.SECONDS);
                if(p==null) throw new IOException("Video decoding stalled. Reconnect to try again.");
                session.read(p);
                ready.add(p);
            }
        } catch(Exception e) {
            if(failure!=null)throw failure;
            throw e;
        } finally {
            decoder.interrupt();
            session.close();
            decoder.join();
        }
    }

    private void release(){
        if(codec!=null)codec.release();
        codec=null;config=null;decoding.clear();
    }

    private void format(int w,int h,String decoder){
        width=w;height=h;description=decoder;
        shown=late=0;bytes=0;measured=started=System.nanoTime();
        renderStart=session.log.renderCount();
        display.size(w,h,decoder);
    }

    private void open(VideoConfig next,int fps) throws IOException {
        release();
        int maxHeight=session.height60==0?1080:session.height60;
        if(next.height>maxHeight || next.width>maxHeight*16/9)
            throw new IOException("Video exceeds the phone’s negotiated decoder size.");
        config=next;
        String mime=next.hevc?MediaFormat.MIMETYPE_VIDEO_HEVC:MediaFormat.MIMETYPE_VIDEO_AVC;
        MediaFormat format=MediaFormat.createVideoFormat(mime,next.width,next.height);
        format.setByteBuffer("csd-0",ByteBuffer.wrap(next.csd0));
        if(next.csd1!=null)format.setByteBuffer("csd-1",ByteBuffer.wrap(next.csd1));
        format.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE,LanSession.MAX_FRAME);
        format.setInteger(MediaFormat.KEY_PRIORITY,0);
        // Startup congestion can lower the first frame's cap. Reserve the
        // negotiated rate for the decoder even while delivery ramps up.
        int operatingRate=session.targetFps==120 && session.height120>=next.height?120:fps;
        if(operatingRate>0)format.setInteger(MediaFormat.KEY_OPERATING_RATE,operatingRate);
        codec=session.decoderName!=null && next.hevc==session.preferHevc
                ?MediaCodec.createByCodecName(session.decoderName):MediaCodec.createDecoderByType(mime);
        MediaCodecInfo decoder=codec.getCodecInfo();
        MediaCodecInfo.CodecCapabilities caps=decoder.getCapabilitiesForType(mime);
        adaptiveWidth=adaptiveHeight=0;
        int maxW=Math.max(1920,next.width),maxH=Math.max(1080,next.height);
        if(next.hevc && caps.isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_AdaptivePlayback)
                && caps.getVideoCapabilities().isSizeSupported(maxW,maxH)){
            format.setInteger(MediaFormat.KEY_MAX_WIDTH,adaptiveWidth=maxW);
            format.setInteger(MediaFormat.KEY_MAX_HEIGHT,adaptiveHeight=maxH);
        }
        boolean lowLatency=caps.isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_LowLatency);
        if(lowLatency)format.setInteger(MediaFormat.KEY_LOW_LATENCY,1);
        highRateHevc=next.hevc && next.height>1080 && operatingRate>60 && decoder.isHardwareAccelerated();
        if(highRateHevc)format.setInteger(MediaFormat.KEY_FRAME_RATE,operatingRate);
        // Some Snapdragon codecs expose only the vendor control. Ask the
        // selected codec about the exact parameter before configuring it.
        boolean qtiLatency=false;
        if(highRateHevc && !lowLatency){
            String key="vendor.qti-ext-dec-low-latency.enable";
            var parameter=codec.getParameterDescriptor(key);
            if(parameter!=null && parameter.getType()==MediaFormat.TYPE_INTEGER){
                format.setInteger(key,1);
                qtiLatency=true;
            }
        }
        String type=next.hevc?"HEVC 4:2:0":"H.264";
        session.log.event(type+" "+next.width+"x"+next.height+" "+decoder.getName()+
                (decoder.isHardwareAccelerated()?" hardware":" software")+", low latency requested="+
                (qtiLatency?"true (QTI)":Boolean.toString(lowLatency))+", operating rate="+operatingRate);
        codec.configure(format,surface,null,0);
        pacer=new FramePacer();
        // PTS carries the local complete-picture receipt time in microseconds.
        // Use the reported render time, even if Android batches notifications.
        codec.setOnFrameRenderedListener((source,pts,ns)->session.log.rendered(pts,ns,display.refreshPeriod()),
                new Handler(Looper.getMainLooper()));
        codec.start();
        preferRefresh(surface,session.displayHz);
        format(next.width,next.height,type+" · "+decoder.getName()+(decoder.isHardwareAccelerated()?" · hardware":" · software"));
    }

    private void decode() throws Exception {
        LanSession.Picture p=null;
        int offset=0;
        while(!Thread.interrupted()){
            if(p==null){
                p=decoding.isEmpty()?ready.take():ready.poll();
                if(p!=null){
                    if(!p.avc && !p.hevc) {
                        if(codec!=null)release();
                        jpeg(p);free.add(p);p=null;continue;
                    }
                    VideoConfig next=VideoConfig.changes(p.data,p.size,p.hevc,config);
                    offset=0;
                    if(next!=config){
                        // Adaptive Surface decoding needs the new parameter sets
                        // and the random access picture in a single input buffer.
                        if(config!=null && next.hevc && next.width<=adaptiveWidth && next.height<=adaptiveHeight &&
                                (next.width!=config.width || next.height!=config.height))config=next;
                        else {open(next,p.fps);offset=next.slice;}
                    }
                }
            }
            if(p!=null && decoding.size()<16){
                int index=codec.dequeueInputBuffer(decoding.isEmpty()?5000:0);
                if(index>=0){
                    ByteBuffer input=codec.getInputBuffer(index);
                    if(input==null || input.remaining()<p.size-offset)throw new IOException("Video frame exceeds the decoder buffer.");
                    input.put(p.data,offset,p.size-offset);
                    long pts=Math.max(receivedPts+1,p.arrived/1000);
                    receivedPts=pts;
                    decoding.put(pts,new Frame(p,config));
                    codec.queueInputBuffer(index,0,p.size-offset,pts,0);
                    free.add(p);p=null;
                }
            }
            if(!decoding.isEmpty()){
                // A new picture can arrive while the single decoder thread
                // waits for output. Recheck input sooner inside an 8 ms slot.
                int waitUs=highRateHevc ? 500 : 2500;
                int index=codec.dequeueOutputBuffer(info,ready.isEmpty() || p!=null?waitUs:0);
                if(index>=0){
                    if((info.flags&MediaCodec.BUFFER_FLAG_CODEC_CONFIG)!=0){
                        codec.releaseOutputBuffer(index,false);
                        continue;
                    }
                    Frame f=decoding.remove(info.presentationTimeUs);
                    if(f==null) throw new IOException("Unexpected video output timestamp.");
                    // Old-size output can still be in flight after a resize.
                    if(f.format.width!=width || f.format.height!=height){
                        session.log.event("Adaptive HEVC resize to "+f.format.width+"x"+f.format.height);
                        format(f.format.width,f.format.height,description);
                    }
                    long now=System.nanoTime();
                    int queued=decoding.size()+ready.size()+(p==null?0:1);
                    long hold=info.size>0?pacer.hold(now,f.time,f.fps,display.refreshPeriod(),
                            queued,session.interacting(now)):FramePacer.EMPTY;
                    boolean draw=hold>=0;
                    if(draw)codec.releaseOutputBuffer(index,now+hold);
                    else codec.releaseOutputBuffer(index,false);
                    completed(f,draw,hold);
                }
                if(!decoding.isEmpty() && System.nanoTime()-decoding.values().iterator().next().time>4_000_000_000L)
                    throw new IOException("The decoder did not return a picture.");
            }
        }
    }

    // Only used when the PC itself selects JPEG or loses its hardware encoder.
    private void jpeg(LanSession.Picture p) throws IOException {
        BitmapFactory.Options options=new BitmapFactory.Options();
        options.inJustDecodeBounds=true;
        BitmapFactory.decodeByteArray(p.data,0,p.size,options);
        if(options.outWidth<1 || options.outWidth>1920 || options.outHeight<1 || options.outHeight>1080 ||
                !"image/jpeg".equals(options.outMimeType)) throw new IOException("Invalid JPEG picture.");
        Bitmap b=BitmapFactory.decodeByteArray(p.data,0,p.size);
        if(b==null)throw new IOException("Could not read JPEG picture.");
        if(!"JPEG".equals(description) || b.getWidth()!=width || b.getHeight()!=height){
            session.log.event("JPEG "+b.getWidth()+"x"+b.getHeight());
            format(b.getWidth(),b.getHeight(),"JPEG");
        }
        Canvas c=surface.lockHardwareCanvas();
        try {c.drawBitmap(b,null,new Rect(0,0,c.getWidth(),c.getHeight()),paint);}
        finally {surface.unlockCanvasAndPost(c);}
        completed(new Frame(p,null),true,0);
    }

    private void completed(Frame f,boolean draw,long hold) throws IOException {
        long now=System.nanoTime();
        session.log.completed(now,draw,hold,f.id);
        bytes+=f.bytes;
        if(draw){
            session.submitted(f.permission,now);
            if(shown<durations.length)durations[shown]=now-f.time;
            ++shown;
            display.picture(f.time,f.x,f.y,f.caretX,f.caretY);
        }else ++late;
        session.receipt(f.id);
        double seconds=(now-measured)*1e-9;
        if(seconds<1 || shown==0)return;
        int n=Math.min(shown,durations.length);
        Arrays.sort(durations,0,n);
        double p50=durations[(n-1)/2]*1e-6,p95=durations[(95*n+99)/100-1]*1e-6;
        double fps=shown/seconds,mbps=bytes*8e-6/seconds;
        session.log.sample(now,fps,mbps,p50,p95,durations[(99*n+99)/100-1]*1e-6,late);
        int renders=session.log.renderCount();
        String summary=String.format(Locale.US,"%d × %d   ·   %.1f submitted fps",width,height,fps);
        if(codec!=null)summary+=String.format(Locale.US,"   ·   %.1f Surface fps",(renders-renderStart)/seconds);
        renderStart=renders;
        String detail=String.format(Locale.US,"%s  •  %.1f Mb/s%nViewer median %.1f ms  ·  %.1f ms p95  ·  %d skipped  ·  %d s",
                description,mbps,p50,p95,late,(now-started)/1_000_000_000L);
        String route=session.videoRoute();
        String motion=session.log.motionStats();
        if(codec!=null && !motion.isEmpty())detail+="\n"+motion;
        if(!route.isEmpty())detail+="\n"+route;
        display.stats(summary,detail);
        measured=now;bytes=0;shown=late=0;
    }
}
