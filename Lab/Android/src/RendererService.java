package org.arcsec.viewer;

import android.app.Service;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.net.*;
import android.os.*;
import android.view.Surface;
import java.io.IOException;

/** The renderer only sees the current single-use video invitation, never the overnight claim. */
public final class RendererService extends Service {
    private volatile LanSession current;
    private volatile long refresh;
    private volatile boolean requestedStop;
    private final Handler main=new Handler(Looper.getMainLooper());

    private void close(){
        LanSession live=current;
        if(live!=null)live.close();
    }

    private final class RendererBinder extends IRenderer.Stub {
        private final int profile;
        RendererBinder(int profile){this.profile=profile;}
        public int version(){return RendererBuild.CODE;}
        public void refresh(long period){refresh=period;}
        public void stop(){requestedStop=true;close();}
        public void play(Surface target,Network cellular,String address,String invitation,long deadline,
                         long period,IProgress progress){
            if(getPackageManager().checkSignatures(Binder.getCallingUid(),android.os.Process.myUid())!=PackageManager.SIGNATURE_MATCH)
                throw new SecurityException("Controller signature mismatch");
            if(current!=null)throw new IllegalStateException("Renderer already in use");
            LanSession session=new LanSession();
            // Profiles use the original experiment IDs. The actual bound
            // renderer version stays constant when switching built-in trials.
            // The controller also packages setup and update-check renderers (599/600).
            // Keep their profile meanings unchanged until a trial release arrives.
            session.configureTrial(profile,RendererBuild.CODE>=680 && address.startsWith("lab:"),RendererBuild.REFRESH_TRIAL);
            session.earlyHandoff=RendererBuild.CODE>=700 && profile==570 && address.startsWith("lab:");
            session.settleRelay=session.earlyHandoff && RendererBuild.CODE>=720;
            session.progressHandoff=session.earlyHandoff && RendererBuild.CODE>=730;
            session.settleRepairs=session.earlyHandoff && RendererBuild.CODE>=750;
            session.checkStalledRelay=session.earlyHandoff && RendererBuild.CODE>=760;
            session.creditDirectPictures=session.earlyHandoff && RendererBuild.CODE>=770;
            session.quickHandoff=session.earlyHandoff && RendererBuild.CODE>=800;
            session.timedHandoff=session.earlyHandoff && RendererBuild.CODE>=820;
            session.pairedPulseHandoff=session.earlyHandoff && RendererBuild.CODE>=830;
            if(RendererBuild.BUNDLED || address.startsWith("lab:"))
                session.log.event((RendererBuild.BUNDLED?"Built-in":"Renderer "+RendererBuild.CODE)+" profile "+profile);
            refresh=period;
            requestedStop=false;
            current=session;
            long end=Math.min(deadline,SystemClock.elapsedRealtime()+900_000);
            new Thread(()->render(session,target,cellular,address,invitation,end,progress),
                    "Arcsec test renderer").start();
        }
    }

    @Override public IBinder onBind(Intent intent){
        return new RendererBinder(intent.getAction()==null?RendererBuild.CODE:Integer.parseInt(intent.getAction()));
    }
    @Override public boolean onUnbind(Intent intent){close();return false;}

    private void render(LanSession session,Surface surface,Network cell,String address,String invitation,
                        long end,IProgress progress){
        ConnectivityManager network=getSystemService(ConnectivityManager.class);
        Runnable timeout=session::close;
        main.postDelayed(timeout,Math.max(0,end-SystemClock.elapsedRealtime()));
        boolean interrupted=false;
        boolean[] early={false};
        try(session){
            var caps=network.getNetworkCapabilities(cell);
            if(caps==null || !caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)
                    || caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
                    || !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
                    || !network.bindProcessToNetwork(cell))throw new IOException("Cellular network unavailable");
            session.enableControl=false;
            session.preferHevc=true;
            session.tryDirectVideo=true;
            session.allowLocalVideo=false;
            session.requestFec=true;
            if(address.startsWith("lab:")){
                session.log.event("Internet · saved lab PC");
                session.connectLab(Integer.parseInt(address.substring(4)),invitation);
            }else{
                session.log.event("Internet · overnight invitation");
                session.connectInternetInvitation(address,invitation);
            }
            session.log.event("Display ready");
            new Playback(session,surface,new Playback.Display(){
                public long refreshPeriod(){return refresh;}
                public void picture(long time,int x,int y){}
                public void size(int w,int h,String decoder){
                    try{progress.size(w,h,decoder);}catch(RemoteException gone){session.close();}
                }
                public void stats(String text,String detail){
                    try{progress.counters(session.log.liveRender());}catch(RemoteException gone){session.close();}
                    if((RendererBuild.BUNDLED || address.startsWith("lab:")) && session.log.earlySample()){
                        early[0]=true;
                        session.close();
                    }
                }
            }).run();
        }catch(Exception error){
            if(SystemClock.elapsedRealtime()<end && !early[0] && !requestedStop){
                interrupted=true;
                session.log.failure(error);
            }
        }finally{
            main.removeCallbacks(timeout);
            surface.release();
            network.bindProcessToNetwork(null);
            current=null;
        }
        session.log.finish(interrupted?"Connection closed":early[0]?"Early sample complete":
                requestedStop?"Playback stopped":"Timed round complete");
        NightStats stats=new NightStats();
        session.log.addTo(stats);
        Bundle data=new Bundle();
        data.putBoolean("interrupted",interrupted);
        data.putInt("rendered",stats.rendered);
        data.putInt("short",stats.shortGaps);
        data.putInt("long",stats.longGaps);
        data.putLong("worst",stats.worst);
        data.putLong("span",stats.span);
        data.putIntArray("latency",stats.latency);
        String report=session.log.report();
        if(!RendererBuild.BUNDLED && address.startsWith("lab:"))
            report+="\nOptional relay copies "+(session.skipRelayCopies?"off":"on")+
                    ", requests skipped "+session.skippedCopyRequests+", relay handoff enabled\n"+
                    "HEVC refresh spacing "+(session.fastRefresh?"adaptive, max 3 requests per 2 s":"standard")+"\n";
        data.putString("report",report);
        try{progress.finished(data);}catch(RemoteException gone){/* Controller closed. */}
    }
}
