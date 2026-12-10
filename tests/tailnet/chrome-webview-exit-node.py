#!/usr/bin/env python3
"""Full Android framework in Chrome: is WebView usable, and does it traverse the exit?

The existing exit qualification (`chrome-exit-node.py`) deliberately boots only
the Android userspace shell. This harness boots the complete framework instead,
adds the WebView provider and a WebView client app as an appended diagnostic
layer, and runs every probe from an Android init service so the checks execute
inside the real framework (not a synthetic guest).

The probe reports over /dev/kmsg, which the Browser guest forwards as worker
log lines, so the evidence channel is the real Android kernel log. Screenshots
come from the rendered canvas, never from `am start` exit status.

Nothing here modifies the original image bytes: `append-framework-overlay.py`
adds a new layer to a copy of the prepared store.

The `--display-only` mode reuses the same fixture, page and screenshot path
without any tailnet session: it only boots the software display, so a run can
attribute a missing frame to the image instead of the network path.
"""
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
sys.path.insert(0, str(Path(__file__).resolve().parent))
from serve_browserwasm import CoopCoepHandler  # noqa: E402
from fixture_state import STATE  # noqa: E402

APK_DIR = ROOT / "artifacts/fixtures/webview-apks"
SITE1 = "https://example.com/"
SITE2 = "https://www.cloudflare.com/"

