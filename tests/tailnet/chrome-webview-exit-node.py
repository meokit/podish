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
import base64
import functools
from http.server import ThreadingHTTPServer
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shlex
import signal
import ssl
import subprocess
import sys
import stat
import tarfile
from threading import Thread
import time
from urllib.parse import urlsplit
from ipaddress import IPv4Address
import xml.etree.ElementTree as ET
from urllib.request import urlopen

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
sys.path.insert(0, str(ROOT / "android"))
sys.path.insert(0, str(Path(__file__).resolve().parent))
from serve_browserwasm import CoopCoepHandler  # noqa: E402
from static_files import StaticRoutes  # noqa: E402
from fixture_state import STATE  # noqa: E402
from https_fixture import fixture_san  # noqa: E402
from webview_provider import MEMBERS as WEBVIEW_PROVIDER_MEMBERS  # noqa: E402

# Built out of tree by android/build-wayland-hwc.sh; the browser-lite rootfs
# does not ship it, and gpu_config.sh only selects the Wayland compositor when
# this exact path exists.
ARTIFACTS = Path(os.environ.get("PODISH_ARTIFACTS") or ROOT / "artifacts")
HWC_SO = ARTIFACTS / "build/hwc/hwcomposer.podish.so"
# Provider tree copied from the Native rootfs of the same AOSP build by
# android/extract-webview-provider.py.
WEBVIEW_PROVIDER = ARTIFACTS / "fixtures/webview-provider"
SITE1 = "https://example.com/"
SITE2 = "https://www.google.com/"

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
# Distinct net::ERR_* codes, not matching lines. A single failed navigation can
# log the same code many times, and `logcat -d` without -b all only reads the
# main buffer while `logcat -c` clears every buffer (so system/crash entries
# would be cleared but never counted).
errcodes() {
    logcat -d -b all 2>/dev/null | grep -o 'net::ERR_[A-Z0-9_]*' | sort -u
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
if [ 'EXTRA_CONTROLS_ENABLED' = 1 ]; then
/system/bin/timeout 6 /system/bin/toybox nc -w 3 1.1.1.1 47123 >/dev/null 2>&1
k "SIGNAL_PORT_RC=$?"
fi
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
k "OAT webview=$(ls /system/product/app/webview/oat/arm64 2>&1 | tr '\n' ' ') browser2=$(ls /system/product/app/Browser2/oat/arm64 2>&1 | tr '\n' ' ')"
k "FEATURE_COUNT $(pm list features 2>/dev/null | grep -c -i webview) ALL_FEATURES=$(pm list features 2>/dev/null | wc -l)"
pm list features 2>/dev/null | grep -i webview | while IFS= read -r l; do k "FEATURE|$l"; done
# A single /dev/kmsg line is capped, so summarise the product permission file
# instead of echoing it: the count of removed features and whether the WebView
# feature is still among them is the whole contract.
k "PERM_PRODUCT unavailable=$(grep -c unavailable-feature /vendor/etc/permissions/podish-browser-lite.xml 2>/dev/null) webview=$(grep -c 'android.software.webview' /vendor/etc/permissions/podish-browser-lite.xml 2>/dev/null) file=$(ls /vendor/etc/permissions/podish-browser-lite.xml 2>&1)"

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

# Tailnet DNS: the guest resolver should point at 100.100.100.100. A tailnet
# MagicDNS name resolves locally and is reachable without any exit; a public
# name only works when an exit is selected, because the query is forwarded.
k "DNS_BEGIN"
k "DNS_PROP net.dns1=$(getprop net.dns1) net.dns2=$(getprop net.dns2)"
dnsp='DNSPEER'
if [ -n "$dnsp" ]; then
    k "DNS_MAGIC|$(timeout 8 ping -c 1 -W 3 "$dnsp" 2>&1 | grep -m1 -E 'PING |unknown host|bad address|Name or service')"
    printf '%s\r\n' 'GET /dns-magic HTTP/1.1' 'Host: podish-dns' 'Connection: close' '' > /data/local/tmp/wv-dns-nc.txt
    /system/bin/timeout 20 /system/bin/toybox nc -w 12 "$dnsp" 80 < /data/local/tmp/wv-dns-nc.txt > /data/local/tmp/wv-dns-out.txt 2>&1
    k "DNS_NC_RC=$?"
    head -4 /data/local/tmp/wv-dns-out.txt | while IFS= read -r l; do k "DNS_NC|$l"; done
fi
if [ 'EXTRA_CONTROLS_ENABLED' = 1 ]; then
k "DNS_PUBLIC|$(timeout 10 ping -c 1 -W 3 example.com 2>&1 | grep -m1 -E 'PING |unknown host|bad address|Name or service')"
fi
k "DNS_END"

# Guest-side control for the exit path, independent of WebView.
if [ 'EXTRA_CONTROLS_ENABLED' = 1 ]; then
k "NC_BEGIN"
printf '%s\r\n' 'GET / HTTP/1.1' 'Host: 1.1.1.1' 'Connection: close' '' > /data/local/tmp/wv-nc.txt
/system/bin/timeout 15 /system/bin/toybox nc -w 10 1.1.1.1 80 < /data/local/tmp/wv-nc.txt > /data/local/tmp/wv-nc-out.txt 2>&1
k "NC_RC=$?"
head -6 /data/local/tmp/wv-nc-out.txt | while IFS= read -r l; do k "NC|$l"; done
fi

# Name resolution is part of the public-site failure story: a poisoned or
# rewritten answer points the client at the wrong host, and the TLS handshake
# then fails with a connection reset that looks like a transport bug. Log the
# addresses the guest actually gets, next to the literal-IP control above.
k "RESOLVE_BEGIN"
for u in 'SITE1' 'SITE2'; do
    [ -n "$u" ] || continue
    hostport=${u#*://}
    name=${hostport%%/*}
    k "RESOLVE|$name|$(ping -c 1 -W 2 "$name" 2>&1 | grep -m1 -E 'PING |unknown host')"
done
k "RESOLVE_END"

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

# Do the isolated renderers exist? A renderer that cannot take its sandbox gid
# aborts in zygote before any URL is requested, and that abort is the whole
# story of a WebView that never paints. The zygote identity is the input to
# that decision, so record it rather than infer it.
z=$(pidof zygote64)
k "ZYGOTE pid=$z"
[ -n "$z" ] && grep -E '^(Uid|Gid|CapEff|CapPrm|CapBnd|NoNewPrivs|Seccomp):' /proc/$z/status 2>/dev/null |
    while IFS= read -r l; do k "ZSTAT|$l"; done
# WebView multiprocess is a supported Global setting, not a hidden switch: with
# it off the provider renders inside the app process, which is the only mode
# this image can run because its zygote cannot create a sandboxed renderer.
k "MULTIPROCESS_CMD $(cmd webviewupdate enable-multiprocess false 2>&1)"
k "MULTIPROCESS_STATE $(dumpsys webviewupdate 2>/dev/null | grep -i 'multiprocess' | tr '\n' ' ')"

# Warm the WebView client once before the timed launches (unless investigating
# the actual first cold navigation). On this guest the
# first cold start loads the provider, spins up the child zygote and starts the
# sandboxed renderer, which takes well over the fixed `am start -W` budget
# (~52s), so a cold timed launch reports `Status: timeout` even when the page
# appears later. The warm-up is a plain VIEW intent to about:blank; it changes
# no product behaviour and makes the measured launches measure the page.
if [ 'PREWARM_ENABLED' = 1 ]; then
k "PREWARM_BEGIN"
am start -n org.chromium.webview_shell/.WebViewBrowserActivity -a android.intent.action.VIEW -d 'about:blank' 2>&1 |
    while IFS= read -r l; do k "PREWARM|$l"; done
n=0
while [ "$n" -lt 90 ]; do
    dumpsys window 2>/dev/null | grep -q 'mCurrentFocus=.*WebViewBrowserActivity' && break
    n=$((n+1)); sleep 2
done
focus=$(dumpsys window 2>/dev/null | grep -m1 mCurrentFocus)
case "$focus" in
    *WebViewBrowserActivity*) warm=1 ;;
    *) warm=0 ;;
esac
k "PREWARM_FOCUS iterations=$n warm=$warm focus=$focus"
# A warm-up that never focuses the client and a warm-up that is merely slow look
# the same in a bare iteration count, so say which one happened. The harness
# refuses to draw page conclusions when this line says warm=0.
[ "$warm" = 1 ] || k "PREWARM_FAILED focus=$focus"
# The renderer also has to finish its first navigation; 20s is enough for
# about:blank once the activity is focused.
sleep 20
k "PREWARM_END"
else
    k "PREWARM_SKIPPED"
fi

# Record what the guest's own ConnectivityService thinks of the network, and
# give the system a fixed settle window, before the first timed navigation. A
# page that fails only while the guest is still booting and one that fails on a
# quiet system look identical on the screenshot; these two states make the
# difference visible instead of assumed.
k "STATE_BEFORE ts=$(date +%s) load=$(cat /proc/loadavg) partial=$(dumpsys connectivity 2>/dev/null | grep -c PARTIAL_CONNECTIVITY) validated=$(dumpsys connectivity 2>/dev/null | grep -c VALIDATED) active=$(dumpsys connectivity 2>/dev/null | grep -m1 'Active default network')"
sleep 45
k "STATE_SETTLED ts=$(date +%s) load=$(cat /proc/loadavg) partial=$(dumpsys connectivity 2>/dev/null | grep -c PARTIAL_CONNECTIVITY) validated=$(dumpsys connectivity 2>/dev/null | grep -c VALIDATED) active=$(dumpsys connectivity 2>/dev/null | grep -m1 'Active default network')"

# Site 1: explicit VIEW intent for the real public site.
logcat -c -b all 2>/dev/null
k "AM1_BEGIN ts=$(date +%s)"
am start -W -a android.intent.action.VIEW -d 'SITE1' 2>&1 | while IFS= read -r l; do k "AM1|$l"; done
k "AM1_END ts=$(date +%s)"
sleep 'SITE1_OBSERVATION_SECONDS'
k "FOCUS1 window=$(dumpsys window 2>/dev/null | grep -m2 -E 'mCurrentFocus|mFocusedApp' | tr '\n' ' ')"
app=$(pidof com.android.webview_shell 2>/dev/null || pidof org.chromium.webview_shell)
k "APPSTAT $( [ -n "$app" ] && grep -E '^(Uid|Gid|CapEff|NoNewPrivs|Seccomp):' /proc/$app/status 2>/dev/null | tr '\n' ' ')"
logcat -d -v brief 2>/dev/null | grep -iE 'net::ERR_|WebViewFactory|cr_LibraryLoader|webview|chromium|setresgid|setresuid|SIGABRT|FATAL' | tail -60 |
    while IFS= read -r l; do k "LOG1|$l"; done
# The events buffer is distinct from main/system. Keep time-stamped relevant
# connectivity transitions from this navigation; never infer stability from
# only the before/after dumpsys snapshots.
logcat -d -b events -v epoch 2>/dev/null | grep -iE 'connectivity|netd|network.*(state|agent)' | tail -60 |
    while IFS= read -r l; do k "NET1|$l"; done
k "ERR1_CODES=$(errcodes | tr '\n' ',')"
k "ERR1_COUNT=$(errcodes | wc -l | tr -d ' ')"
k "STAGE1_DONE"
# FIRST_ONLY_END

# Same-boot retry with the same URL. If the first navigation aborted while the
# guest was still settling, a second attempt on a quiet system succeeds; if the
# socket path is broken for every attempt, it fails again the same way. The
# connectivity state is logged on both sides so the retry cannot silently
# change the conditions it is meant to hold constant.
logcat -c 2>/dev/null
k "RETRY_BEGIN load=$(cat /proc/loadavg) partial=$(dumpsys connectivity 2>/dev/null | grep -c PARTIAL_CONNECTIVITY) validated=$(dumpsys connectivity 2>/dev/null | grep -c VALIDATED)"
am start -W -a android.intent.action.VIEW -d 'SITE1' 2>&1 | while IFS= read -r l; do k "RETRY|$l"; done
k "RETRY_END"
sleep 45
k "RETRY_FOCUS window=$(dumpsys window 2>/dev/null | grep -m2 -E 'mCurrentFocus|mFocusedApp' | tr '\n' ' ')"
logcat -d -v brief 2>/dev/null | grep -iE 'net::ERR_|ssl_client|chromium|cr_' | tail -30 |
    while IFS= read -r l; do k "RLOG|$l"; done
k "RETRY_ERR_CODES=$(errcodes | tr '\n' ',')"
k "RETRY_ERR_COUNT=$(errcodes | wc -l | tr -d ' ')"
# IPHTTP_SITE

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
logcat -d -v brief 2>/dev/null | grep -iE 'net::ERR_|SIGABRT|FATAL|setresgid|chromium|AwContents|cr_' | tail -40 |
    while IFS= read -r l; do k "LOG2|$l"; done
k "ERR2_CODES=$(errcodes | tr '\n' ',')"
k "ERR2_COUNT=$(errcodes | wc -l | tr -d ' ')"

# Same-boot retry for site 2. Site 1 has shown a transient first-navigation
# transport abort; the second site is retried the same way so a failure there
# cannot be mistaken for a permanent result.
logcat -c 2>/dev/null
k "RETRY2_BEGIN load=$(cat /proc/loadavg) partial=$(dumpsys connectivity 2>/dev/null | grep -c PARTIAL_CONNECTIVITY)"
am start -W -a android.intent.action.VIEW -d 'SITE2' 2>&1 | while IFS= read -r l; do k "RETRY2|$l"; done
k "RETRY2_END"
sleep 45
k "RETRY2_FOCUS window=$(dumpsys window 2>/dev/null | grep -m2 -E 'mCurrentFocus|mFocusedApp' | tr '\n' ' ')"
logcat -d -v brief 2>/dev/null | grep -iE 'net::ERR_|ssl_client|chromium|cr_' | tail -30 |
    while IFS= read -r l; do k "RLOG2|$l"; done
k "RETRY2_ERR_CODES=$(errcodes | tr '\n' ',')"
k "RETRY2_ERR_COUNT=$(errcodes | wc -l | tr -d ' ')"
# PEER_SITE
k "PROBE_DONE"
"""

# Optional third site: a tiny HTTP service that runs inside the tailnet fixture,
# so the request line and User-Agent arrive at a server we own. This evidence
# does not depend on a screenshot or on Chromium logging.
PEER_SH = r"""# Server-side corroboration: the only requests this fixture sees are ours.
# The shell GET comes first so the fixture logs one request that the WebView
# cannot have produced; it separates "guest HTTP reaches the tailnet" from
# "WebView rendered a page".
u='PEER'
hostport=${u#*://}
hostport=${hostport%%/*}
host=${hostport%%:*}
port=${hostport#*:}
k "HTTP3_BEGIN target=$host:$port"
printf '%s\r\n' "GET /shell?from=guest-shell HTTP/1.0" "Host: $host" 'User-Agent: podish-guest-probe' '' > /data/local/tmp/wv-http3.txt
/system/bin/timeout 25 /system/bin/toybox nc -w 20 "$host" "$port" < /data/local/tmp/wv-http3.txt > /data/local/tmp/wv-http3-out.txt 2>&1
k "HTTP3_RC=$?"
head -6 /data/local/tmp/wv-http3-out.txt | while IFS= read -r l; do k "HTTP3|$l"; done
k "HTTP3_END"
logcat -c 2>/dev/null
k "AM3_BEGIN"
am start -W -a android.intent.action.VIEW -d 'PEER' 2>&1 | while IFS= read -r l; do k "AM3|$l"; done
k "AM3_END"
sleep 45
k "FOCUS3 window=$(dumpsys window 2>/dev/null | grep -m2 -E 'mCurrentFocus|mFocusedApp' | tr '\n' ' ')"
logcat -d -v brief 2>/dev/null | grep -iE 'net::ERR_|SIGABRT|FATAL|chromium|AwContents' | tail -30 |
    while IFS= read -r l; do k "LOG3|$l"; done
k "ERR3_CODES=$(errcodes | tr '\n' ',')"
k "ERR3_COUNT=$(errcodes | wc -l | tr -d ' ')"
"""
# Port-80 control on a public address reached through the same exit. It proves
# the app's TCP/HTTP path out of the guest independently of TLS, and it needs no
# permission or property change: the URL is a plain http:// IP literal supplied
# by the caller, so name resolution cannot be blamed either.
IPHTTP_SH = r"""logcat -c 2>/dev/null
k "IPHTTP_BEGIN"
am start -W -a android.intent.action.VIEW -d 'IPHTTP_SITE' 2>&1 | while IFS= read -r l; do k "IPHTTP|$l"; done
k "IPHTTP_END"
sleep 30
logcat -d -v brief 2>/dev/null | grep -iE 'net::ERR_|ssl_client|chromium' | tail -20 |
    while IFS= read -r l; do k "ILOG|$l"; done
k "IPHTTP_ERR_CODES=$(errcodes | tr '\n' ',')"
k "IPHTTP_ERR_COUNT=$(errcodes | wc -l | tr -d ' ')"
"""

# Site substitution happens in make_fixture: site 2 is selectable because the
# reachability of a given origin differs per exit network.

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
# A zero tag count is ambiguous: either the HAL never ran or the ring buffer
# rotated. Record the buffer size and an unfiltered search to tell them apart.
k "LOGCAT_LINES=$(logcat -d 2>/dev/null | wc -l) PODISH_HITS=$(logcat -d 2>/dev/null | grep -c Podish)"
logcat -d -b all 2>/dev/null | grep Podish | tail -8 | while IFS= read -r l; do k "HWCANY|$l"; done
# The composed layer stack is where a blank desktop becomes visible: a Launcher
# layer that exists but never produces new buffers looks exactly like a solid
# canvas, and `--list` distinguishes them.
k "SF_LIST $(dumpsys SurfaceFlinger --list 2>/dev/null | head -14 | tr '\n' '|')"
k "SF_DISPLAY $(dumpsys SurfaceFlinger --display-id 2>/dev/null | head -4 | tr '\n' ' ')"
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
const ev=window.evidence={output:"",kmsg:[],allLogs:[],networkProfile:[],stats:[],events:[],errors:[],frames:0};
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
    if(m.includes("NET_PROFILE ") && ev.networkProfile.length<4096) ev.networkProfile.push(m);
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
// Runtime display attribution: "no Wayland client connected" is reported
// separately from "the HWC library is missing", which fails before start.
window.displayDiagnostics=async()=>{
    try{return JSON.parse(await client.invoke('GetDisplayDiagnostics', []));}
    catch(e){return {error:String(e)};}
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


def make_static_routes(fixture, wwwroot, client_src=None):
    """Every tree this harness serves; nothing else is reachable."""
    return StaticRoutes([
        ("/fixture/", fixture),
        ("/src/", client_src or ROOT / "Podish.Browser/frontend/src"),
        ("/public/", wwwroot),
    ])


def base_file(base, path):
    """Read one file out of the prepared store; the last layer that has it wins.

    This mirrors how the guest resolves a path: layers are applied in order, so
    an appended diagnostic layer must not be consulted here. Only the image's own
    layers are read, which is what an overlay copy needs as its base text.
    Returns None when no layer carries the path.
    """
    meta = json.loads(base.read_text())
    for layer in reversed(meta["Layers"]):
        index = json.loads((base.parent / layer["IndexPath"]).read_text())
        entry = next((e for e in index if e["Path"] == path), None)
        if entry is None:
            continue
        with (base.parent / layer["BlobPath"]).open("rb") as f:
            f.seek(entry["DataOffset"])
            return f.read(entry["Size"])
    return None


def base_build_prop(base):
    """Read /system/build.prop out of the prepared store."""
    return base_file(base, "/system/build.prop")


def property_key(line):
    """Parse `key = value` the way Android's property loader splits it.

    Whitespace around the key and the value is optional, so `ro.k = 9` and
    `ro.k=9` are the same property. Both the writer and the verifier must use
    this one parser, otherwise they share a blind spot and report success for a
    value the guest never reads.
    """
    body = line.rstrip(b"\r\n")
    if b"=" not in body:
        return None, None
    key, value = body.split(b"=", 1)
    return key.strip(b" \t\r\x0b\x0c"), value.strip(b" \t\r\x0b\x0c")


def property_lines(text, key):
    """Indices of every line assigning `key`, including spaced spellings."""
    key_bytes = key.encode()
    return [index for index, line in enumerate(text.splitlines(keepends=True))
            if property_key(line)[0] == key_bytes]


def with_property(text, key, value):
    """Set `key` in a build.prop-style file by its full property key.

    Matching a substring would treat `ro.hw_timeout_multiplier_extra` as the
    same property; ignoring whitespace would keep a stale `key = 9` line that
    Android evaluates after our line. Collapse every spelling of the key into
    one `key=value` line at the first occurrence, keep every other byte, and
    append only when the key is absent.
    """
    key_bytes = key.encode()
    wanted = f"{key}={value}".encode()
    lines = text.splitlines(keepends=True)
    matches = property_lines(text, key)
    if not matches:
        if lines and not lines[-1].endswith((b"\n", b"\r")):
            lines[-1] += b"\n"
        lines.append(wanted + b"\n")
        return b"".join(lines)
    first = matches[0]
    ending = lines[first][len(lines[first].rstrip(b"\r\n")):] or b"\n"
    out = []
    for index, line in enumerate(lines):
        if index == first:
            out.append(wanted + ending)
        elif index in matches:
            continue
        else:
            out.append(line)
    return b"".join(out)


def effective_property(text, key):
    """Last value for `key`, the way Android's property loader reads the file."""
    value = None
    for line in text.splitlines():
        parsed_key, parsed_value = property_key(line)
        if parsed_key == key.encode():
            value = parsed_value
    return value


_UNAVAILABLE = re.compile(
    r"<unavailable-feature\b[^>]*?(?:/>|>.*?</unavailable-feature>)", re.S)


def _declarations(text):
    """(tag, name) for every unavailable-feature element, for the identity check."""
    root = ET.fromstring(text)
    return sorted((element.tag, element.get("name"))
                  for element in root.iter() if element.tag.endswith("unavailable-feature"))


def without_unavailable_feature(text, feature):
    """Drop exactly the <unavailable-feature name="..."> element for `feature`.

    The Browser product removes `android.software.webview` this way, and AOSP's
    SystemServer only starts WebViewUpdateService when PackageManager reports the
    feature, so the product file is the thing that has to change.

    The element is located by parsing it and checking its `name` attribute, not
    by dropping a source line: one line may carry several declarations, and a
    line filter would take the neighbours with it. Everything outside the
    removed span stays byte-identical, and the surviving declarations are
    compared before and after.
    """
    # Locate the target in the parsed tree first, so a comment that happens to
    # contain the same markup is never counted as a declaration.
    root = ET.fromstring(text)
    targets = [element for element in root.iter()
               if element.tag.endswith("unavailable-feature")
               and element.get("name") == feature]
    if len(targets) != 1:
        raise SystemExit(
            f"Expected one <unavailable-feature name=\"{feature}\">, found {len(targets)}")
    target_tag = targets[0].tag

    comments = [(match.start(), match.end())
                for match in re.finditer(r"<!--.*?-->", text, re.S)]
    removed = []

    def replace(match):
        span = match.group(0)
        if any(start <= match.start() < end for start, end in comments):
            return span  # the markup is text inside a comment, not an element
        try:
            element = ET.fromstring(span)
        except ET.ParseError:
            return span
        if element.tag.endswith("unavailable-feature") and element.get("name") == feature:
            removed.append(span)
            return ""
        return span

    updated = _UNAVAILABLE.sub(replace, text)
    if len(removed) != 1:
        raise SystemExit(
            f"Removed {len(removed)} spans for <unavailable-feature name=\"{feature}\">")
    expected = _declarations(text).copy()
    expected.remove((target_tag, feature))
    if _declarations(updated) != expected:
        raise SystemExit("Permission declarations changed beyond the removed feature")
    return updated


def layer_reserve(contents, name):
    """Refuse a second overlay entry for the same destination path."""
    if name in contents:
        raise SystemExit(f"Duplicate overlay path: {name}")


def layer_add(tar, contents, name, data, mode):
    layer_reserve(contents, name)
    info = tarfile.TarInfo(name)
    info.mode, info.size = mode, len(data)
    info.uid = info.gid = 0
    tar.addfile(info, io.BytesIO(data))
    contents[name] = {"bytes": len(data), "sha256": hashlib.sha256(data).hexdigest()}


def open_directory(path):
    """Open a directory by walking from / with O_NOFOLLOW at every component.

    Resolving the whole path first would accept a symlinked ancestor between the
    check and the open; walking from a fixed root descriptor means every step
    acts on the directory the previous descriptor named. The provider root itself
    is the last component, so a symlinked root is rejected too.
    """
    path = Path(os.path.abspath(path))
    descriptor = os.open("/", os.O_RDONLY | os.O_DIRECTORY)
    try:
        for part in path.parts[1:]:
            try:
                child = os.open(part, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW,
                                dir_fd=descriptor)
            except OSError as error:
                raise SystemExit(f"Refusing a non-directory or symlinked component "
                                 f"'{part}' in {path}: {error}") from error
            os.close(descriptor)
            descriptor = child
        return descriptor
    except BaseException:
        os.close(descriptor)
        raise


def read_regular(descriptor, name, label):
    """Read one regular, unlinked file relative to an open directory.

    The type is checked with lstat before opening so a special file is rejected
    without an open(); the descriptor is then opened with O_NOFOLLOW so a link
    replacement fails, and with O_NONBLOCK so a FIFO replacement cannot block
    the open. fstat must match the lstat identity (st_dev, st_ino) and size, not
    merely "a regular file with one link": otherwise another ordinary file
    swapped into the same name would be accepted. O_NONBLOCK has no effect on
    reads from regular files, which is what this function accepts.
    """
    try:
        status = os.lstat(name, dir_fd=descriptor)
    except OSError as error:
        raise SystemExit(f"Cannot stat provider member {label}: {error}") from error
    if stat.S_ISLNK(status.st_mode):
        raise SystemExit(f"Refusing a symlink in the provider tree: {label}")
    if not stat.S_ISREG(status.st_mode):
        raise SystemExit(f"Provider member is not a regular file: {label}")
    if status.st_nlink != 1:
        raise SystemExit(f"Refusing a hard-linked provider member: {label}")
    try:
        stream = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=descriptor)
    except OSError as error:
        raise SystemExit(f"Provider member changed while checking it: {label}: {error}") from error
    try:
        final = os.fstat(stream)
        if not stat.S_ISREG(final.st_mode) or final.st_nlink != 1:
            raise SystemExit(f"Provider member changed while opening it: {label}")
        if (final.st_dev, final.st_ino) != (status.st_dev, status.st_ino):
            raise SystemExit(f"Provider member was replaced after it was checked: {label}")
        if final.st_size != status.st_size:
            raise SystemExit(f"Provider member changed size after it was checked: {label}")
        chunks = []
        while chunk := os.read(stream, 1 << 22):
            chunks.append(chunk)
    finally:
        os.close(stream)
    data = b"".join(chunks)
    if len(data) != final.st_size:
        raise SystemExit(f"Provider member changed while it was read: {label}")
    return data


def layer_write(tar, contents, name, data, source):
    info = tarfile.TarInfo(name)
    info.mode, info.size = 0o644, len(data)
    info.uid = info.gid = 0
    tar.addfile(info, io.BytesIO(data))
    contents[name] = {"bytes": len(data), "sha256": hashlib.sha256(data).hexdigest(),
                      "from": str(source)}


def layer_add_file(tar, contents, name, source):
    """Add one file through the same fd-based checks as a provider member."""
    layer_reserve(contents, name)
    directory = open_directory(source.parent)
    try:
        data = read_regular(directory, source.name, name)
    finally:
        os.close(directory)
    layer_write(tar, contents, name, data, source)


def layer_add_provider(tar, contents, source):
    """Copy exactly the shared provider payload, rejecting any indirection.

    The walk starts from an O_NOFOLLOW descriptor of the provider root and opens
    each directory component relative to its parent, so neither the root nor an
    ancestor can be swapped for a link after a check. The extractor and this
    injector share one member list so the diagnostic layer cannot carry a file
    the extractor would not have copied, or miss one it would.
    """
    root = open_directory(source)
    try:
        for name in WEBVIEW_PROVIDER_MEMBERS:
            parts = Path(name).parts
            directory = os.dup(root)
            try:
                for part in parts[:-1]:
                    try:
                        child = os.open(part, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW,
                                        dir_fd=directory)
                    except OSError as error:
                        raise SystemExit(
                            f"Refusing a symlinked provider directory '{part}' in {name}: "
                            f"{error}") from error
                    os.close(directory)
                    directory = child
                data = read_regular(directory, parts[-1], name)
            finally:
                os.close(directory)
            layer_write(tar, contents, name, data, source / name)
    finally:
        os.close(root)


def navigation_script(site1=SITE1, site2=SITE2, peer_url="", http_ip_url="",
                      dns_peer_name="", cold_webview=False, first_only=False):
    """Render the guest script with one isolated first navigation when requested."""
    script = PROBE_SH
    if first_only:
        script = script.split("# FIRST_ONLY_END", 1)[0] + 'k "PROBE_DONE"\n'
    script = script.replace("# PEER_SITE\n", PEER_SH if peer_url else "")
    script = script.replace("# IPHTTP_SITE\n", IPHTTP_SH if http_ip_url else "")
    values = {
        "SITE1": site1, "SITE2": "" if first_only else site2, "PEER": peer_url,
        "IPHTTP_SITE": http_ip_url, "DNSPEER": dns_peer_name,
        "PREWARM_ENABLED": "0" if cold_webview else "1",
        # First-only is for attribution, not shell public-network smoke tests.
        "EXTRA_CONTROLS_ENABLED": "0" if first_only else "1",
        # Give a cold application time to paint *after* am start -W returned;
        # a timeout still does not mean that the page failed.
        "SITE1_OBSERVATION_SECONDS": "120" if first_only else "60",
    }
    # A one-pass replacement keeps values shell literals and cannot turn a
    # placeholder embedded in a URL into a different endpoint.
    return re.sub(r"'([A-Z0-9_]+)'",
                  lambda m: shlex.quote(values[m[1]]) if m[1] in values else m[0],
                  script)


def make_fixture(base, out, include_webview, hw_timeout_multiplier=0, display_only=False,
                 hwc_so=None, webview_provider=None, peer_url="", http_ip_url="", site2=SITE2,
                 dns_peer_name="", site1=SITE1, cold_webview=False, first_only=False,
                 https_fixture_ca=None):
    """Append one diagnostic layer: the probe service, plus what the image lacks."""
    archive = out / "diagnostic.tar"
    contents = {}
    with tarfile.open(archive, "w", format=tarfile.USTAR_FORMAT) as tar:
        script = (DISPLAY_PROBE_SH if display_only else
                  navigation_script(site1, site2, peer_url, http_ip_url,
                                    dns_peer_name, cold_webview, first_only))
        layer_add(tar, contents, "system/bin/podish-wv-probe.sh", script.encode(), 0o755)
        layer_add(tar, contents, "system/etc/init/podish-wv-probe.rc", PROBE_RC.encode(), 0o644)
        if https_fixture_ca:
            name, data = fixture_ca_entry(https_fixture_ca)
            if base_file(base, "/" + name) is not None:
                raise SystemExit("Refusing to overwrite any CA in the base image")
            layer_add(tar, contents, name, data, 0o644)
        if hwc_so:
            # /vendor/lib64/hw/hwcomposer.podish.so is built out of tree and is
            # not in any browser-lite export; without it gpu_config.sh leaves
            # ro.hardware.hwcomposer empty and SurfaceFlinger never presents.
            layer_add_file(tar, contents, "vendor/lib64/hw/hwcomposer.podish.so", hwc_so)
        if hw_timeout_multiplier:
            # The Browser device profile scales Android's watchdog timeouts for
            # the direct export path; this diagnostic boot uses the unscaled
            # entry point, so add the property to an overlay copy of the file
            # (the original blob is never rewritten).
            key = "ro.hw_timeout_multiplier"
            prop = with_property(base_build_prop(base), key, hw_timeout_multiplier)
            layer_add(tar, contents, "system/build.prop", prop, 0o644)
        if include_webview:
            # The Browser profile trims the WebView provider and the product
            # declares the feature unavailable. Both are copied from the Native
            # profile of the same AOSP build; neither is rebuilt or re-signed.
            layer_add_provider(tar, contents, webview_provider)
            # A profile that keeps the feature needs no permission override; a
            # missing file is the desired state, not an error.
            product = base_file(base, "/vendor/etc/permissions/podish-browser-lite.xml")
            if product is None:
                contents["vendor/etc/permissions/podish-browser-lite.xml"] = {
                    "bytes": 0, "sha256": None, "note": "absent in this profile; feature not removed"}
            else:
                fixed = without_unavailable_feature(product.decode(), "android.software.webview").encode()
                layer_add(tar, contents, "vendor/etc/permissions/podish-browser-lite.xml",
                          fixed, 0o644)
    # Verify the archive itself, not just the writer's bookkeeping: exactly one
    # build.prop entry and its effective value is the one that was requested.
    if hw_timeout_multiplier:
        verify_build_prop(archive, "ro.hw_timeout_multiplier", str(hw_timeout_multiplier))
    fixture = out / "fixture"
    subprocess.run([sys.executable, str(ROOT / "android/append-framework-overlay.py"),
                    str(base), str(archive), str(fixture)], check=True)
    # The qualification server refuses symlinks that leave a declared root, and
    # a prepared store normally shares its base blobs and indexes by symlink.
    # Hardlink the same inodes instead: no 1 GB copy, still contained.
    metadata = json.loads(fixture.joinpath("image.json").read_text())
    for layer in metadata["Layers"]:
        for key in ("BlobPath", "IndexPath"):
            dest = fixture / layer[key]
            if not dest.exists():
                dest.parent.mkdir(parents=True, exist_ok=True)
                os.link((base.parent / layer[key]).resolve(strict=True), dest)
    for path in sorted(fixture.rglob("*")):
        if path.is_symlink():
            target = path.resolve(strict=True)
            path.unlink()
            os.link(target, path)
    return fixture, contents


def verify_build_prop(archive, key, value):
    """One build.prop entry, exactly one assignment, and the right value."""
    with tarfile.open(archive, "r:") as tar:
        members = [member for member in tar.getmembers()
                   if member.name.removeprefix("./") == "system/build.prop"]
        if len(members) != 1:
            raise SystemExit(f"Expected one system/build.prop, found {len(members)}")
        payload = tar.extractfile(members[0])
        if payload is None:
            raise SystemExit("system/build.prop is not a regular file")
        text = payload.read()
    assignments = property_lines(text, key)
    if len(assignments) != 1:
        raise SystemExit(
            f"Expected one {key} assignment in build.prop, found {len(assignments)}")
    actual = effective_property(text, key)
    if actual != value.encode():
        raise SystemExit(f"Overlay build.prop has {key}={actual!r}, expected {value!r}")


def fixture_ca_entry(path):
    """Only a public CA certificate, not a key, may enter the isolated guest."""
    directory = open_directory(path.parent)
    try:
        data = read_regular(directory, path.name, "HTTPS fixture CA")
    finally:
        os.close(directory)
    if len(data) > 16384 or not re.fullmatch(
            rb"-----BEGIN CERTIFICATE-----\r?\n[A-Za-z0-9+/=\r\n]+-----END CERTIFICATE-----\r?\n?",
            data):
        raise SystemExit("HTTPS fixture requires exactly one public PEM certificate")
    try:
        info = subprocess.run(["openssl", "x509", "-noout", "-subject_hash_old", "-ext", "basicConstraints"],
                              input=data, check=True, capture_output=True).stdout.decode()
    except subprocess.CalledProcessError as error:
        raise SystemExit("Invalid HTTPS fixture CA certificate") from error
    cert_hash = info.splitlines()[0] if info else ""
    if not re.fullmatch(r"[0-9a-f]{8}", cert_hash) or "CA:TRUE" not in info:
        raise SystemExit("HTTPS fixture certificate must be a valid CA with subject_hash_old")
    # Android 13's Conscrypt uses OpenSSL's legacy subject-name hash.
    return f"system/etc/security/cacerts/{cert_hash}.0", data


def host_fixture_spki(cert):
    """Pin the local Headscale transport certificate in host Chrome only."""
    public_key = subprocess.run(["openssl", "x509", "-in", str(cert), "-pubkey", "-noout"],
                                check=True, capture_output=True).stdout
    der = subprocess.run(["openssl", "pkey", "-pubin", "-outform", "DER"],
                         input=public_key, check=True, capture_output=True).stdout
    return base64.b64encode(hashlib.sha256(der).digest()).decode("ascii")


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
    p.add_argument("--client-src", type=Path, default=ROOT / "Podish.Browser/frontend/src",
                   help="matching frontend source for a historical publish (not the compiled assets)")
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
                   help="append the WebView provider, Browser2 and a product permission file that no "
                        "longer removes android.software.webview (both are required)")
    p.add_argument("--hwc-so", type=Path, default=HWC_SO,
                   help="built Wayland HWC HAL to inject at /vendor/lib64/hw/hwcomposer.podish.so")
    p.add_argument("--webview-provider", type=Path, default=WEBVIEW_PROVIDER,
                   help="provider tree from android/extract-webview-provider.py")
    p.add_argument("--site2", default=SITE2,
                   help="second public site; the default origin is unreachable from some exit networks")
    p.add_argument("--site1", default=SITE1,
                   help="first navigation target (use Apple directly to test Apple-first)")
    p.add_argument("--cold-webview", action="store_true",
                   help="do not start WebView on about:blank before site 1")
    p.add_argument("--first-only", action="store_true",
                   help="capture site 1 without any retry or later navigation")
    p.add_argument("--https-fixture-ca", type=Path,
                   help="test CA from https_fixture.py; only for --first-only to an isolated tailnet peer")
    p.add_argument("--dns-peer-name", default="",
                   help="MagicDNS name resolved in the guest (short or FQDN)")
    p.add_argument("--peer-url", default="",
                   help="tailnet HTTP URL opened as a third site; the fixture logs the request it receives")
    p.add_argument("--http-ip-url", default="",
                   help="public http:// IP-literal URL opened after site 1 is retried; separates the "
                        "app's TCP/HTTP path from TLS and from name resolution")
    p.add_argument("--hw-timeout-multiplier", type=int, default=5,
                   help="ro.hw_timeout_multiplier for the diagnostic boot (0 keeps the image default)")
    p.add_argument("--host-log", type=Path)
    p.add_argument("--exit-pid-file", type=Path)
    p.add_argument("--chrome", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
    p.add_argument("--timeout", type=int, default=1200)
    a = p.parse_args()
    if a.first_only and (a.kill_exit_mid_run or a.peer_url or a.http_ip_url or a.display_only):
        p.error("--first-only is incompatible with later-site/control or display-only probes")
    if a.https_fixture_ca:
        try:
            target = urlsplit(a.site1)
            target_port = target.port
        except ValueError as error:
            p.error(str(error))
        if (not a.first_only or target.scheme != "https" or target.username is not None
                or target.password is not None or target_port not in (None, 443)):
            p.error("--https-fixture-ca requires --first-only with a credential-free HTTPS URL on port 443")
        try:
            fixture_san(target.hostname or "")
        except ValueError as error:
            p.error(str(error))
    if a.http_ip_url:
        # The cleartext control is only a control if it cannot silently become
        # something else: it must be plain http to an IPv4 literal on port 80,
        # so no redirect hop, proxy setting or name resolution is involved.
        parsed = urlsplit(a.http_ip_url)
        detail = None
        if parsed.scheme != "http":
            detail = "the scheme must be http://"
        elif parsed.port not in (None, 80):
            detail = "the port must be 80"
        else:
            try:
                IPv4Address(parsed.hostname or "")
            except ValueError:
                detail = "the host must be an IPv4 literal"
        if detail:
            p.error(f"--http-ip-url {a.http_ip_url!r} is not a valid cleartext control: {detail}")
    if not a.display_only and not a.exit_stable_id:
        p.error("--exit-stable-id is required unless --display-only")
    if a.kill_exit_mid_run and a.display_only:
        p.error("--kill-exit-mid-run has no exit daemon to kill in --display-only")
    a.out.mkdir(parents=True, exist_ok=False, mode=0o700)
    for required, hint in ((a.hwc_so, "build it with android/build-wayland-hwc.sh"),
                           (a.webview_provider if a.with_webview else None,
                            "run android/extract-webview-provider.py on the Native rootfs tar")):
        if required is not None and not required.exists():
            p.error(f"missing {required}: {hint}")
    fixture, overlay = make_fixture(a.android_image, a.out, a.with_webview, a.hw_timeout_multiplier,
                                    a.display_only, a.hwc_so, a.webview_provider, a.peer_url,
                                    a.http_ip_url, a.site2, a.dns_peer_name, a.site1,
                                    a.cold_webview, a.first_only, a.https_fixture_ca)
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

    routes = make_static_routes(fixture, a.wwwroot, a.client_src)

    class Handler(CoopCoepHandler):
        def translate_path(self, raw):
            return routes.translate(self, raw)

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

    result = {"mode": a.mode, "withWebview": a.with_webview,
              "sites": [] if a.display_only else ([a.site1] if a.first_only else
                       [x for x in (a.site1, a.site2, a.peer_url) if x]),
              "coldWebView": a.cold_webview, "firstOnly": a.first_only,
              "displayOnly": a.display_only, "query": a.query, "image": str(a.android_image),
              "overlay": overlay, "shots": [], "clientSrc": str(a.client_src),
              "clientSha256": hashlib.sha256((a.client_src / "worker-client.js").read_bytes()).hexdigest()}
    with ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Handler, directory=str(a.wwwroot))) as server, \
            sync_playwright() as pw:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        # The non-public Headscale fixture is verified by Python above and
        # pinned by SPKI in the ephemeral host Chrome context. Do not disable
        # certificate checking for unrelated host sites or for guest WebView.
        chrome_args = [] if a.display_only else [
            "--ignore-certificate-errors-spki-list=" + host_fixture_spki(STATE / "cert.pem")]
        browser = pw.chromium.launch(executable_path=a.chrome, args=chrome_args)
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
        last_focus = ""

        def shoot(tag):
            """Capture the canvas and record what the guest was focused on.

            A png only says the compositor had a surface. Pairing it with the
            last focus line and a per-tag detail entry is what lets a later
            reader tell a WebView page from a Launcher frame, and a failed
            capture is recorded instead of printed and forgotten.
            """
            name = a.out / f"{tag}.png"
            try:
                page.locator("canvas").screenshot(path=name, timeout=15000)
            except Exception as error:
                result.setdefault("shotFailures", []).append({"tag": tag, "error": str(error)})
                print("SHOT FAILED", tag, error, flush=True)
                return
            shots.append(name.name)
            result["shots"].append(name.name)
            result.setdefault("shotDetails", []).append({
                "tag": tag, "file": name.name,
                "seconds": round(time.monotonic() - started, 1),
                "focus": last_focus,
                "focusWebView": "WebViewBrowserActivity" in last_focus,
            })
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
            am1 = am2 = am3 = None
            last_canvas = 0.0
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
                    if "FOCUS" in line and "window=" in line:
                        last_focus = line
                    if "AM1_BEGIN" in line and am1 is None:
                        am1 = time.monotonic()
                        last_focus = ""
                        # A cold WebView in this guest needs well over a minute
                        # before it can paint, so keep observing past the first
                        # ten seconds instead of only capturing the splash.
                        schedule = [(am1 + d, f"site1-{int(d)}s") for d in (3, 20, 45, 75, 105, 150)]
                    if "RETRY_BEGIN" in line:
                        # A shot after the next intent cannot be attributed to
                        # the previous navigation (especially site1-105/150s).
                        schedule.clear()
                        last_focus = ""
                        now0 = time.monotonic()
                        schedule += [(now0 + d, f"retry-{int(d)}s") for d in (10, 30, 55)]
                    if "RETRY2_BEGIN" in line:
                        schedule.clear()
                        last_focus = ""
                        now0 = time.monotonic()
                        schedule += [(now0 + d, f"retry2-{int(d)}s") for d in (10, 30, 55)]
                    if "IPHTTP_BEGIN" in line:
                        schedule.clear()
                        last_focus = ""
                        now0 = time.monotonic()
                        schedule += [(now0 + d, f"iphttp-{int(d)}s") for d in (10, 30)]
                    if "AM2_BEGIN" in line and am2 is None:
                        schedule.clear()
                        last_focus = ""
                        am2 = time.monotonic()
                        schedule += [(am2 + d, f"site2-{int(d)}s") for d in (3, 20, 45)]
                    if "AM3_BEGIN" in line and am3 is None:
                        schedule.clear()
                        last_focus = ""
                        am3 = time.monotonic()
                        schedule += [(am3 + d, f"site3-{int(d)}s") for d in (10, 30, 50)]
                    if a.first_only and "STAGE1_DONE" in line and "site1-final.png" not in shots:
                        shoot("site1-final")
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
                # A single presented frame is reported once by design, so a
                # still canvas must be sampled over time: an unchanged uniform
                # canvas is a blank desktop, not a rendering success.
                if now - last_canvas >= 5:
                    last_canvas = now
                    try:
                        sample = page.evaluate("window.canvasStats()")
                    except Exception:
                        sample = None
                    if sample:
                        series = result.setdefault("canvasSeries", [])
                        if len(series) < 400:
                            series.append({"seconds": round(now - started, 1), **sample})
                page.wait_for_timeout(1000)
            e = page.evaluate("window.evidence")
            kmsg = [redact(x, auth) for x in e["kmsg"]]
            def first(sub):
                return next((x for x in kmsg if sub in x), "")

            def field(prefix, name):
                return next((x.split(f"{name}:", 1)[1].strip()
                             for x in kmsg if f"{prefix}|{name}:" in x), None)

            def attempt(name, prefix, focus_tag, err_tag, url, shot_prefix):
                total = field(prefix, "TotalTime")
                focus = first(f"{focus_tag} window=") if focus_tag else ""
                codes = first(f"{err_tag}_CODES=")
                count = first(f"{err_tag}_COUNT=")
                count_text = count.split("=", 1)[1] if count else ""
                return {
                    "name": name,
                    "url": url,
                    "status": field(prefix, "Status"),
                    "totalTimeMs": int(total) if total and total.isdigit() else None,
                    "focus": focus,
                    "focusWebView": "WebViewBrowserActivity" in focus,
                    "errorCodes": codes.split("=", 1)[1] if codes else "",
                    "errCount": int(count_text) if count_text.isdigit() else None,
                    "shots": [d["tag"] for d in result.get("shotDetails", [])
                              if d["tag"].startswith(shot_prefix)],
                }

            if not a.display_only:
                # `sites` above lists the first attempt at each origin; these
                # entries keep the retries distinguishable from it in the JSON.
                result["sitesAreFirstAttempts"] = True
                result["attempts"] = [
                    attempt("example-first" if a.site1 == SITE1 else "site1-first",
                            "AM1", "FOCUS1", "ERR1", a.site1, "site1-"),
                    attempt("example-retry" if a.site1 == SITE1 else "site1-retry",
                            "RETRY", "RETRY_FOCUS", "RETRY_ERR", a.site1, "retry-"),
                    attempt("site2-first", "AM2", "FOCUS2", "ERR2", a.site2, "site2-"),
                    attempt("site2-retry", "RETRY2", "RETRY2_FOCUS", "RETRY2_ERR", a.site2, "retry2-"),
                    attempt("peer", "AM3", "FOCUS3", "ERR3", a.peer_url, "site3-"),
                ] + ([attempt("http-ip", "IPHTTP", "", "IPHTTP_ERR", a.http_ip_url, "iphttp-")]
                     if a.http_ip_url else [])
                result["attempts"] = [x for x in result["attempts"] if x["url"]]
                if a.first_only:
                    result["attempts"] = result["attempts"][:1]
                prewarm_line = first("PREWARM_FOCUS")
                result["prewarm"] = prewarm_line or None
                result["pageConclusionValid"] = ("WebViewBrowserActivity" in first("FOCUS1 window=")
                                                 if a.cold_webview else "warm=1" in prewarm_line)
                if not result["pageConclusionValid"]:
                    print("PAGE CONCLUSION INVALID: the WebView client was not focused "
                          "after the first launch/warm-up", flush=True)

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
            else:
                try:
                    result["canvasStats"] = page.evaluate("window.canvasStats()")
                except Exception as error:
                    result["canvasStats"] = {"error": str(error)}
            (a.out / "guest.txt").write_text("\n".join(kmsg) + "\n" + result["guestOutput"])
            (a.out / "worker-logs.txt").write_text("\n".join(e.get("allLogs", [])) + "\n")
            profile = e.get("networkProfile", [])
            result["networkProfileEvents"] = len(profile)
            if profile:
                log = a.out / "network-profile.txt"
                payload = ("\n".join(profile) + "\n").encode()
                log.write_bytes(payload)
                result["networkProfileSha256"] = hashlib.sha256(payload).hexdigest()
            result["guestKmsgForwarded"] = sum(1 for x in e.get("allLogs", []) if "guest kmsg" in x)
            if a.host_log:
                forwards = [x for x in host_since(a.host_log, host_offset).splitlines()
                            if "forwarding incoming connection" in x or "startPacketCopy" in x]
                result["hostForward"] = forwards
            # Preserve the guest/navigation evidence even when a historical
            # publish lacks a compatible display diagnostic RPC.
            (a.out / "result.json").write_text(json.dumps(result, indent=2) + "\n")
            try:
                diagnostics = page.evaluate("""() => Promise.race([
                    window.displayDiagnostics(),
                    new Promise(resolve => setTimeout(() => resolve({error: "display diagnostic timeout"}), 5000))
                ])""")
                result["displayDiagnostics"] = diagnostics
                if isinstance(diagnostics, dict) and "error" not in diagnostics:
                    if diagnostics.get("frames", 0) == 0:
                        print("DISPLAY DIAG: the compositor presented no frame; "
                              f"waylandClients={diagnostics.get('waylandClients')} "
                              f"socket={diagnostics.get('waylandSocket')}", flush=True)
                    elif diagnostics.get("waylandClients", 0) == 0:
                        print("DISPLAY DIAG: frames appeared without an accepted Wayland client", flush=True)
                    else:
                        print("DISPLAY DIAG:", json.dumps(diagnostics, sort_keys=True), flush=True)
            except Exception as error:
                result["displayDiagnostics"] = {"error": str(error)}
                print("DISPLAY DIAG failed", error, flush=True)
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
