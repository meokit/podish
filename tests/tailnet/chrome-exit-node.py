#!/usr/bin/env python3
"""Real Android shell: selected approved exit, unselected control, stopped exit."""
import argparse
import functools
from http.server import ThreadingHTTPServer
import io
import json
import os
from pathlib import Path
import re
import signal
import ssl
import subprocess
import sys
import tarfile
from threading import Thread
import time
from urllib.parse import urlsplit
from urllib.request import urlopen

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

sys.path.insert(0, str(Path(__file__).resolve().parent))
from fixture_state import STATE  # noqa: E402
PAGE = r"""<!doctype html><meta charset=utf-8><link rel=icon href=data:,><pre></pre>
<script type=module>
import {createPodishWorkerClient} from '/src/worker-client.js';
const client=createPodishWorkerClient(), enc=new TextEncoder(), dec=new TextDecoder();
const ev=window.evidence={output:"",stats:[],events:[],errors:[]};
client.onOutput((_,data)=>{const s=dec.decode(data,{stream:true});ev.output+=s;document.querySelector("pre").textContent+=s;});
client.onLog((_,m)=>{
    let i=m.indexOf("TAILNET_STATS ");
    if(i>=0){try{ev.stats.push(JSON.parse(m.slice(i+14)));}catch{ev.errors.push("stats parse");}}
});
client.onError(e=>ev.errors.push(String(e)));
window.start=async(publicKey,auth,stableId,enable)=>{
    try{
        await client.ready;
        const ctl=await client.startControlSession({url:"wss://localhost:18443/ts2021",controlPublic:publicKey,
            authKey:auth,hostname:enable?"podish-android-exit":"podish-android-no-exit"});
        let deadline=performance.now()+15000;
        while(performance.now()<deadline){
            const e=await ctl.poll(250);
            if(e.state==="Idle")continue;
            ev.events.push(e.state);
            if(e.state==="Netmap"){ev.map=await ctl.netmap();break;}
            if(["Unauthorized","AuthNeeded","ProtocolError","Disconnected"].includes(e.state))throw Error(e.state+" "+e.reason);
        }
        if(!ev.map)throw Error("netmap deadline");
        const peer=ev.map.Peers.find(p=>p.StableID===stableId);
        if(!peer?.ExitNodeOption||peer.Online!==true||!peer.AllowedIPs.includes("0.0.0.0/0"))throw Error("approved exit candidate missing");
        ev.candidate=peer;
        // Prove that a regular unapproved peer cannot be selected.
        const denied=ev.map.Peers.find(p=>!p.ExitNodeOption && p.Key!==peer.Key);
        const deniedKey=denied?.Key ?? ("nodekey:"+"00".repeat(32));
        try{await client.startTailnetRelay(ctl,999,deniedKey);throw Error("unapproved accepted");}
        catch(e){if(!String(e).includes("not an approved online IPv4 candidate"))throw e;ev.unapprovedRejected=true;}
        ev.relay=await client.startTailnetRelay(ctl,999,enable?peer.Key:null);
        const start=JSON.parse(await client.invoke("StartStoredImageShell",[new URL("/fixture/image.json",location.href).href,24,80]));
        if(!start.ok)throw Error(start.error);
        client.startRunLoop();ev.started=true;
    }catch(e){ev.errors.push(String(e));}
};
window.http=()=>client.writeInput(enc.encode(String.raw`printf '%s\r\n' 'GET / HTTP/1.1' 'Host: 1.1.1.1' 'Connection: close' '' | /system/bin/timeout 12 /system/bin/toybox nc -w 8 1.1.1.1 80; rc=$?; printf '\nEXIT_HTTP_RC=%s\n' "$rc"`+"\n"));
window.dns=()=>client.writeInput(enc.encode("/system/bin/podish-dns-probe; echo EXIT_DNS_RC=$?\n"));
window.stop=()=>client.terminate();
</script>"""


def make_fixture(a):
    exe=a.out/"podish-dns-probe"
    subprocess.run(["zig","cc","-target","aarch64-linux-musl","-static","-O2",
                    str(ROOT/"tests/tailnet/exit-dns-probe.c"),"-o",str(exe)],check=True)
    archive=a.out/"diagnostic.tar"
    with tarfile.open(archive,"w",format=tarfile.USTAR_FORMAT) as tar:
        link=tarfile.TarInfo("apex/com.android.runtime")
        link.type=tarfile.SYMTYPE;link.linkname="/system/apex/com.android.runtime"
        tar.addfile(link)
        info=tarfile.TarInfo("system/bin/podish-dns-probe")
        payload=exe.read_bytes();info.size=len(payload);info.mode=0o755
        tar.addfile(info,io.BytesIO(payload))
    fixture=a.out/"fixture"
    subprocess.run([sys.executable,str(ROOT/"android/append-framework-overlay.py"),
                    str(a.android_image),str(archive),str(fixture)],check=True)
    return fixture


