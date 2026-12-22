package org.arcsec.viewer;

import android.content.SharedPreferences;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.security.SecureRandom;
import java.util.Arrays;
import java.util.Base64;

/** Local bridge to a single paired motion lab. The renderer never gets the phone key. */
final class LabPeer implements AutoCloseable {
    static {System.loadLibrary("arcsec_lab");}
    private static native byte[] start(byte[] credentials) throws IOException;
    private static native void stop();
    private final SharedPreferences prefs;
    private final byte[] credentials=new byte[80];
    private String session;
    InetSocketAddress address;

    LabPeer(SharedPreferences prefs,String text) throws IOException {
        this.prefs=prefs;
        String id=prefs.getString("station",null);
        if(text.matches("ARC1\\.[A-Za-z0-9_-]{64}")){
            System.arraycopy(Base64.getUrlDecoder().decode(text.substring(5)),0,credentials,32,48);
        }else if(text.isEmpty() && id!=null){
            System.arraycopy(Base64.getUrlDecoder().decode(id),0,credentials,32,32);
        }else throw new IOException("Paste the setup code from the Arcsec Lab tray menu on your PC.");
    }

    NightLink connect(NightLink link)throws IOException {
        if(address!=null)return link;
        String stored=prefs.getString("phoneKey",null);
        if(stored==null){
            byte[] key=new byte[32];
            new SecureRandom().nextBytes(key);
            stored=Base64.getUrlEncoder().encodeToString(key);
            // Save before enrollment. The PC can consume the code even if the reply is lost.
            if(!prefs.edit().putString("phoneKey",stored).commit())throw new IOException("Cannot save phone identity");
        }
        System.arraycopy(Base64.getUrlDecoder().decode(stored),0,credentials,0,32);
        byte[] response=start(credentials);
        String secret=Base64.getUrlEncoder().encodeToString(Arrays.copyOfRange(response,2,50));
        if(session!=null && !session.equals(secret))throw new IOException("PC restarted. Start a new test.");
        session=secret;
        if(link==null){
            String id=Base64.getUrlEncoder().encodeToString(Arrays.copyOfRange(credentials,32,64));
            prefs.edit().putString("station",id).apply();
            Arrays.fill(credentials,64,80,(byte)0);
            link=new NightLink(secret);
            link.feedback=true;
        }
        address=new InetSocketAddress("127.0.0.1",((response[0]&255)<<8)|(response[1]&255));
        return link;
    }
    String[] video(String reply)throws IOException{
        if(!reply.matches("127\\.0\\.0\\.1:[0-9]{4,5}#[A-Za-z0-9_-]{64}"))
            throw new IOException("Invalid video reply");
        return new String[]{"lab:"+address.getPort(),reply.substring(reply.indexOf('#')+1)};
    }
    @Override public void close(){stop();Arrays.fill(credentials,(byte)0);}
}
