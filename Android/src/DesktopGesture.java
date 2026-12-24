package org.arcsec.viewer;

/** Lock in the intent of a stroke so a pinch cannot turn into wheel events or a click. */
final class DesktopGesture {
    enum Mode { IDLE, TAP, WORD_TAP, HOLD, TWO, RIGHT_TAP, PAN, PINCH, SCROLL, DRAG }
    Mode mode=Mode.IDLE;
    private final float slop,step;
    private float wheelY;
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
    }

    void beginTap(float px,float py,long permission,long time){
        // Allow a little finger drift without joining taps on distant words.
        boolean word=time<=wordTapUntil && permission!=0 && permission==grant
                && Math.hypot(px-x,py-y)<=2*slop;
        wordTapUntil=-1;
        begin(px,py,0,permission,word?Mode.WORD_TAP:Mode.TAP);
    }

    void pair(float ax,float ay,float bx,float by,long grant){
        tapPair=(mode==Mode.TAP || mode==Mode.WORD_TAP) && grant!=0;
        targetX=x;targetY=y;secondX=bx;secondY=by;
        begin((ax+bx)/2,(ay+by)/2,(float)Math.hypot(ax-bx,ay-by),grant,Mode.TWO);
    }

    // Check each finger so a rotation or brief swipe cannot turn into a click.
    void trackPair(float ax,float ay,float bx,float by){
        if(tapPair && (Math.hypot(ax-targetX,ay-targetY)>slop ||
                Math.hypot(bx-secondX,by-secondY)>slop))tapPair=false;
    }

    void lift(float remainingX,float remainingY){
        boolean right=mode==Mode.TWO && tapPair;
        begin(remainingX,remainingY,0,right?grant:0,right?Mode.RIGHT_TAP:Mode.PAN);
    }

    Mode move(float px,float py,float distance,boolean zoomed){
        float dx=Math.abs(px-x),dy=Math.abs(py-y);
        if(mode==Mode.TWO){
            float spread=Math.abs(distance-span);
            if(spread>slop && spread>=dy*.6f)mode=Mode.PINCH;
            else if(grant!=0 && dy>slop*1.5f && dy>dx)mode=Mode.SCROLL;
            else if(grant==0 && Math.hypot(dx,dy)>slop)mode=Mode.PINCH;
        }else if(mode==Mode.RIGHT_TAP && Math.hypot(dx,dy)>slop){
            mode=Mode.PAN;
        }else if((mode==Mode.TAP || mode==Mode.WORD_TAP || mode==Mode.HOLD) && Math.hypot(dx,dy)>slop){
            if((mode==Mode.HOLD || mode==Mode.WORD_TAP) && grant!=0)mode=Mode.DRAG;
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
