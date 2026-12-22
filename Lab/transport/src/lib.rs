//! Private, paired transport for Arcsec Lab's loopback TLS connections.
use anyhow::{Result, ensure, Context};
use iroh::{Endpoint, EndpointId, SecretKey, address_lookup::{AddrFilter, PkarrResolver},
           endpoint::{presets, Connection, SendStream, RecvStream}};
use std::{sync::{Mutex, OnceLock}, time::Duration, net::Ipv4Addr};
use tokio::{io, net::{TcpListener, TcpStream}, runtime::{Builder, Runtime}, time::timeout};

const ALPN: &[u8] = b"arcsec/motion-lab/1";
const WAIT: Duration = Duration::from_secs(18);
static RUNTIME: OnceLock<Runtime> = OnceLock::new();
fn runtime() -> &'static Runtime {
    RUNTIME.get_or_init(|| Builder::new_multi_thread().worker_threads(2).enable_all().build().unwrap())
}

async fn forward(tcp: TcpStream, streams: (SendStream, RecvStream)) -> Result<()> {
    tcp.set_nodelay(true)?;
    let mut quic = io::join(streams.1, streams.0);
    io::copy_bidirectional(&mut quic, &mut { tcp }).await?;
    Ok(())
}

// One authenticated phone per installation. An initial setup secret expires
// and is consumed once. Subsequent connections require the same iroh identity.
#[cfg(not(target_os = "android"))]
mod pc {
    use super::*;
    use std::{fs, path::Path, sync::Arc, time::Instant};
    use subtle::ConstantTimeEq;
    struct Host {
        device: Mutex<Option<EndpointId>>,
        setup: [u8;16],
        expires: Instant,
        code: [u8;48],
        port: u16,
    }
    impl Host {
        fn authorize(&self, device: EndpointId, request: &[u8;16]) -> Result<()> {
            let mut saved = self.device.lock().unwrap();
            if let Some(id) = *saved {
                ensure!(id == device, "Different phone");
            } else {
                ensure!(Instant::now() < self.expires && bool::from(self.setup.ct_eq(request)), "Pairing declined");
                fs::write("phone.tmp", device.as_bytes())?;
                fs::rename("phone.tmp", "phone.id")?;
                *saved = Some(device);
                let _ = fs::remove_file("pair.txt");
            }
            Ok(())
        }
        async fn serve(&self, conn: Connection) -> Result<()> {
            timeout(Duration::from_secs(8), async {
                let (mut send, mut recv) = conn.accept_bi().await?;
                let mut request = [0u8;16];
                recv.read_exact(&mut request).await?;
                self.authorize(conn.remote_id(), &request)?;
                send.write_all(&self.code).await?;
                send.finish()?;
                Ok::<_,anyhow::Error>(())
            }).await??;
            while let Ok(streams) = conn.accept_bi().await {
                let port = self.port;
                tokio::spawn(async move {
                    if let Ok(tcp) = TcpStream::connect((Ipv4Addr::LOCALHOST,port)).await {
                        let _ = forward(tcp, streams).await;
                    }
                });
            }
            Ok(())
        }
    }
    async fn run(secret: [u8;32], host: Host) -> Result<()> {
        let ep = Endpoint::builder(presets::N0)
            .addr_filter(AddrFilter::relay_only())
            .secret_key(SecretKey::from_bytes(&secret))
            .alpns(vec![ALPN.to_vec()]).bind().await?;
        timeout(WAIT, ep.online()).await?;
        fs::write("station.id", ep.id().as_bytes())?;
        let host = Arc::new(host);
        while let Some(incoming) = ep.accept().await {
            let host = host.clone();
            tokio::spawn(async move {
                if let Ok(Ok(conn)) = timeout(WAIT, incoming).await {
                    let _ = host.serve(conn).await;
                }
            });
        }
        Ok(())
    }
    // Called by the dedicated lab process. Never accepts a target IP or command.
    #[unsafe(no_mangle)]
    pub extern "C" fn lab_host(key: &[u8;32], setup: &[u8;16], code: &[u8;48], port:u16) -> i32 {
        let device = if Path::new("phone.id").exists() {
            let Some(id) = fs::read("phone.id").ok().and_then(|v| <[u8;32]>::try_from(v).ok())
                .and_then(|v| EndpointId::from_bytes(&v).ok()) else {return 2};
            Some(id)
        } else {None};
        let host = Host {device:Mutex::new(device),setup:*setup,
            expires:Instant::now()+Duration::from_secs(3600),code:*code,port};
        if runtime().block_on(run(*key, host)).is_ok() {0} else {1}
    }
}

