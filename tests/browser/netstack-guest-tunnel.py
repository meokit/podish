#!/usr/bin/env python3
"""Qualify the shared tunnel in a running guest, optionally with an Android image."""
import argparse
import base64
import functools
from http.server import ThreadingHTTPServer
import io
import json
from pathlib import Path
import subprocess
import sys
import tarfile
from threading import Thread
import time
from urllib.parse import urlsplit
from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

PROBE_SH = r"""#!/system/bin/sh
emit() { echo "TUNNEL_PROBE $*" > /dev/kmsg; }
emit "TUNNEL_PROBE_SHELL_READY netd=$(getprop init.svc.netd)"
timeout 15 ping -c 3 -W 3 10.88.0.1 > /data/local/tmp/podish-tunnel-ping.txt 2>&1
rc=$?
while IFS= read -r line; do emit "PING $line"; done < /data/local/tmp/podish-tunnel-ping.txt
emit "TUNNEL_PROBE_PING_EXIT=$rc"
# Keep address and framework probes independent: ip/netlink or binder
# dump may stall during early Android boot.
(timeout 5 ifconfig eth0 2>&1 | while IFS= read -r line; do emit "IP $line"; done) &
(timeout 5 ip -4 addr show dev eth0 2>&1 | while IFS= read -r line; do emit "IP $line"; done) &
for i in $(seq 1 180); do
    emit "CONNECTIVITY_CHECK $i"
    timeout 20 dumpsys connectivity > /data/local/tmp/podish-tunnel-connectivity.txt 2>&1
    if grep -q 'Ethernet CONNECTED' /data/local/tmp/podish-tunnel-connectivity.txt; then
        grep -E 'Active default network:|Ethernet CONNECTED|10\.88\.0\.2' /data/local/tmp/podish-tunnel-connectivity.txt |
            while IFS= read -r line; do emit "CONNECTIVITY $line"; done
        emit "TUNNEL_PROBE_CONNECTED"
        exit 0
    fi
    sleep 5
done
emit "TUNNEL_PROBE_CONNECTIVITY_TIMEOUT"
"""
PROBE_RC = """service podish_tunnel_probe /system/bin/sh /system/bin/podish-tunnel-probe.sh
    user root
    group root system inet
    disabled
    oneshot

on property:init.svc.netd=running
    start podish_tunnel_probe
"""

