package org.arcsec.viewer;

/** Lock in the intent of a stroke so a pinch cannot turn into wheel events or a click. */
final class DesktopGesture {
    enum Mode { IDLE, TAP, HOLD, TWO, PAN, PINCH, SCROLL, DRAG }
    Mode mode=Mode.IDLE;
    private final float slop,step;
    private float wheelY;
    float x,y,span;
    long grant;

    DesktopGesture(float slop,float step){this.slop=slop;this.step=step;}

    void begin(float x,float y,float span,long grant,Mode mode){
        this.x=x;this.y=wheelY=y;this.span=span;this.grant=grant;this.mode=mode;
    }

    Mode move(float px,float py,float distance,boolean zoomed){
        float dx=Math.abs(px-x),dy=Math.abs(py-y);
        if(mode==Mode.TWO){
            float spread=Math.abs(distance-span);
            if(spread>slop && spread>=dy*.6f)mode=Mode.PINCH;
            else if(grant!=0 && dy>slop*1.5f && dy>dx)mode=Mode.SCROLL;
            else if(grant==0 && Math.hypot(dx,dy)>slop)mode=Mode.PINCH;
        }else if((mode==Mode.TAP || mode==Mode.HOLD) && Math.hypot(dx,dy)>slop){
            if(mode==Mode.HOLD && grant!=0)mode=Mode.DRAG;
            else if(grant!=0 && !zoomed && dy>dx)mode=Mode.SCROLL;
            else mode=Mode.PAN;
        }
        return mode;
    }

    int wheel(float py){
        // Swipe up to read further down the page. Keep fractional movement between events.
        int ticks=(int)((py-wheelY)/step);
        wheelY+=ticks*step;
        return ticks*120;
    }
}