def stop_fixture_only(pid_file):
    pid=int(pid_file.read_text().strip())
    # Never touch the system daemon or any other process.
    command=subprocess.check_output(["ps","-p",str(pid),"-o","command="],text=True).strip()
    root=STATE/"official-peer"
    expected=(str(root/"tailscaled-exit")+" --tun=userspace-networking --state="+str(root/"exit-daemon-state/tailscaled.state")+
              " --socket="+str(root/"exit-daemon.sock")+" --no-logs-no-support --port=0 --verbose=2")
    if command!=expected:raise AssertionError("PID is not the isolated exit fixture")
    os.kill(pid,signal.SIGTERM)
    for _ in range(50):
        if subprocess.run(["ps","-p",str(pid)],stdout=subprocess.DEVNULL).returncode!=0:
            return
        time.sleep(.1)
    raise AssertionError("exit fixture did not stop")


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--wwwroot",type=Path,required=True)
    p.add_argument("--out",type=Path,required=True)
    p.add_argument("--android-image",type=Path,required=True)
    p.add_argument("--exit-stable-id",required=True)
    p.add_argument("--host-log",type=Path,required=True)
    p.add_argument("--exit-pid-file",type=Path,required=True)
    p.add_argument("--chrome",default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
    a=p.parse_args()
    a.out.mkdir(parents=True,exist_ok=False,mode=0o700)
    fixture=make_fixture(a)
    ctx=ssl.create_default_context(cafile=str(STATE/"cert.pem"))
    with urlopen("https://localhost:18443/key?v=131",context=ctx,timeout=5) as r:
        public=json.load(r)["publicKey"]
    auth=(STATE/"preauth-key").read_text().strip()
    initial_host_offset=a.host_log.stat().st_size
    class Handler(CoopCoepHandler):
        def translate_path(self,raw):
            path=urlsplit(raw).path
            if path.startswith("/fixture/"):return str(fixture/path.removeprefix("/fixture/"))
            if path.startswith("/src/"):return str(ROOT/"Podish.Browser/frontend/src"/path.removeprefix("/src/"))
            if path.startswith("/public/"):return super().translate_path(path.removeprefix("/public"))
            return super().translate_path(raw)
        def do_GET(self):
            if urlsplit(self.path).path=="/probe":
                payload=PAGE.encode();self.send_response(200);self.send_header("Content-Type","text/html; charset=utf-8")
                self.send_header("Content-Length",str(len(payload)));self.end_headers();self.wfile.write(payload);return
            try:super().do_GET()
            except (BrokenPipeError,ConnectionResetError):pass
        def log_message(self,*_):pass
    result={}
    with ThreadingHTTPServer(("127.0.0.1",0),functools.partial(Handler,directory=str(a.wwwroot))) as server,sync_playwright() as pw:
        thread=Thread(target=server.serve_forever,daemon=True);thread.start()
        try:
            def open_guest(mode,enable):
                browser=pw.chromium.launch(executable_path=a.chrome,args=["--ignore-certificate-errors"])
                page=browser.new_page();errors=[]
                log=(a.out/f"{mode}-console.log").open("w")
                def console(m):
                    text=m.text.replace(auth,"[redacted]")
                    print(m.type,text,file=log,flush=True)
                    if m.type=="error":errors.append(text)
                page.on("console",console)
                page.on("pageerror",lambda err:errors.append(str(err).replace(auth,"[redacted]")))
                page.goto(f"http://127.0.0.1:{server.server_port}/probe?imageCache=off")
                page.wait_for_function("typeof window.start==='function'")
                page.evaluate("([pub,auth,id,enabled])=>{void window.start(pub,auth,id,enabled)}",[public,auth,a.exit_stable_id,enable])
                started=time.monotonic()
                while time.monotonic()-started<50:
                    e=page.evaluate("window.evidence")
                    if e["errors"]:raise AssertionError(e["errors"])
                    if e.get("started"):break
                    page.wait_for_timeout(200)
                assert e.get("started"),e
                assert e["events"]==["Connecting","Registered","Netmap"],e
                assert e.get("unapprovedRejected"),e
                assert bool(e["relay"]["exitNodeKey"])==enable,e["relay"]
                page.wait_for_timeout(1000)
                return browser,page,log,errors

            def command(page,operation):
                before=page.evaluate("window.evidence.output.length")
                start=time.monotonic()
                page.evaluate(f"window.{operation}()")
                marker="EXIT_"+operation.upper()+"_RC="
                while time.monotonic()-start<25:
                    e=page.evaluate("window.evidence")
                    if e["errors"]:raise AssertionError(e["errors"])
                    raw=e["output"][before:].replace("\r","")
                    rc=next((x for x in raw.splitlines() if re.fullmatch(re.escape(marker)+r"\d+",x)),None)
                    if rc:break
                    page.wait_for_timeout(100)
                assert rc,raw
                clean=[x for x in raw.splitlines() if x.startswith(("HTTP/","DNS_RESPONSE","DNS_TIMEOUT","nc:","EXIT_"))]
                return {"rc":int(rc.split("=")[1]),"elapsedMs":(time.monotonic()-start)*1000,"output":clean}

            def host_since(offset):
                with a.host_log.open("rb") as f:
                    f.seek(offset);return f.read().decode(errors="replace")
            def forward_lines(text):
                return [line for line in text.splitlines() if
                        ("netstack:" in line and ("1.1.1.1:80" in line or "8.8.8.8:53" in line))]

            # Approved candidate exists on both runs; only explicit selection differs.
            for mode,enable in [("disabled",False),("enabled",True)]:
                browser,page,log,errors=open_guest(mode,enable)
                try:
                    entry=result[mode]={"http":command(page,"http"),"dns":command(page,"dns")}
                    page.wait_for_timeout(1200)
                    e=page.evaluate("window.evidence")
                    entry["stats"]=e["stats"];entry["relay"]=e["relay"];entry["candidate"]=e["candidate"]
                    assert not errors,errors
                    last=e["stats"][-1]
                    if enable:
                        assert entry["http"]["rc"]==0 and any(re.match(r"HTTP/1\.[01] [23]\d\d",x) for x in entry["http"]["output"]),entry
                        assert entry["dns"]["rc"]==0 and any(x.startswith("DNS_RESPONSE") for x in entry["dns"]["output"]),entry
                        assert last["exitIpTx"]>0 and last["exitIpRx"]>0,last
                        lines=forward_lines(host_since(initial_host_offset))
                        assert any("1.1.1.1:80" in x for x in lines) and any("8.8.8.8:53" in x for x in lines),lines
                        entry["hostForward"]=lines
                    else:
                        assert entry["http"]["rc"]!=0 and entry["dns"]["rc"]!=0,entry
                        assert last["noRoute"]>0 and last["exitIpTx"]==last["exitIpRx"]==0,last
                        assert not forward_lines(host_since(initial_host_offset))
                    print(mode,json.dumps({k:v for k,v in entry.items() if k!="stats"}),flush=True)
                    page.screenshot(path=a.out/f"{mode}.png")
                    (a.out/f"{mode}-guest.txt").write_text(e["output"].replace(auth,"[redacted]"))
                    if enable:
                        rx_before=last["exitIpRx"]
                        stop_fixture_only(a.exit_pid_file)
                        page.wait_for_timeout(1000)
                        down=result["stopped"]={"http":command(page,"http"),"dns":command(page,"dns")}
                        page.wait_for_timeout(1200)
                        e=page.evaluate("window.evidence")
                        down["stats"]=e["stats"];down["lastStats"]=e["stats"][-1]
                        assert down["http"]["rc"]!=0 and down["dns"]["rc"]!=0,down
                        assert e["stats"][-1]["exitIpRx"]==rx_before,e["stats"][-1]
                        assert not errors,errors
                        page.screenshot(path=a.out/"stopped.png")
                        (a.out/"stopped-guest.txt").write_text(e["output"].replace(auth,"[redacted]"))
                        print("stopped",json.dumps({k:v for k,v in down.items() if k!="stats"}),flush=True)
                finally:
                    page.evaluate("window.stop?.()");browser.close();log.close()
            result["status"]="PASS"
            print("PASS real Android public IPv4 HTTP and UDP DNS via selected official exit; unselected and stopped exit fail closed")
        finally:
            (a.out/"result.json").write_text(json.dumps(result,indent=2).replace(auth,"[redacted]")+"\n")
            server.shutdown();thread.join()


if __name__=="__main__":main()
