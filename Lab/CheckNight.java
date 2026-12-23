package org.arcsec.viewer;
import java.io.*;
import java.net.*;
import java.nio.file.*;
import java.util.*;
import javax.net.ssl.*;

public class CheckNight {
    static void checkCopyTrial() throws Exception {
        try(var session=new LanSession();
            var udp=new DatagramSocket(new InetSocketAddress(InetAddress.getLoopbackAddress(),0));
            var path=new DirectVideo(udp,new byte[76],1)){
            udp.setSoTimeout(20); // Same starting socket timeout as the route handshake.
            session.configureTrial(560,false,false);
            if(session.skipRelayCopies || !session.spaceUnusedCopies)throw new AssertionError("Built-in profile changed");
            session.configureTrial(560,true,false);
            path.fastRepair=path.hevc=true;
            if(path.read(2,session)!=null || path.copyRequests!=0 || session.skippedCopyRequests!=1 ||
                session.awaitingCopy() || session.fasterSettle || session.spaceUnusedCopies)
                throw new AssertionError("No-copy trial failed to hand off after silence");
            session.configureTrial(560,true,true);
            if(!session.fastRefresh || session.skipRelayCopies || session.spaceUnusedCopies || session.fasterSettle)
                throw new AssertionError("Refresh trial must only change refresh timing");
            path.recordRefresh(1_000_000_000L);
            if(path.refreshAllowedAt(2,false)!=3_000_000_000L || path.refreshAllowedAt(4,false)!=1_600_000_000L ||
                path.refreshAllowedAt(2,true)!=1_080_000_000L)throw new AssertionError("HEVC refresh spacing");
            path.recordRefresh(1_100_000_000L);
            path.recordRefresh(1_200_000_000L);
            if(path.refreshAllowedAt(4,true)!=3_000_000_000L)throw new AssertionError("Rolling refresh request limit");
            session.configureTrial(570,true,true);
            if(session.fastRefresh || session.skipRelayCopies || session.fasterSettle || session.spaceUnusedCopies)
                throw new AssertionError("Control must restore optional copies with identical pacing");
            path.feedback(60,40);
            path.probes=new Diagnostics();
            long start=1_000_000_000L;
            for(int i=0;i<=3;i++)path.probes.relayPulse(50*i,start+i*50_000_000L);
            if(!path.relayReadyAfterSilence(start,start+150_000_000L,false) ||
                    path.relayReadyAfterSilence(start+40_000_000L,start+150_000_000L,false) ||
                    !path.relayReadyAfterSilence(start+40_000_000L,start+150_000_000L,true) ||
                    path.relayReadyAfterSilence(start+60_000_000L,start+150_000_000L,true) ||
                    path.relayReadyAfterSilence(start,start+230_000_000L,true))
                throw new AssertionError("Early handoff requires sustained UDP silence and a live relay");
            path.probes=null;
            path.startHandoff(3,true);
            long repair=System.nanoTime();
            if(path.playingRepairs(repair))throw new AssertionError("No relay video yet");
            path.replayDelivered(repair);
            if(!path.playingRepairs(repair+65_000_000L) || path.playingRepairs(repair+200_000_000L))
                throw new AssertionError("Only defer a probe return while HEVC repairs are arriving");
            path.startHandoff(3,true);
            if(path.playingRepairs(repair+90_000_000L))throw new AssertionError("A new outage must race immediately");
            path.pause(3);
            long now=System.nanoTime();
            if(path.nextProbeDelay(now)==0 || path.nextProbeDelay(now-210_000_000L)!=0)
                throw new AssertionError("Only hold the return while relay video is flowing");
            path.startHandoff(4,false);
            path.pause(4);
            if(path.nextProbeDelay(System.nanoTime())!=0)
                throw new AssertionError("Fresh route verification must remain immediate");
        }
        System.out.println("PASS no-copy handoff and independent HEVC refresh trial with rolling limit");
    }

