package org.arcsec.viewer;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.ClipData;
import android.content.ClipDescription;
import android.content.ClipboardManager;
import android.content.SharedPreferences;
import android.content.pm.ActivityInfo;
import android.content.pm.PackageManager;
import android.media.MediaCodec;
import android.net.ConnectivityManager;
import android.net.LinkAddress;
import android.net.LinkProperties;
import android.net.Network;
import android.os.*;
import android.text.InputType;
import android.text.InputFilter;
import android.view.*;
import android.view.inputmethod.EditorInfo;
import android.widget.*;
import java.io.*;
import java.net.*;
import java.util.*;
import java.util.concurrent.*;
import javax.net.ssl.SSLException;
import static org.arcsec.viewer.Style.*;

public final class ViewerActivity extends Activity {
    private Style style;
    private SharedPreferences hosts,options;
    private Nearby discovery;
    private LinearLayout list,saved;
    private TextView status,local;
    private EditText address,code;
    private Attempt current;
    // Keep the most recent session, including the reason for an automatic retry.
    private static Diagnostics latest;
    private static String beforeRetry="";
    private boolean active,inSettings;
    private String message;
    private final Handler handler=new Handler(Looper.getMainLooper());

    @Override protected void onCreate(Bundle b){
        super.onCreate(b);
        style=new Style(this);
        hosts=getSharedPreferences("paired_hosts",MODE_PRIVATE);
        options=getSharedPreferences("viewer_options",MODE_PRIVATE);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        if(Build.VERSION.SDK_INT>=33)
            getOnBackInvokedDispatcher().registerOnBackInvokedCallback(
                android.window.OnBackInvokedDispatcher.PRIORITY_DEFAULT,this::back);
    }
    @Override protected void onStart(){
        super.onStart();active=true;
        if(current==null && !inSettings)home();
    }
    @Override protected void onStop(){
        active=false;stopDiscovery();
        if(current!=null)end(current,null);
        super.onStop();
    }
    @Override public void onBackPressed(){back();}
    private void back(){
        if(current!=null && current.desktop!=null && current.desktop.dismissKeyboard())return;
        if(current!=null)end(current,"Disconnected.");
        else if(inSettings)home();
        else finish();
    }

    private String version(){
        try {return getPackageManager().getPackageInfo(getPackageName(),0).versionName;}
        catch(PackageManager.NameNotFoundException e){throw new IllegalStateException(e);}
    }
    private void copyLogs(){
        String header="Arcsec "+version()+" | Android "+Build.VERSION.RELEASE+" | "+
                Build.MANUFACTURER+" "+Build.MODEL+"\n";
        ClipData clip=ClipData.newPlainText("Arcsec diagnostics",header+beforeRetry+latest.report());
        PersistableBundle extras=new PersistableBundle();
        extras.putBoolean(ClipDescription.EXTRA_IS_SENSITIVE,true);
        clip.getDescription().setExtras(extras);
        getSystemService(ClipboardManager.class).setPrimaryClip(clip);
        if(Build.VERSION.SDK_INT<33)Toast.makeText(this,"Logs copied",Toast.LENGTH_SHORT).show();
    }

    private Display.Mode highRefreshMode(){
        Display screen=getWindow().getDecorView().getDisplay();
        if(screen==null)return null;
        Display.Mode active=screen.getMode();
        for(Display.Mode mode:screen.getSupportedModes()){
            if(mode.getPhysicalWidth()==active.getPhysicalWidth() &&
                    mode.getPhysicalHeight()==active.getPhysicalHeight() &&
                    Math.abs(mode.getRefreshRate()-120)<1)return mode;
        }
        return null;
    }

    private void immersive(boolean enable){
        Display.Mode mode=enable && options.getBoolean("highRate",true)?highRefreshMode():null;
        if(enable)current.session.displayHz=mode==null?0:mode.getRefreshRate();
        WindowManager.LayoutParams attributes=getWindow().getAttributes();
        attributes.preferredDisplayModeId=mode==null?0:mode.getModeId();
        attributes.preferredRefreshRate=mode==null?0:mode.getRefreshRate();
        if(enable && options.getBoolean("screenshots",false))attributes.flags&=~WindowManager.LayoutParams.FLAG_SECURE;
        else attributes.flags|=WindowManager.LayoutParams.FLAG_SECURE;
        getWindow().setAttributes(attributes);
        WindowInsetsController bars=getWindow().getInsetsController();
        if(bars!=null){
            bars.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
            if(enable)bars.hide(WindowInsets.Type.systemBars());else bars.show(WindowInsets.Type.systemBars());
        }
        setRequestedOrientation(enable?ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE:ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED);
    }

