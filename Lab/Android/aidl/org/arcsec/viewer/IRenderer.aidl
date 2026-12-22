package org.arcsec.viewer;
import android.view.Surface;
import android.net.Network;
import org.arcsec.viewer.IProgress;

interface IRenderer {
    int version();
    oneway void play(in Surface target, in Network cellular, String address, String invitation,
                     long deadline, long refreshPeriod, IProgress callback);
    oneway void stop();
    oneway void refresh(long period);
}
