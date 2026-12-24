package org.arcsec.viewer;

import android.content.Context;
import android.graphics.Typeface;
import android.graphics.drawable.InsetDrawable;
import android.text.InputType;
import android.view.*;
import android.view.inputmethod.*;
import android.widget.*;
import java.util.Arrays;
import static org.arcsec.viewer.RemoteControls.*;
import static org.arcsec.viewer.Style.*;

/** A row of PC keys above the Android keyboard. No local text field or clipboard access. */
final class RemoteKeyboard extends LinearLayout {
    private final Style style;
    private final RemoteControls input;
    private final LinearLayout row;
    private final Button ctrl,alt,shift;
    private final HorizontalScrollView scroll;
    private BaseInputConnection connection;
    private long grant;
    private int modifiers;

    RemoteKeyboard(Context context,RemoteControls input,Runnable done){
        super(context);
        this.input=input;
        style=new Style(context);
        setBackgroundColor(BG);
        setBaselineAligned(false);
        setClickable(true);
        setFocusableInTouchMode(true);
        setDescendantFocusability(FOCUS_BLOCK_DESCENDANTS);
        setGravity(Gravity.CENTER_VERTICAL);
        scroll=new HorizontalScrollView(context);
        scroll.setHorizontalScrollBarEnabled(false);
        scroll.setHorizontalFadingEdgeEnabled(true);
        scroll.setFadingEdgeLength(style.dp(16));
        row=style.row();
        row.setBaselineAligned(false);
        scroll.addView(row);
        addView(scroll,flex());
        style.space(this,4);
        Button close=button("Done",done);
        close.setTextColor(TEAL);
        close.setBackground(keyBackground(PANEL));
        addView(close);

        special("Esc",27);
        ctrl=modifier("Ctrl",CTRL);
        alt=modifier("Alt",ALT);
        shift=modifier("Shift",SHIFT);
        special("Tab",9);
        special("Alt+Tab",ALT|9);
        special("←",37);special("↑",38);special("↓",40);special("→",39);
        special("Del",46);special("Enter",13);special("Backspace",8);
        special("Home",36);special("End",35);special("PgUp",33);special("PgDn",34);special("Ins",45);
        for(int i=1;i<=11;i++)special("F"+i,0x6f+i);
        setVisibility(GONE);
    }

    private InsetDrawable keyBackground(int color){
        int inset=style.dp(6);
        return new InsetDrawable(style.ripple(color,8),0,inset,0,inset);
    }
    private Button button(String label,Runnable tap){
        Button b=style.button(label,false,tap);
        b.setBackground(keyBackground(SOFT));
        b.setTextSize(label.length()==1?20:14);
        b.setTypeface(Typeface.create("sans-serif-medium",Typeface.NORMAL));
        b.setGravity(Gravity.CENTER);
        b.setIncludeFontPadding(false);
        b.setMinWidth(style.dp(48));b.setMaxLines(1);
        b.setPadding(style.dp(9),0,style.dp(9),0);
        return b;
    }
    private void special(String label,int code){
        row.addView(button(label,()->{
            finishComposition();
            press(code);
        }));
        style.space(row,4);
    }
    private Button modifier(String label,int flag){
        Button b=button(label,()->select(modifiers^flag));
        row.addView(b);style.space(row,4);
        return b;
    }
    private void select(int flags){
        if(modifiers==flags)return;
        modifiers=flags;
        highlight(ctrl,CTRL);highlight(alt,ALT);highlight(shift,SHIFT);
    }
    private void highlight(Button key,int flag){
        boolean on=(modifiers&flag)!=0;
        key.setSelected(on);
        key.setTextColor(on?BG:INK);
        key.setBackground(keyBackground(on?TEAL:SOFT));
    }
    private void press(int... keys){
        if(grant==0 || !hasWindowFocus() || keys.length==0)return;
        keys[0]|=modifiers;
        select(0);
        input.keys(grant,keys);
    }