    private LinearLayout screen(){
        ScrollView scroll=new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.setClipToPadding(false);
        insets(scroll,style.dp(20));
        LinearLayout body=style.column();
        FrameLayout center=new FrameLayout(this);
        center.addView(body,new FrameLayout.LayoutParams(Math.min(style.dp(560),
                Math.max(style.dp(220),getResources().getDisplayMetrics().widthPixels-style.dp(40))),-2,Gravity.CENTER_HORIZONTAL));
        center.addOnLayoutChangeListener((v,l,t,r,b,l0,t0,r0,b0)->{
            int width=Math.min(style.dp(560),r-l);
            if(width>0 && body.getLayoutParams().width!=width)
                body.setLayoutParams(new FrameLayout.LayoutParams(width,-2,Gravity.CENTER_HORIZONTAL));
        });
        scroll.addView(center,-1,-2);
        setContentView(scroll);
        return body;
    }
    private void brand(LinearLayout body){
        LinearLayout header=style.row();
        ImageView logo=new ImageView(this);
        logo.setImageResource(R.drawable.arcsec_wordmark);
        logo.setContentDescription("Arcsec");
        header.addView(logo,style.dp(161),style.dp(38));
        header.addView(new Space(this),flex());
        if(current==null)header.addView(style.iconButton(R.drawable.settings,"Viewer settings",this::settings),style.dp(48),style.dp(48));
        body.addView(header,fill());
    }
    private void home(){
        inSettings=false;
        stopDiscovery();
        LinearLayout body=screen();brand(body);
        if(message!=null){
            style.space(body,14);
            TextView m=style.label(message,15,INK,false);
            m.setBackground(style.box(SOFT,14));int p=style.dp(13);m.setPadding(p,p,p,p);
            body.addView(m,fill());message=null;
        }
        saved=style.column();body.addView(saved,fill());
        savedRows();
        style.space(body,14);
        LinearLayout quality=style.row();
        quality.setBackground(style.ripple(0,12));
        quality.setMinimumHeight(style.dp(48));
        quality.addView(style.label("Stream quality",15,DIM,false),flex());
        quality.addView(style.label(qualitySummary(),15,TEAL,true));
        style.space(quality,6);
        ImageView arrow=new ImageView(this);arrow.setImageResource(R.drawable.chevron);
        quality.addView(arrow,style.dp(18),style.dp(18));
        quality.setOnClickListener(v->settings());
        body.addView(quality,fill());
        style.space(body,24);
        LinearLayout row=style.row();
        row.addView(style.label("Nearby PCs",19,INK,true),flex());
        ImageButton refresh=style.iconButton(R.drawable.refresh,"Refresh nearby PCs",this::discover);
        refresh.setBackground(style.ripple(0,24));
        row.addView(refresh,style.dp(48),style.dp(48));
        body.addView(row,fill());
        list=style.column();body.addView(list,fill());
        status=style.label("",14,DIM,false);style.space(body,8);body.addView(status,fill());
        local=style.label("",13,DIM,false);
        style.space(body,12);body.addView(local,fill());
        discover();
    }
    private String qualitySummary(){
        int height=options.getInt("resolution",0),fps=options.getInt("fps",0);
        String size=height==2160?"4K":height+"p";
        if(height==0 && fps==0)return "PC default";
        if(height==0)return fps+" fps";
        return fps==0?size:size+" · "+fps+" fps";
    }
    private LinearLayout group(LinearLayout body,String heading){
        style.space(body,22);
        TextView title=style.label(heading,15,TEAL,true);
        title.setAccessibilityHeading(true);
        body.addView(title);
        style.space(body,8);
        LinearLayout card=style.card();
        card.setPadding(style.dp(16),style.dp(3),style.dp(16),style.dp(3));
        body.addView(card,fill());
        return card;
    }
    private void settings(){
        stopDiscovery();
        inSettings=true;
        LinearLayout body=screen(),header=style.row();
        ImageButton back=style.iconButton(R.drawable.back,"Back to PCs",this::home);
        header.addView(back,style.dp(48),style.dp(48));style.space(header,14);
        header.addView(style.label("Settings",24,INK,true),flex());
        body.addView(header,fill());
        LinearLayout video=group(body,"Stream quality");
        choice(video,"resolution","Resolution",new int[]{0,720,1080,1440,2160},
                new String[]{"PC default","720p","1080p","1440p","4K (2160p)"});
        style.divider(video);
        choice(video,"fps","Frame rate",new int[]{0,30,60,120},
                new String[]{"PC default","30 fps","60 fps","120 fps"});
        style.space(body,8);
        body.addView(style.label("Applies on your next connection to Windows 0.71 or later. Your PC, phone and network can limit quality.",13,DIM,false),fill());
        LinearLayout display=group(body,"Display");
        if(highRefreshMode()!=null){
            option(display,"highRate","Prefer 120 Hz","Request a higher refresh rate on this screen.",true);
            style.divider(display);
        }
        option(display,"hevc","Prefer HEVC","Required for resolutions above 1080p.",true);
        LinearLayout input=group(body,"Controls");
        Switch control=option(input,"control","Remote control","Use touch, keyboard and mouse when the PC allows it.",true);
        style.divider(input);
        Switch keyboard=option(input,"keyboard","Automatic keyboard","Open and close the keyboard when you tap in and out of text fields.",true);
        style.divider(input);
        Switch zoom=option(input,"zoom","Zoom while typing","Magnify the area around the text cursor.",true);
        bind(control,"control",keyboard,zoom);
        LinearLayout connection=group(body,"Connection");
        Switch direct=option(connection,"direct","Direct video","Use encrypted UDP for saved local PCs and Internet streaming when available.",true);
        style.divider(connection);
        Switch repair=option(connection,"repair","Recover lost packets","Use extra data to reduce interruptions.",true);
        bind(direct,"direct",repair);
        LinearLayout privacy=group(body,"Privacy");
        option(privacy,"screenshots","Allow screenshots","Also allow screen recording while viewing a PC.",false);
        style.space(body,22);
        if(latest!=null){
            body.addView(style.button("Copy connection details",false,this::copyLogs),fill());
            style.space(body,14);
        }
        body.addView(style.label("Arcsec for Android  ·  "+version(),13,DIM,false));
    }
    private void choice(LinearLayout group,String key,String name,int[] values,String[] names){
        LinearLayout row=style.row();
        row.setBackground(style.ripple(0,10));
        row.setMinimumHeight(style.dp(58));
        row.addView(style.label(name,16,INK,true),flex());
        TextView value=style.label("",15,DIM,false);
        int stored=options.getInt(key,0);
        for(int i=0;i<values.length;i++)if(values[i]==stored)value.setText(names[i]);
        row.addView(value);style.space(row,6);
        ImageView arrow=new ImageView(this);arrow.setImageResource(R.drawable.chevron);
        row.addView(arrow,style.dp(18),style.dp(18));
        row.setOnClickListener(v->new AlertDialog.Builder(this).setTitle(name)
            .setSingleChoiceItems(names,Arrays.asList(names).indexOf(value.getText().toString()),(dialog,i)->{
                options.edit().putInt(key,values[i]).apply();
                value.setText(names[i]);
                dialog.dismiss();
            }).setNegativeButton("Cancel",null).show());
        group.addView(row,fill());
    }
    private Switch option(LinearLayout body,String key,String text,String help,boolean defaultValue){
        LinearLayout row=style.row(),labels=style.column();
        row.setBackground(style.ripple(0,10));
        row.setPadding(0,style.dp(13),0,style.dp(13));
        labels.addView(style.label(text,16,INK,true));style.space(labels,3);
        labels.addView(style.label(help,13,DIM,false));
        row.addView(labels,flex());style.space(row,12);
        Switch box=new Switch(this);
        box.setMinimumHeight(style.dp(48));
        box.setContentDescription(text);
        if(key!=null){
            box.setChecked(options.getBoolean(key,defaultValue));
            box.setOnCheckedChangeListener((v,value)->options.edit().putBoolean(key,value).apply());
        }
        row.setOnClickListener(v->box.toggle());
        row.addView(box);
        body.addView(row,fill());
        return box;
    }
    private void bind(Switch parent,String key,Switch... children){
        setEnabled(parent.isChecked(),children);
        parent.setOnCheckedChangeListener((button,on)->{
            options.edit().putBoolean(key,on).apply();
            setEnabled(on,children);
        });
    }
    private void setEnabled(boolean on,Switch[] children){
        for(Switch child:children){
            View row=(View)child.getParent();
            child.setEnabled(on);row.setEnabled(on);row.setAlpha(on?1:.48f);
        }
    }
    private LinearLayout connectionChoices(Runnable close){
        LinearLayout panel=style.card();
        panel.setPadding(style.dp(16),style.dp(4),style.dp(16),style.dp(4));
        style.action(panel,R.drawable.globe,"Add PC over Internet","Save a PC using its add code",
                ()->{close.run();internet("Add PC",null,true,false);});
        style.divider(panel);
        style.action(panel,R.drawable.invitation,"Internet invitation","View once with a private invitation",
                ()->{close.run();internet("Internet invitation",null,false,false);});
        style.divider(panel);
        style.action(panel,R.drawable.computer,"Enter local address","Pair or use a local invitation",
                ()->{close.run();manual();});
        return panel;
    }
    private void addPc(){
        AlertDialog dialog=new AlertDialog.Builder(this).setTitle("Add a PC").setNegativeButton("Cancel",null).create();
        ScrollView scroll=new ScrollView(this);scroll.addView(connectionChoices(dialog::dismiss));
        dialog.setView(scroll);
        dialog.show();
    }
    private void savedRows(){
        saved.removeAllViews();
        var devices=hosts.getAll();
        style.space(saved,24);
        if(devices.isEmpty()){
            saved.addView(style.label("Connect to a PC",24,INK,true));
            style.space(saved,16);
            saved.addView(connectionChoices(()->{}),fill());
            return;
        }
        LinearLayout heading=style.row();
        heading.addView(style.label("Saved PCs",21,INK,true),flex());
        heading.addView(style.button("+ Add PC",false,this::addPc));
        saved.addView(heading,fill());
        for(Map.Entry<String,?> entry:new TreeMap<>(devices).entrySet()){
            String ip=entry.getKey(),name=entry.getValue().toString().split("\n",2)[0];
            addComputer(saved,name,ip,true);
        }
    }