# Runs as an Android init service. Every line goes to /dev/kmsg with a WVB|
# prefix; the harness treats those lines as the guest transcript.
PROBE_SH = r"""#!/system/bin/sh
# Android init sends a service's stdout to /dev/null. Guest /dev/kmsg writes are
# surfaced by the Browser worker as "[guest kmsg]" log lines, so that is the
# evidence channel; the harness strips the wrapper.
k() {
    echo "WVB|$*" > /dev/kmsg
    printf 'WVB|%s\n' "$*" >> /dev/console 2>/dev/null
}
waitprop() {
    n=0
    while [ "$n" -lt "$2" ]; do
        [ "$(getprop "$1")" = "$3" ] && return 0
        n=$((n+1)); sleep 2
    done
    return 1
}
k "PROBE_START model=$(getprop ro.product.model) multiplier=$(getprop ro.hw_timeout_multiplier)"
i=0
while [ "$i" -lt 12 ]; do
    k "HB $i netd=$(getprop init.svc.netd) zygote=$(getprop init.svc.zygote) boot=$(getprop sys.boot_completed)"
    i=$((i+1)); sleep 5
done
# Distinctive destination: only the probe uses this port on this host.
/system/bin/timeout 6 /system/bin/toybox nc -w 3 1.1.1.1 47123 >/dev/null 2>&1
k "SIGNAL_PORT_RC=$?"
if waitprop sys.boot_completed 600 1; then k "BOOT_COMPLETED=1"; else k "BOOT_TIMEOUT boot=$(getprop sys.boot_completed)"; fi

k "PKG_WEBVIEW_BEGIN"
pm list packages -f 2>&1 | grep -i webview | while IFS= read -r l; do k "PKG|$l"; done
k "PKG_WEBVIEW_END"
k "WEBVIEWUPDATE_BEGIN"
dumpsys webviewupdate 2>&1 | head -48 | while IFS= read -r l; do k "WVU|$l"; done
k "WEBVIEWUPDATE_END"
k "PROP_BEGIN"
getprop 2>&1 | grep -i webview | while IFS= read -r l; do k "PROP|$l"; done
k "PROP_END"
k "TREE webview_dir=$(ls /system/product/app/webview 2>&1 | tr '\n' ' ')"
k "TREE cacerts=$(ls /system/etc/security/cacerts 2>/dev/null | wc -l) browser_dir=$(ls /system/product/app/Browser2 2>&1 | tr '\n' ' ')"

k "CONNECTIVITY_BEGIN"
n=0
while [ "$n" -lt 150 ]; do
    timeout 20 dumpsys connectivity > /data/local/tmp/wv-conn.txt 2>&1
    grep -q 'Ethernet CONNECTED' /data/local/tmp/wv-conn.txt && break
    n=$((n+1)); sleep 4
done
grep -E 'Active default network:|Ethernet CONNECTED|LinkAddresses|DnsAddresses' /data/local/tmp/wv-conn.txt 2>/dev/null | head -12 |
    while IFS= read -r l; do k "CONN|$l"; done
k "CONNECTIVITY_END iterations=$n"

# Guest-side control for the exit path, independent of WebView.
k "NC_BEGIN"
printf '%s\r\n' 'GET / HTTP/1.1' 'Host: 1.1.1.1' 'Connection: close' '' > /data/local/tmp/wv-nc.txt
/system/bin/timeout 15 /system/bin/toybox nc -w 10 1.1.1.1 80 < /data/local/tmp/wv-nc.txt > /data/local/tmp/wv-nc-out.txt 2>&1
k "NC_RC=$?"
head -6 /data/local/tmp/wv-nc-out.txt | while IFS= read -r l; do k "NC|$l"; done

# How the framework exposes (or fails to expose) the WebView update service,
# plus any boot-time WebView log, before the per-site log buffer is cleared.
k "SERVICE_BEGIN"
service list 2>&1 | grep -iE 'webview|package|activity' | head -8 |
    while IFS= read -r l; do k "SVC|$l"; done
k "SERVICE_END"
k "BOOTLOG_BEGIN"
logcat -d -b all -v brief 2>/dev/null | grep -iE 'WebViewUpdateService|WebViewFactory|webview' | head -25 |
    while IFS= read -r l; do k "BOOTLOG|$l"; done
k "BOOTLOG_END"

# Site 1: explicit VIEW intent for the real public site.
logcat -c 2>/dev/null
k "AM1_BEGIN"
am start -W -a android.intent.action.VIEW -d 'SITE1' 2>&1 | while IFS= read -r l; do k "AM1|$l"; done
k "AM1_END"
sleep 60
k "FOCUS1 window=$(dumpsys window 2>/dev/null | grep -m2 -E 'mCurrentFocus|mFocusedApp' | tr '\n' ' ')"
logcat -d -v brief 2>/dev/null | grep -iE 'net::ERR_|WebViewFactory|cr_LibraryLoader|webview|chromium|setresgid|setresuid|SIGABRT|FATAL' | tail -60 |
    while IFS= read -r l; do k "LOG1|$l"; done
k "ERR1_COUNT=$(logcat -d 2>/dev/null | grep -c 'net::ERR_')"
k "STAGE1_DONE"

# Same shell-level exit check again: this is the mid-run negative control.
k "NC2_BEGIN"
printf '%s\r\n' 'GET / HTTP/1.1' 'Host: 1.1.1.1' 'Connection: close' '' > /data/local/tmp/wv-nc2.txt
/system/bin/timeout 15 /system/bin/toybox nc -w 10 1.1.1.1 80 < /data/local/tmp/wv-nc2.txt > /data/local/tmp/wv-nc2-out.txt 2>&1
k "NC2_RC=$?"
head -6 /data/local/tmp/wv-nc2-out.txt | while IFS= read -r l; do k "NC2|$l"; done

# Site 2: a second real public site, same path, different origin.
logcat -c 2>/dev/null
k "AM2_BEGIN"
am start -W -a android.intent.action.VIEW -d 'SITE2' 2>&1 | while IFS= read -r l; do k "AM2|$l"; done
k "AM2_END"
sleep 35
k "FOCUS2 window=$(dumpsys window 2>/dev/null | grep -m2 -E 'mCurrentFocus|mFocusedApp' | tr '\n' ' ')"
logcat -d -v brief 2>/dev/null | grep -iE 'net::ERR_|SIGABRT|FATAL|setresgid' | tail -40 |
    while IFS= read -r l; do k "LOG2|$l"; done
k "ERR2_COUNT=$(logcat -d 2>/dev/null | grep -c 'net::ERR_')"
k "PROBE_DONE"
"""
PROBE_SH = PROBE_SH.replace("'SITE1'", f"'{SITE1}'").replace("'SITE2'", f"'{SITE2}'")