// Android only resolves the PC's relay address. It never publishes a phone record.
async fn dial(secret:[u8;32], address:[u8;32], setup:[u8;16])
    -> Result<(TcpListener, Endpoint, Connection, [u8;48])> {
    let ep = Endpoint::builder(presets::N0).clear_address_lookup()
        .address_lookup(PkarrResolver::n0_dns())
        .secret_key(SecretKey::from_bytes(&secret)).bind().await?;
    let conn = ep.connect(EndpointId::from_bytes(&address)?, ALPN).await?;
    let (mut send,mut recv) = conn.open_bi().await?;
    send.write_all(&setup).await?;
    send.finish()?;
    let mut code = [0u8;48];
    recv.read_exact(&mut code).await.context("Pairing declined")?;
    let listener = TcpListener::bind((Ipv4Addr::LOCALHOST,0)).await?;
    Ok((listener,ep,conn,code))
}

static CLIENT: Mutex<Option<tokio::task::JoinHandle<()>>> = Mutex::new(None);
fn stop() {
    if let Some(previous) = CLIENT.lock().unwrap().take() { previous.abort(); }
}
fn start(input: &[u8]) -> Result<[u8;50]> {
    ensure!(input.len()==80, "Wrong pairing length");
    stop();
    let (listener,ep,conn,code) = runtime().block_on(async {
        timeout(WAIT,dial(input[..32].try_into()?,input[32..64].try_into()?,input[64..].try_into()?)).await?
    })?;
    let mut result = [0u8;50];
    result[..2].copy_from_slice(&listener.local_addr()?.port().to_be_bytes());
    result[2..].copy_from_slice(&code);
    *CLIENT.lock().unwrap() = Some(runtime().spawn(async move {
        let _ep = ep;
        loop {
            tokio::select! {
                _ = conn.closed() => break,
                tcp = listener.accept() => {
                    let Ok((tcp,_)) = tcp else {break};
                    let c = conn.clone();
                    tokio::spawn(async move {
                        if let Ok(streams) = c.open_bi().await {
                            let _ = forward(tcp,streams).await;
                        }
                    });
                }
            }
        }
    }));
    Ok(result)
}

#[cfg(not(target_os = "android"))]
#[unsafe(no_mangle)]
pub extern "C" fn lab_check(input: &[u8;80], output:&mut [u8;50]) -> i32 {
    match start(input) {
        Ok(result) => { *output = result; 0 },
        Err(e) => { eprintln!("Connection check failed: {e}"); 1 },
    }
}
#[cfg(target_os = "android")]
mod android {
    use super::*;
    use jni::{JNIEnv, objects::{JClass,JByteArray}, sys::jbyteArray};

    #[unsafe(no_mangle)]
    pub extern "system" fn Java_org_arcsec_viewer_LabPeer_start(
        mut env:JNIEnv, _:JClass, input:JByteArray) -> jbyteArray {
        let outcome = (|| -> Result<jbyteArray> {
            let data = start(&env.convert_byte_array(input)?)?;
            Ok(env.byte_array_from_slice(&data)?.into_raw())
        })();
        match outcome {
            Ok(data) => data,
            Err(e) => {
                let _ = env.throw_new("java/io/IOException", if e.to_string()=="Pairing declined" {
                    "Pairing declined. Check the PC and setup code."
                } else { "Cannot reach the saved PC. Check the lab host and mobile data." });
                std::ptr::null_mut()
            }
        }
    }
    #[unsafe(no_mangle)]
    pub extern "system" fn Java_org_arcsec_viewer_LabPeer_stop(_:JNIEnv, _:JClass) { stop(); }
}