    private void addComputer(LinearLayout parent,String name,String ip,boolean trusted){
        style.space(parent,10);
        LinearLayout card=style.card(),row=style.row();
        ImageView icon=new ImageView(this);icon.setImageResource(R.drawable.computer);
        row.addView(icon,style.dp(26),style.dp(26));style.space(row,12);
        LinearLayout labels=style.column();
        TextView pc=style.label(name,17,INK,true);pc.setMaxLines(2);
        labels.addView(pc);labels.addView(style.label(ip,13,DIM,false));
        row.addView(labels,flex());
        card.addView(row,fill());
        if(trusted){
            ImageButton more=style.iconButton(R.drawable.more,"Manage "+name,()->manage(name,ip));
            more.setBackground(style.ripple(0,24));
            row.addView(more,style.dp(48),style.dp(48));
            Switch virtual=option(card,null,"Virtual screen","For this connection only. Turns off other displays and may move windows. Restoring the layout may wake the monitor.",false);
            LinearLayout routes=style.row();
            boolean remote=options.contains(routeKey(ip));
            routes.addView(style.button("Local network",!remote,()->connect(name,ip,null,virtual.isChecked())),flex());
            style.space(routes,10);
            routes.addView(style.button("Internet",remote,()->internet(name,ip,false,virtual.isChecked())),flex());
            card.addView(routes,fill());
        }else row.addView(style.button("Pair",true,()->connect(name,ip,null,false)));
        parent.addView(card,fill());
    }

