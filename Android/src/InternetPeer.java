package org.arcsec.viewer;

import java.io.IOException;
import java.net.InetSocketAddress;
import java.util.Base64;

final class InternetPeer {
    private static native int dial(byte[] ticket);

    static byte[] decode(String code) throws IOException {
        if(!code.startsWith("ARC2.") || !code.substring(5).matches("[A-Za-z0-9_-]{64}"))
            throw new IOException("Paste the full Internet setup code from Arcsec on the PC.");
        return Base64.getUrlDecoder().decode(code.substring(5));
    }

    static InetSocketAddress connect(String code) throws IOException {
        System.loadLibrary("arcsec_net");
        int port=dial(decode(code));
        if(port==0)throw new IOException("Cannot reach the PC through iroh. Check that it’s online, unlocked and sharing with Internet enabled.");
        return new InetSocketAddress("127.0.0.1",port);
    }
}
