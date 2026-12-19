package org.lanshare.viewer;

import java.io.*;
import java.net.*;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.*;

final class Nearby {
    final Inet4Address local;
    final int prefix;
    private volatile boolean stopped;
    private volatile DatagramSocket udp;

    Nearby(Inet4Address address,int prefix){this.local=address;this.prefix=prefix;}

    interface Listener { void update(Map<String,String> computers); }

    void discover(Listener listener) throws IOException {
        if(prefix<1 || prefix>30)return;
        int ip=ByteBuffer.wrap(local.getAddress()).getInt();
        InetAddress broadcast=InetAddress.getByAddress(ByteBuffer.allocate(4).putInt(ip|(-1>>>prefix)).array());
        Map<String,String> names=new LinkedHashMap<>();
        Map<String,Long> seen=new HashMap<>();
        byte[] bytes=new byte[97];
        try(DatagramSocket socket=new DatagramSocket(new InetSocketAddress(local,0))){
            udp=socket;
            socket.setBroadcast(true);
            long next=0;
            while(!stopped){
                long now=System.nanoTime()/1_000_000;
                if(now>=next){
                    socket.send(new DatagramPacket(LanSession.FIND,LanSession.FIND.length,broadcast,LanSession.PORT));
                    if(seen.entrySet().removeIf(e->now-e.getValue()>6500)){
                        names.keySet().retainAll(seen.keySet());
                        listener.update(new LinkedHashMap<>(names));
                    }
                    next=now+2000;
                }
                socket.setSoTimeout((int)Math.max(1,next-now));
                DatagramPacket response=new DatagramPacket(bytes,bytes.length);
                try {socket.receive(response);}
                catch(SocketTimeoutException timeout){continue;}
                if(response.getPort()!=LanSession.PORT || response.getLength()>96 ||
                        !LanSession.sameLan(local,prefix,response.getAddress()))continue;
                String msg=new String(bytes,0,response.getLength(),StandardCharsets.UTF_8);
                if(!msg.startsWith(LanSession.NOTICE))continue;
                String name=msg.substring(LanSession.NOTICE.length());
                if(!name.matches("[\\p{L}\\p{N}._-]{1,63}"))continue;
                String addr=response.getAddress().getHostAddress();
                if(!names.containsKey(addr) && names.size()>=32)continue;
                seen.put(addr,System.nanoTime()/1_000_000);
                if(!name.equals(names.put(addr,name)))listener.update(new LinkedHashMap<>(names));
            }
        }finally{udp=null;}
    }

    void stop(){stopped=true;DatagramSocket active=udp;if(active!=null)active.close();}
}