    private String routeKey(String ip){
        return "iroh."+hosts.getString(ip,"").split("\n",2)[1];
    }

    private void internet(String name,String ip,boolean adding,boolean virtualScreen){
        boolean invited=ip==null && !adding;
        LinearLayout form=style.column();
        int pad=style.dp(22);form.setPadding(pad,pad/2,pad,0);
        String stored=ip==null?null:options.getString(routeKey(ip),null);
        String help=adding?"Only use a code from a PC you trust. It must already recognize this phone."
            :invited?"Use your invitation within 15 minutes for one view-only session."
            :stored!=null?"Connect over the Internet using your saved setup."
            :"Enable Internet on "+name+". Paste its setup code or connect once on the same local network.";
        form.addView(style.label(help,15,INK,false));
        EditText endpoint=new EditText(this);
        endpoint.setHint(adding?"Paste PC add code":invited?"Paste Internet invitation":"Paste Internet setup code");
        endpoint.setSingleLine();
        endpoint.setInputType(InputType.TYPE_CLASS_TEXT|InputType.TYPE_TEXT_VARIATION_PASSWORD);
        endpoint.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        if(stored!=null){
            endpoint.setVisibility(View.GONE);
            style.space(form,12);
            form.addView(style.button("Use a new setup code",false,()->{
                endpoint.setVisibility(View.VISIBLE);
                endpoint.requestFocus();
            }),fill());
        }
        form.addView(endpoint,fill());
        style.space(form,16);
        boolean direct=options.getBoolean("direct",true);
        form.addView(style.label("Stream quality  ·  "+qualitySummary(),14,TEAL,true));
        style.space(form,10);
        form.addView(style.label("Relays can see addresses and traffic volume. "+(direct?
                "Direct video shares addresses with the PC and Cloudflare STUN.":"Direct video is off."),13,DIM,false));
        ScrollView scroll=new ScrollView(this);
        scroll.addView(form);
        AlertDialog dialog=new AlertDialog.Builder(this).setTitle(adding?"Add PC over Internet":invited?"Internet invitation":name).setView(scroll)
            .setNegativeButton("Cancel",null).setPositiveButton(adding?"Save and connect":"Connect",null).show();
        dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(v->{
            if(!active || current!=null)return;
            String destination=endpoint.getText().toString().trim();
            try {
                if(adding){
                    var setup=InternetPeer.parseSetup(destination);
                    if(hosts.contains(setup.host().getHostAddress()))
                        throw new IOException("A PC is already saved at that address. Use Internet under Saved PCs.");
                    current=new Attempt(null,setup.host(),setup.name(),null,setup.pin(),setup.route());
                    endpoint.getText().clear();
                }else if(invited){
                    String[] parts=LanSession.splitInternetInvitation(destination);
                    current=new Attempt(null,null,name,parts[1],null,parts[0]);
                    endpoint.getText().clear();
                }else{
                    if(destination.isEmpty() && stored!=null)destination=stored;
                    InternetPeer.decode(destination);
                    String saved=hosts.getString(ip,null);
                    if(saved==null)throw new IOException("Use an Internet invitation for an unsaved PC.");
                    byte[] pin=Base64.getDecoder().decode(saved.split("\n",2)[1]);
                    current=new Attempt(null,LanSession.privateIp(ip),name,null,pin,destination);
                    current.session.virtualScreen=virtualScreen;
                }
                dialog.dismiss();
                stopDiscovery();
                current.session.tryDirectVideo=direct;
                current.session.requestFec=options.getBoolean("repair",true);
                current.begin();
            }catch(IOException e){endpoint.setError(e.getMessage());}
        });
    }