    static void checkRenderTiming(){
        Diagnostics log=new Diagnostics();
        log.event("HEVC 4:2:0 1920x1080");
        for(int i=0;i<32;i++)log.event("Route change");
        log.event("Adaptive HEVC resize to 1280x720");
        for(int i=0;i<24;i++)log.event("Route change");
        if(!log.report().contains("HEVC 4:2:0 1920x1080") || !log.report().contains("1280x720"))
            throw new AssertionError("Handoffs hid a decoder or resize event");
        long first=System.nanoTime()/1000*1000;
        byte[] fields=new byte[28];
        log.pathTiming(first,1,true,false,fields,100,true,first);
        log.received(first,fields,null,false);
        log.rendered(first/1000,first+8_000_000L,8_333_333L);
        long late=first+100_000_000L;
        fields[4]=4;fields[5]=76; // 110 ms send gap on the skipped picture
        log.pathTiming(late,2,true,false,fields,0,true,late);
        log.received(late,fields,null,false);
        log.completed(late,false,FramePacer.NO_SLOT,2);
        fields[4]=0;
        long next=late+20_000_000L;
        log.pathTiming(next,3,true,false,fields,100,true,first+15_000_000L);
        log.rendered(next/1000,next+8_000_000L,8_333_333L);
        String report=log.report();
        if(!report.contains("Receipt to Surface render p50 / p95 ms 8 / 8 ") ||
           !report.contains("UDP complete to Surface p50 / p95 / max ms 8 / 113 / 113.0, matched 2 ") ||
           !report.contains("UDP 100.0 120.00 ") || !report.contains(" 110.0 1\n") ||
           !report.contains("excess beyond 100 ms total 20.0 ms"))throw new AssertionError(report);
        log.rendered(next/1000+50_000,next+57_999_998L,8_333_333L);
        log.rendered(next/1000+150_000,next+157_999_994L,8_333_333L);
        if(!log.report().contains("gaps >=45.8 / >=95.8 ms 3 / 2,") ||
           !log.report().contains("gaps >=50 / >=100 ms 2 / 1,"))throw new AssertionError("Refresh rounding");
        Diagnostics sample=new Diagnostics();
        for(int i=0;i<=7200;i++){
            long pts=first+i*1_000_000_000L/60;
            sample.rendered(pts/1000,pts+8_000_000L,8_333_333L);
        }
        long later=first+121_000_000_000L;
        sample.rendered(later/1000,later+8_000_000L,8_333_333L);
        String timed=sample.report();
        if(!timed.contains("First 120 s Surface 120.000 s, 7201 callbacks, 60.000 fps, gaps >=50 / >=100 / >=250 ms 0 / 0 / 0, max 16.7 ms, excess beyond 100 ms 0.0 ms, p95 8 ms") ||
           !timed.contains("gaps >=50 / >=100 ms 1 / 1, max 1000.0 ms"))throw new AssertionError(timed);
        System.out.println("PASS skipped head, in-order wait, Surface gap excess, 120 Hz rounding and fixed sample");
    }
    static void checkRendererSetup()throws IOException{
        String local="android.permission.ACCESS_LOCAL_NETWORK";
        int granted=2,implicit=4; // Android PackageInfo flags, on a desktop JVM.
        RendererPermissions.verify(new String[]{"android.permission.INTERNET",local,
                "android.permission.ACCESS_NETWORK_STATE"},new int[]{granted,implicit|granted,granted},36,37);
        for(String name:new String[]{local,"android.permission.CAMERA"}){
            try{
                RendererPermissions.verify(new String[]{name},
                        new int[]{name.equals(local)?granted:implicit},36,37);
                throw new AssertionError("Unexpected permission accepted "+name);
            }catch(IOException expected){
                if(!expected.getMessage().contains(name))throw expected;
            }
        }
        System.out.println("PASS Android 17 implicit local network and rejection of extra renderer permissions");
        var other=new RendererInstall.Installation(590,false);
        if(!other.needsSetup() || !new RendererInstall.Installation(589,false).needsSetup())
            throw new AssertionError("Older renderer must allow confirmed repair");
        try{
            other.managedCode();
            throw new AssertionError("Unmanaged renderer allowed an automatic update");
        }catch(RendererInstall.OtherInstaller expected){}
        var ready=new RendererInstall.Installation(590,true);
        if(ready.needsSetup() || ready.managedCode()!=590 || new RendererInstall.Installation(610,false).needsSetup())
            throw new AssertionError("Unexpected reinstall or downgrade");
        System.out.println("PASS confirmed renderer repair and unattended update ownership");
    }
    static void checkHeat(){
        if(NightPower.issue(false,false,80,100)==null || NightPower.issue(true,false,21,100)!=null ||
                NightPower.issue(true,false,40,200)==null || NightPower.issue(true,false,-1,100)==null ||
                NightPower.issue(false,true,10,100)!=null)
            throw new AssertionError("Charger and battery reserve checks");
        System.out.println("PASS charger default, battery opt-in and reserve cutoff");
        var heat=new NightThermals();
        heat.sample(0,0);
        heat.beginRound(0);
        heat.sample(1000,1);
        heat.sample(61000,3);
        String stats=heat.endRound(61000);
        if(!heat.cooling || !heat.pausedRound || !stats.contains("Thermal peaks by minute light severe")
                || !stats.contains("Thermal pause at 61 s"))throw new AssertionError(stats);
        heat.sample(62000,1);
        heat.sample(181000,2);
        heat.sample(182000,1);
        heat.sample(301999,0);
        if(!heat.cooling)throw new AssertionError("Cooling resumed early");
        heat.sample(302000,1);
        heat.beginRound(302000);
        if(heat.cooling || heat.pausedRound || !heat.total(302000).equals("Cooling time 241 s"))
            throw new AssertionError("No automatic restart");
        System.out.println("PASS severe pause, timer reset on moderate, restart after 120 s cool");
    }
    static void checkOffer(NightLink link,Path dir,InetSocketAddress endpoint,int round,int installed,int expected,String report)throws Exception{
        String offer=link.exchange(endpoint,round,true,report,installed);
        if(link.offered==null || link.offered.version()!=expected ||
                !Arrays.equals(link.offered.apk(),Files.readAllBytes(dir.resolve("renderer-"+expected+".apk"))))
            throw new AssertionError("Wrong renderer offer: "+offer);
        System.out.println("PASS authenticated result-driven renderer transfer "+installed+" -> "+expected);
    }
    static void checkMotion(int port,String next)throws Exception{
        try(var video=new LanSession()){
            video.preferHevc=true;
            video.enableControl=false;
            video.tryDirectVideo=true;
            video.allowLocalVideo=false;
            video.connectLab(port,next.split("#")[1]);
            var frame=new LanSession.Picture();
            for(int i=0;i<10;i++){
                video.read(frame);
                if(frame.permission!=0 || !frame.hevc || frame.size<=0)throw new AssertionError("Expected view-only HEVC");
                video.receipt(frame.id);
            }
            System.out.println("HEVC via "+video.videoRoute());
        }
    }
    public static void main(String[] args) throws Exception {
        checkCopyTrial();
        if(args.length==2){
            // A disposable iroh peer gives the test the port and TLS pin over stdin.
            String[] local=new BufferedReader(new InputStreamReader(System.in)).readLine().split(" ");
            int port=Integer.parseInt(local[0]);
            var endpoint=new InetSocketAddress("127.0.0.1",port);
            var link=new NightLink(local[1]);
            link.feedback=true;
            boolean pauseTest=args[1].equals("pause");
            int candidate=args[1].matches("[0-9]+")?Integer.parseInt(args[1]):0;
            int rounds=pauseTest?2:candidate>0?3:1;
            String host="";
            Path run=null;
            for(int n=1;n<=rounds;n++){
                if(n==1 || pauseTest || n==3){
                    String next=link.exchange(endpoint,n-1,true,"",0,false,520);
                    if(n==1)host=link.build;
                    if(!host.equals(link.build))throw new AssertionError("Unexpected Windows change");
                    checkMotion(port,next);
                }
                boolean pause=pauseTest && n==1;
                if(candidate>0 && n<rounds){
                    if(n==1){
                        try(var paths=Files.list(Path.of(args[0]))){
                            run=paths.filter(p->Files.exists(p.resolve("station.run")) && !Files.exists(p.resolve("end.txt"))).findFirst().orElseThrow();
                        }
                        Files.copy(run.getParent().getParent().resolve("renderer-"+candidate+".apk"),run.resolve("renderer-"+candidate+".apk"));
                    }
                    Files.writeString(run.resolve("update-00"+n+".txt"),"590\n"+candidate+"\nCodex: test paired delivery");
                }
                for(int i=0;i<8;i++){
                    try {
                        int renderer=candidate>0 && n==2?590:0;
                        String reply=link.exchange(endpoint,n,n<rounds,pause?"Display paused · partial round":"Smoke sample",renderer,pause,520);
                        if(!link.saved)throw new AssertionError("Missing report receipt");
                        if(candidate>0 && n==1){
                            if(link.acceptedUpdate || !link.build.equals(host))throw new AssertionError("Offered update without opt-in");
                            checkMotion(port,reply);
                            System.out.println("PASS paired built-in run ignores a staged APK");
                        }else if(candidate>0 && n==2){
                            if(link.offered==null || link.offered.version()!=candidate || link.nextProfile!=0 ||
                               !link.why.equals("Codex: test paired delivery") ||
                               !Arrays.equals(link.offered.apk(),Files.readAllBytes(run.resolve("renderer-"+candidate+".apk"))) ||
                               Files.exists(run.resolve("reports/003.host")))throw new AssertionError("Wrong paired renderer delivery");
                            System.out.println("PASS paired renderer "+candidate+" and change note before next worker");
                        }else if(!(pause?reply.startsWith("COOL "):reply.equals("DONE")))
                            throw new AssertionError("Missing delivery receipt or unexpected station response");
                        break;
                    }catch(IOException wait){if(i==7)throw wait;Thread.sleep(300);}
                }
            }
            if(pauseTest){
                var stats=new NightStats();
                stats.rendered=600;
                stats.pause(5000);
                stats.resume(25000);
                if(!stats.summary(30000).contains("60.00 including setup"))throw new AssertionError("Hidden time counted");
                System.out.println("PASS paired display pause, resume on same claim and hidden time excluded");
            }
            System.out.println("PASS paired lab, motion video and report receipt through bridge");
            return;
        }
        checkRendererSetup();
        checkHeat();
        checkRenderTiming();
        String sample="HEVC 4:2:0 1920x1080\n+900.01s  Timed round complete\n"+
            "MediaCodec Surface callbacks 53555, 59.62 fps, last display 60.0 Hz, gaps >=50 / >=100 ms 430 / 20, max 270.8 ms\n"+
            "Receipt to Surface render p50 / p95 ms 10 / 15 (callbacks may be delayed or missing)\n"+
            "Callbacks by reported display rate (60 / 120 / other Hz) 53555 / 0 / 0\n"+
            "Whole picture requests 0, relay batches requested 20, backup pictures used 0\n";
        Path dir=Path.of(args[0]);
        String[] pair=Files.readAllLines(dir.resolve("ready.txt")).get(0).split("#");
        int port=Integer.parseInt(pair[0].split(":")[1]);
        var endpoint=new InetSocketAddress("127.0.0.1",port);
        NightLink link=new NightLink(pair[1]);
        link.feedback=true;
        String prev="";
        for(int round=0;round<=10;round++){
            String result="";
            for(int wait=0;wait<6;wait++){
                try{
                    if(round==1){
                        for(String report:new String[]{"Thermal pause at 61 s",""}){
                            String hold=link.exchange(endpoint,1,true,report,520,true);
                            if(!hold.equals("COOL "+pair[0]) || link.offered!=null || Files.exists(dir.resolve("reports/002.host")))
                                throw new AssertionError("Unexpected launch during cooling");
                        }
                        System.out.println("PASS cooling uploads report, renews claim without launching video or installing");
                        result=link.exchange(endpoint,1,true,"");
                    }else if(round==2 || round==3){
                        if(round==2)checkOffer(link,dir,endpoint,2,520,530,sample);
                        else checkOffer(link,dir,endpoint,3,530,570,sample.replace("10 / 15","10 / 20"));
                        result=link.exchange(endpoint,round,true,"");
                    }else if(round==4 || round==5){
                        if(round==4)Files.writeString(dir.resolve("next-renderer.txt"),"570");
                        int profile=round==4?520:530;
                        int expected=round==4?530:570;
                        String shorter=sample.replace("53555","7155").replace("900.01","121.0");
                        String report=round==4?shorter.replace("Timed round","Manual sample"):
                            shorter.replace("10 / 15","10 / 20").replace("Timed round","Early sample");
                        link.exchange(endpoint,round,true,report,0,false,profile);
                        if(!link.saved || !link.why.contains(round==4?"relay requests":"Restore"))
                            throw new AssertionError("Missing receipt or change explanation "+link.why);
                        if(link.nextProfile!=expected || link.offered!=null || link.acceptedUpdate)
                            throw new AssertionError("Expected built-in profile "+expected+" without an APK");
                        System.out.println("PASS built-in profile "+profile+" -> "+expected+" without installation");
                        result=link.exchange(endpoint,round,true,"",0,false,expected);
                    }else if(round==6){
                        Files.writeString(dir.resolve("profile-006.txt"),"520\nRestore baseline after review");
                        link.exchange(endpoint,round,true,sample,0,false,570);
                        if(!link.saved || link.nextProfile!=520 || !link.why.equals("Restore baseline after review"))
                            throw new AssertionError("Missing reviewer note");
                        System.out.println("PASS reviewed profile and explanation at requested boundary");
                        result=link.exchange(endpoint,round,true,"",0,false,520);
                    }else if(round>=7 && round<=9){
                        String report=sample.replace("60.0 Hz","120.0 Hz").replace("53555 / 0 / 0","0 / 53555 / 0")
                                .replace("59.62",round==7?"58.40":"58.30");
                        if(round==8)report=report.replace("Timed round","Early sample").replace("53555","7155")
                                .replace("900.01","122.73").replace("430 / 20","57 / 3");
                        result=link.exchange(endpoint,round,true,report,0,false,round==7?520:530);
                        if(round==7){
                            if(link.nextProfile!=530)throw new AssertionError("Missing backup trial");
                            result=link.exchange(endpoint,round,true,"",0,false,530);
                        }else if(link.nextProfile!=0 || !link.why.contains(round==8?"one more":"two comparable"))
                            throw new AssertionError("Discarded a comparable trial below 59 fps: "+link.why);
                        if(round==9)System.out.println("PASS below-target jitter and weighted early and timed samples");
                    }else result=link.exchange(endpoint,round,round<10,round==0?"":"Log "+round);
                    break;
                }catch(IOException e){if(wait==5)throw e;Thread.sleep(250);}
            }
            if(round==10){
                if(!link.saved || !result.equals("DONE"))throw new AssertionError("No final confirmation");
                if(!Files.readString(dir.resolve("reports/001.txt")).equals("Arcsec-Renderer=520\nThermal pause at 61 s")
                        || !Files.readString(dir.resolve("reports/010.txt")).equals("Log 10"))throw new AssertionError("Logs");
                System.out.println("PASS authenticated reports and shutdown");break;
            }
            String[] video=result.split("#");
            if(link.build.isEmpty() || link.change.isEmpty())throw new AssertionError("Missing host version or note");
            if(!video[0].equals(pair[0]) || result.equals(prev))throw new AssertionError("Wrong address or reused video invite");
            prev=result;
            try(var s=new LanSession()){
                s.preferHevc=true;s.enableControl=false;
                s.connectLab(port,video[1]);
                var frame=new LanSession.Picture();
                int hevc=0;
                for(int i=0;i<32 && hevc<10;i++){
                    s.read(frame);
                    if(frame.permission!=0)throw new AssertionError("Unexpected control permission");
                    if(frame.hevc && frame.size>0)hevc++;
                    s.receipt(frame.id);
                }
                if(hevc<10)throw new AssertionError("HEVC absent");
                if(round==0){
                    Files.writeString(dir.resolve("next-build.txt"),"66");
                }
                System.out.println("PASS round "+(round+1)+" fresh pinned invitation, 10 HEVC frames, view only");
            }
        }
    }
}
