package org.arcsec.viewer;

import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.security.SecureRandom;
import java.util.*;
import javax.net.ssl.*;

final class NightLink {
    private final byte[] claim=new byte[16];
    private final byte[] code;
    record Update(int version,byte[] apk){}
    Update offered;
    int nextProfile;
    boolean acceptedUpdate;
    boolean feedback,saved;
    String why="",build="",change="";
    NightLink(String key){
        new SecureRandom().nextBytes(claim);
        code=Base64.getUrlDecoder().decode(key);
    }

    String exchange(InetSocketAddress endpoint,int round,boolean more,String report) throws Exception {
        return exchange(endpoint,round,more,report,0);
    }

    String exchange(InetSocketAddress endpoint,int round,boolean more,String report,int renderer) throws Exception {
        return exchange(endpoint,round,more,report,renderer,false);
    }

    String exchange(InetSocketAddress endpoint,int round,boolean more,String report,int renderer,boolean cooling) throws Exception {
        return exchange(endpoint,round,more,report,renderer,cooling,0);
    }

    String exchange(InetSocketAddress endpoint,int round,boolean more,String report,int renderer,boolean cooling,int profile) throws Exception {
        offered=null;
        nextProfile=0;
        acceptedUpdate=false;
        saved=false;
        why="";
        build="";
        change="";
        boolean boundary=more && round>0 && !report.isEmpty();
        // Keep the profile first for saved PCs. A second header opts in to a
        // signed renderer offer without giving up the active pacing profile.
        boolean request=boundary && renderer>0 && (profile==0 || (feedback && !cooling));
        if(request)report="Arcsec-Renderer="+renderer+"\n"+report;
        if(profile>0 && !report.isEmpty())report="Arcsec-Profile="+profile+"\n"+report;
        byte[] data=report.getBytes(StandardCharsets.UTF_8);
        if(data.length>65536)throw new IOException("Report too large");
        try(var check=new LanSession(); var raw=new Socket()){
            SSLContext ctx=SSLContext.getInstance("TLS");
            ctx.init(null,new TrustManager[]{check.new PinnedHost(Arrays.copyOfRange(code,16,48),true)},null);
            raw.connect(endpoint,8000);
            try(var tls=(SSLSocket)ctx.getSocketFactory().createSocket(raw,endpoint.getHostString(),endpoint.getPort(),true)){
                tls.setEnabledProtocols(new String[]{"TLSv1.3"});
                tls.setSoTimeout(10000);
                tls.startHandshake();
                tls.setSoTimeout(more?45000:6000);
                var out=new DataOutputStream(new BufferedOutputStream(tls.getOutputStream()));
                out.write(code,0,16);
                out.write(claim);
                out.writeInt(round);
                out.writeByte((feedback?128:0)|(!more?0:cooling?2:1));
                out.writeInt(data.length);
                out.write(data);
                out.flush();
                var in=new BufferedInputStream(tls.getInputStream());
                var result=new StringBuilder();
                for(int i=0;i<1024 && result.length()<480;i++){
                    int b=in.read();
                    if(b=='\n'){
                        String line=result.toString();
                        result.setLength(0);
                        if(feedback){
                            if(data.length>0 && line.equals("SAVED "+round)){saved=true;continue;}
                            if(line.startsWith("WHY ")){why=line.substring(4);continue;}
                            if(line.matches("HOST [0-9.]+ .+")){
                                int space=line.indexOf(' ',5);
                                build=line.substring(5,space);
                                change=line.substring(space+1);
                                continue;
                            }
                            if(data.length>0 && !saved)throw new IOException("Missing report receipt");
                        }
                        if(boundary && profile>0 && !cooling && line.matches("PROFILE 5[2-7]0"))
                            nextProfile=Integer.parseInt(line.substring(8));
                        if(request && !cooling && line.matches("UPDATE [0-9]{3,4} [0-9]{1,7}")){
                            acceptedUpdate=true;
                            tls.setSoTimeout(10000);
                            String[] fields=line.split(" ");
                            int version=Integer.parseInt(fields[1]), length=Integer.parseInt(fields[2]);
                            if(version<=renderer || length<=0 || length>2*1024*1024)throw new IOException("Invalid renderer offer");
                            byte[] apk=new byte[length];
                            new DataInputStream(in).readFully(apk);
                            offered=new Update(version,apk);
                        }
                        return line;
                    }
                    if(b<32 || b>126)throw new IOException("Unexpected reply");
                    result.append((char)b);
                }
                throw new IOException("Invalid reply");
            }
        }
    }
}
