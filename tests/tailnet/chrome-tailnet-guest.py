#!/usr/bin/env python3
"""Real Android AArch64 userspace shell -> Rust WG/DERP -> official tsnet echo."""
import argparse
import functools
from http.server import ThreadingHTTPServer
import importlib.util
import ipaddress
import json
from pathlib import Path
import ssl
import sys
from threading import Thread
import time
from urllib.parse import urlsplit
from urllib.request import urlopen

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

spec = importlib.util.spec_from_file_location("guest_fixture", ROOT / "tests/browser/netstack-guest-tunnel.py")
fixture_module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture_module)
sys.path.insert(0, str(Path(__file__).resolve().parent))
from fixture_state import STATE  # noqa: E402
PAGE = r"""<!doctype html><meta charset=utf-8><link rel=icon href=data:,><pre></pre>
<script type=module>
import {createPodishWorkerClient} from '/src/worker-client.js';
const client = createPodishWorkerClient();
const ev = window.evidence = {output:"", stats:[], states:[], errors:[]};
const pre = document.querySelector("pre"), enc=new TextEncoder(), dec=new TextDecoder();
client.onOutput((_,data)=>{const s=dec.decode(data,{stream:true});ev.output+=s;pre.textContent+=s;});
client.onLog((_,m)=>{
    let i=m.indexOf("TAILNET_STATS ");
    if(i>=0) {try{ev.stats.push(JSON.parse(m.slice(i+14)));}catch{ev.errors.push("stats parse")}}
});
client.onError(e=>ev.errors.push(String(e)));
client.onControl(data=>{if(data[0]===2)ev.exit=new DataView(data.buffer,data.byteOffset).getInt32(1,true)});
window.rejectUnregistered = async () => {
    ev.unregistered = await client.runDerpSessionProbe("wss://localhost:18443/derp",5000);
    return ev.unregistered;
};
window.start = async (controlPublic,auth) => {
    try {
        await client.ready;
        const ctl=await client.startControlSession({url:"wss://localhost:18443/ts2021",controlPublic,
            authKey:auth,hostname:"podish-android-tailnet"});
        ev.nodePublic=ctl.nodePublic;
        let deadline=performance.now()+15000;
        while(performance.now()<deadline) {
            const e=await ctl.poll(250);
            if(e.state==="Idle")continue;
            ev.states.push(e.state);
            if(e.state==="Netmap"){ev.map=await ctl.netmap();break;}
            if(["Unauthorized","AuthNeeded","ProtocolError","Disconnected"].includes(e.state))throw Error(e.state+" "+e.reason);
        }
        if(!ev.map)throw Error("netmap timeout");
        ev.relay=await client.startTailnetRelay(ctl,999);
        const start=JSON.parse(await client.invoke("StartStoredImageShell",[new URL("/fixture/image.json",location.href).href,24,80]));
        if(!start.ok)throw Error(start.error);
        client.startRunLoop();
        ev.started=true;
    }catch(e){ev.errors.push(String(e));}
};
window.echo = peer => client.writeInput(enc.encode("printf 'podish-tailnet-echo\\n' | /system/bin/timeout 20 /system/bin/toybox nc -w 15 "+peer+" 9000; echo TAILNET_ECHO_RC=$?\n"));
window.offline = peer => client.writeInput(enc.encode("printf 'offline-check\\n' | /system/bin/timeout 22 /system/bin/toybox nc -w 18 "+peer+" 9000; echo TAILNET_OFFLINE_RC=$?\n"));
window.stop = () => client.terminate();
</script>"""


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--wwwroot",type=Path,required=True)
    p.add_argument("--out",type=Path,required=True)
    p.add_argument("--android-image",type=Path,required=True)
    p.add_argument("--peer",default="100.64.0.10")
    p.add_argument("--offline",default="100.64.0.9")
    p.add_argument("--host-log",type=Path,required=True)
    p.add_argument("--chrome",default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
    a=p.parse_args()
    a.peer=str(ipaddress.IPv4Address(a.peer))
    a.offline=str(ipaddress.IPv4Address(a.offline))
    a.out.mkdir(parents=True,exist_ok=False,mode=0o700)
    fixture=fixture_module.android_image(a.android_image,a.out,shell_only=True)
    ctx=ssl.create_default_context(cafile=str(STATE/"cert.pem"))
    with urlopen("https://localhost:18443/key?v=131",context=ctx,timeout=5) as response:
        pub=json.load(response)["publicKey"]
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
    e={}
    with ThreadingHTTPServer(("127.0.0.1",0),functools.partial(Handler,directory=str(a.wwwroot))) as http, sync_playwright() as pw:
        thread=Thread(target=http.serve_forever,daemon=True);thread.start()
        browser=pw.chromium.launch(executable_path=a.chrome,args=["--ignore-certificate-errors"])
        page=browser.new_page()
        with (a.out/"console.log").open("w") as log:
            errors=[]
            def on_console(m):
                text=m.text.replace(auth,"[redacted]")
                print(m.type,text,file=log,flush=True)
                if m.type=="error":errors.append(text)
            page.on("console",on_console)
            page.on("pageerror",lambda err:errors.append(str(err).replace(auth,"[redacted]")))
            try:
                page.goto(f"http://127.0.0.1:{http.server_port}/probe?imageCache=off")
                page.wait_for_function("typeof window.start === 'function'")
                rejected=page.evaluate("window.rejectUnregistered()")
                assert rejected["result"].startswith("FAIL DERP session") and "state=Ready" not in rejected["result"],rejected
                print("UNREGISTERED DERP",rejected,flush=True)
                page.evaluate("([pub,auth])=>{void window.start(pub,auth)}",[pub,auth])
                start=time.monotonic()
                while time.monotonic()-start<50:
                    e=page.evaluate("window.evidence")
                    if e.get("errors"):raise AssertionError(e["errors"])
                    if e.get("started"):break
                    page.wait_for_timeout(200)
                assert e.get("started"),e
                assert e["states"]==["Connecting","Registered","Netmap"],e
                assert e["relay"]["ready"] and e["relay"]["notePreferred"]==1,e["relay"]
                assert any(a.peer+"/32" in peer["AllowedIPs"] and peer["Online"] is True for peer in e["map"]["Peers"]),e["map"]
                assert any(a.offline+"/32" in peer["AllowedIPs"] and peer["Online"] is False for peer in e["map"]["Peers"]),e["map"]
                # Wait for shell input readiness, then issue the actual Android toybox command.
                page.wait_for_timeout(1000)
                page.evaluate("peer=>window.echo(peer)",a.peer)
                echo_start=time.monotonic()
                while time.monotonic()-echo_start<35:
                    e=page.evaluate("window.evidence")
                    text=e["output"].replace("\r","")
                    if e["errors"]:raise AssertionError(e["errors"])
                    if "TAILNET_ECHO_RC=0" in text.splitlines() and "podish-tailnet-echo" in text.splitlines():break
                    page.wait_for_timeout(100)
                e["echoElapsedMs"]=(time.monotonic()-echo_start)*1000
                assert "TAILNET_ECHO_RC=0" in text.splitlines() and "podish-tailnet-echo" in text.splitlines(),e
                print("GUEST ECHO",repr(text[-1000:]),"elapsedMs",e["echoElapsedMs"],flush=True)
                echo_elapsed=e["echoElapsedMs"]
                page.evaluate("peer=>window.offline(peer)",a.offline)
                offline_start=time.monotonic()
                while time.monotonic()-offline_start<35:
                    e=page.evaluate("window.evidence")
                    text=e["output"].replace("\r","")
                    if e["errors"]:raise AssertionError(e["errors"])
                    rc=next((line for line in text.splitlines() if line.startswith("TAILNET_OFFLINE_RC=")),None)
                    if rc and rc!="TAILNET_OFFLINE_RC=0" and any(s["peerNotHere"]>0 or s["expired"]>0 for s in e["stats"]):break
                    page.wait_for_timeout(100)
                e["echoElapsedMs"]=echo_elapsed
                e["offlineElapsedMs"]=(time.monotonic()-offline_start)*1000
                assert rc and rc!="TAILNET_OFFLINE_RC=0",e
                assert any(s["peerNotHere"]>0 or s["expired"]>0 for s in e["stats"]),e
                assert any(s["handshakeTx"]>0 and s["handshakeRx"]>0 and s["ipTx"]>0 and s["ipRx"]>0 for s in e["stats"]),e
                with a.host_log.open("rb") as h:
                    h.seek(initial_host_offset)
                    host=h.read().decode(errors="replace")
                echo_lines=[line for line in host.splitlines() if "ECHO_RX" in line or "ECHO_TX" in line]
                assert any("ECHO_RX" in line and "podish-tailnet-echo" in line for line in echo_lines),echo_lines
                e["hostEcho"]=echo_lines
                e["passed"]=not errors
                print("HOST ECHO","\n".join(echo_lines),flush=True)
                print("GUEST OFFLINE",rc,"elapsedMs",e["offlineElapsedMs"],flush=True)
                print("LAST STATS",json.dumps(e["stats"][-1]),flush=True)
                assert e["passed"],errors
                print("PASS real Android shell TCP echo over WG/DERP to official Tailscale tsnet; offline peer distinguished")
            finally:
                e["consoleErrors"]=errors
                (a.out/"result.json").write_text(json.dumps(e,indent=2).replace(auth,"[redacted]")+"\n")
                (a.out/"guest.txt").write_text(e.get("output","").replace(auth,"[redacted]"))
                page.screenshot(path=a.out/"guest.png",timeout=10000)
                page.evaluate("window.stop?.()")
                browser.close();http.shutdown();thread.join()


if __name__=="__main__":main()
