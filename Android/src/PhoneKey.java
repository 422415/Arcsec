package org.arcsec.viewer;

import java.net.Socket;
import java.security.*;
import java.security.cert.X509Certificate;
import javax.net.ssl.X509KeyManager;

// Schannel can advertise its local issuers. Our device identity is self-signed
// and authenticated by Arcsec on both screens, independently of that list.
final class PhoneKey implements X509KeyManager {
    // A separate alias ensures an APK update cannot reuse the original restricted RSA key.
    // Existing pairings pin the key stored under this alias.
    static final String ALIAS="lanshare-viewer-p256";
    private final PrivateKey key;
    private final X509Certificate cert;

    PhoneKey(KeyStore store,char[] password) throws GeneralSecurityException {
        key=(PrivateKey)store.getKey(ALIAS,password);
        cert=(X509Certificate)store.getCertificate(ALIAS);
        if(key==null || cert==null) throw new KeyStoreException("Missing viewer identity");
        cert.checkValidity();
    }
    public String chooseClientAlias(String[] types,Principal[] issuers,Socket s) {
        for(String type:types) if(key.getAlgorithm().equalsIgnoreCase(type)) return ALIAS;
        return null;
    }
    public String[] getClientAliases(String type,Principal[] issuers) {
        return key.getAlgorithm().equalsIgnoreCase(type)?new String[]{ALIAS}:null;
    }
    public X509Certificate[] getCertificateChain(String alias){return ALIAS.equals(alias)?new X509Certificate[]{cert}:null;}
    public PrivateKey getPrivateKey(String alias){return ALIAS.equals(alias)?key:null;}
    public String chooseServerAlias(String type,Principal[] issuers,Socket socket){return null;}
    public String[] getServerAliases(String type,Principal[] issuers){return null;}
}
