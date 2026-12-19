package org.lanshare.viewer;

// Schedule on the Surface timeline without sleeping on the decoder thread.
final class FramePacer {
    private long lastArrival, lastTarget, budget;
    private int rate,steady;
    private long lastJitter, cushionUntil, lastMiss, shortReserveUntil;

    // Negative means a newer picture is queued and this one cannot use
    // a display slot within the latency budget. Always keep the last one.
    long hold(long now,long arrived,int fps,long refresh,int queued,boolean interacting){
        long gap=arrived-lastArrival;
        lastArrival=arrived;
        long age=now-arrived;
        if(queued>0 && age>=80_000_000L)return -1;
        boolean matched=fps==60 && Math.abs(refresh-16_666_667L)<500_000L;
        boolean fast=fps==60 && refresh<=10_000_000L;
        // Remember short stalls across pacing resets, never across input.
        if(!fast || interacting || rate!=fps || gap<0 || gap>=100_000_000L){
            lastJitter=cushionUntil=lastMiss=shortReserveUntil=0;
        }else if(gap>=16_666_667L+refresh){
            // After a 50–99 ms gap, rebuild half a refresh on the next
            // on-time frames without holding the late picture itself.
            boolean stalled=gap>=50_000_000L;
            if(stalled)shortReserveUntil=arrived+220_000_000L;
            else if(lastMiss!=0 && arrived-lastMiss<=120_000_000L)
                shortReserveUntil=Math.max(shortReserveUntil,arrived+120_000_000L);
            lastMiss=arrived;
            if(gap>=33_333_333L){
                if(lastJitter!=0 && arrived-lastJitter<=500_000_000L)
                    cushionUntil=Math.max(cushionUntil,arrived+(stalled?220_000_000L:180_000_000L));
                lastJitter=arrived;
            }
        }
        if(fps<=0 || fps>120 || fps!=rate || gap<0 || gap>=(matched?100_000_000L:3_000_000_000L/fps)){
            rate=fps;
            steady=0;
            budget=0;
            lastTarget=now;
            return 0;
        }
        long period=1_000_000_000L/fps;
        long slot=Math.min(refresh,period);
        if(interacting || fps<24){
            steady=0;
            budget=0;
            if(queued>=2 && now-lastTarget<slot)return -1;
            lastTarget=now;
            return 0;
        }
        long jitter=Math.max(0,Math.abs(gap-period)-1_000_000L);
        steady=(matched || fast) && queued==0 && jitter<2_000_000L?steady+1:0;
        if(matched){
            // At 60 Hz keep one refresh of room for a burst. Charge decode
            // time against the deadline and return 2 ms per steady frame.
            budget=0;
            long room=Math.max(0,Math.min(slot,26_000_000L-age));
            long spacing=steady>=3?period-2_000_000L:period;
            if(queued>0){
                if(queued>=3 && now<lastTarget)return -1;
                long available=now+room-lastTarget;
                if(available<(queued==1?slot/3:slot/2))return -1;
                spacing=Math.min(slot,Math.max(slot*2/3,available/2));
            }
            long target=Math.max(lastTarget,Math.min(now+room,lastTarget+spacing));
            lastTarget=Math.max(now,target);
            return lastTarget-now;
        }
        // Ignore sub-millisecond jitter. Grow the allowance quickly, then
        // return it gradually. Do not carry a late decode into the next frame.
        long limit=Math.min(10_000_000L,slot);
        long decay=steady>=3?3_000_000L:750_000L;
        if(fast && gap>=period+slot)budget=limit;
        else budget=Math.min(limit,Math.max(budget-decay,(budget+jitter)/2));
        // A burst can still occupy the next refresh after the decode queue
        // empties. Spend the second slot only until normal spacing fits.
        boolean draining=fast && (queued>0 || gap<slot || lastTarget+slot>arrived+16_000_000L);
        long deadline=draining?23_000_000L:fast?16_000_000L:20_000_000L;
        long room=Math.max(0,Math.min(draining?2*slot:limit,deadline-age));
        long hold;
        if(queued>0){
            // A 120 Hz screen can show two 60 fps pictures 8.3 ms apart
            // after a burst. Only reserve a slot if it is close enough.
            long available=now+room-lastTarget;
            if(available<(fast || queued==1?slot/2:slot*3/4))return -1;
            // Keep full refreshes through the backlog. Split scarce time
            // only at the tail of closely spaced arrivals.
            long spacing=slot;
            if(fast && queued==1 && gap<slot/2 && available<slot*3/2)
                spacing=Math.max(slot/2,available/2);
            else if(!fast && queued==1)spacing=Math.min(slot,available/2);
            hold=Math.max(0,Math.min(room,lastTarget+spacing-now));
        }else{
            // On fast screens, release the reserve gradually during steady
            // motion. Keep one refresh between targets where the budget allows.
            boolean burst=fast && budget>=slot*3/4;
            long spacing=draining?slot:fast && !burst?period-slot/4:period;
            hold=Math.max(0,Math.min(Math.min(room,budget),lastTarget+spacing-now));
            if(fast)hold=Math.max(hold,Math.min(room,lastTarget+slot-now));
            if(burst && gap<period+slot && steady<2)
                hold=Math.max(hold,Math.min(budget/2,12_000_000L-age));
            if(fast && (arrived<cushionUntil || arrived<shortReserveUntil) && gap<period+slot){
                // Rebuild at most 2 ms per picture and shed the reserve
                // smoothly. A late arrival consumes it immediately.
                long reserve=Math.max(Math.min(slot,(cushionUntil-arrived)/16),
                        Math.min(slot/2,(shortReserveUntil-arrived)/16));
                long target=lastTarget+period+2_000_000L;
                hold=Math.max(hold,Math.min(Math.min(room,reserve),target-now));
            }
            hold=Math.max(hold,lastTarget-now);
        }
        lastTarget=now+hold;
        return hold;
    }
}
