package org.arcsec.viewer;
final class Check660 {
    public static void main(String[] args) {
        final long t=1000000000L, slot=1000000000L/60;
        FramePacer p=new FramePacer();
        p.hold(t+12000000,t,60,slot,0,false);
        long clear=p.hold(t+19000000,t+12000000,60,slot,0,false);
        long next=p.hold(t+22000000,t+15000000,60,slot,0,false);
        if(clear!=slot/3 || next<=slot/2 || next>slot)throw new AssertionError(clear+" "+next);
        if(p.hold(t+207000000,t+200000000,60,slot,0,false)!=0)throw new AssertionError("post-stall");
        System.out.println("PASS 60 Hz hold after drain, burst, stall in ns "+clear+" "+next+" 0");
    }
}
