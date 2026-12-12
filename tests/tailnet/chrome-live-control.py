#!/usr/bin/env python3
"""Interactive authorization and strict live-control withdrawal in isolated Headscale.

Uses a pinned local binary, disposable local database, loopback-only endpoints,
and a certificate pin scoped to this new Chrome process. No public Tailscale
account, production tailnet, external guest network or shared fixture state.
Never return/log a registration URL, fixture key, private identity or peer map.
"""
import argparse
import base64
import contextlib
import functools
import hashlib
from http.server import ThreadingHTTPServer
import ipaddress
import json
from pathlib import Path
import ssl
import subprocess
import sys
import tempfile
from threading import Thread
import time
from urllib.parse import urlsplit
from urllib.request import urlopen

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler
from static_files import StaticRoutes

HASH = "7348ad39eabc943dad14b78d268bd43c2189aae34756ee60e5f09ce36b54c4d3"
PAGE = """<!doctype html><meta charset=utf-8>
<script type=module>
import {createPodishWorkerClient} from '/src/worker-client.js';
const client = createPodishWorkerClient();
let current;
const evidence={output:"", stats:[], logs:[], exited:false, disconnects:0};
const dec=new TextDecoder();
client.onOutput((_,data)=>{evidence.output+=dec.decode(data,{stream:true});});
client.onLog((_,m)=>{
  const at=m.indexOf("TAILNET_STATS ");
  if(at>=0) { try{evidence.stats.push(JSON.parse(m.slice(at+14)));}catch{} }
  else if(evidence.startingGuest && evidence.logs.length<30 && evidence.output.length<2000)evidence.logs.push(m.slice(0,500));
});
client.onControl(data=>{if(data[0]===2){evidence.exited=true;evidence.exitCode=new DataView(data.buffer,data.byteOffset).getInt32(1,true);}});
client.onTailnetDisconnect(()=>evidence.disconnects++);
await client.ready;
self.probeReady = true;
self.startControl = async cfg => { current = await client.startControlSession(cfg); };
self.untilEvent = async (targets, timeout=15000) => {
  const events = [], limit = performance.now()+timeout;
  while (performance.now()<limit) {
    const event = await current.poll(250);
    if (event.state === 'Idle') continue;
    events.push(event.state);
    if (targets.includes(event.state) || ['Unauthorized','Disconnected','ProtocolError'].includes(event.state)) return events;
  }
  return [...events,'Timeout'];
};
self.authUrl = () => current.authUrl();
self.followup = () => current.continueAuthorization();
self.stopControl = async () => { await current.stop(); };
self.keepFixturePeerOnline=()=>{
  const pump=async()=>{try{await current.poll(50);}catch{return;}setTimeout(pump,50);};
  void pump();
};
self.startLive = async () => {
  const stats = await client.startLiveTailnetRelay(current,999,null);
  return {ready:stats.ready,livePolicy:stats.livePolicy};
};
self.waitWithdrawal = async () => {
  const limit = performance.now()+15000;
  while (performance.now()<limit) {
    const stats=JSON.parse(await client.invoke('PollTailnetRelay',[250]));
    if (stats.error) return {ready:stats.ready,livePolicy:stats.livePolicy,peers:stats.peers,liveFlows:stats.liveFlows};
  }
  return {timeout:true};
};
self.startGuest=async()=>{
  evidence.startingGuest=true;
  const res=JSON.parse(await client.invoke('StartStoredImageShell',[new URL('/guest/image.json',location.href).href,24,80]));
  if(!res.ok)throw Error("Local synthetic guest start failed");
  client.startRunLoop();
};
self.waitGuestReady=async()=>{
  const limit=performance.now()+20000;
  while(performance.now()<limit){
    if(evidence.exited)break;
    if(evidence.output.includes("LIVE_GUEST_READY")&&evidence.output.includes("LIVE_GUEST_TICK"))
      return {ready:true,exited:false};
    await new Promise(r=>setTimeout(r,20));
  }
  return {ready:evidence.output.includes("LIVE_GUEST_READY"),handshakeAttempted:evidence.stats.some(s=>s.handshakeTx>0),
    exited:evidence.exited,exitCode:evidence.exitCode,
    lastGuestOutput:evidence.output.slice(-500),
    lastStats:evidence.stats.map(s=>({error:s.error,ready:s.ready,policyRejected:s.policyRejected,handshakeTx:s.handshakeTx})).slice(-3),
    guestLogs:evidence.logs.filter(m=>!m.includes("AuthURL")&&!m.includes("tskey-"))};
};
self.disconnectControl=()=>current.disconnect();
self.waitGuestRevoked=async(expected)=>{
  const limit = performance.now()+15000;
  while(performance.now()<limit && evidence.disconnects<expected && !evidence.exited)
    await new Promise(r=>setTimeout(r,100));
  const revoked=evidence.stats.findLast(s=>s.error&&s.livePolicy&&!s.ready);
  const ticks=(evidence.output.match(/LIVE_GUEST_TICK/g)||[]).length;
  await new Promise(r=>setTimeout(r,700));
  return {exited:evidence.exited, disconnects:evidence.disconnects,
    queuesEmpty:!!revoked&&revoked.peers===0&&revoked.queued===0&&revoked.liveFlows===0,
    guestKeptTicking:(evidence.output.match(/LIVE_GUEST_TICK/g)||[]).length>ticks,
    offlineReflectorBlocked:client.readTunnelPacket()===null};
};
self.guestContinuity=()=>({exited:evidence.exited,
  guestStarts:(evidence.output.match(/LIVE_GUEST_READY/g)||[]).length});
self.stopLive=()=>client.stopTailnetRelay();
self.terminate=()=>client.terminate();
</script>"""