    private void manage(String name,String ip){
        new AlertDialog.Builder(this).setTitle(name)
            .setItems(new String[]{"Rename on this phone","Forget PC"},(dialog,index)->{
                if(index==1){forget(name,ip);return;}
                EditText field=new EditText(this);
                field.setSingleLine();field.setFilters(new InputFilter[]{new InputFilter.LengthFilter(48)});
                field.setText(name);field.selectAll();
                int p=style.dp(22);
                LinearLayout box=style.column();box.setPadding(p,p/2,p,0);box.addView(field,fill());
                AlertDialog rename=new AlertDialog.Builder(this).setTitle("Rename PC").setView(box)
                        .setPositiveButton("Save",null).setNegativeButton("Cancel",null).show();
                rename.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(v->{
                    String label=field.getText().toString().replace('\n',' ').replace('\r',' ').trim();
                    if(label.isEmpty()){field.setError("Enter a PC name");return;}
                    String pin=hosts.getString(ip,"").split("\n",2)[1];
                    hosts.edit().putString(ip,label+"\n"+pin).apply();
                    rename.dismiss();savedRows();
                });
            }).setNegativeButton("Cancel",null).show();
    }
    private void forget(String name,String ip){
        new AlertDialog.Builder(this).setTitle("Forget "+name+"?")
            .setMessage("This phone will forget the PC’s certificate. To pair again, forget this viewer on the PC too.")
            .setNegativeButton("Cancel",null)
            .setPositiveButton("Forget PC",(d,w)->{options.edit().remove(routeKey(ip)).apply();hosts.edit().remove(ip).apply();savedRows();discover();}).show();
    }
    private void stopDiscovery(){
        if(discovery!=null){discovery.stop();discovery=null;}
        handler.removeCallbacksAndMessages(null);
    }
    private Nearby network(){
        ConnectivityManager cm=getSystemService(ConnectivityManager.class);
        Network n=cm.getActiveNetwork();
        LinkProperties props=n==null?null:cm.getLinkProperties(n);
        if(props==null)return null;
        for(LinkAddress link:props.getLinkAddresses()){
            InetAddress a=link.getAddress();
            if(a instanceof Inet4Address && a.isSiteLocalAddress())
                return new Nearby((Inet4Address)a,link.getPrefixLength());
        }
        return null;
    }
    private void discover(){
        stopDiscovery();
        list.removeAllViews();
        Nearby net=network();
        discovery=net;
        if(net==null){
            local.setText("");status.setText("Join the PC’s Wi-Fi network to pair nearby.");return;
        }
        local.setText("This phone   ·   "+net.local.getHostAddress());
        status.setText("Looking for PCs on this network…");
        handler.postDelayed(()->{
            if(discovery==net && list.getChildCount()==0)
                status.setText("Choose Start pairing on the PC to make it appear here.");
        },4200);
        new Thread(()->{
            try{
                net.discover(found->runOnUiThread(()->{
                    if(discovery!=net)return;
                    list.removeAllViews();
                    for(Map.Entry<String,String> entry:found.entrySet()){
                        if(!hosts.contains(entry.getKey()))addComputer(list,entry.getValue(),entry.getKey(),false);
                    }
                    status.setText(list.getChildCount()==0?"Waiting for a new pairing invitation…":
                            "Confirm the same eight digits on both devices.");
                }));
            }catch(IOException | SecurityException e){
                runOnUiThread(()->{if(discovery==net)status.setText("Discovery unavailable. Choose Enter local address to connect.");});
            }
        },"Arcsec nearby").start();
    }

