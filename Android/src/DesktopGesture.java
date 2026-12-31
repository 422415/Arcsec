package org.arcsec.viewer;

/** Lock in the intent of a stroke so a pinch cannot turn into wheel events or a click. */
final class DesktopGesture {
    enum Mode { IDLE, TAP, WORD_TAP, HOLD, TWO, RIGHT_TAP, PAN, PINCH, SCROLL, DRAG }
    Mode mode=Mode.IDLE;
    private final float slop,step;
    private float wheelY;
    private int wheelSent,partialStep;
    boolean targeted,retargeted;
    private boolean tapPair;
    private float secondX,secondY;
    float targetX,targetY;
    float x,y,span;
    long grant;
    long wordTapUntil=-1;

    DesktopGesture(float slop,float step){this.slop=slop;this.step=step;}

    /** Match a desktop tap to the focus Windows reports on subsequent pictures. */
    static final class KeyboardTap {
        enum Result { WAIT, SHOW, HIDE }
        final long grant;
        final float u,v;
        volatile long sentAt;
        private long pointedAt;

        KeyboardTap(long grant,float u,float v){this.grant=grant;this.u=u;this.v=v;}

        Result picture(long arrived,int x,int y,int caretX,int caretY){
            long sent=sentAt;
            if(sent==0 || arrived<sent)return Result.WAIT;
            // Ignore pictures still showing the pointer at its old location.
            // Some editors hide it, in which case allow time for the round trip.
            if(x>=0 && y>=0){
                if(Math.abs(x/65535f-u)>.006f || Math.abs(y/65535f-v)>.006f)return Result.WAIT;
            }else if(arrived-sent<90_000_000L)return Result.WAIT;
            if(pointedAt==0)pointedAt=arrived;
            long elapsed=arrived-pointedAt;
            // UI Automation can take another sample to reflect a field change.
            // In wide empty fields the insertion point can be far to the left.
            if(caretX>=0 && caretY>=0 && Math.abs(caretY/65535f-v)<=.035f)
                return elapsed>=75_000_000L?Result.SHOW:Result.WAIT;
            return elapsed>=250_000_000L?Result.HIDE:Result.WAIT;
        }
    }

    void begin(float x,float y,float span,long grant,Mode mode){
        this.x=x;this.y=wheelY=y;this.span=span;this.grant=grant;this.mode=mode;
        wheelSent=partialStep=0;
        targeted=retargeted=false;
    }

    void beginTap(float px,float py,long permission,long time){
        // Allow a little finger drift without joining taps on distant words.
        boolean word=time<=wordTapUntil && permission!=0 && permission==grant
                && Math.hypot(px-x,py-y)<=2*slop;
        wordTapUntil=-1;
        begin(px,py,0,permission,word?Mode.WORD_TAP:Mode.TAP);
    }

    void pair(float ax,float ay,float bx,float by,long grant){
        // A second finger can land after a one-finger scroll has started.
        // Switch to the midpoint without losing the partial wheel step.
        if(mode==Mode.SCROLL){
            wheelY+=(by-ay)/2;
            return;
        }
        tapPair=(mode==Mode.TAP || mode==Mode.WORD_TAP) && grant!=0;
        targetX=x;targetY=y;secondX=bx;secondY=by;
        begin((ax+bx)/2,(ay+by)/2,(float)Math.hypot(ax-bx,ay-by),grant,Mode.TWO);
    }

    Mode movePair(float ax,float ay,float bx,float by){
        if(mode!=Mode.TWO)return mode;
        if(tapPair && (Math.hypot(ax-targetX,ay-targetY)>slop ||
                Math.hypot(bx-secondX,by-secondY)>slop))tapPair=false;

        // Use each finger's movement since the second one landed. A leading
        // finger can change the span well before both start moving together.
        float ady=ay-(2*y-secondY),bdy=by-secondY;
        float dx=Math.abs((ax+bx)/2-x),dy=Math.abs((ady+bdy)/2);
        float spread=Math.abs((float)Math.hypot(ax-bx,ay-by)-span);
        boolean together=ady*bdy>0 && Math.min(Math.abs(ady),Math.abs(bdy))>slop/2;
        if(grant!=0 && dy>slop && dy>dx && (spread<=dy || (together && spread<=2*dy)))
            return mode=Mode.SCROLL;

        // A pinch changes spacing more than it moves the midpoint. Allow
        // one stationary finger too, but require a longer stroke in that case.
        double travel=Math.hypot(dx,dy);
        if(spread>Math.max(2*slop,span*.08f) && spread>1.5*travel &&
                (spread>2*travel+slop/2 || spread>4*slop))return mode=Mode.PINCH;
        if(grant==0 && travel>slop && spread<=travel)return mode=Mode.PAN;
        return mode;
    }

    void lift(float remainingX,float remainingY){
        // The last finger often drifts as it lifts. Don't pan a zoomed page.
        if(mode==Mode.SCROLL){mode=Mode.IDLE;return;}
        boolean right=mode==Mode.TWO && tapPair;
        begin(remainingX,remainingY,0,right?grant:0,right?Mode.RIGHT_TAP:Mode.PAN);
    }

    Mode move(float px,float py,boolean zoomed){
        float dx=Math.abs(px-x),dy=Math.abs(py-y);
        if(mode==Mode.RIGHT_TAP && Math.hypot(dx,dy)>slop){
            mode=Mode.PAN;
        }else if((mode==Mode.TAP || mode==Mode.WORD_TAP || mode==Mode.HOLD) && Math.hypot(dx,dy)>slop){
            if((mode==Mode.HOLD || mode==Mode.WORD_TAP) && grant!=0)mode=Mode.DRAG;
            else if(grant!=0 && !zoomed && dy>dx)mode=Mode.SCROLL;
            else mode=Mode.PAN;
        }
        return mode;
    }

    int wheel(float py,boolean stalled,boolean up){
        // Round cumulative travel so high-resolution swipes retain small deltas.
        int travel=Math.round((py-wheelY)*120/step);
        int delta=travel-wheelSent;
        wheelSent=travel;
        if(!stalled){
            partialStep=0;
            return delta;
        }
        // If the page stops responding, use conventional 120-unit detents.
        // Only new travel counts. Never replay a stalled swipe or let a
        // leftover fraction absorb a reversal away from the page edge.
        if((delta<0 && partialStep>0) || (delta>0 && partialStep<0))partialStep=0;
        partialStep+=delta;
        int whole=partialStep/120*120;
        partialStep-=whole;
        // Preserve a short swipe even if it never crossed a complete step.
        return up && !targeted && whole==0?partialStep:whole;
    }
}
