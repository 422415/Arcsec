package org.arcsec.viewer;

import java.io.IOException;
import java.util.Arrays;

/** The host sends complete Annex B access units. Start a decoder from an IDR's
 * parameter sets rather than assuming every desktop has a 16:9 aspect ratio. */
final class VideoConfig {
    final byte[] csd0,csd1;
    final boolean hevc;
    final int width,height;
    final int slice;
    private VideoConfig(byte[] vps,byte[] sps,byte[] pps,int slice) throws IOException {
        this.slice=slice;
        hevc=vps!=null;
        if(hevc){
            csd0=java.nio.ByteBuffer.allocate(vps.length+sps.length+pps.length)
                    .put(vps).put(sps).put(pps).array();
            csd1=null;
            Bits bits=new Bits(sps,6);
            bits.read(4);
            int layers=bits.read(3);
            bits.read(1);
            // profile_tier_level: general profile + level, then optional sublayers.
            bits.skip(96);
            int flags=layers==0?0:bits.read(16);
            for(int i=0;i<layers;i++){
                if((flags&(0x8000>>2*i))!=0)bits.skip(88);
                if((flags&(0x4000>>2*i))!=0)bits.skip(8);
            }
            bits.ue();
            if(bits.ue()!=1)throw new IOException("Expected HEVC 4:2:0.");
            int w=bits.ue(),h=bits.ue();
            if(w>3840 || h>2176)throw new IOException("Choose 4K or lower on the PC.");
            if(bits.read(1)!=0){
                w-=2*(bits.ue()+bits.ue());
                h-=2*(bits.ue()+bits.ue());
            }
            if(w<2 || h<2 || w>3840 || h>2160 || bits.ue()!=0 || bits.ue()!=0)
                throw new IOException("Expected 8-bit HEVC at 4K or lower.");
            width=w;height=h;
            return;
        }
        csd0=sps;csd1=pps;
        Bits bits=new Bits(sps,5);
        int profile=bits.read(8);
        bits.read(16); bits.ue();
        if(profile!=66 && profile!=77 && profile!=88){
            if(bits.ue()!=1 || bits.ue()!=0 || bits.ue()!=0) throw new IOException("Expected 8-bit AVC 4:2:0.");
            bits.read(1);
            if(bits.read(1)!=0){
                for(int i=0;i<8;i++) if(bits.read(1)!=0){
                    int last=8,next=8;
                    for(int j=0;j<(i<6?16:64);j++){
                        if(next!=0) next=(last+bits.se()) & 255;
                        if(next!=0) last=next;
                    }
                }
            }
        }
        bits.ue();
        int order=bits.ue();
        if(order==0)bits.ue();
        else if(order==1){
            bits.read(1);bits.se();bits.se();
            int n=bits.ue();
            if(n>255)throw new IOException("Invalid AVC picture order.");
            while(n-->0)bits.se();
        }
        bits.ue();bits.read(1);
        int w=(bits.ue()+1)*16,h=(bits.ue()+1)*16;
        int field=bits.read(1);
        if(field==0){bits.read(1);h*=2;}
        if(w>1920 || h>1088) throw new IOException("Choose 1080p or lower on the PC.");
        bits.read(1);
        if(bits.read(1)!=0){
            w-=2*(bits.ue()+bits.ue());
            h-=2*(2-field)*(bits.ue()+bits.ue());
        }
        if(w<2 || h<2 || h>1080)throw new IOException("Invalid AVC picture size.");
        width=w;height=h;
    }

    static VideoConfig changes(byte[] b,int size,boolean hevc,VideoConfig old) throws IOException {
        return parse(b,0,size,hevc,old,false);
    }

    static boolean independent(byte[] record,int offset,boolean hevc){
        try{return parse(record,offset,record.length,hevc,null,true)!=null;}
        catch(IOException invalid){return false;}
    }

    private static VideoConfig parse(byte[] b,int offset,int size,boolean hevc,VideoConfig old,boolean recovery) throws IOException {
        if(old!=null && old.hevc!=hevc)old=null;
        int pos=start(b,offset,size);
        if(pos<0) throw new IOException("Expected an Annex B video frame.");
        byte[] v=null,s=null,p=null;
        while(pos>=0){
            int nal=pos+(b[pos+2]==1?3:4);
            if(nal>=size)break;
            int type=hevc?(b[nal]>>>1)&63:b[nal]&31;
            if(hevc?type<=31:type>=1 && type<=5){
                if(recovery && (hevc?type!=19 && type!=20:type!=5))return null;
                if(v==null && s==null && p==null && old!=null)return old;
                if(s==null || p==null || (hevc && v==null))break;
                if(hevc?(type<16 || type>21):type!=5)break;
                VideoConfig next=new VideoConfig(v,s,p,pos);
                return old!=null && Arrays.equals(old.csd0,next.csd0) && Arrays.equals(old.csd1,next.csd1)?old:next;
            }
            int next=start(b,nal+1,size);
            if(hevc?type>=32 && type<=34:type==7 || type==8){
                int len=(next<0?size:next)-nal;
                if(len>65536)throw new IOException("Oversized video parameter set.");
                byte[] config=new byte[4+len];
                config[3]=1;
                System.arraycopy(b,nal,config,4,len);
                if(type==32)v=config;else if(type==7 || type==33)s=config;else p=config;
            }
            pos=next;
        }
        throw new IOException("Incomplete video keyframe. Reconnect to request a new picture.");
    }

    private static int start(byte[] b,int first,int n){
        for(int i=first;i+3<n;i++) if(b[i]==0 && b[i+1]==0 &&
                (b[i+2]==1 || (b[i+2]==0 && b[i+3]==1)))return i;
        return -1;
    }

    private static final class Bits {
        final byte[] data;
        int bit,n;
        Bits(byte[] s,int header){
            data=new byte[s.length];
            for(int i=header;i<s.length;i++){
                if(s[i]==3 && s[i-1]==0 && s[i-2]==0)continue;
                data[n++]=s[i];
            }
        }
        int read(int count) throws IOException {
            if(bit+count>n*8) throw new IOException("Truncated video configuration.");
            int v=0;
            for(int i=0;i<count;i++) {v=(v<<1)|((data[bit/8]>>>(7-bit%8))&1);bit++;}
            return v;
        }
        void skip(int count) throws IOException {bit+=count;read(0);}
        int ue() throws IOException {
            int z=0;
            while(read(1)==0) if(++z>23)throw new IOException("Invalid video configuration.");
            return (1<<z)-1+read(z);
        }
        int se() throws IOException {int v=ue();return (v&1)==0?-(v/2):(v+1)/2;}
    }
}