    private void manual(){
        LinearLayout form=style.column();
        int pad=style.dp(22);form.setPadding(pad,pad/2,pad,0);
        address=new EditText(this);
        address.setHint("PC address, e.g. 192.168.1.20");
        address.setInputType(InputType.TYPE_CLASS_PHONE);address.setSingleLine();
        code=new EditText(this);code.setHint("Invitation code (optional)");
        code.setInputType(InputType.TYPE_CLASS_TEXT|InputType.TYPE_TEXT_VARIATION_PASSWORD);
        code.setSingleLine();code.setImeOptions(EditorInfo.IME_ACTION_DONE);
        code.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        form.addView(address,fill());form.addView(code,fill());
        style.space(form,12);
        form.addView(style.label("Leave the code blank to pair nearby. For one-time access, enter the invitation code from the PC.",14,DIM,false));
        if(local.length()>0){style.space(form,12);form.addView(style.label(local.getText().toString(),14,TEAL,true));}
        ScrollView scroll=new ScrollView(this);scroll.addView(form);
        AlertDialog dialog=new AlertDialog.Builder(this).setTitle("Enter local address").setView(scroll)
            .setPositiveButton("Connect",null).setNegativeButton("Cancel",null).show();
        dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(v->{
            String ip=address.getText().toString().trim(),token=code.getText().toString().trim();
            try {LanSession.privateIp(ip);}catch(IOException e){address.setError(e.getMessage());return;}
            if(!token.isEmpty() && !token.matches("[A-Za-z0-9_-]{64}")){
                code.setError("Paste the 64-character code from the PC.");return;
            }
            dialog.dismiss();connect("PC at "+ip,ip,token.isEmpty()?null:token,false);
        });
        dialog.setOnDismissListener(d->{code.setText("");address=null;code=null;});
    }