PROBE_RC = """service podish_wv_probe /system/bin/sh /system/bin/podish-wv-probe.sh
    user root
    group root system inet sdcard_rw net_raw
    disabled
    oneshot

# netd is up early enough to run the probe while the framework keeps booting;
# the script itself waits for sys.boot_completed.
on property:init.svc.netd=running
    start podish_wv_probe
"""

# Display-only probe: no WebView, no network traffic, no `am start`. It exists to
# prove when the guest reaches the framework and whether the compositor is alive,
# so a frame count of zero cannot be confused with an installation side effect.
DISPLAY_PROBE_SH = r"""#!/system/bin/sh
# /dev/kmsg writes are forwarded by the Browser worker as "[guest kmsg]" lines.
k() {
    echo "WVB|$*" > /dev/kmsg
    printf 'WVB|%s\n' "$*" >> /dev/console 2>/dev/null
}
k "DISPLAY_PROBE_START model=$(getprop ro.product.model) multiplier=$(getprop ro.hw_timeout_multiplier)"
k "FACTORY $(getprop ro.build.version.release) $(getprop ro.product.cpu.abi)"
i=0
while [ "$i" -lt 12 ]; do
    k "HB $i netd=$(getprop init.svc.netd) zygote=$(getprop init.svc.zygote) sf=$(getprop init.svc.surfaceflinger) boot=$(getprop sys.boot_completed)"
    i=$((i+1)); sleep 5
done
n=0
booted=0
while [ "$n" -lt 300 ]; do
    if [ "$(getprop sys.boot_completed)" = "1" ]; then booted=1; break; fi
    n=$((n+1)); sleep 2
done
if [ "$booted" = "1" ]; then k "BOOT_COMPLETED=1"; else k "BOOT_TIMEOUT boot=$(getprop sys.boot_completed)"; fi
k "SF_CHECK $(service check SurfaceFlinger 2>&1 | tr '\n' ' ')"
k "SF_SVC $(getprop init.svc.surfaceflinger) bootanim=$(getprop init.svc.bootanim)"
ut=$(getprop sys.uptime_seconds)
k "UPTIME seconds defined=$( [ -n "$ut" ] && echo 1 || echo 0 )"
sleep 20
k "FOCUS $(dumpsys window 2>/dev/null | grep -m2 -E 'mCurrentFocus|mFocusedApp' | tr '\n' ' ')"
# The host presents a frame only when a guest Wayland client commits a shm
# buffer to /run/wayland-0, so the socket, its peers and the compositor HAL are
# the decisive evidence for a frame count of zero.
# gpu_config.sh only sets ro.hardware.hwcomposer=podish when
# /vendor/lib64/hw/hwcomposer.podish.so exists, so that file decides the
# display backend; report the file and the resulting properties together.
k "HWC_PROP hwcomposer=$(getprop ro.hardware.hwcomposer) gralloc=$(getprop ro.hardware.gralloc) egl=$(getprop ro.hardware.egl) podish_wayland=$(getprop ro.boot.podish_wayland) gpu_mode=$(getprop ro.boot.redroid_gpu_mode)"
k "HWC_FILES $(ls /vendor/lib64/hw/hwcomposer* /vendor/lib64/hw/gralloc.podish* 2>&1 | tr '\n' ' ')"
k "WAYLAND_ENV display=$(getprop ro.wayland.display) xdg=$(getprop ro.xdg.runtime) hwcomposer=$(getprop init.svc.vendor.hwcomposer-2-4)"
k "WAYLAND_SOCKET $(ls -l /run/wayland-0 2>&1 | tr '\n' ' ')"
sf=$(pidof surfaceflinger)
k "SF_PID=$sf"
[ -n "$sf" ] && tr '\0' '\n' < /proc/$sf/environ 2>/dev/null | grep -i wayland | while IFS= read -r l; do k "SFENV|$l"; done
[ -n "$sf" ] && ls -l /proc/$sf/fd 2>/dev/null | grep -iE 'wayland|socket' | head -8 | while IFS= read -r l; do k "SFFD|$l"; done
k "WAYLAND_UNIX $(grep -c wayland /proc/net/unix 2>/dev/null)"
grep -i wayland /proc/net/unix 2>/dev/null | head -6 | while IFS= read -r l; do k "WUNIX|$l"; done
ps -A -o PID,NAME 2>/dev/null | grep -iE 'compos|surface|wayland|allocator' | while IFS= read -r l; do k "PS|$l"; done
# The guest HWC is the only Wayland client, and its tag is the one channel that
# states whether it connected at all; the generic grep is drowned by VSYNC spam.
k "HWC_TAG_LINES=$(logcat -d -s PodishWaylandHwc:V '*:S' 2>/dev/null | wc -l)"
# WebView provider status on the image under test (step 2 of the qualification).
k "PKG_WEBVIEW_BEGIN"
pm list packages -f 2>&1 | grep -i webview | while IFS= read -r l; do k "PKG|$l"; done
k "PKG_WEBVIEW_END"
dumpsys webviewupdate 2>&1 | head -20 | while IFS= read -r l; do k "WVU|$l"; done
service list 2>&1 | grep -i webview | while IFS= read -r l; do k "SVC|$l"; done
k "FEATURE_COUNT $(pm list features 2>/dev/null | grep -c -i webview)"
pm list features 2>/dev/null | grep -i webview | while IFS= read -r l; do k "FEATURE|$l"; done
k "WV_TREE app=$(ls /system/app/webview /system/product/app/webview 2>&1 | tr '\n' ' ')"
k "WV_LIBS $(ls /system/lib64/libwebviewchromium* /system/product/lib64/libwebviewchromium* 2>&1 | tr '\n' ' ')"
k "WV_PERM $(cat /system/etc/permissions/android.software.webview.xml 2>/dev/null | tr '\n' ' ')"
getprop 2>&1 | grep -i webview | while IFS= read -r l; do k "WVPROP|$l"; done
logcat -d -s PodishWaylandHwc:V '*:S' 2>/dev/null | tail -12 | while IFS= read -r l; do k "HWC|$l"; done
logcat -d -v brief 2>/dev/null | grep -iE 'wayland|surfaceflinger|composer|gralloc' | grep -v VSYNC | tail -15 | while IFS= read -r l; do k "DLOG|$l"; done
k "DISPLAY_PROBE_DONE"
"""