    void open(long permission){
        grant=permission;
        setVisibility(VISIBLE);
        scroll.scrollTo(0,0);
        requestFocus();
        post(()->{
            if(grant!=0)getContext().getSystemService(InputMethodManager.class).showSoftInput(this,0);
        });
    }
    boolean showing(){return grant!=0;}
    void finishComposition(){
        if(connection!=null)connection.finishComposingText();
    }
    void dismiss(){
        connection=null;
        grant=0;
        select(0);
        getContext().getSystemService(InputMethodManager.class).hideSoftInputFromWindow(getWindowToken(),0);
        clearFocus();
        setVisibility(GONE);
    }
    @Override public boolean onCheckIsTextEditor(){return true;}
    @Override public boolean dispatchKeyEvent(KeyEvent event){
        // Some soft keys, notably Backspace, arrive through the focused view.
        if(event.getDeviceId()==KeyCharacterMap.VIRTUAL_KEYBOARD && connection!=null
                && connection.sendKeyEvent(event))return true;
        return super.dispatchKeyEvent(event);
    }
    @Override public InputConnection onCreateInputConnection(EditorInfo info){
        if(!showing())return null;
        // The text and caret live on Windows. Advertising an empty local editor
        // can make the IME suppress Backspace at what it sees as position zero.
        info.inputType=InputType.TYPE_NULL;
        info.imeOptions=EditorInfo.IME_FLAG_NO_FULLSCREEN|EditorInfo.IME_FLAG_NO_EXTRACT_UI|
                EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING|EditorInfo.IME_ACTION_NONE;
        info.initialSelStart=info.initialSelEnd=-1;
        connection=new BaseInputConnection(this,false){
            private String composing="";
            private boolean active(){return this==connection && isFocused() && hasWindowFocus();}
            private boolean updateText(CharSequence text,boolean pending){
                if(!active())return false;
                int[] keys=compositionKeys(composing,text);
                composing=pending && keys!=null?text.toString():"";
                if(keys==null){
                    select(0);
                    Toast.makeText(getContext(),"Use characters on a US PC keyboard.",Toast.LENGTH_SHORT).show();
                }else press(keys);
                return true;
            }
            @Override public boolean setComposingText(CharSequence text,int position){
                return updateText(text,true);
            }
            @Override public boolean commitText(CharSequence text,int position){
                return updateText(text,false);
            }
            @Override public boolean finishComposingText(){
                composing="";
                return true;
            }
            @Override public boolean deleteSurroundingText(int before,int after){
                if(!active() || before<0 || after<0 || before>32 || after>32)return false;
                composing=composing.substring(0,Math.max(0,composing.length()-before));
                int[] keys=new int[before+after];
                Arrays.fill(keys,0,before,8);
                Arrays.fill(keys,before,keys.length,46);
                press(keys);
                return true;
            }
            @Override public boolean deleteSurroundingTextInCodePoints(int before,int after){
                return deleteSurroundingText(before,after);
            }
            @Override public boolean performEditorAction(int action){
                if(!active())return false;
                finishComposingText();
                press(13);return true;
            }
            @Override public boolean sendKeyEvent(KeyEvent event){
                if(!active())return false;
                if(event.getAction()==KeyEvent.ACTION_MULTIPLE && event.getCharacters()!=null)
                    return commitText(event.getCharacters(),1);
                int vk=virtualKey(event.getKeyCode());
                if(vk==0 && event.isPrintingKey()){
                    int c=event.getUnicodeChar();
                    if(c>=32 && c<=126)vk=character((char)c);
                }
                if(vk==0 || vk>=16 && vk<=18)return false;
                if(event.getAction()==KeyEvent.ACTION_UP)return true;
                if(event.getAction()!=KeyEvent.ACTION_DOWN)return false;
                int flags=(event.isShiftPressed()?SHIFT:0)|(event.isAltPressed()?ALT:0)|(event.isCtrlPressed()?CTRL:0);
                if(vk==8 && flags==0)return deleteSurroundingText(1,0);
                finishComposingText();
                press(vk|flags);
                return true;
            }
        };
        return connection;
    }
}
