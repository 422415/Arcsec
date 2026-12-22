package org.arcsec.viewer;

import android.content.*;
import android.os.*;
import java.io.IOException;
import java.util.concurrent.*;

/** Bound only during the check or one round. Never hold a binding across a package update. */
final class RendererConnection implements ServiceConnection,AutoCloseable {
    private final Context context;
    private final CompletableFuture<IRenderer> connected=new CompletableFuture<>();
    final CompletableFuture<Bundle> done=new CompletableFuture<>();
    private volatile boolean closed;
    RendererConnection(Context owner,boolean separate,int profile)throws IOException{
        context=owner;
        Intent service=separate
                ?new Intent().setClassName(RendererInstall.PACKAGE,"org.arcsec.viewer.RendererService")
                :new Intent(owner,RendererService.class);
        if(profile!=0)service.setAction(Integer.toString(profile));
        if(!owner.bindService(service,this,Context.BIND_AUTO_CREATE))throw new IOException("Cannot open the renderer");
    }
    IRenderer connect(int expected)throws Exception{
        IRenderer remote=connected.get(10,TimeUnit.SECONDS);
        if(remote.version()!=expected)throw new IOException("Wrong running renderer version");
        return remote;
    }
    @Override public void onServiceConnected(ComponentName name,IBinder binder){
        if(!closed)connected.complete(IRenderer.Stub.asInterface(binder));
    }
    @Override public void onServiceDisconnected(ComponentName name){
        IOException problem=new IOException("Renderer disconnected");
        connected.completeExceptionally(problem);
        done.completeExceptionally(problem);
    }
    @Override public void onBindingDied(ComponentName name){onServiceDisconnected(name);}
    @Override public void onNullBinding(ComponentName name){onServiceDisconnected(name);}
    @Override public void close(){closed=true;context.unbindService(this);}
}
