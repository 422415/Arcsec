package org.arcsec.viewer;

import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.Base64;

final class InternetPeer {
    private static native int dial(byte[] ticket);
    static native int media(int bridge,int app,int udp);

    static byte[] decode(String code) throws IOException {
        if(!code.startsWith("ARC2.") || !code.substring(5).matches("[A-Za-z0-9_-]{64}"))
            throw new IOException("Paste the full Internet setup code from Arcsec on the PC.");
        return Base64.getUrlDecoder().decode(code.substring(5));
    }

    // An add code appends the PC's certificate pin, LAN IPv4 and machine name
    // to its route. Only the route is sent to iroh. The PC must trust this phone.
    record Setup(String route, byte[] pin, Inet4Address host, String name) {}

    static Setup parseSetup(String code) throws IOException {
        int dot=code.lastIndexOf('.');
        if(dot!=69 || !code.substring(dot+1).matches("[A-Za-z0-9_-]{50,132}"))
            throw new IOException("Paste the complete add code for a new PC.");
        String route=code.substring(0,dot);
        decode(route);
        byte[] info;
        try {info=Base64.getUrlDecoder().decode(code.substring(dot+1));}
        catch(IllegalArgumentException e){throw new IOException("Invalid PC add code.");}
        InetAddress address=InetAddress.getByAddress(Arrays.copyOfRange(info,32,36));
        String name=new String(info,36,info.length-36,StandardCharsets.US_ASCII);
        if(!address.isSiteLocalAddress() || !name.matches("[A-Za-z0-9][A-Za-z0-9_-]{0,62}"))
            throw new IOException("Invalid PC address or name.");
        return new Setup(route,Arrays.copyOf(info,32),(Inet4Address)address,name);
    }

    static InetSocketAddress connect(String code) throws IOException {
        System.loadLibrary("arcsec_net");
        int port=dial(decode(code));
        if(port==0)throw new IOException("Cannot reach the PC through iroh. Check that it’s online, unlocked and sharing with Internet enabled.");
        return new InetSocketAddress("127.0.0.1",port);
    }
}
