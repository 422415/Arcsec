package org.arcsec.viewer;

import android.content.Context;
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
        setClickable(true);
        setFocusableInTouchMode(true);
        setDescendantFocusability(FOCUS_BLOCK_DESCENDANTS);
        setGravity(Gravity.CENTER_VERTICAL);
        scroll=new HorizontalScrollView(context);
        row=style.row();
        scroll.addView(row);
        addView(scroll,flex());
        style.space(this,4);
        addView(button("Done",done));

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

    private Button button(String label,Runnable tap){
        Button b=style.button(label,false,tap);
        b.setMinWidth(style.dp(48));b.setSingleLine();
        b.setPadding(style.dp(12),0,style.dp(12),0);
        return b;
    }
    private void special(String label,int code){
        row.addView(button(label,()->{
            if(connection!=null)connection.finishComposingText();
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
        key.setBackground(style.ripple(on?TEAL:SOFT,14));
    }
    private void press(int... keys){
        if(grant==0 || !hasWindowFocus() || keys.length==0)return;
        keys[0]|=modifiers;
        select(0);
        input.keys(grant,keys);
    }
    private void type(CharSequence text){
        int[] keys=new int[text.length()];
        for(int i=0;i<keys.length;i++){
            keys[i]=character(text.charAt(i));
            if(keys[i]==0){
                select(0);
                Toast.makeText(getContext(),"Use characters on a US PC keyboard.",Toast.LENGTH_SHORT).show();
                return;
            }
        }
        press(keys);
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
    void dismiss(){
        connection=null;
        grant=0;
        select(0);
        getContext().getSystemService(InputMethodManager.class).hideSoftInputFromWindow(getWindowToken(),0);
        clearFocus();
        setVisibility(GONE);
    }
    @Override public boolean onCheckIsTextEditor(){return true;}
    @Override public InputConnection onCreateInputConnection(EditorInfo info){
        if(!showing())return null;
        info.inputType=InputType.TYPE_CLASS_TEXT|InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD|
                InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS;
        info.imeOptions=EditorInfo.IME_FLAG_NO_FULLSCREEN|EditorInfo.IME_FLAG_NO_EXTRACT_UI|
                EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING|EditorInfo.IME_ACTION_NONE;
        info.initialSelStart=info.initialSelEnd=0;
        connection=new BaseInputConnection(this,true){
            private boolean active(){return this==connection && isFocused() && hasWindowFocus();}
            @Override public boolean commitText(CharSequence text,int position){
                if(!active())return false;
                getEditable().clear();
                type(text);
                return true;
            }
            @Override public boolean finishComposingText(){
                if(active() && getEditable().length()>0)type(getEditable());
                getEditable().clear();
                return super.finishComposingText();
            }
            @Override public boolean deleteSurroundingText(int before,int after){
                if(!active() || before<0 || after<0 || before>32 || after>32)return false;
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
                if(event.getAction()==KeyEvent.ACTION_UP)return true;
                if(event.getCharacters()!=null){type(event.getCharacters());return true;}
                int vk=virtualKey(event.getKeyCode());
                if(vk==0 || vk>=16 && vk<=18)return false;
                press(vk|(event.isShiftPressed()?SHIFT:0)|(event.isAltPressed()?ALT:0)|(event.isCtrlPressed()?CTRL:0));
                return true;
            }
        };
        return connection;
    }
}
