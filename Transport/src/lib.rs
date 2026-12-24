//! One iroh stream carries one Arcsec TLS connection. Neither peer supplies
//! a TCP destination. The host always connects to its own loopback listener.
use anyhow::{Result, ensure};
use iroh::{Endpoint, endpoint::{presets, Connection, RecvStream, SendStream}};
use std::{net::Ipv4Addr, time::Duration, sync::OnceLock};
use tokio::{io, net::TcpStream, runtime::{Builder, Runtime}, time::timeout};

const ALPN: &[u8] = b"arcsec/desktop/1";
const WAIT: Duration = Duration::from_secs(18);

fn runtime() -> &'static Runtime {
    static RT: OnceLock<Runtime> = OnceLock::new();
    RT.get_or_init(|| Builder::new_multi_thread().worker_threads(2).enable_all().build().unwrap())
}

async fn forward(mut tcp: TcpStream, send: SendStream, recv: RecvStream) -> Result<()> {
    tcp.set_nodelay(true)?;
    let mut quic = io::join(recv, send);
    io::copy_bidirectional(&mut quic, &mut tcp).await?;
    Ok(())
}

#[cfg(not(target_os = "android"))]
mod host {
    use super::*;
    use iroh::{SecretKey, address_lookup::AddrFilter};
    use std::sync::Mutex;
    use subtle::ConstantTimeEq;
    use tokio::{sync::oneshot, task::{JoinHandle, JoinSet}};

    // Limit access to the local listener before the pinned TLS handshake.
    // An Internet code alone never substitutes for a saved viewer certificate.
    async fn accept(conn: Connection, access: [u8;16], port: u16) -> Result<()> {
        let (tcp,send,recv) = timeout(Duration::from_secs(8),async {
            let (mut send,mut recv) = conn.accept_bi().await?;
            let mut request = [0u8;16];
            recv.read_exact(&mut request).await?;
            ensure!(bool::from(access.ct_eq(&request)), "Unknown desktop");
            let tcp = TcpStream::connect((Ipv4Addr::LOCALHOST, port)).await?;
            send.write_all(&[1]).await?;
            Ok::<_,anyhow::Error>((tcp,send,recv))
        }).await??;
        forward(tcp,send,recv).await
    }

    async fn serve(ep: Endpoint, access: [u8;16], port: u16, mut stop: oneshot::Receiver<()>) {
        let mut active = JoinSet::new();
        loop {
            tokio::select! {
                _ = &mut stop => break,
                Some(_) = active.join_next(), if !active.is_empty() => {},
                incoming = ep.accept() => {
                    let Some(incoming) = incoming else { break };
                    if active.len() >= 8 { incoming.refuse(); continue; }
                    active.spawn(async move {
                        if let Ok(Ok(conn)) = timeout(WAIT, incoming).await {
                            let _ = accept(conn,access,port).await;
                        }
                    });
                }
            }
        }
        active.shutdown().await;
        ep.close().await;
    }

    type Server = (oneshot::Sender<()>, JoinHandle<()>);
    static SERVER: Mutex<Option<Server>> = Mutex::new(None);

    #[unsafe(no_mangle)]
    pub extern "C" fn arcsec_host(seed:&[u8;32], access:&[u8;16], port:u16, id:&mut [u8;32]) -> i32 {
        let mut server = SERVER.lock().unwrap();
        if server.is_some() || port==0 { return 1; }
        let rt = runtime();
        let Ok(ep) = rt.block_on(async {
            Endpoint::builder(presets::N0).addr_filter(AddrFilter::relay_only())
                .secret_key(SecretKey::from_bytes(seed)).alpns(vec![ALPN.to_vec()]).bind().await
        }) else {return 2};
        *id = *ep.id().as_bytes();
        let (tx,rx) = oneshot::channel();
        *server = Some((tx,rt.spawn(serve(ep,*access,port,rx))));
        0
    }

    #[unsafe(no_mangle)]
    pub extern "C" fn arcsec_stop() {
        if let Some((stop,task)) = SERVER.lock().unwrap().take() {
            let _ = stop.send(());
            let _ = runtime().block_on(task);
        }
    }
}