    private void connect(String name,String ip,String invitation,boolean virtualScreen){
        if(!active || current!=null)return;
        try{
            Nearby net=network();
            if(net==null)throw new IOException("Join your local network first.");
            Inet4Address pc=LanSession.privateIp(ip);
            if(pc.equals(net.local))throw new IOException("Enter the address on the PC, not this phone’s address.");
            String entry=invitation==null?hosts.getString(ip,null):null;
            byte[] pin=entry==null?null:Base64.getDecoder().decode(entry.split("\n",2)[1]);
            if(invitation==null && pin==null && !LanSession.sameLan(net.local,net.prefix,pc))
                throw new IOException("Nearby pairing needs the same subnet. Use a one-time invitation instead.");
            stopDiscovery();
            current=new Attempt(net.local,pc,entry==null?name:entry.split("\n",2)[0],invitation,pin,null);
            current.session.virtualScreen=virtualScreen && pin!=null;
            current.begin();
        }catch(IOException e){
            latest=new Diagnostics();
            latest.event("Checking local network");
            latest.failure(e);
            latest.finish("Connection unavailable");
            message=e.getMessage();home();
        }
    }

    private final class Attempt implements Runnable {
        final LanSession session=new LanSession();
        final Inet4Address local,host;
        final String name;
        final byte[] pin;
        final String invitation;
        final String relay;
        final Thread thread=new Thread(this,"Arcsec connection");
        final CompletableFuture<Boolean> approval=new CompletableFuture<>();
        DesktopView desktop;
        TextView progress;
        LinearLayout options;
        volatile boolean watching;
        boolean retry;

        Attempt(Inet4Address local,Inet4Address host,String name,String invitation,byte[] pin,String relay){
            this.local=local;this.host=host;this.name=name;this.invitation=invitation;this.pin=pin;
            this.relay=relay;
        }
        void begin(){
            if(!retry)beforeRetry="";
            latest=session.log;
            session.preferHevc=ViewerActivity.this.options.getBoolean("hevc",true);
            if(relay==null && pin!=null){
                session.tryLanVideo=ViewerActivity.this.options.getBoolean("direct",true);
                session.requestFec=ViewerActivity.this.options.getBoolean("repair",true);
            }
            session.targetHeight=ViewerActivity.this.options.getInt("resolution",0);
            session.targetFps=ViewerActivity.this.options.getInt("fps",0);
            session.enableControl=ViewerActivity.this.options.getBoolean("control",true);
            session.log.event(relay!=null?(invitation!=null?"Internet · one-time invitation":"Internet · saved PC"):
                    invitation!=null?"One-time invitation":pin==null?"Nearby pairing":"Saved connection");
            LinearLayout body=screen();brand(body);style.space(body,36);
            body.addView(style.label(name,25,INK,true));style.space(body,5);
            body.addView(style.label(relay!=null?"Internet":host.getHostAddress(),15,DIM,false));
            style.space(body,24);
            progress=style.label(retry?"Connection interrupted. Reconnecting…":"Connecting securely…",17,INK,true);body.addView(progress,fill());
            options=style.column();body.addView(options,fill());
            style.space(body,14);body.addView(style.button("Cancel",false,()->end(this,"Connection cancelled.")),fill());
            thread.start();
        }
        boolean confirm(String digits) throws Exception {
            runOnUiThread(()->{
                if(current!=this)return;
                progress.setText("Do the numbers match?");
                style.space(options,14);
                TextView number=style.label(digits,36,TEAL,true);
                number.setTypeface(android.graphics.Typeface.MONOSPACE);
                number.setPadding(0,style.dp(20),0,style.dp(20));number.setGravity(Gravity.CENTER);
                number.setBackground(style.box(PANEL,18));
                options.addView(number,fill());style.space(options,14);
                options.addView(style.label("Check all eight digits on the PC. Only if they match, choose Match and share there and confirm below.",15,DIM,false));
                style.space(options,22);
                options.addView(style.button("Match and connect",true,()->{
                    options.removeAllViews();progress.setText("Waiting for the PC to confirm…");
                    approval.complete(true);
                }),fill());
            });
            return approval.get(60,TimeUnit.SECONDS);
        }

