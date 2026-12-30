package org.arcsec.viewer;

import android.content.Context;
import android.content.res.ColorStateList;
import android.graphics.Typeface;
import android.graphics.drawable.*;
import android.view.*;
import android.widget.*;

final class Style {
    static final int BG=0xff0b121b,PANEL=0xff152331,INK=0xfff2f7fc,DIM=0xffa8bdcc,
            TEAL=0xff66e3cd,SOFT=0xff1d3440,ERROR=0xffffbd9f;
    private final Context ctx;
    Style(Context ctx){this.ctx=ctx;}
    int dp(int n){return Math.round(ctx.getResources().getDisplayMetrics().density*n);}
    LinearLayout column(){
        LinearLayout l=new LinearLayout(ctx);l.setOrientation(LinearLayout.VERTICAL);return l;
    }
    LinearLayout row(){
        LinearLayout l=new LinearLayout(ctx);l.setGravity(Gravity.CENTER_VERTICAL);return l;
    }
    TextView label(String text,int sp,int color,boolean bold){
        TextView t=new TextView(ctx);t.setTextColor(color);t.setTextSize(sp);
        if(bold)t.setTypeface(Typeface.create("sans-serif-medium",Typeface.NORMAL));
        t.setText(text);
        t.setLineSpacing(0,1.09f);
        return t;
    }
    void space(LinearLayout l,int height){
        if(l.getOrientation()==LinearLayout.HORIZONTAL)l.addView(new Space(ctx),dp(height),1);
        else l.addView(new Space(ctx),1,dp(height));
    }
    GradientDrawable box(int color,int radius){
        GradientDrawable d=new GradientDrawable();
        d.setColor(color);d.setCornerRadius(dp(radius));
        return d;
    }
    LinearLayout card(){
        LinearLayout panel=column();
        panel.setBackground(box(PANEL,18));
        int p=dp(16);
        panel.setPadding(p,p,p,p);
        return panel;
    }
    void divider(LinearLayout panel){
        View line=new View(ctx);
        line.setBackgroundColor(0xff293b4a);
        panel.addView(line,-1,dp(1));
    }
    void action(LinearLayout panel,int icon,String title,String subtitle,Runnable open){
        LinearLayout line=row();
        line.setBackground(ripple(PANEL,10));
        line.setPadding(dp(2),dp(12),dp(2),dp(12));
        ImageView symbol=new ImageView(ctx);
        symbol.setImageResource(icon);
        line.addView(symbol,dp(24),dp(24));
        space(line,14);
        LinearLayout text=column();
        text.addView(label(title,16,INK,true));
        text.addView(label(subtitle,13,DIM,false));
        line.addView(text,flex());
        space(line,8);
        ImageView arrow=new ImageView(ctx);
        arrow.setImageResource(R.drawable.chevron);
        line.addView(arrow,dp(18),dp(18));
        line.setOnClickListener(v->open.run());
        panel.addView(line,fill());
    }
    RippleDrawable ripple(int color,int radius){
        return new RippleDrawable(ColorStateList.valueOf(0x35bdfdf8),box(color,radius),color==0?box(INK,radius):null);
    }
    Button button(String text,boolean primary,Runnable action){
        Button b=new Button(ctx);
        b.setText(text);b.setTextSize(15);b.setAllCaps(false);
        b.setStateListAnimator(null);b.setLetterSpacing(0);
        b.setMinHeight(dp(48));b.setMinWidth(0);b.setMinimumWidth(0);
        b.setTextColor(primary?BG:INK);
        b.setBackground(ripple(primary?TEAL:SOFT,12));
        b.setPadding(dp(15),dp(9),dp(15),dp(9));
        b.setOnClickListener(v->action.run());
        return b;
    }
    ImageButton iconButton(int icon,String label,Runnable action){
        ImageButton b=new ImageButton(ctx);
        b.setImageResource(icon);
        b.setContentDescription(label);
        b.setBackground(ripple(SOFT,14));
        b.setPadding(0,0,0,0);
        b.setOnClickListener(v->action.run());
        return b;
    }
    static LinearLayout.LayoutParams fill(){return new LinearLayout.LayoutParams(-1,-2);}
    static LinearLayout.LayoutParams flex(){return new LinearLayout.LayoutParams(0,-2,1);}
    static void insets(View v,int pad) {
        v.setPadding(pad,pad,pad,pad);
        v.setOnApplyWindowInsetsListener((view,i)->{
            android.graphics.Insets b=i.getInsets(WindowInsets.Type.systemBars()|WindowInsets.Type.displayCutout()|WindowInsets.Type.ime());
            view.setPadding(b.left+pad,b.top+pad,b.right+pad,b.bottom+pad);
            return i;
        });
    }
}
