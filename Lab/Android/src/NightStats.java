package org.arcsec.viewer;

import java.util.Locale;

final class NightStats {
    int rendered,intervals,longGaps,shortGaps;
    final int[] latency=new int[501];
    long span,worst;
    int interrupted;
    private long pausedAt=-1,hiddenMs;
    synchronized void pause(long elapsedMs){pausedAt=elapsedMs;}
    synchronized void resume(long elapsedMs){
        if(pausedAt>=0)hiddenMs+=elapsedMs-pausedAt;
        pausedAt=-1;
    }
    synchronized String summary(long elapsedMs){
        elapsedMs=(pausedAt>=0?pausedAt:elapsedMs)-hiddenMs;
        if(rendered==0)return "Waiting for rendered frames. Interrupted attempts "+interrupted;
        int p95=0, sum=0;
        while(p95<500 && (sum+=latency[p95])*100L<rendered*95L)p95++;
        return String.format(Locale.US,
                "%.2f rendered fps during playback   ·   %.2f including setup and retries\n"+
                "%d gaps ≥50 ms   ·   %d ≥100 ms   ·   %.1f ms longest\n"+
                "Receipt to Surface p95 %d%s ms   ·   %d interruptions",
                intervals*1e9/Math.max(1L,span),rendered*1000.0/Math.max(1L,elapsedMs),shortGaps,longGaps,
                worst*1e-6,p95,p95==500?"+":"",interrupted);
    }
}