        @Override public void run(){
            try(LanSession link=session){
                Playback.chooseDecoder(link);
                if(invitation==null)session.log.event("Opening phone identity");
                PhoneKey key=invitation==null?ViewerIdentity.open():null;
                if(pin!=null || invitation!=null)runOnUiThread(()->{
                    if(current==this && !retry)progress.setText("Connecting… Check the PC if it asks for approval.");
                });
                if(relay!=null)session.log.event("Connecting to PC through iroh");
                byte[] fingerprint=relay==null?link.connect(local,host,LanSession.PORT,invitation,pin,key,this::confirm)
                        :invitation!=null?link.connectInternetInvitation(relay,invitation):link.connectInternet(relay,pin,key);
                CompletableFuture<DesktopView> view=new CompletableFuture<>();
                runOnUiThread(()->{
                    if(current!=this)return;
                    if(invitation==null && !hosts.contains(host.getHostAddress()))
                        hosts.edit().putString(host.getHostAddress(),name+"\n"+Base64.getEncoder().encodeToString(fingerprint)).apply();
                    // A pasted code is saved only after the PC proves its existing pin.
                    if(pin!=null && (relay!=null || session.internetCode!=null))
                        ViewerActivity.this.options.edit().putString(routeKey(host.getHostAddress()),relay!=null?relay:session.internetCode).apply();
                    immersive(true);
                    desktop=new DesktopView(ViewerActivity.this,name,session,ViewerActivity.this.options,ViewerActivity.this::copyLogs,()->end(this,"Disconnected."),
                            ()->end(this,"Display closed. Reconnect to resume."));
                    setContentView(desktop);
                    view.complete(desktop);
                });
                DesktopView target=view.get(5,TimeUnit.SECONDS);
                Surface surface=target.awaitSurface();
                watching=true;
                session.log.event("Display ready");
                new Playback(link,surface,target).run();
            }catch(InterruptedException e){Thread.currentThread().interrupt();return;}
            catch(Exception e){
                session.log.failure(e);
                if((e instanceof SocketTimeoutException || e instanceof SocketException) &&
                        watching && relay!=null && pin!=null && !retry){
                    runOnUiThread(()->{
                        if(!active || current!=this)return;
                        session.log.finish("Connection interrupted");
                        beforeRetry=session.log.report()+"\nAutomatic reconnect\n";
                        desktop.finish();
                        immersive(false);
                        // A fresh pinned connection renegotiates the route, keys and input grant.
                        current=new Attempt(null,host,name,null,pin,relay);
                        current.retry=true;
                        current.session.tryDirectVideo=session.tryDirectVideo;
                        current.session.virtualScreen=session.virtualScreen;
                        current.session.requestFec=session.requestFec;
                        current.begin();
                    });
                    return;
                }
                if(e instanceof MediaCodec.CodecException codec)
                    session.log.event("Decoder error "+codec.getErrorCode());
                String text=explain(e);
                runOnUiThread(()->end(this,text));
            }
        }

        private String explain(Exception e){
            if(e instanceof SSLException ssl)return session.tlsFailure(ssl);
            if(e instanceof TimeoutException)return "Confirmation timed out. Start pairing again.";
            if(e instanceof SocketTimeoutException || e instanceof SocketException || e instanceof EOFException){
                if(watching)return e instanceof SocketTimeoutException?"Video stopped arriving. Check your connection and reconnect.":"The PC disconnected.";
                if(relay!=null && invitation!=null)return "The invitation may have expired or been used. Ask the PC for a new Internet invitation.";
                if(relay!=null)return "The Internet connection closed. Check that the PC is sharing with Internet enabled.";
                if(pin!=null)return session.savedConnectionFailure();
                return "Could not connect. Start pairing or create a fresh invitation on the PC.";
            }
            return e.getMessage()==null?"Could not open this desktop.":e.getMessage();
        }
    }

    @Override public boolean dispatchKeyEvent(KeyEvent event){
        if(current!=null && current.desktop!=null && hasWindowFocus() && current.desktop.key(event))return true;
        return super.dispatchKeyEvent(event);
    }

    private void end(Attempt a,String why){
        if(current!=a)return;
        current=null;
        a.session.log.finish(why==null?"App backgrounded":a.watching?"Disconnected":"Connection ended");
        if(a.desktop!=null)a.desktop.finish();
        a.approval.complete(false);a.thread.interrupt();a.session.close();
        if(a.desktop!=null)immersive(false);
        message=why;
        if(active)home();
    }
}
