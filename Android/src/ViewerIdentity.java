package org.lanshare.viewer;

import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import java.security.*;
import java.security.spec.ECGenParameterSpec;
import java.util.Date;
import javax.security.auth.x500.X500Principal;

final class ViewerIdentity {
    static PhoneKey open() throws Exception {
        KeyStore store=KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if(!store.containsAlias(PhoneKey.ALIAS)) {
            KeyPairGenerator gen=KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC,"AndroidKeyStore");
            long now=System.currentTimeMillis();
            gen.initialize(new KeyGenParameterSpec.Builder(PhoneKey.ALIAS,
                    KeyProperties.PURPOSE_SIGN|KeyProperties.PURPOSE_VERIFY)
                    .setCertificateSubject(new X500Principal("CN=LAN Share Viewer"))
                    .setCertificateNotBefore(new Date(now-60_000))
                    .setCertificateNotAfter(new Date(now+5L*365*24*3600*1000))
                    .setAlgorithmParameterSpec(new ECGenParameterSpec("secp256r1"))
                    // Conscrypt hashes the TLS transcript before asking Keystore to sign.
                    // SHA-256 also allows Keystore to self-sign the device certificate.
                    .setDigests(KeyProperties.DIGEST_NONE,KeyProperties.DIGEST_SHA256)
                    .build());
            gen.generateKeyPair();
        }
        return new PhoneKey(store,null);
    }
}