PAGE = r"""<!doctype html><meta charset="utf-8"><link rel="icon" href="data:,"><canvas width="960" height="540"></canvas><pre></pre>
<script type="module">
import {createPodishWorkerClient} from "/src/worker-client.js";
const client = createPodishWorkerClient(), pre = document.querySelector("pre");
const ev = window.evidence = {packets:[], guestLog:[], output:"", peerReplies:0};
const local = 0x0a580002, peer = 0x0a580001;
const decoder = new TextDecoder(), encoder = new TextEncoder();
let closed = false, pendingEcho = null;
const delay = ms => new Promise(resolve=>setTimeout(resolve,ms));
function checksum(bytes) { let sum=0; for(let i=0;i<bytes.length;i+=2)sum+=(bytes[i]<<8)|(bytes[i+1]??0); while(sum>>>16)sum=(sum&65535)+(sum>>>16); return (~sum)&65535; }
function ip(n){return [n>>>24,(n>>>16)&255,(n>>>8)&255,n&255].join(".")}
function summary(packet) {
    const v=new DataView(packet.buffer,packet.byteOffset,packet.byteLength), h=(packet[0]&15)*4;
    if(packet.length<h+8||packet[0]>>>4!==4||packet[9]!==1) return null;
    return {bytes:packet.length,src:ip(v.getUint32(12)),dst:ip(v.getUint32(16)),type:packet[h],code:packet[h+1],
        id:v.getUint16(h+4),seq:v.getUint16(h+6),validChecksum:checksum(packet.subarray(0,h))===0&&checksum(packet.subarray(h))===0,
        atMs:performance.now()};
}
function reply(packet) {
    const p=packet.slice(),v=new DataView(p.buffer),h=(p[0]&15)*4;
    const src=v.getUint32(12);v.setUint32(12,v.getUint32(16));v.setUint32(16,src);
    p[h]=0;p[h+1]=0;v.setUint16(h+2,0);v.setUint16(h+2,checksum(p.subarray(h)));
    v.setUint16(10,0);v.setUint16(10,checksum(p.subarray(0,h)));return p;
}
function request() {
    const data=encoder.encode("guest-tunnel-echo"),p=new Uint8Array(28+data.length),v=new DataView(p.buffer);
    p[0]=0x45;p[8]=64;p[9]=1;v.setUint16(2,p.length);v.setUint32(12,peer);v.setUint32(16,local);
    p[20]=8;v.setUint16(24,0x6271);v.setUint16(26,1);p.set(data,28);
    v.setUint16(22,checksum(p.subarray(20)));v.setUint16(10,checksum(p.subarray(0,20)));return p;
}
function text(line){pre.textContent+=line+"\n"}
function observe(line){ev.guestLog.push(line); if(line.includes("TUNNEL_PROBE"))text(line);}
client.onLog((_,m)=>observe(m));
client.onOutput((_,data)=>{const s=decoder.decode(data,{stream:true});ev.output+=s;pre.textContent+=s;});
client.onError(e=>{ev.error=String(e);text("WORKER ERROR "+e)});
client.onControl(data=>{if(data[0]===2){ev.exit=new DataView(data.buffer,data.byteOffset).getInt32(1,true);closed=true;}});
client.onFrame(()=>{ev.firstFrameMs=performance.now();});
(async()=>{
 while(!closed){
    await client.waitForTunnelOutput(1000);
    let packet;
    while((packet=client.readTunnelPacket())){
        const s=summary(packet);
        if(!s)continue;
        ev.packets.push({direction:"guest->JS",...s});
        if(s.type===8&&s.dst==="10.88.0.1"&&s.src==="10.88.0.2"&&s.validChecksum){
            const p=reply(packet),r=summary(p),rc=client.writeTunnelPacket(p);
            ev.packets.push({direction:"JS->guest",...r,rc,responderMs:performance.now()-s.atMs});
            if(rc===p.length)ev.peerReplies++;
        }else if(s.type===0&&s.id===0x6271&&s.seq===1&&s.src==="10.88.0.2"&&s.dst==="10.88.0.1"&&s.validChecksum&&pendingEcho&&decoder.decode(packet.subarray((packet[0]&15)*4+8))==="guest-tunnel-echo"){
            ev.B2={rttMs:performance.now()-pendingEcho.start,packet:s,before:pendingEcho.before,after:client.tunnelStats()};
            text("PASS B2 "+JSON.stringify(ev.B2));pendingEcho=null;
        }
    }
 }
})().catch(e=>{ev.error=String(e);text("PACKET LOOP ERROR "+e)});
window.inject = async()=>{
    if(pendingEcho||ev.B2)return;
    // Prefer an observed scheduler park but do not fake readiness.
    const deadline=performance.now()+1000;
    while(!client.tunnelStats().waiting&&performance.now()<deadline)await delay(2);
    pendingEcho={start:performance.now(),before:client.tunnelStats()};
    const packet=request(),rc=client.writeTunnelPacket(packet);
    ev.packets.push({direction:"JS->guest",...summary(packet),rc});
    if(rc!==packet.length){ev.error="B2 ingress rc="+rc;pendingEcho=null;}
};
window.start=async(android, hardware)=>{
    try{
        await client.ready;
        const url=new URL("/fixture/image.json",location.href);
        if(android)client.attachDesktop(document.querySelector("canvas"),hardware);
        const method=android?(hardware?"StartAndroidDesktopWithWebGpu":"StartAndroidDesktop"):"StartStoredImageShell";
        const started=JSON.parse(await client.invoke(method,[url.href,24,80]));
        if(!started.ok)throw Error(started.error);
        client.startRunLoop();ev.started=true;
    }catch(e){ev.error=String(e);text("START ERROR "+e)}
};
window.resumeShell=()=>client.writeInput(encoder.encode("\n"));
window.runAndroidShellProbe=()=>client.writeInput(encoder.encode(
    "echo TUNNEL_PROBE_SHELL_READY; /system/bin/ping -c 3 -W 3 10.88.0.1; echo TUNNEL_PROBE_PING_EXIT=$?; echo TUNNEL_PROBE_WAITING_FOR_HOST; read x; echo TUNNEL_PROBE_SHELL_RESUMED\n"));
window.stop=()=>client.stopSession();
window.terminate=()=>{closed=true;client.terminate();};
</script>"""


