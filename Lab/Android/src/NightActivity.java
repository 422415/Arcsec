package org.arcsec.viewer;

import android.app.Activity;
import android.content.*;
import android.net.*;
import android.os.*;
import android.text.InputType;
import android.view.*;
import android.view.inputmethod.InputMethodManager;
import android.widget.*;
import java.io.*;
import java.nio.charset.StandardCharsets;
import java.time.Instant;
import java.util.Locale;
import java.util.concurrent.TimeUnit;
import static org.arcsec.viewer.Style.*;

public final class NightActivity extends Activity implements SurfaceHolder.Callback {
    private static final long MINUTE=60_000L, DURATION=8*60*MINUTE, ROUND=5*MINUTE;
    private final Handler main=new Handler(Looper.getMainLooper());
    private Style style;
    private ConnectivityManager network;
    private PowerManager power;
    private TextView status,format,counters,banner;
    private Button send;
    private LabPeer peer;
    private int hz;
    private volatile boolean manual;
    private volatile String live="";
    private String decision="";
    private int saved;
    private SurfaceView video;
    // Android can reuse the same Surface object after surfaceDestroyed. Each
    // visible interval needs a distinct identity, even for a quick app switch.
    private record Screen(Surface surface){}
    private volatile Screen screen;
    private final ConditionVariable visible=new ConditionVariable();
    private SurfaceHolder ready;
    private boolean foreground;
    private File results;
    private volatile long period=16_666_667L;
    private volatile String stopped;
    private volatile IRenderer current;
    private int renderer,profile;
    private boolean updating,checked,allowBattery;
    private String updateNote="";
    private volatile long deadline;
    private long started;
    private int round;
    private NightStats total;
    private NightThermals thermal;
    private boolean active;
    private String first;
    private NightLink host;
    private String lastSummary="";

    @Override protected void onCreate(Bundle b){
        super.onCreate(b);
        style=new Style(this);
        network=getSystemService(ConnectivityManager.class);
        power=getSystemService(PowerManager.class);
        var prefs=getPreferences(0);
        String name=prefs.getString("latest",null);
        if(name!=null)results=new File(getFilesDir(),name);
        home(prefs.getString("summary",""));
    }

