"""Exercise a disposable station twice, without consuming anyone's pairing."""
import argparse, base64, ctypes, os, secrets, shutil, subprocess, tempfile, time
from pathlib import Path

night = Path(__file__).resolve().parents[1]
parser=argparse.ArgumentParser(description=__doc__)
parser.add_argument('--renderer',type=int,help='Check a newly built paired renderer release')
release=parser.parse_args().renderer
java = Path(os.environ['JAVA_HOME'])/'bin'
with tempfile.TemporaryDirectory(prefix="smoke-", dir=night) as td:
    root=Path(td)
    data=root/'smoke-data'
    for name in ('ArcsecNight.exe','ArcsecGpu.dll','arcsec_lab.dll'):
        shutil.copyfile(night/'bin'/'station'/name,root/name)
    dll=ctypes.CDLL(str(night/'transport/target/release/arcsec_lab.dll'))
    cp=f"{root};{night}/Android/bin/viewer.jar"
    if release:
        apk=night/'Android/bin'/f'renderer-{release*10}.apk'
        if not 60<=release<=999 or not apk.is_file():raise ValueError("Build a paired renderer first")
        shutil.copyfile(apk,data.parent/apk.name)
        cp=f"{root};{night}/Android/bin/renderer.jar;{night}/Android/bin/viewer.jar"
    # A desktop JVM uses DirectVideo's regular socket reader, without Android kernel timestamps.
    socket_api=root/'KernelReceiver.java'
    socket_api.write_text("""package org.arcsec.viewer;
final class KernelReceiver {
    static KernelReceiver open(java.net.DatagramSocket udp,byte[] buffer){return null;}
    long timestamp;
    int receive(int timeout){throw new AssertionError("Android only");}
    void close(){}
}""")
    subprocess.run([java/'javac.exe','-cp',cp,'-d',root,socket_api,night/'CheckNight.java'],check=True)
    device=secrets.token_bytes(32)
    def wait(test):
        deadline=time.monotonic()+26
        while not test():
            if (data/'error.txt').exists(): raise RuntimeError((data/'error.txt').read_text())
            if time.monotonic()>deadline or app.poll()!=None: raise RuntimeError('Station did not become ready')
            time.sleep(.2)
    app=subprocess.Popen([root/'ArcsecNight.exe','--station-check'],cwd=root,creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        wait(lambda:(data/'pair.txt').is_file())
        code=(data/'pair.txt').read_text()
        assert code.startswith('ARC1.')
        pairing=base64.urlsafe_b64decode(code[5:])
        time.sleep(3)
        for n in (1,2):
            reply=ctypes.create_string_buffer(50)
            assert dll.lab_check(device+pairing,reply)==0
            port=int.from_bytes(reply.raw[:2],'big')
            token=base64.urlsafe_b64encode(reply.raw[2:]).decode()
            mode='pause' if n==1 else str(release*10) if release else 'check'
            subprocess.run([java/'java.exe','-cp',cp,'org.arcsec.viewer.CheckNight',str(data),mode],
                input=f"{port} {token}\n",text=True,timeout=55,check=True)
            wait(lambda:len(list(data.glob('Arcsec-Night-*/end.txt')))==n)
            assert not (data/'pair.txt').exists()
            pairing=pairing[:32]+bytes(16)
        print("PASS new tests on the same paired PC without reissuing setup codes")
    finally:
        app.terminate()
        app.wait(5)
