package org.arcsec.viewer;

import java.util.Arrays;
import static android.os.PowerManager.*;

/** One sample per second on the controller thread, shared with the round worker. */
final class NightThermals {
    static final long COOL_MS=120_000;
    private static final String[] LEVELS={"normal","light","moderate","severe","critical","emergency","shutdown"};
    private final int[] counts=new int[LEVELS.length];
    private final StringBuilder peaks=new StringBuilder();
    private int first,last,minute,peak;
    private long roundStart,coolSince=-1,pausedAt,pausedMs;
    private boolean recording;
    volatile boolean cooling,pausedRound;

    synchronized void beginRound(long now){
        roundStart=now;
        recording=true;
        pausedRound=cooling;
        first=peak=last;
        minute=0;
        peaks.setLength(0);
        Arrays.fill(counts,0);
    }

    synchronized void sample(long now,int level){
        last=level;
        if(recording){
            int next=(int)((now-roundStart)/60_000);
            if(next!=minute){
                peaks.append(LEVELS[peak]).append(' ');
                minute=next;
                peak=level;
            }
            peak=Math.max(peak,level);
            counts[level]++;
        }
        if(!cooling && level>=THERMAL_STATUS_SEVERE){
            cooling=true;
            pausedAt=now;
            if(recording)pausedRound=true;
        }
        if(!cooling)return;
        if(level>THERMAL_STATUS_LIGHT)coolSince=-1;
        else if(coolSince<0)coolSince=now;
        else if(now-coolSince>=COOL_MS){
            pausedMs+=now-pausedAt;
            coolSince=-1;
            cooling=false;
        }
    }

    synchronized String coolingStatus(long now){
        return "Cooling · "+LEVELS[last]+" · "+(coolSince<0?"waiting for light or normal":
                (COOL_MS-(now-coolSince)+999)/1000+" s until restart");
    }

    synchronized String total(long now){
        return "Cooling time "+((pausedMs+(cooling?now-pausedAt:0))/1000)+" s";
    }

    synchronized String endRound(long now){
        recording=false;
        StringBuilder summary=new StringBuilder("Thermal start / end ").append(LEVELS[first]).append(" / ").append(LEVELS[last]);
        summary.append("\nThermal samples (1 s)");
        for(int i=0;i<counts.length;i++)if(counts[i]>0)summary.append(' ').append(LEVELS[i]).append(' ').append(counts[i]);
        return summary+"\nThermal peaks by minute "+peaks+LEVELS[peak]+"\n"+
                (pausedRound?"Thermal pause at "+Math.max(0,pausedAt-roundStart)/1000+" s\n":"")+total(now);
    }
}
