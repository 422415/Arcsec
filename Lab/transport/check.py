"""Connect two disposable lab identities through the real discovery service."""
import ctypes, os, secrets, socket, tempfile, threading, time
from pathlib import Path

dll = ctypes.CDLL(str(Path(__file__).resolve().parent/"target/release/arcsec_lab.dll"))
with tempfile.TemporaryDirectory(dir=Path(__file__).parent) as tmp, socket.socket() as listener:
    prior = os.getcwd()
    try:
        os.chdir(tmp)
        listener.bind(("127.0.0.1",0))
        listener.listen(1)
        listener.settimeout(5)
        key,setup,code,device = map(secrets.token_bytes,[32,16,48,32])
        worker=threading.Thread(target=dll.lab_host,args=(key,setup,code,listener.getsockname()[1]),daemon=True)
        worker.start()
        deadline=time.monotonic()+24
        while worker.is_alive() and not Path("station.id").exists() and time.monotonic()<deadline:
            time.sleep(.25)
        addr=Path("station.id").read_bytes()
        assert len(addr)==32
        time.sleep(3)
        reply=ctypes.create_string_buffer(50)
        assert dll.lab_check(device+addr+setup,reply)==0 and reply.raw[2:]==code
        print('PASS one-time enrollment through public discovery')
        with socket.create_connection(('127.0.0.1',int.from_bytes(reply.raw[:2],"big")),5) as phone:
            phone.sendall(b"phone")
            with listener.accept()[0] as pc:
                pc.settimeout(5)
                assert pc.recv(5)==b"phone"
                pc.sendall(b"pc")
                assert phone.recv(2)==b"pc"
        assert dll.lab_check(secrets.token_bytes(32)+addr+setup,reply)!=0
        assert dll.lab_check(device+addr+bytes(16),reply)==0
        print('PASS bidirectional stream, declined second identity and saved phone reconnect')
    finally:
        os.chdir(prior)
