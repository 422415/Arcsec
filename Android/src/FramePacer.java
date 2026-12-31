package org.arcsec.viewer;

// Schedule on the Surface timeline without sleeping on the decoder thread.
final class FramePacer {
    static final int STALE=-1, BUSY=-2, MATCHED=-3, NO_SLOT=-4, EMPTY=-5;
    private long lastArrival, lastTarget, budget;
    private int rate,steady;
    private long lastJitter, cushionUntil, lastMiss, lastShortStall, shortReserveUntil;
    private long catchUpUntil;
    private boolean largeBurst;

    // Negative means a newer picture is queued and this one cannot use
    // a display slot within the latency budget. Always keep the last one.
    long hold(long now,long arrived,int fps,long refresh,int queued,boolean interacting){
        long gap=arrived-lastArrival;
        lastArrival=arrived;
        long age=now-arrived;
        if(queued>0 && age>=80_000_000L)return STALE;
        boolean matched=fps==60 && Math.abs(refresh-16_666_667L)<500_000L;
        boolean fast=fps==60 && refresh<=10_000_000L;
        boolean at120=fast && Math.abs(refresh-8_333_333L)<=500_000L;
        if(interacting || rate!=fps || !at120 || gap<0)catchUpUntil=0;
        else if(gap>=50_000_000L){
            // The decoder can release the first picture before the rest of
            // the burst is queued. Allow tighter spacing as the queue fills.
            catchUpUntil=arrived+3*refresh;
            largeBurst=queued>=4;
        }
        else if(gap>=refresh)catchUpUntil=0;
        // Remember short stalls across pacing resets, never across input.
        if(!fast || interacting || rate!=fps || gap<0 || gap>=100_000_000L){
            lastJitter=cushionUntil=lastMiss=lastShortStall=shortReserveUntil=0;
        }else if(gap>=16_666_667L+refresh){
            // After a 50–99 ms gap, rebuild half a refresh on the next
            // on-time frames without holding the late picture itself.
            boolean stalled=gap>=50_000_000L;
            if(stalled){
                // Retain only half a refresh between nearby stalls while
                // arrivals stay uneven. Keep the normal receipt deadline.
                boolean repeated=at120 && lastShortStall!=0 && arrived-lastShortStall<=500_000_000L;
                shortReserveUntil=arrived+(repeated?400_000_000L:220_000_000L);
                lastShortStall=arrived;
            }else if(lastMiss!=0 && arrived-lastMiss<=120_000_000L)
                shortReserveUntil=Math.max(shortReserveUntil,arrived+120_000_000L);
            lastMiss=arrived;
            if(gap>=33_333_333L){
                if(lastJitter!=0 && arrived-lastJitter<=500_000_000L){
                    // The fade below divides the remaining time by 16.
                    // At 120 Hz reserve roughly a quarter of the lateness.
                    long span=at120?Math.min(220_000_000L,Math.max(100_000_000L,4*(gap-16_666_667L))):
                            (stalled?220_000_000L:180_000_000L);
                    cushionUntil=Math.max(cushionUntil,arrived+span);
                }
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
            if(queued>=2 && now-lastTarget<slot){
                // During a small burst allow one pending high-refresh slot.
                // Bound receipt-to-release time even when decoding ran late.
                long wait=lastTarget+slot-now;
                // A high-bitrate decode can already cost 14–16 ms. Keep a
                // nearly due slot, but never reserve a second future one.
                if(fps<=60 || refresh>10_000_000L || lastTarget>now || queued>3 ||
                        (queued==3 && wait>1_000_000L) ||
                        age+wait>(wait<=2_000_000L && queued==2?18_000_000L:16_000_000L))return BUSY;
                lastTarget+=slot;
                return wait;
            }
            if(fps>60 && refresh<=10_000_000L && lastTarget>now)return lastTarget-now;
            lastTarget=now;
            return 0;
        }
        long jitter=Math.max(0,Math.abs(gap-period)-1_000_000L);
        steady=(matched || fast) && queued==0 && jitter<2_000_000L?steady+1:0;
        if(at120 && steady==6){
            long end=arrived+5*period;
            shortReserveUntil=Math.min(shortReserveUntil,end);
            cushionUntil=Math.min(cushionUntil,end);
        }else if(!at120 && steady==10)shortReserveUntil=Math.min(shortReserveUntil,arrived+4*period);
        if(matched){
            // Keep a full refresh for a burst or a pending Surface target.
            // Once drained, reserve only a third of a refresh for jitter at 60 Hz.
            budget=0;
            long room=Math.max(0,Math.min(slot,26_000_000L-age));
            if(queued==0 && gap>=slot/2 && lastTarget<=now)room=Math.min(room,slot/3);
            long spacing=steady>=3?period-2_000_000L:period;
            if(queued>0){
                if(queued>=3 && now<lastTarget)return MATCHED;
                long available=now+room-lastTarget;
                if(available<(queued==1?slot/3:slot/2))return MATCHED;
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
        // Only a flush of five or more pictures on a 120 Hz display can
        // spend a third of a refresh extra. Never extend an expired deadline.
        boolean catchUp=draining && arrived<catchUpUntil && gap<slot/2;
        if(catchUp && largeBurst && age<deadline)deadline+=slot/3;
        long room=Math.max(0,Math.min(draining?2*slot:limit,deadline-age));
        long hold;
        if(queued>0){
            // A 120 Hz screen can show two 60 fps pictures 8.3 ms apart
            // after a burst. Only reserve a slot if it is close enough.
            long available=now+room-lastTarget;
            if(available<(fast || queued==1?slot/2:slot*3/4))return NO_SLOT;
            // After a stall, leave some room for the end of a tight burst.
            // Keep full spacing when all queued pictures fit.
            long spacing=slot;
            if(fast && queued==1 && gap<slot/2 && available<slot*3/2)
                spacing=Math.max(slot/2,available/2);
            else if(catchUp && queued>=2)
                spacing=Math.min(slot,Math.max(slot/2,available/(queued+1)));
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