PAGE = r"""<!doctype html><meta charset=utf-8><link rel=icon href=data:,><canvas width=960 height=540 style="border:1px solid #333"></canvas><pre style="font:10px monospace"></pre>
<script type=module>
import {createPodishWorkerClient} from '/src/worker-client.js';
const client=createPodishWorkerClient(), dec=new TextDecoder();
const ev=window.evidence={output:"",kmsg:[],allLogs:[],stats:[],events:[],errors:[],frames:0};
const pre=document.querySelector("pre");
let buf="";
// /dev/kmsg writes from the guest arrive on the console output stream, so the
// probe transcript is split out of that stream line by line.
client.onOutput((_,data)=>{
    const s=dec.decode(data,{stream:true}); ev.output+=s; buf+=s;
    let i;
    while((i=buf.indexOf("\n"))>=0){
        const line=buf.slice(0,i); buf=buf.slice(i+1);
        if(line.includes("WVB|")){ev.kmsg.push(line); pre.textContent+=line+"\n";}
    }
});
client.onLog((_,m)=>{
    if(ev.allLogs.length<200000) ev.allLogs.push(m);
    if(m.includes("WVB|")){ev.kmsg.push(m); pre.textContent+=m+"\n";}
    let i=m.indexOf("TAILNET_STATS ");
    if(i>=0){try{ev.stats.push(JSON.parse(m.slice(i+14)));}catch{ev.errors.push("stats parse");}}
});
client.onError(e=>ev.errors.push(String(e)));
client.onFrame(()=>{ev.frames++;});
client.attachDesktop(document.querySelector("canvas"));
window.start=async(publicKey,auth,stableId,enable)=>{
    try{
        await client.ready;
        const ctl=await client.startControlSession({url:"wss://localhost:18443/ts2021",controlPublic:publicKey,
            authKey:auth,hostname:enable?"podish-wv-exit":"podish-wv-no-exit"});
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
        ev.relay=await client.startTailnetRelay(ctl,999,enable?peer.Key:null);
        const start=JSON.parse(await client.invoke("StartAndroidDesktop",
            [new URL("/fixture/image.json",location.href).href,24,80]));
        if(!start.ok)throw Error(start.error);
        client.startRunLoop();ev.started=true;
    }catch(e){ev.errors.push(String(e));}
};
window.stop=()=>client.terminate();
// Display-only: no control session, no relay, no exit selection. This is the
// same StartAndroidDesktop entry point the device UI uses.
window.startDesktop=async()=>{
    try{
        await client.ready;
        const start=JSON.parse(await client.invoke("StartAndroidDesktop",
            [new URL("/fixture/image.json",location.href).href,24,80]));
        if(!start.ok)throw Error(start.error);
        client.startRunLoop();ev.started=true;
    }catch(e){ev.errors.push(String(e));}
};
// Distinct-colour count on a sparse grid: a uniform fill proves the canvas was
// cleared, not painted, without trusting an `am start` exit status.
window.canvasStats=()=>{
    const c=document.querySelector("canvas"),ctx=c.getContext("2d");
    if(!c.width||!c.height)return null;
    const d=ctx.getImageData(0,0,c.width,c.height).data,seen=new Set();
    let r=0,g=0,b=0,n=0;
    for(let i=0;i<d.length;i+=4*97){seen.add((d[i]<<16)|(d[i+1]<<8)|d[i+2]);r+=d[i];g+=d[i+1];b+=d[i+2];n++;}
    return {width:c.width,height:c.height,uniqueColors:seen.size,samples:n,
        mean:[Math.round(r/n),Math.round(g/n),Math.round(b/n)]};
};
</script>"""


