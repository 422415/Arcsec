package org.lanshare.viewer;

import android.os.ParcelFileDescriptor;
import android.system.*;
import java.io.IOException;
import java.net.DatagramSocket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;

/** Timestamp the same connected socket used for the authenticated UDP probes. */
final class KernelReceiver {
    // Linux UAPI constants omitted from OsConstants. The new timestamp format
    // always contains two 64-bit fields, including on a 32-bit app process.
    private static final int SO_TIMESTAMPNS_NEW=64, MSG_DONTWAIT=0x40;
    private final ParcelFileDescriptor socket;
    private final StructPollfd[] poll={new StructPollfd()};
    private final StructMsghdr message;
    long timestamp;

    static KernelReceiver open(DatagramSocket udp,byte[] buffer){
        var socket=ParcelFileDescriptor.fromDatagramSocket(udp);
        if(socket==null)return null;
        try{
            Os.setsockoptInt(socket.getFileDescriptor(),OsConstants.SOL_SOCKET,SO_TIMESTAMPNS_NEW,1);
            return new KernelReceiver(socket,buffer);
        }catch(ErrnoException unsupported){
            // Older kernels can still stream using DatagramSocket.receive.
            try{socket.close();}catch(IOException ignored){}
            return null;
        }
    }

    private KernelReceiver(ParcelFileDescriptor socket,byte[] buffer){
        this.socket=socket;
        poll[0].fd=socket.getFileDescriptor();
        poll[0].events=(short)OsConstants.POLLIN;
        message=new StructMsghdr(null,new ByteBuffer[]{ByteBuffer.wrap(buffer)},null,0);
    }

    // A single reader holds the duplicate for at most one 20 ms receive.
    synchronized int receive(int timeoutMs) throws IOException {
        timestamp=0;
        try{
            if(Os.poll(poll,timeoutMs)==0)return -1;
            message.msg_iov[0].clear();
            message.msg_control=null;
            message.msg_flags=0;
            int n=Os.recvmsg(poll[0].fd,message,MSG_DONTWAIT);
            if(message.msg_control!=null && (message.msg_flags&OsConstants.MSG_CTRUNC)==0){
                for(StructCmsghdr c:message.msg_control){
                    if(c.cmsg_level!=OsConstants.SOL_SOCKET || c.cmsg_type!=SO_TIMESTAMPNS_NEW ||
                       c.cmsg_data.length!=16)continue;
                    ByteBuffer time=ByteBuffer.wrap(c.cmsg_data).order(ByteOrder.nativeOrder());
                    timestamp=time.getLong()*1_000_000_000L+time.getLong();
                    break;
                }
            }
            return n;
        }catch(ErrnoException e){
            if(e.errno==OsConstants.EAGAIN || e.errno==OsConstants.EINTR)return -1;
            throw new IOException(e);
        }
    }

    synchronized void close(){
        try{socket.close();}catch(IOException ignored){}
    }
}