def synthetic_image(out):
    exe = out / "guest"
    subprocess.run(["zig", "cc", "-target", "aarch64-linux-musl", "-static", "-O2",
                    str(ROOT / "tests/browser/netstack-guest-ping.c"), "-o", str(exe)], check=True)
    image = out / "fixture"
    image.mkdir()
    entries = [dict(Path=p, Type=0x4000, Mode=0o755) for p in ("/", "/bin", "/dev", "/proc", "/sys", "/tmp")]
    entries.append(dict(Path="/bin/sh", Type=0x8000, Mode=0o755, Size=exe.stat().st_size,
                        InlineData=base64.b64encode(exe.read_bytes()).decode()))
    (image / "index.json").write_text(json.dumps(entries))
    (image / "blob.bin").write_bytes(b"\0")
    (image / "image.json").write_text(json.dumps(dict(ImageReference="probe", Registry="", Repository="", Tag="",
        ManifestDigest="", StoreDirectory="", Layers=[dict(Digest="probe", MediaType="", Size=1, BlobPath="blob.bin", IndexPath="index.json")])))
    return image


def android_image(base, out, shell_only=False):
    archive = out / "diagnostic.tar"
    with tarfile.open(archive, "w", format=tarfile.USTAR_FORMAT) as tar:
        if shell_only:
            # The real Android init normally activates APEX mounts. For this
            # isolated shell test point the runtime APEX at the indexed files;
            # the actual Android shell/ping binaries remain unmodified.
            info = tarfile.TarInfo("apex/com.android.runtime")
            info.type = tarfile.SYMTYPE
            info.linkname = "/system/apex/com.android.runtime"
            tar.addfile(info)
        else:
            for name, data, mode in (("system/bin/podish-tunnel-probe.sh", PROBE_SH, 0o755),
                                     ("system/etc/init/podish-tunnel-probe.rc", PROBE_RC, 0o644)):
                payload = data.encode()
                info = tarfile.TarInfo(name)
                info.mode, info.size = mode, len(payload)
                tar.addfile(info, io.BytesIO(payload))
    image = out / "fixture"
    subprocess.run([sys.executable, str(ROOT/"android/append-framework-overlay.py"), str(base), str(archive), str(image)], check=True)
    return image


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--wwwroot",type=Path,required=True)
    p.add_argument("--out",type=Path,required=True)
    p.add_argument("--android-image",type=Path,help="prepared Android image.json, otherwise a synthetic AArch64 guest")
    p.add_argument("--angle-dir",type=Path,help="independently qualified ANGLE module; enables hardware display")
    p.add_argument("--android-shell",action="store_true",help="run actual Android userspace shell/ping without booting init (B-only fallback)")
    p.add_argument("--early-ingress", action="store_true", help="diagnose tunnel coexistence before netd is ready; full-mode acceptance still requires netd/CONNECTED and B1")
    p.add_argument("--chrome",default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
    p.add_argument("--timeout",type=int,default=900)
    a=p.parse_args()
    if a.android_shell and not a.android_image:
        p.error("--android-shell requires --android-image")
    a.out.mkdir(parents=True,exist_ok=False)
    fixture=android_image(a.android_image,a.out,a.android_shell) if a.android_image else synthetic_image(a.out)
    full_android=bool(a.android_image and not a.android_shell)
    class Handler(CoopCoepHandler):
        def translate_path(self, raw):
            path=urlsplit(raw).path
            if path.startswith("/fixture/"):return str(fixture/path.removeprefix("/fixture/"))
            if path.startswith("/src/"):return str(ROOT/"Podish.Browser/frontend/src"/path.removeprefix("/src/"))
            if path.startswith("/public/"):return super().translate_path(path.removeprefix("/public"))
            if a.angle_dir and path.startswith("/angle-webgpu/"):return str(a.angle_dir/path.removeprefix("/angle-webgpu/"))
            return super().translate_path(raw)
        def do_GET(self):
            if urlsplit(self.path).path=="/probe":
                payload=PAGE.encode();self.send_response(200);self.send_header("Content-Type","text/html; charset=utf-8")
                self.send_header("Content-Length",str(len(payload)));self.end_headers();self.wfile.write(payload);return
            try:super().do_GET()
            except (BrokenPipeError,ConnectionResetError):pass
        def log_message(self,*_):pass
    with ThreadingHTTPServer(("127.0.0.1",0),functools.partial(Handler,directory=str(a.wwwroot))) as server, sync_playwright() as pw:
        thread=Thread(target=server.serve_forever,daemon=True);thread.start()
        browser=pw.chromium.launch(executable_path=a.chrome, args=["--enable-unsafe-webgpu", "--enable-gpu"] if a.angle_dir else [])
        page=browser.new_page(viewport={"width":1200,"height":900})
        with (a.out/"console.log").open("w") as log:
            errors = []
            def on_console(message):
                print(message.type, message.text, file=log, flush=True)
                if message.type == "error":
                    errors.append(message.text)
            def on_pageerror(error):
                print("PAGE ERROR", error, file=log, flush=True)
                errors.append(str(error))
            page.on("console", on_console)
            page.on("pageerror", on_pageerror)
            start=time.monotonic(); e={}; injected=False; resumed=False; shell_probe=False
            try:
                page.goto(f"http://127.0.0.1:{server.server_port}/probe?imageCache=off" +
                          ("&fuseProfile=1" if full_android else ""))
                page.wait_for_function("typeof window.start==='function'")
                page.evaluate("([android,hardware])=>{void window.start(android,hardware)}",[full_android,bool(a.angle_dir)])
                while time.monotonic()-start<a.timeout:
                    e=page.evaluate("window.evidence")
                    if e.get("error"):break
                    text="\n".join(e["guestLog"])+"\n"+e["output"]
                    if a.android_shell and e.get("started") and not shell_probe:
                        page.evaluate("window.runAndroidShellProbe()"); shell_probe=True
                    shell_ready = "TUNNEL_PROBE_SHELL_READY" in e["output"].splitlines() or any(
                        "TUNNEL_PROBE_SHELL_READY" in line for line in e["guestLog"])
                    if (shell_ready or (a.early_ingress and e.get("started"))) and not injected:
                        page.evaluate("()=>{void window.inject()}");injected=True
                    if e.get("B2") and "TUNNEL_PROBE_PING_EXIT=0" in text and not full_android and not resumed:
                        page.evaluate("window.resumeShell()");resumed=True
                    connected = (not full_android and "TUNNEL_PROBE_SHELL_RESUMED" in e["output"].splitlines()) or (
                        full_android and "TUNNEL_PROBE_CONNECTED" in text and "10.88.0.2" in text
                        and "netd=running" in text)
                    b2 = e.get("B2") or {}
                    woke = (b2.get("before", {}).get("waiting") and
                            b2.get("after", {}).get("notified", 0) > b2.get("before", {}).get("notified", 0))
                    if connected and woke and "TUNNEL_PROBE_PING_EXIT=0" in text and e.get("peerReplies",0)>=3:
                        e["passed"]=True;break
                    if e.get("exit") is not None:break
                    page.wait_for_timeout(1000)
                    if int(time.monotonic()-start)%30<2:
                        print(f"T+{time.monotonic()-start:.1f}s started={e.get('started')} peerReplies={e.get('peerReplies')} B2={bool(e.get('B2'))} tail={text[-350:]}",flush=True)
                text = "\n".join(e.get("guestLog", [])) + "\n" + e.get("output", "")
                e["dataPlanePassed"] = bool(
                    not errors and e.get("B2") and e.get("peerReplies", 0) >= 3
                    and "TUNNEL_PROBE_PING_EXIT=0" in text)
                e["passed"] = bool(e.get("passed") and not errors)
                e["consoleErrors"] = errors
                print("RESULT", "PASS" if e.get("passed") else "FAIL", "peerReplies",e.get("peerReplies"),"B2",e.get("B2"),flush=True)
                print("\n".join(x for x in e.get("guestLog",[]) if "TUNNEL_PROBE" in x),e.get("output",""),flush=True)
            finally:
                (a.out/"result.json").write_text(json.dumps(e,indent=2)+"\n")
                (a.out/"guest.txt").write_text("\n".join(e.get("guestLog",[]))+e.get("output",""))
                page.screenshot(path=a.out/"final.png",timeout=10000)
                if full_android:page.locator("canvas").screenshot(path=a.out/"canvas.png",timeout=10000)
                page.evaluate("window.terminate?.()")
                browser.close();server.shutdown();thread.join()
    if not e.get("passed"):raise SystemExit(1)

if __name__=="__main__":main()