    private void home(String message){
        var page=new ScrollView(this);
        insets(page,22);
        var body=style.column();
        page.addView(body);
        body.addView(style.label("ARCSEC    /    MOTION LAB",13,TEAL,true));
        style.space(body,18);
        body.addView(style.label("Cellular motion test",28,INK,true));
        style.space(body,10);
        body.addView(style.label("1080p60   ·   HEVC   ·   Automatic quality",15,INK,true));
        style.space(body,14);
        var day=new CheckBox(this);
        day.setChecked(hz==120);
        day.setOnCheckedChangeListener((v,on)->hz=on?120:60);
        day.setText("Daytime viewing · request 120 Hz");
        day.setTextColor(INK);
        day.setTextSize(16);
        body.addView(day,fill());
        body.addView(style.label("Night mode dims the screen and requests 60 Hz. Keep Wi-Fi off. Switching apps pauses video. Return to resume the test. Up to 8 hours, potentially over 10 GB.",15,DIM,false));
        style.space(body,12);
        body.addView(style.label("Motion pattern only. Severe heat pauses video until the phone stays at light or normal for 2 minutes. Critical heat ends the test.",15,DIM,false));
        style.space(body,14);
        var battery=new CheckBox(this);
        battery.setChecked(allowBattery);
        battery.setOnCheckedChangeListener((v,on)->allowBattery=on);
        battery.setText("Allow battery power for this run");
        battery.setTextColor(INK);
        battery.setTextSize(16);
        battery.setMinHeight(style.dp(48));
        body.addView(battery,fill());
        body.addView(style.label("By default, unplugging stops the test. With battery power enabled, the test stops at "+NightPower.RESERVE+"% while unplugged.",15,DIM,false));
        style.space(body,16);
        var note=style.label(message,15,INK,false);
        if(checked){
            body.addView(style.label(updateNote,15,TEAL,true));
            style.space(body,8);
            body.addView(style.label("For this test, the PC can send signed Arcsec Test Renderer updates between rounds. If Android needs confirmation, updates pause and testing continues.",15,DIM,false));
            style.space(body,8);
            body.addView(style.button("Use built-in trials instead",false,()->{checked=false;updating=false;home(message);}),fill());
        }else{
            body.addView(style.label("Built-in trials",18,TEAL,true));
            style.space(body,6);
            body.addView(style.label("Send results to your PC automatically every 5 minutes, sooner after stalls, or tap Send now. Your PC can adjust pacing and backups between rounds. No APK installs.",15,DIM,false));
            style.space(body,8);
            body.addView(style.button("Enable renderer updates for this test",false,()->{
                if(!getPackageManager().canRequestPackageInstalls()){
                    startActivityForResult(new Intent(android.provider.Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                            Uri.parse("package:"+getPackageName())),2);
                    return;
                }
                checkRenderer();
            }),fill());
            style.space(body,6);
            body.addView(style.label("Optional. Allow installs from this Lab to set up the signed Arcsec Test Renderer and check automatic updates.",14,DIM,false));
        }
        style.space(body,12);
        var code=new EditText(this);
        boolean paired=getPreferences(0).contains("station");
        code.setHint(paired?"Saved PC · leave blank to reconnect":"Paste PC setup code or invitation");
        code.setSingleLine();
        code.setInputType(InputType.TYPE_CLASS_TEXT|InputType.TYPE_TEXT_VARIATION_PASSWORD|InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
        code.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        code.setSaveEnabled(false);
        code.setTextSize(15);
        body.addView(code,fill());
        style.space(body,12);
        String start=paired?(checked?"Start on saved PC with updates":"Start on saved PC"):
                (checked?"Start with renderer updates":"Start with built-in trials");
        body.addView(style.button(start,true,()->{
            try {
                String text=code.getText().toString().trim();
                boolean station=!text.contains("#");
                String[] parts=station?null:LanSession.splitInternetInvitation(text);
                allowBattery=battery.isChecked();
                int level=power.getCurrentThermalStatus();
                String issue=issue(level);
                if(issue!=null){note.setText(issue);return;}
                if(level>=PowerManager.THERMAL_STATUS_SEVERE){note.setText("Let the phone cool before starting.");return;}
                if(cellular()==null){note.setText("Turn Wi-Fi off and check your mobile data connection.");return;}
                peer=station?new LabPeer(getPreferences(0),text):null;
                hz=day.isChecked()?120:60;
                getSystemService(InputMethodManager.class).hideSoftInputFromWindow(code.getWindowToken(),0);
                code.getText().clear();
                begin(parts);
            } catch(IOException e){note.setText(e.getMessage());}
        }),fill());
        style.space(body,16);
        body.addView(note,fill());
        if(getPreferences(0).contains("history")){
            style.space(body,10);
            body.addView(style.button("View change history",false,this::history),fill());
        }
        if(paired){
            style.space(body,10);
            body.addView(style.button("Forget saved PC",false,()->new android.app.AlertDialog.Builder(this)
                .setMessage("Remove this PC? Choose Forget phone in the PC tray menu before pairing again.")
                .setNegativeButton("Cancel",null).setPositiveButton("Forget",(d,i)->{
                    getPreferences(0).edit().remove("station").remove("phoneKey").apply();
                    home(message);
                }).show()),fill());
        }
        style.space(body,16);
        if(results!=null && results.isFile()){
            style.space(body,12);
            body.addView(style.button("Save last test log",false,()->{
                var intent=new Intent(Intent.ACTION_CREATE_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE)
                        .setType("text/plain").putExtra(Intent.EXTRA_TITLE,results.getName());
                startActivityForResult(intent,1);
            }),fill());
        }
        setContentView(page);
    }

    private void history(){
        new android.app.AlertDialog.Builder(this).setTitle("Test activity")
            .setMessage(getPreferences(0).getString("history","Waiting for the first round."))
            .setPositiveButton("Close",null).show();
    }
    private void notice(String message){
        main.post(()->{
            var prefs=getPreferences(0);
            String time=java.time.LocalTime.now().withNano(0).toString();
            String text=time+"   "+message+"\n\n"+prefs.getString("history","");
            prefs.edit().putString("history",text.substring(0,Math.min(text.length(),14000))).apply();
            if(active)banner.setText(message);
        });
    }

    private void checkRenderer(){
        TextView checking=style.label("Checking Arcsec Test Renderer…",17,TEAL,true);
        checking.setGravity(Gravity.CENTER);
        setContentView(checking);
        new Thread(()->{
            try{
                renderer=RendererInstall.setup(this);
                verifyBinding();
                checked=updating=true;
                updateNote="Renderer "+renderer+" connected · automatic updates enabled";
                main.post(()->{if(!isDestroyed())home(getPreferences(0).getString("summary",""));});
            }catch(Exception e){
                main.post(()->{
                    if(isDestroyed() || isFinishing())return;
                    home("Setup failed · "+e.getMessage());
                    if(e instanceof RendererInstall.OtherInstaller){
                        new android.app.AlertDialog.Builder(this)
                            .setTitle("Repair renderer setup")
                            .setMessage(e.getMessage()+" To retry, open its settings and uninstall only Arcsec Test Renderer. Keep Arcsec Overnight Lab and your saved PC. Return here and tap Enable renderer updates for this test.")
                            .setNegativeButton("Cancel",null)
                            .setPositiveButton("Open renderer settings",(d,i)->startActivity(new Intent(
                                android.provider.Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                                Uri.parse("package:"+RendererInstall.PACKAGE))))
                            .show();
                    }
                });
            }
        },"Arcsec update check").start();
    }
    private void verifyBinding()throws Exception{
        try(var connection=new RendererConnection(this,true,520)){connection.connect(renderer);}
    }

    @Override protected void onActivityResult(int request,int result,Intent data){
        super.onActivityResult(request,result,data);
        if(request==2){
            if(getPackageManager().canRequestPackageInstalls())checkRenderer();
            else toast("Renderer updates off · built-in trials available");
            return;
        }
        if(request!=1 || result!=RESULT_OK || data==null || data.getData()==null)return;
        File log=results;
        // The controller can stop the renderer before its socket closes. Keep
        // the controller's final status with the export, including older runs.
        String summary=getPreferences(0).getString("summary","");
        new Thread(()->{
            try(var input=new FileInputStream(log); var output=getContentResolver().openOutputStream(data.getData())){
                if(output==null)throw new IOException();
                input.transferTo(output);
                if(!summary.isEmpty())output.write(("\nOvernight Lab status\n"+summary+"\n").getBytes(StandardCharsets.UTF_8));
                toast("Log saved");
            }catch(IOException e){toast("Unable to save the log");}
        }).start();
    }
    private void toast(String s){main.post(()->Toast.makeText(this,s,Toast.LENGTH_SHORT).show());}

    private String issue(int level){
        if(level>=PowerManager.THERMAL_STATUS_CRITICAL)return "Critical heat. Test stopped.";
        Intent charge=registerReceiver(null,new IntentFilter(Intent.ACTION_BATTERY_CHANGED));
        if(charge==null)return "Power status unavailable.";
        return NightPower.issue(allowBattery,charge.getIntExtra(BatteryManager.EXTRA_PLUGGED,0)>0,
                charge.getIntExtra(BatteryManager.EXTRA_LEVEL,-1),charge.getIntExtra(BatteryManager.EXTRA_SCALE,-1));
    }
    private Network cellular(){
        Network n=network.getActiveNetwork();
        if(n==null)return null;
        var c=network.getNetworkCapabilities(n);
        return c!=null && c.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)
                && !c.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
                && c.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
                && c.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)?n:null;
    }

    private void begin(String[] parts){
        profile=checked && peer==null?0:520;
        if(!checked){
            renderer=RendererBuild.CODE;
            updating=false;
            updateNote="Built-in trials";
        }
        active=true;stopped=null;round=0;total=new NightStats();
        screen=null;ready=null;visible.close();
        started=now();deadline=started+DURATION;
        thermal=new NightThermals();
        thermal.sample(started,power.getCurrentThermalStatus());
        first=peer==null?parts[0]:"saved";host=peer==null?new NightLink(parts[1]):null;
        saved=0;live="";decision="";manual=false;
        results=new File(getFilesDir(),"Arcsec-"+System.currentTimeMillis()+".txt");
        lastSummary="";
        getPreferences(0).edit().putString("latest",results.getName()).remove("summary").apply();
        var body=style.column();
        insets(body,16);
        status=style.label("Connecting to the lab PC…",16,TEAL,true);
        body.addView(status,fill());
        style.space(body,10);
        video=new SurfaceView(this);
        video.getHolder().setFixedSize(1920,1080);
        video.getHolder().addCallback(this);
        var frame=new FrameLayout(this);
        frame.addView(video,new FrameLayout.LayoutParams(-1,-1,Gravity.CENTER));
        frame.addOnLayoutChangeListener((v,l,t,r,b,ol,ot,or,ob)->{
            int width=Math.min(r-l,(b-t)*16/9);
            if(width>0 && video.getLayoutParams().width!=width)
                video.setLayoutParams(new FrameLayout.LayoutParams(width,width*9/16,Gravity.CENTER));
        });
        body.addView(frame,new LinearLayout.LayoutParams(-1,0,1));
        format=style.label("Waiting for motion…",14,DIM,false);
        counters=style.label("",14,INK,false);
        body.addView(format,fill());
        body.addView(counters,fill());
        style.space(body,10);
        banner=style.label("Reports go to your PC automatically.",14,TEAL,true);
        banner.setMaxLines(4);
        banner.setEllipsize(android.text.TextUtils.TruncateAt.END);
        banner.setBackground(style.box(PANEL,12));
        banner.setPadding(style.dp(10),style.dp(6),style.dp(10),style.dp(6));
        banner.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        banner.setOnClickListener(v->history());
        body.addView(banner,fill());
        style.space(body,8);
        var actions=style.row();
        send=style.button("Send now",true,()->{
            if(current==null || stopped!=null || thermal.cooling)return;
            manual=true;
            send.setEnabled(false);
            status.setText("Sending this sample and continuing…");
            closeVideo();
        });
        send.setEnabled(false);
        actions.addView(send,flex());
        style.space(actions,6);
        actions.addView(style.button("Changes",false,this::history),flex());
        style.space(actions,6);
        actions.addView(style.button("Stop & send",false,()->stop("Stopped on phone")),flex());
        body.addView(actions,fill());
        var params=getWindow().getAttributes();
        params.screenBrightness=hz==60?0.04f:-1f;
        params.preferredRefreshRate=hz;
        var display=getDisplay();
        if(display!=null){
            var currentMode=display.getMode();
            for(var mode:display.getSupportedModes()){
                if(mode.getPhysicalWidth()==currentMode.getPhysicalWidth() && mode.getPhysicalHeight()==currentMode.getPhysicalHeight()
                        && Math.abs(mode.getRefreshRate()-hz)<0.5f){
                    params.preferredDisplayModeId=mode.getModeId();
                    break;
                }
            }
        }
        getWindow().setAttributes(params);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        setContentView(body);
        notice((hz==60?"Night · dim 60 Hz":"Day · 120 Hz")+" requested · automatic reporting on");
        if(updating)notice(updateNote);
        main.post(watch);
    }
    private static long now(){return SystemClock.elapsedRealtime();}
    private final Runnable watch=new Runnable(){
        public void run(){
            if(!active || stopped!=null)return;
            long time=now();
            boolean paused=thermal.cooling;
            int level=power.getCurrentThermalStatus();
            thermal.sample(time,level);
            String problem=issue(level);
            if(problem!=null){stop(problem);return;}
            if(time>=started+DURATION){stop("Eight hours complete");return;}
            if(thermal.cooling){
                if(!paused)closeVideo();
                status.setText(thermal.coolingStatus(time));
                counters.setText("Playback paused · "+thermal.total(time));
            }else if(paused){
                status.setText("Cooled down · reconnecting to PC");
            }
            main.postDelayed(this,1000);
        }
    };
    private void closeVideo(){
        IRenderer link=current;
        if(link!=null)try{link.stop();}catch(RemoteException gone){/* Already stopped. */}
    }
    private void stop(String why){
        if(!active || stopped!=null)return;
        stopped=why;
        visible.open();
        status.setText("Stopping and saving…");
        closeVideo();
        if(first!=null){first=null;finishTest(why);}
    }
    @Override protected void onStart(){
        super.onStart();
        foreground=true;
        showDisplay();
    }
    @Override protected void onStop(){
        foreground=false;
        if(isFinishing())stop("Test screen closed");
        else hideDisplay();
        super.onStop();
    }
    @Override protected void onDestroy(){
        stop("Test screen closed");
        super.onDestroy();
    }
    @Override public void surfaceCreated(SurfaceHolder holder){
        if(!active || video.getHolder()!=holder)return;
        ready=holder;
        showDisplay();
    }
    @Override public void surfaceDestroyed(SurfaceHolder holder){
        if(ready!=holder)return;
        ready=null;
        hideDisplay();
    }
    private void hideDisplay(){
        if(!active || stopped!=null || screen==null)return;
        visible.close();
        screen=null;
        total.pause(now()-started);
        live="";
        send.setEnabled(false);
        closeVideo();
        format.setText("Video paused");
        counters.setText("");
        notice("Test paused while the display is hidden");
    }
    private void showDisplay(){
        if(!active || stopped!=null || !foreground || ready==null || screen!=null)return;
        Surface surface=ready.getSurface();
        if(!surface.isValid())return;
        if(first==null){
            // Android may have suspended the safety timer while we were away.
            main.removeCallbacks(watch);
            watch.run();
            if(stopped!=null)return;
            total.resume(now()-started);
            if(!thermal.cooling)status.setText("Resuming test…");
            format.setText("Waiting for motion…");
            notice("Display restored · continuing this test");
        }
        surface.setFrameRate(hz,Surface.FRAME_RATE_COMPATIBILITY_FIXED_SOURCE,Surface.CHANGE_FRAME_RATE_ONLY_IF_SEAMLESS);
        updateRate();
        screen=new Screen(surface);
        visible.open();
        if(first==null)return;
        String initial=first;first=null;
        new Thread(()->runNight(initial),"Arcsec overnight").start();
    }
    @Override public void surfaceChanged(SurfaceHolder holder,int fmt,int w,int h){updateRate();}
    private void updateRate(){
        var display=video.getDisplay();
        if(display==null || display.getRefreshRate()<=0)return;
        long value=Math.round(1e9/display.getRefreshRate());
        if(period==value)return;
        period=value;
        IRenderer link=current;
        if(link!=null)try{link.refresh(value);}catch(RemoteException gone){/* Round closed. */}
    }
    private String play(String[] next,Network cell,Screen target)throws Exception{
        if(target!=screen)return "Display paused";
        try(var connection=new RendererConnection(this,checked,profile)){
            IRenderer link=connection.connect(renderer);
            String selection=(host.build.isEmpty()?"":"Windows "+host.build+" · ")+
                    mode();
            String reason=decision;
            current=link;
            if(stopped!=null || thermal.cooling || target!=screen)return "Stopped before playback";
            link.play(target.surface(),cell,next[0],next[1],deadline,period,new IProgress.Stub(){
                public void size(int w,int h,String decoder){
                    main.post(()->{if(active && current==link && target==screen){video.getHolder().setFixedSize(w,h);format.setText(decoder);}});
                }
                public void counters(String value){
                    main.post(()->{
                        if(!active || current!=link || target!=screen)return;
                        updateRate();counters.setText(value);
                        if(!value.contains("rendered fps"))return;
                        send.setEnabled(stopped==null && !thermal.cooling && !manual);
                        if(!live.equals(selection)){
                            live=selection;
                            notice("Running "+selection+(reason.isEmpty()?"":"\n"+reason));
                        }
                    });
                }
                public void finished(Bundle summary){connection.done.complete(summary);}
            });
            if(stopped!=null || thermal.cooling || target!=screen)link.stop();
            Bundle data=connection.done.get(Math.max(0,deadline-now())+15_000,TimeUnit.MILLISECONDS);
            int rendered=data.getInt("rendered");
            total.rendered+=rendered;
            total.intervals+=Math.max(0,rendered-1);
            total.shortGaps+=data.getInt("short");
            total.longGaps+=data.getInt("long");
            total.worst=Math.max(total.worst,data.getLong("worst"));
            total.span+=data.getLong("span");
            int[] latency=data.getIntArray("latency");
            for(int i=0;i<total.latency.length;i++)total.latency[i]+=latency[i];
            if(data.getBoolean("interrupted") && stopped==null && !manual && !thermal.pausedRound && target==screen)total.interrupted++;
            return data.getString("report");
        }finally{current=null;main.post(()->send.setEnabled(false));}
    }
    private String mode(){
        return (checked?"Renderer "+renderer:"Built-in")+(profile==0?"":" · profile "+profile);
    }
    private void update(NightLink.Update offer,Screen target){
        show("Checking renderer "+offer.version()+"…");
        int previous=renderer;
        try{
            int level=power.getCurrentThermalStatus();
            if(!updating || stopped!=null || target!=screen || thermal.cooling ||
                    level>=PowerManager.THERMAL_STATUS_SEVERE || issue(level)!=null || now()+60_000>=started+DURATION){
                notice("Renderer "+offer.version()+" deferred · test paused or ending");
                return;
            }
            boolean ok=RendererInstall.install(this,offer.apk(),offer.version(),false);
            if(!ok)throw new IOException("Android requested approval");
            renderer=offer.version();
            verifyBinding();
            updateNote="Renderer "+previous+" → "+renderer+" installed and connected";
        }catch(Exception blocked){
            updating=false;
            try{
                if(RendererInstall.installed(this)!=previous)throw new IOException("Previous renderer unavailable");
                renderer=previous;
                verifyBinding();
            }catch(Exception unavailable){
                checked=false;
                renderer=RendererBuild.CODE;
                if(profile==0)profile=520;
            }
            updateNote="Renderer "+offer.version()+" updates paused · "+(blocked instanceof IOException?blocked.getMessage():blocked.getClass().getSimpleName())+" · continuing with "+mode();
        }
        notice(updateNote);
    }
    private void show(String s){main.post(()->{if(active && stopped==null && !thermal.cooling)status.setText(s);});}
    private void save(String report) throws IOException {
        try(var f=new FileOutputStream(results,true)){f.write(report.getBytes(StandardCharsets.UTF_8));}
    }

    private void runNight(String address){
        String report="";
        String reason="Test complete";
        long retrySince=now();
        int delay=2;
        try {
            while(true){
                Screen target=screen;
                boolean more=stopped==null && now()+15_000<started+DURATION;
                boolean hold=more && (target==null || thermal.cooling);
                if(!more && round==0)break;
                // The PC can hold an existing claim only after the first launch.
                if(hold && round==0){
                    if(target==null)visible.block(MINUTE);
                    else Thread.sleep(1000);
                    retrySince=now();
                    continue;
                }
                String[] next;
                Network cell;
                String step="Checking cellular data";
                try {
                    cell=cellular();
                    if(cell==null){network.bindProcessToNetwork(null);throw new IOException();}
                    step="Binding to cellular data";
                    if(!cell.equals(network.getBoundNetworkForProcess()) && !network.bindProcessToNetwork(cell))throw new IOException();
                    step=round==0?"Contacting PC":"Exchanging round "+round+" with PC";
                    show(round==0?"Contacting PC…":report.isEmpty()?"Preparing the next round…":"Sending round "+round+" to PC…");
                    if(peer!=null)host=peer.connect(host);
                    if(stopped!=null && round==0)break;
                    if(more && target!=screen)continue;
                    String reply=host.exchange(peer==null?LanSession.relayAddress(address):peer.address,
                            round,more,report,updating?renderer:0,hold,profile);
                    if(!report.isEmpty() && saved<round && (host.saved || !host.feedback && !reply.equals("RETRY"))){
                        saved=round;
                        notice("PC received round "+round+(host.why.isEmpty()?"":"\n"+host.why));
                    }
                    if(reply.equals("DONE")){reason="PC received the results";break;}
                    if(hold){
                        // Use the PC's existing idle exchange. Save partial results
                        // without starting video, trials or installs while paused.
                        if(!reply.startsWith("COOL "))throw new IOException("No pause confirmation");
                        String renewed=reply.substring(5);
                        if(peer==null){LanSession.relayAddress(renewed);address=renewed;}
                        report="";
                        delay=2;
                        if(target==null)visible.block(MINUTE);
                        else for(int i=0;i<60 && thermal.cooling && stopped==null;i++)Thread.sleep(1000);
                        retrySince=now();
                        continue;
                    }
                    if(host.nextProfile!=0){
                        decision=host.why;
                        notice("PC sent profile "+host.nextProfile+" for the next round\n"+decision);
                        profile=host.nextProfile;
                        report="";
                        continue;
                    }
                    if(host.offered!=null){
                        report="";
                        decision=host.why;
                        notice("PC sent renderer "+host.offered.version()+" · checking installer\n"+decision);
                        update(host.offered,target);
                        continue;
                    }
                    if(!more)break;
                    step="Reading the next invitation";
                    next=peer==null?LanSession.splitInternetInvitation(reply):peer.video(reply);
                    if(!host.build.isEmpty() && !live.startsWith("Windows "+host.build+" ·")){
                        decision=(decision.isEmpty()?"":decision+"\n")+host.change;
                        notice("PC launching Windows "+host.build+"\n"+host.change);
                    }
                }catch(Exception e){
                    if(peer!=null){
                        peer.address=null;
                        if(e instanceof IOException && e.getMessage()!=null &&
                                (e.getMessage().startsWith("Pairing declined") || e.getMessage().startsWith("PC restarted"))){
                            reason=e.getMessage();break;
                        }
                    }
                    if(host!=null && host.acceptedUpdate && !report.isEmpty()){
                        report="";
                        updateNote="Update download interrupted · keeping renderer "+renderer;
                        notice(updateNote);
                        continue;
                    }
                    // On stop the motion worker may still own the listener.
                    // Retry only the final upload, never another playback round.
                    if(!more && !report.isEmpty() && now()-retrySince<6000){
                        Thread.sleep(2000);
                        continue;
                    }
                    if(!more || now()-retrySince>=9*MINUTE){
                        reason=step+" failed ("+e.getClass().getSimpleName()+") after "+((now()-retrySince)/1000)+" s. Local results retained";
                        break;
                    }
                    show(step+" failed · retry in "+delay+" s");
                    for(int i=0;i<delay && stopped==null && screen==target;i++)Thread.sleep(1000);
                    delay=Math.min(delay*2,30);
                    continue;
                }
                address=next[0];delay=2;
                round++;
                manual=false;
                show("Round "+round+"  ·  "+mode()+"  ·  "+((now()-started)/MINUTE)+" min  ·  "+hz+" Hz requested");
                String time=Instant.now().toString();
                deadline=Math.min(started+DURATION,now()+ROUND);
                thermal.beginRound(now());
                String detail;
                try{
                    detail=play(next,cell,target);
                }catch(Exception failure){
                    if(stopped==null && !thermal.pausedRound && target==screen)total.interrupted++;
                    detail="Renderer failed · "+failure.getClass().getSimpleName();
                }
                String heat=thermal.endRound(now());
                decision="";
                boolean hidden=target!=screen;
                if(hidden){
                    // A renderer deadline can race the surface loss. Do not
                    // present that partial sample as a completed trial.
                    detail=detail.replace("Timed round complete","Playback stopped")
                            .replace("Early sample complete","Playback stopped")+"\nDisplay paused · partial round\n";
                }else if(manual && stopped==null && !thermal.pausedRound && detail.contains("Playback stopped"))detail+="\nManual sample complete\n";
                if(detail.contains("Early sample complete"))notice("Repeated stalls or a long freeze · sending round "+round+" early");
                lastSummary=total.summary(now()-started);
                String config=updateNote+(profile==0?"":" · profile "+profile)+(allowBattery?" · battery allowed":" · charger required")+
                        " · requested "+hz+" Hz"+(host.build.isEmpty()?"":" · Windows "+host.build);
                report=String.format(Locale.US,"\nArcsec Overnight Lab 0.57.2 | renderer %d | Android %s | %s %s\nRound %d   %s   %.1f s elapsed\n%s\n%s\n%s\n%s\n",
                        renderer,Build.VERSION.RELEASE,Build.MANUFACTURER,Build.MODEL,round,time,(now()-started)*.001,config,lastSummary,heat,detail);
                if(stopped!=null)report+="Stop reason: "+stopped+"\n";
                save(report);
                getPreferences(0).edit().putString("summary","Saved through round "+round+"\n"+lastSummary).apply();
                retrySince=now();
                if(stopped==null && !hidden && !manual && !detail.contains("Early sample complete") && now()<deadline)Thread.sleep(3000);
            }
        }catch(Exception e){reason="Test ended · "+e.getClass().getSimpleName();}
        finally{
            if(peer!=null)peer.close();
            network.bindProcessToNetwork(null);
            if(round>saved)reason+="\nUpload unconfirmed. Results saved on this phone.";
            String finalStatus=(stopped==null?"":stopped+"\n")+reason;
            main.post(()->finishTest(finalStatus));
        }
    }
    private void finishTest(String end){
        active=false;
        checked=updating=allowBattery=false;
        hz=60;
        host=null;
        main.removeCallbacks(watch);
        getWindow().clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        var params=getWindow().getAttributes();params.screenBrightness=-1;
        params.preferredRefreshRate=0;
        params.preferredDisplayModeId=0;
        getWindow().setAttributes(params);
        String summary=end+"\n"+saved+" of "+round+" rounds confirmed by PC\n"+thermal.total(now())+"\n"+lastSummary;
        getPreferences(0).edit().putString("summary",summary).apply();
        if(!isDestroyed())home(summary);
    }
}