def base_build_prop(base):
    """Read /system/build.prop out of the prepared store's first layer blob."""
    meta = json.loads(base.read_text())
    layer = meta["Layers"][0]
    index = json.loads((base.parent / layer["IndexPath"]).read_text())
    entry = next(e for e in index if e["Path"] == "/system/build.prop")
    with (base.parent / layer["BlobPath"]).open("rb") as f:
        f.seek(entry["DataOffset"])
        return f.read(entry["Size"])


def make_fixture(base, out, include_webview, hw_timeout_multiplier=0, display_only=False):
    """Append one diagnostic layer: the probe service, plus WebView APKs if asked."""
    archive = out / "diagnostic.tar"
    with tarfile.open(archive, "w", format=tarfile.USTAR_FORMAT) as tar:
        def add(name, data, mode):
            info = tarfile.TarInfo(name)
            info.mode, info.size = mode, len(data)
            info.uid = info.gid = 0
            tar.addfile(info, io.BytesIO(data))
        add("system/bin/podish-wv-probe.sh", (DISPLAY_PROBE_SH if display_only else PROBE_SH).encode(), 0o755)
        add("system/etc/init/podish-wv-probe.rc", PROBE_RC.encode(), 0o644)
        if hw_timeout_multiplier:
            # The Browser device profile scales Android's watchdog timeouts for
            # the direct export path; this diagnostic boot uses the unscaled
            # entry point, so add the property to an overlay copy of the file
            # (the original blob is never rewritten).
            prop = base_build_prop(base)
            if b"ro.hw_timeout_multiplier" not in prop:
                prop = prop.rstrip(b"\n") + b"\nro.hw_timeout_multiplier=%d\n" % hw_timeout_multiplier
            add("system/build.prop", prop, 0o644)
        if include_webview:
            # The Browser profile trims the WebView tree at export time, so the
            # provider and a WebView client app come from the Native profile of
            # the same AOSP build. Neither is rebuilt or re-signed here.
            for src, dest in ((APK_DIR / "webview.apk", "system/product/app/webview/webview.apk"),
                              (APK_DIR / "Browser2.apk", "system/product/app/Browser2/Browser2.apk")):
                info = tar.gettarinfo(str(src), dest)
                info.mode, info.uid, info.gid = 0o644, 0, 0
                with src.open("rb") as f:
                    tar.addfile(info, f)
    fixture = out / "fixture"
    subprocess.run([sys.executable, str(ROOT / "android/append-framework-overlay.py"),
                    str(base), str(archive), str(fixture)], check=True)
    return fixture


