package org.arcsec.viewer;

import android.app.*;
import android.content.*;
import android.content.pm.*;
import android.net.Uri;
import android.os.*;
import java.io.*;
import java.util.Arrays;
import java.util.concurrent.*;
import static android.content.pm.PackageInstaller.*;

/** Only this controller's own signed, fixed-ID, view-only test renderer can be replaced. */
public final class RendererInstall extends BroadcastReceiver {
    static final String PACKAGE="org.arcsec.overnight.renderer";
    private static final int MIN_READY=590, SETUP=599, CHECK=600;
    private static final int FLAGS=PackageManager.GET_SIGNING_CERTIFICATES | PackageManager.GET_PERMISSIONS;
    private static final ConcurrentMap<Integer,BlockingQueue<Intent>> callbacks=new ConcurrentHashMap<>();

    @Override public void onReceive(Context context,Intent result){
        var queue=callbacks.get(result.getIntExtra(EXTRA_SESSION_ID,-1));
        if(queue!=null)queue.offer(result);
    }

    static final class OtherInstaller extends IOException {
        OtherInstaller(){super("Android did not register Lab to update Arcsec Test Renderer.");}
    }

    record Installation(int code,boolean managed) {
        // A verified older copy can be upgraded with Android's confirmation.
        boolean needsSetup(){return code<SETUP && (code<MIN_READY || !managed);}
        int managedCode()throws OtherInstaller{
            if(!managed)throw new OtherInstaller();
            return code;
        }
    }

    private static Installation inspect(Context context)throws Exception{
        PackageManager pm=context.getPackageManager();
        PackageInfo app;
        try {app=pm.getPackageInfo(PACKAGE,FLAGS);}
        catch(PackageManager.NameNotFoundException absent){return new Installation(0,false);}
        verify(context,app);
        var source=pm.getInstallSourceInfo(PACKAGE);
        String owner=Build.VERSION.SDK_INT>=34?source.getUpdateOwnerPackageName():null;
        return new Installation(Math.toIntExact(app.getLongVersionCode()),
                context.getPackageName().equals(owner!=null?owner:source.getInstallingPackageName()));
    }

    static int installed(Context context)throws Exception{
        return inspect(context).managedCode();
    }

    static int setup(Activity activity)throws Exception{
        var current=inspect(activity);
        if(current.needsSetup()){
            try(var in=activity.getAssets().open("setup.apk")){
                install(activity,in.readAllBytes(),SETUP,true);
            }
        }else if(current.managedCode()!=SETUP){
            return current.code();
        }
        try(var in=activity.getAssets().open("check.apk")){
            if(!install(activity,in.readAllBytes(),CHECK,false))
                throw new IOException("Android requires a tap for renderer updates. Built-in trials are available.");
        }
        return CHECK; // install verified the installed version and updater after success.
    }

    private static void verify(Context context,PackageInfo app)throws Exception{
        var controller=context.getPackageManager().getPackageInfo(context.getPackageName(),FLAGS);
        if(app==null || !PACKAGE.equals(app.packageName) || app.applicationInfo.targetSdkVersion<36
                || app.signingInfo==null || !Arrays.equals(app.signingInfo.getApkContentsSigners(),
                        controller.signingInfo.getApkContentsSigners()))
            throw new IOException("Renderer identity check failed");
        RendererPermissions.verify(app.requestedPermissions,app.requestedPermissionsFlags,
                app.applicationInfo.targetSdkVersion,Build.VERSION.SDK_INT);
    }

    // Initial setup (including migration from the invitation-only renderer) can prompt.
    // Between rounds abandon an update if Android requires a tap.
    static boolean install(Activity activity,byte[] apk,int code,boolean setup)throws Exception{
        PackageManager pm=activity.getPackageManager();
        if(!pm.canRequestPackageInstalls())throw new IOException("Allow installs for Arcsec Overnight Lab first");
        var current=inspect(activity);
        if(code<=current.code() || (setup ? code!=SETUP : current.managedCode()<MIN_READY))
            throw new IOException("Wrong renderer upgrade");
        File file=File.createTempFile("candidate-", ".apk",activity.getCacheDir());
        try{
            try(var out=new FileOutputStream(file)){out.write(apk);}
            PackageInfo candidate=pm.getPackageArchiveInfo(file.getPath(),FLAGS);
            verify(activity,candidate);
            if(candidate.getLongVersionCode()!=code)throw new IOException("Renderer version mismatch");
        }finally{file.delete();}

        PackageInstaller installer=pm.getPackageInstaller();
        SessionParams params=new SessionParams(SessionParams.MODE_FULL_INSTALL);
        params.setAppPackageName(PACKAGE);
        params.setSize(apk.length);
        params.setRequireUserAction(setup?SessionParams.USER_ACTION_REQUIRED:SessionParams.USER_ACTION_NOT_REQUIRED);
        int id=installer.createSession(params);
        BlockingQueue<Intent> queue=new LinkedBlockingQueue<>();
        callbacks.put(id,queue);
        Intent callback=new Intent(activity,RendererInstall.class).setData(Uri.parse("arcsec-install:"+id));
        var receiver=PendingIntent.getBroadcast(activity,id,callback,PendingIntent.FLAG_MUTABLE|PendingIntent.FLAG_CANCEL_CURRENT);
        boolean finished=false;
        try(Session session=installer.openSession(id)){
            try(var stream=session.openWrite("base.apk",0,apk.length)){
                stream.write(apk);
                session.fsync(stream);
            }
            if(activity.isFinishing() || activity.isDestroyed())throw new IOException("Setup closed");
            session.commit(receiver.getIntentSender());
            for(;;){
                Intent result=queue.poll(setup?120:45,TimeUnit.SECONDS);
                if(result==null)throw new IOException("Installer timed out");
                int status=result.getIntExtra(EXTRA_STATUS,STATUS_FAILURE);
                if(status==STATUS_PENDING_USER_ACTION){
                    if(!setup)return false;
                    Intent prompt=result.getParcelableExtra(Intent.EXTRA_INTENT);
                    if(prompt==null)throw new IOException("Missing install confirmation");
                    activity.runOnUiThread(()->{
                        if(!activity.isFinishing() && !activity.isDestroyed())activity.startActivity(prompt);
                    });
                    continue;
                }
                finished=true;
                if(status!=STATUS_SUCCESS)throw new IOException("Android declined the renderer install ("+status+")");
                if(installed(activity)!=code)throw new IOException("New renderer not installed");
                return true;
            }
        }finally{
            callbacks.remove(id);
            receiver.cancel();
            if(!finished)installer.abandonSession(id);
        }
    }
}

final class RendererPermissions {
    static void verify(String[] permissions,int[] flags,int targetSdk,int deviceSdk)throws IOException{
        if(permissions==null)return;
        for(int i=0;i<permissions.length;i++){
            String name=permissions[i];
            if("android.permission.INTERNET".equals(name) || "android.permission.ACCESS_NETWORK_STATE".equals(name))continue;
            // Android 17 splits local network access out of INTERNET for SDK 36 apps.
            // Accept only the system-added entry, never an explicit request.
            int bits=flags!=null && i<flags.length?flags[i]:0;
            if(deviceSdk>=37 && targetSdk==36 && "android.permission.ACCESS_LOCAL_NETWORK".equals(name) &&
                    (bits & PackageInfo.REQUESTED_PERMISSION_IMPLICIT)!=0)continue;
            throw new IOException("Unexpected renderer permission "+name+" (flags "+bits+")");
        }
    }
}