class Handler(CoopCoepHandler):
    def __init__(self, *args, guest_root, **kwargs):
        self.routes = StaticRoutes([
            ("/src/", ROOT / "Podish.Browser/frontend/src"),
            ("/public/", kwargs["directory"]),
            ("/guest/", guest_root),
        ])
        super().__init__(*args, **kwargs)

    def translate_path(self, path):
        return self.routes.translate(self, path)

    def do_GET(self):
        if urlsplit(self.path).path == "/probe":
            payload = PAGE.encode()
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
        else:
            try:
                super().do_GET()
            except (BrokenPipeError, ConnectionResetError):
                pass

    def log_message(self, *args):
        pass


@contextlib.contextmanager
def fixture(binary, port, grpc_port, stun_port):
    if hashlib.file_digest(binary.open("rb"), "sha256").hexdigest() != HASH:
        raise RuntimeError("Headscale binary hash mismatch")
    home = Path.home() / ".podish"
    home.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="live-", dir=home) as temporary:
        root = Path(temporary)
        cert = root / "cert.pem"
        key = root / "tls.key"
        subprocess.run(["openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt",
                        "ec_paramgen_curve:P-256", "-nodes", "-days", "1", "-subj", "/CN=localhost",
                        "-addext", "subjectAltName=DNS:localhost,IP:127.0.0.1",
                        "-addext", "extendedKeyUsage=serverAuth", "-keyout", str(key),
                        "-out", str(cert)], check=True, capture_output=True)
        pub = subprocess.check_output(["openssl","x509","-in",str(cert),"-pubkey","-noout"])
        spki = subprocess.check_output(["openssl","pkey","-pubin","-outform","der"], input=pub)
        pin = base64.b64encode(hashlib.sha256(spki).digest()).decode()
        config = root / "config.yaml"
        config.write_text(f"""server_url: https://localhost:{port}
listen_addr: 127.0.0.1:{port}
metrics_listen_addr: ""
grpc_listen_addr: 127.0.0.1:{grpc_port}
grpc_allow_insecure: false
noise:
  private_key_path: {root}/noise.key
prefixes:
  v4: 100.64.0.0/10
  v6: fd7a:115c:a1e0::/48
  allocation: sequential
derp:
  server:
    enabled: true
    region_id: 999
    region_code: podish-live-local
    region_name: Podish live local fixture
    verify_clients: true
    stun_listen_addr: "127.0.0.1:{stun_port}"
    private_key_path: {root}/derp.key
    automatically_add_embedded_derp_region: true
    ipv4: 127.0.0.1
  urls: []
  paths: []
  auto_update_enabled: false
disable_check_updates: true
database:
  type: sqlite
  sqlite:
    path: {root}/headscale.sqlite
    write_ahead_log: true
tls_cert_path: {cert}
tls_key_path: {key}
log:
  level: info
  format: text
policy:
  mode: file
  path: ""
dns:
  magic_dns: false
  override_local_dns: false
unix_socket: {root}/headscale.sock
unix_socket_permission: "0600"
logtail:
  enabled: false
""")
        command = [str(binary), "--config", str(config)]
        def cli(*args):
            # A local enrollment ID or local fixture auth key may be in
            # arguments/output. Never propagate CalledProcessError or stdout.
            result = subprocess.run([*command, *args], capture_output=True, text=True, timeout=15)
            if result.returncode:
                raise RuntimeError(f"Local fixture {args[0]} command failed")
            return result.stdout

        with (root/"headscale.log").open("w") as log:
            process = subprocess.Popen([*command,"serve"], stdout=log, stderr=log)
            try:
                ctx = ssl.create_default_context(cafile=str(cert))
                endpoint = f"https://localhost:{port}"
                for _ in range(50):
                    if process.poll() is not None:
                        raise RuntimeError("Isolated Headscale exited")
                    try:
                        with urlopen(endpoint+"/health", context=ctx, timeout=1) as response:
                            if response.status == 200: break
                    except OSError:
                        time.sleep(0.2)
                else:
                    raise RuntimeError("Isolated Headscale did not become ready")
                user = json.loads(cli("users","create","podish-live-fixture","-o","json"))
                auth = cli("preauthkeys","create","--user",str(user["id"]),"--reusable","--expiration","1h").strip()
                with urlopen(endpoint+"/key?v=131", context=ctx, timeout=5) as response:
                    public = json.load(response)["publicKey"]
                yield cli, public, auth, pin
            finally:
                process.terminate()
                try: process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def make_guest_image(root, peer_ip):
    # Use the authorized, local fixture's peer address; reject any other range.
    addr = ipaddress.IPv4Address(peer_ip)
    if addr not in ipaddress.IPv4Network("100.64.0.0/10"):
        raise RuntimeError("Not a local fixture peer IPv4")
    exe = root / "guest"
    subprocess.run(["zig","cc","-target","aarch64-linux-musl","-static","-O2",
                    '-DFIXTURE_PEER="'+str(addr)+'"',str(ROOT/"tests/browser/netstack-live-revocation.c"),
                    "-o",str(exe)],check=True,capture_output=True)
    entries = [dict(Path=p,Type=0x4000,Mode=0o755)
               for p in ("/","/bin","/dev","/proc","/sys","/tmp")]
    entries.append(dict(Path="/bin/sh",Type=0x8000,Mode=0o755,Size=exe.stat().st_size,
                        InlineData=base64.b64encode(exe.read_bytes()).decode()))
    (root/"index.json").write_text(json.dumps(entries))
    (root/"blob.bin").write_bytes(b"\0")
    (root/"image.json").write_text(json.dumps(dict(ImageReference="live-fixture",Registry="",Repository="",Tag="",
        ManifestDigest="",StoreDirectory="",Layers=[dict(Digest="probe",MediaType="",Size=1,
            BlobPath="blob.bin",IndexPath="index.json")])))


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("wwwroot", type=Path)
    p.add_argument("--headscale", required=True, type=Path)
    p.add_argument("--port", type=int, default=19443)
    p.add_argument("--grpc-port", type=int, default=19444)
    p.add_argument("--stun-port", type=int, default=14478)
    p.add_argument("--chromium", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
    p.add_argument("--guest", action="store_true", help="reconnect a running AArch64 guest, then withdraw its fixture peer")
    a = p.parse_args()
    result = {}
    with fixture(a.headscale.resolve(),a.port,a.grpc_port,a.stun_port) as (cli,public,auth,pin), \
        tempfile.TemporaryDirectory(prefix="live-guest-") as guest_tmp, \
        ThreadingHTTPServer(("127.0.0.1",0), functools.partial(Handler,directory=str(a.wwwroot.resolve()),guest_root=Path(guest_tmp))) as server, \
        sync_playwright() as pw:
        thread = Thread(target=server.serve_forever,daemon=True)
        thread.start()
        browser = pw.chromium.launch(executable_path=a.chromium,
            args=["--ignore-certificate-errors-spki-list="+pin])
        try:
            def page():
                new = browser.new_page()
                new.set_default_timeout(45000)
                new.on("response", lambda response: print(
                    f"Browser fixture HTTP {response.status} {urlsplit(response.url).path}",
                    flush=True) if response.status >= 400 and urlsplit(response.url).hostname == "127.0.0.1" else None)
                new.goto(f"http://127.0.0.1:{server.server_port}/probe?imageCache=off")
                new.wait_for_function("self.probeReady === true",timeout=120000)
                assert new.evaluate("crossOriginIsolated")
                return new

            endpoint = f"wss://localhost:{a.port}/ts2021"
            first = page()
            first.evaluate("cfg=>self.startControl(cfg)", {"url":endpoint,"controlPublic":public,
                "hostname":"live-fixture-peer","authKey":auth})
            result["peer"] = first.evaluate("self.untilEvent(['Netmap'])")
            print("Peer registration:", result["peer"], flush=True)
            assert result["peer"][-1] == "Netmap"
            if a.guest:
                # Do not create a delayed offline-peer delta while arming the
                # guest; keep the isolated peer's control stream online.
                first.evaluate("self.keepFixturePeerOnline()")
            else:
                first.evaluate("self.stopControl()")
                first.evaluate("self.terminate()")
                first.close()
            local = json.loads(cli("nodes","list","-o","json"))
            assert len(local) == 1
            peer_id = str(local[0]["id"])
            if a.guest:
                peer_ip = next(x for x in local[0]["ip_addresses"] if ":" not in x)
                make_guest_image(Path(guest_tmp),peer_ip)
            page2 = page()
            def authorize(hostname):
                page2.evaluate("cfg=>self.startControl(cfg)", {"url":endpoint,"controlPublic":public,
                    "hostname":hostname})
                initial = page2.evaluate("self.untilEvent(['AuthNeeded'])")
                assert initial[-1] == "AuthNeeded", initial
                link = urlsplit(page2.evaluate("self.authUrl()"))
                assert link.scheme == "https" and link.hostname == "localhost" and link.port == a.port
                registration = link.path.rstrip("/").split("/")[-1]
                if not registration:
                    raise RuntimeError("Local fixture authorization id missing")
                page2.evaluate("self.followup()")
                # Only authorize the disposable localhost fixture account.
                cli("auth","register","--auth-id",registration,"--user","podish-live-fixture")
                followup = page2.evaluate("self.untilEvent(['Netmap'])")
                assert followup[-1] == "Netmap", followup
                return initial, followup

            result["interactiveInitial"], result["interactiveFollowup"] = authorize("live-interactive")
            result["live"] = page2.evaluate("self.startLive()")
            assert result["live"] == {"ready":True,"livePolicy":True}
            if a.guest:
                page2.evaluate("self.startGuest()")
                result["guestBeforeWithdrawal"] = page2.evaluate("self.waitGuestReady()")
                print("Guest state:", result["guestBeforeWithdrawal"], flush=True)
                assert result["guestBeforeWithdrawal"] == {"ready":True,"exited":False}
            if a.guest:
                page2.evaluate("self.disconnectControl()")
                result["guestAfterDisconnect"] = page2.evaluate("self.waitGuestRevoked(1)")
                g = result["guestAfterDisconnect"]
                assert not g["exited"] and g["disconnects"] == 1 and g["queuesEmpty"] and g["guestKeptTicking"] and g["offlineReflectorBlocked"], g
                result["reloginInitial"], result["reloginFollowup"] = authorize("live-reconnected")
                result["reconnected"] = page2.evaluate("self.startLive()")
                assert result["reconnected"] == {"ready":True,"livePolicy":True}
                result["sameGuest"] = page2.evaluate("self.guestContinuity()")
                assert result["sameGuest"] == {"exited":False,"guestStarts":1}
            cli("nodes","delete","--identifier",peer_id,"--force")
            if a.guest:
                result["guestAfterWithdrawal"] = page2.evaluate("self.waitGuestRevoked(2)")
                g = result["guestAfterWithdrawal"]
                assert not g["exited"] and g["disconnects"] == 2 and g["queuesEmpty"] and g["guestKeptTicking"] and g["offlineReflectorBlocked"], g
            else:
                result["withdrawn"] = page2.evaluate("self.waitWithdrawal()")
                assert result["withdrawn"] == {"ready":False,"livePolicy":True,"peers":0,"liveFlows":0}
            page2.evaluate("self.stopLive()")
            page2.evaluate("self.terminate()")
            result["status"] = "PASS"
        finally:
            browser.close()
            server.shutdown()
            thread.join()
            print(json.dumps(result, indent=2))


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        # Playwright/CLI exception details can carry transient registration URLs.
        sys.stderr.write(f"Live control fixture failed ({type(exc).__name__})\n")
        sys.exit(1)
