package org.arcsec.viewer;

final class NightPower {
    static final int RESERVE=20;

    static String issue(boolean allowBattery,boolean plugged,int level,int scale){
        if(plugged)return null;
        if(!allowBattery)return "Charger required. Plug in or allow battery power before starting.";
        if(level<0 || scale<=0 || level>scale)return "Battery level unavailable. Connect the charger.";
        if(100L*level<=RESERVE*(long)scale)return "Battery at or below "+RESERVE+"%. Connect the charger.";
        return null;
    }
}