def redact(text, secret):
    """Remove a fixture credential; an empty secret must not rewrite every byte."""
    return text.replace(secret, "[redacted]") if secret else text


def stop_fixture_only(pid_file):
    pid = int(pid_file.read_text().strip())
    command = subprocess.check_output(["ps", "-p", str(pid), "-o", "command="], text=True).strip()
    root = STATE / "official-peer"
    expected = (str(root / "tailscaled-exit") + " --tun=userspace-networking --state=" +
                str(root / "exit-daemon-state/tailscaled.state") +
                " --socket=" + str(root / "exit-daemon.sock") + " --no-logs-no-support --port=0 --verbose=2")
    if command != expected:
        raise AssertionError("PID is not the isolated exit fixture")
    os.kill(pid, signal.SIGTERM)
    for _ in range(50):
        if subprocess.run(["ps", "-p", str(pid)], stdout=subprocess.DEVNULL).returncode != 0:
            return
        time.sleep(.1)
    raise AssertionError("exit fixture did not stop")


def host_since(path, offset):
    with path.open("rb") as f:
        f.seek(offset)
        return f.read().decode(errors="replace")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--wwwroot", type=Path, required=True)
    p.add_argument("--out", type=Path, required=True)
    p.add_argument("--android-image", type=Path, required=True)
    p.add_argument("--exit-stable-id", default="",
                   help="required unless --display-only")
    p.add_argument("--mode", choices=("enabled", "disabled"), default="enabled",
                   help="enabled: exit selected (optionally killed mid-run); disabled: no exit selected")
    p.add_argument("--display-only", action="store_true",
                   help="boot the software display only: no tailnet session, no exit node, no WebView overlay")
    p.add_argument("--query", default="imageCache=off",
                   help="page query string; changes image cache and FUSE profiling, not the frame path")
    p.add_argument("--display-grace", type=int, default=45,
                   help="seconds to keep observing after boot_completed in --display-only mode")
    p.add_argument("--kill-exit-mid-run", action="store_true",
                   help="negative control inside one boot: kill the isolated exit daemon after site 1")
    p.add_argument("--with-webview", action="store_true",
                   help="append the WebView provider and Browser2 from the Native profile of the same build")
    p.add_argument("--hw-timeout-multiplier", type=int, default=5,
                   help="ro.hw_timeout_multiplier for the diagnostic boot (0 keeps the image default)")
    p.add_argument("--host-log", type=Path)
    p.add_argument("--exit-pid-file", type=Path)
    p.add_argument("--chrome", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
    p.add_argument("--timeout", type=int, default=1200)
    a = p.parse_args()
    if not a.display_only and not a.exit_stable_id:
        p.error("--exit-stable-id is required unless --display-only")
    if a.kill_exit_mid_run and a.display_only:
        p.error("--kill-exit-mid-run has no exit daemon to kill in --display-only")
    a.out.mkdir(parents=True, exist_ok=False, mode=0o700)
    fixture = make_fixture(a.android_image, a.out, a.with_webview, a.hw_timeout_multiplier, a.display_only)
    public = auth = ""
    if not a.display_only:
        ctx = ssl.create_default_context(cafile=str(STATE / "cert.pem"))
        with urlopen("https://localhost:18443/key?v=131", context=ctx, timeout=5) as r:
            public = json.load(r)["publicKey"]
        auth = (STATE / "preauth-key").read_text().strip()
    host_offset = a.host_log.stat().st_size if a.host_log else 0
    enable = a.mode == "enabled"
    if a.kill_exit_mid_run and not (enable and a.exit_pid_file and a.host_log):
        p.error("--kill-exit-mid-run needs --mode enabled with --exit-pid-file and --host-log")

    class Handler(CoopCoepHandler):
        def translate_path(self, raw):
            path = urlsplit(raw).path
            if path.startswith("/fixture/"):
                return str(fixture / path.removeprefix("/fixture/"))
            if path.startswith("/src/"):
                return str(ROOT / "Podish.Browser/frontend/src" / path.removeprefix("/src/"))
            if path.startswith("/public/"):
                return super().translate_path(path.removeprefix("/public"))
            return super().translate_path(raw)

        def do_GET(self):
            if urlsplit(self.path).path == "/probe":
                payload = PAGE.encode()
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)
                return
            try:
                super().do_GET()
            except (BrokenPipeError, ConnectionResetError):
                pass

        def log_message(self, *_):
            pass

    result = {"mode": a.mode, "withWebview": a.with_webview, "sites": [] if a.display_only else [SITE1, SITE2],
              "displayOnly": a.display_only, "query": a.query, "image": str(a.android_image), "shots": []}
    with ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Handler, directory=str(a.wwwroot))) as server, \
            sync_playwright() as pw:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        browser = pw.chromium.launch(executable_path=a.chrome, args=["--ignore-certificate-errors"])
        page = browser.new_page(viewport={"width": 1100, "height": 760})
        errlog = (a.out / "console.log").open("w")
        errors = []

        def console(m):
            text = redact(m.text, auth)
            # A guest process retries one unsupported prctl option thousands of
            # times during boot. Keeping each line would triple the CDP traffic
            # without adding evidence, so count them and drop the payload.
            if "Unhandled option" in text:
                result["prctlFloodLines"] = result.get("prctlFloodLines", 0) + 1
                return
            print(m.type, text, file=errlog, flush=True)
            if m.type == "error":
                errors.append(text)
        page.on("console", console)
        page.on("pageerror", lambda err: errors.append(redact(str(err), auth)))
        shots = []

        def shoot(tag):
            name = a.out / f"{tag}.png"
            page.locator("canvas").screenshot(path=name, timeout=15000)
            shots.append(name.name)
            result["shots"].append(name.name)
            print("SHOT", tag, flush=True)

        try:
            page.goto(f"http://127.0.0.1:{server.server_port}/probe?{a.query}")
            page.wait_for_function("typeof window.start==='function'")
            if a.display_only:
                page.evaluate("()=>{void window.startDesktop()}")
            else:
                page.evaluate("([pub,auth,id,enabled])=>{void window.start(pub,auth,id,enabled)}",
                              [public, auth, a.exit_stable_id, enable])
            started = time.monotonic()
            am1 = am2 = None
            booted = False
            killed = False
            seen = 0
            schedule = []
            first_frame = None
            frames_seen = 0
            boot_completed_at = None
            while time.monotonic() - started < a.timeout:
                e = page.evaluate("window.evidence")
                if e["errors"]:
                    print("EVIDENCE ERRORS", e["errors"], flush=True)
                    break
                if e.get("started") and not booted:
                    booted = True
                    print(f"T+{time.monotonic()-started:.0f}s guest started", flush=True)
                lines = e["kmsg"][seen:]
                seen = len(e["kmsg"])
                for line in lines:
                    if "AM1_BEGIN" in line and am1 is None:
                        am1 = time.monotonic()
                        schedule = [(am1 + d, f"site1-{int(d)}s") for d in (3, 15, 30, 45)]
                    if "AM2_BEGIN" in line and am2 is None:
                        am2 = time.monotonic()
                        schedule += [(am2 + d, f"site2-{int(d)}s") for d in (3, 20)]
                    if a.kill_exit_mid_run and not killed and "FOCUS1 " in line:
                        stop_fixture_only(a.exit_pid_file)
                        killed = True
                        result["exitKilledAt"] = "FOCUS1"
                        print("KILLED isolated exit daemon after site 1", flush=True)
                    print("KMSG", redact(line, auth).strip(), flush=True)
                now = time.monotonic()
                # Frame accounting is the primary signal: a guest that never
                # presents a Wayland shm frame cannot have rendered any UI.
                if e["frames"] > frames_seen:
                    frames_seen = e["frames"]
                    if first_frame is None:
                        first_frame = time.monotonic() - started
                        print(f"FIRST_FRAME T+{first_frame:.1f}s", flush=True)
                        if a.display_only:
                            try:
                                shoot("first-frame")
                            except Exception as error:
                                print("SHOT FAILED first-frame", error, flush=True)
                if a.display_only and boot_completed_at is None and any("BOOT_COMPLETED=1" in x for x in e["kmsg"]):
                    boot_completed_at = time.monotonic() - started
                    print(f"BOOT_COMPLETED T+{boot_completed_at:.1f}s", flush=True)
                for due, tag in list(schedule):
                    if now >= due:
                        schedule.remove((due, tag))
                        try:
                            shoot(tag)
                        except Exception as error:  # a stalled canvas is evidence too
                            print("SHOT FAILED", tag, error, flush=True)
                if "PROBE_DONE" in "".join(e["kmsg"]):
                    break
                if a.display_only and boot_completed_at is not None and \
                        now - started > boot_completed_at + a.display_grace:
                    try:
                        shoot("after-grace")
                    except Exception as error:
                        print("SHOT FAILED after-grace", error, flush=True)
                    break
                if int(time.monotonic() - started) % 30 < 2:
                    print(f"T+{time.monotonic()-started:.0f}s frames={e['frames']} kmsg={len(e['kmsg'])} "
                          f"output={len(e['output'])} tail={e['output'][-160:]!r}", flush=True)
                page.wait_for_timeout(1000)
            e = page.evaluate("window.evidence")
            kmsg = [redact(x, auth) for x in e["kmsg"]]
            result.update({
                "events": e["events"], "candidate": e.get("candidate"), "relay": e.get("relay"),
                "frames": e["frames"], "firstFrameSeconds": first_frame, "stats": e["stats"],
                "consoleErrors": errors, "kmsg": kmsg,
                "guestOutput": redact(e["output"], auth)[-20000:],
                "completed": "PROBE_DONE" in "".join(e["kmsg"]),
                "bootCompleted": any("BOOT_COMPLETED=1" in x for x in e["kmsg"]),
            })
            if a.display_only:
                result["bootCompletedSeconds"] = boot_completed_at
                try:
                    result["canvasStats"] = page.evaluate("window.canvasStats()")
                except Exception as error:
                    result["canvasStats"] = {"error": str(error)}
                try:
                    shoot("final")
                except Exception as error:
                    print("SHOT FAILED final", error, flush=True)
            (a.out / "guest.txt").write_text("\n".join(kmsg) + "\n" + result["guestOutput"])
            (a.out / "worker-logs.txt").write_text("\n".join(e.get("allLogs", [])) + "\n")
            result["guestKmsgForwarded"] = sum(1 for x in e.get("allLogs", []) if "guest kmsg" in x)
            if a.host_log:
                forwards = [x for x in host_since(a.host_log, host_offset).splitlines()
                            if "forwarding incoming connection" in x or "startPacketCopy" in x]
                result["hostForward"] = forwards
            print(json.dumps({k: v for k, v in result.items() if k not in ("kmsg", "guestOutput", "stats")},
                             indent=2), flush=True)
        finally:
            (a.out / "result.json").write_text(json.dumps(result, indent=2) + "\n")
            try:
                page.screenshot(path=a.out / "page.png", timeout=15000)
            except Exception:
                pass
            page.evaluate("window.stop?.()")
            errlog.close()
            browser.close()
            server.shutdown()
            thread.join()


if __name__ == "__main__":
    main()