#[cfg(any(target_os = "android",test))]
mod client {
    use super::*;
    use iroh::{EndpointId, address_lookup::PkarrResolver};
    use tokio::net::TcpListener;

    // The phone uses a fresh endpoint. Only the PC publishes a relay record.
    async fn dial(ticket:&[u8]) -> Result<(Endpoint,Connection,SendStream,RecvStream)> {
        ensure!(ticket.len()==48, "Invalid code");
        let id = EndpointId::from_bytes(ticket[..32].try_into()?)?;
        let ep = Endpoint::builder(presets::N0).clear_address_lookup()
            .address_lookup(PkarrResolver::n0_dns()).bind().await?;
        let conn = ep.connect(id,ALPN).await?;
        let (mut send,mut recv) = conn.open_bi().await?;
        send.write_all(&ticket[32..]).await?;
        let mut ready = [0];
        recv.read_exact(&mut ready).await?;
        ensure!(ready==[1],"Desktop unavailable");
        Ok((ep,conn,send,recv))
    }

    pub fn start(ticket:&[u8]) -> Result<u16> {
        runtime().block_on(async {
            let (ep,conn,send,recv) = timeout(WAIT,dial(ticket)).await??;
            let listener = TcpListener::bind((Ipv4Addr::LOCALHOST,0)).await?;
            let port = listener.local_addr()?.port();
            tokio::spawn(async move {
                if let Ok(Ok((tcp,_))) = timeout(Duration::from_secs(5),listener.accept()).await {
                    drop(listener);
                    let _ = forward(tcp,send,recv).await;
                }
                conn.close(0u32.into(),b"done");
                ep.close().await;
            });
            Ok(port)
        })
    }
}

#[cfg(target_os = "android")]
#[unsafe(no_mangle)]
pub extern "system" fn Java_org_arcsec_viewer_InternetPeer_dial(
    env:jni::JNIEnv, _:jni::objects::JClass, input:jni::objects::JByteArray) -> i32 {
    env.convert_byte_array(input).ok().and_then(|bytes|client::start(&bytes).ok()).unwrap_or(0) as i32
}

// Real discovery is opt-in. The public record uses an ephemeral test identity
// and a dedicated loopback echo server, never the user's saved PC.
#[cfg(all(test, not(target_os = "android")))]
#[test]
#[ignore = "contacts iroh discovery and relays"]
fn saved_route_reconnects() -> Result<()> {
    use std::io::{Read, Write};
    use std::net::{TcpListener, TcpStream};
    let seed = iroh::SecretKey::generate().to_bytes();
    let mut ticket = iroh::SecretKey::generate().to_bytes().to_vec();
    ticket.resize(48, 0);
    ticket[32..].copy_from_slice(&iroh::SecretKey::generate().to_bytes()[..16]);
    let mut id = [0u8;32];
    for restart in 0..2 {
        let listener = TcpListener::bind((Ipv4Addr::LOCALHOST, 0))?;
        let port = listener.local_addr()?.port();
        assert_eq!(host::arcsec_host(&seed, ticket[32..].try_into()?, port, &mut id), 0);
        if restart==0 { ticket[..32].copy_from_slice(&id); }
        assert_eq!(&ticket[..32], &id);
        std::thread::sleep(Duration::from_secs(6));
        for _ in 0..2 {
            let dialed = client::start(&ticket)?;
            let mut phone = TcpStream::connect((Ipv4Addr::LOCALHOST, dialed))?;
            let (mut pc, _) = listener.accept()?;
            pc.set_read_timeout(Some(WAIT))?;
            phone.set_read_timeout(Some(WAIT))?;
            phone.write_all(b"phone")?;
            let mut received = [0u8;5];
            pc.read_exact(&mut received)?;
            assert_eq!(&received,b"phone");
            pc.write_all(b"reply")?;
            phone.read_exact(&mut received)?;
            assert_eq!(&received,b"reply");
        }
        let mut wrong = ticket.clone();
        wrong[47] ^= 1;
        assert!(client::start(&wrong).is_err());
        listener.set_nonblocking(true)?;
        assert_eq!(listener.accept().unwrap_err().kind(), io::ErrorKind::WouldBlock);
        host::arcsec_stop();
    }
    Ok(())
}
