#!/system/bin/sh
# Run by the prepared fixture's podish_home_probe service.
exec >/podish-desktop/net-diag.log 2>&1
set -u
out=/podish-desktop

collect_network() {
    {
        echo "=== /sys/class/net ==="
        ls -la /sys/class/net /sys/devices/virtual/net
        for d in /sys/class/net/*; do
            echo "--- $d ---"
            for k in address ifindex mtu operstate flags type; do
                echo -n "$k="; cat "$d/$k"
            done
        done
        echo "=== /proc/net ==="
        cat /proc/net/dev /proc/net/route /proc/net/if_inet6
        echo "=== /etc/resolv.conf ==="
        cat /etc/resolv.conf
        echo "=== ip addr / route / rule ==="
        timeout 5 ip addr show
        timeout 5 ip route show table all
        timeout 5 ip rule show
    } > "$out/net-state.txt" 2>&1
    dump_status=0
    timeout 20 dumpsys connectivity > "$out/connectivity.txt" 2>&1 || {
        echo "DIAG_FAIL dumpsys connectivity"
        dump_status=1
    }
    timeout 20 dumpsys ethernet > "$out/ethernet.txt" 2>&1
    timeout 20 dumpsys dnsresolver > "$out/dnsresolver.txt" 2>&1
    timeout 20 dumpsys netd > "$out/netd.txt" 2>&1
    timeout 20 dumpsys network_stack > "$out/network_stack_after.txt" 2>&1
    # The fixture already streams live logcat to logcat.txt. Use a distinct
    # file for the final timestamped snapshot to avoid competing writers.
    timeout 20 logcat -d -v time > "$out/logcat-final.txt" 2>&1 || {
        echo "DIAG_FAIL logcat"
        dump_status=1
    }
    return "$dump_status"
}

finish() {
    code=$1
    collect_network || code=1
    echo "DIAG_COMPLETE exit=$code"
    echo "$code" > "$out/probe.exit.tmp"
    mv "$out/probe.exit.tmp" "$out/probe.exit"
    exit "$code"
}

fail() {
    echo "DIAG_FAIL $*"
    finish 1
}

ready=false
for i in $(seq 1 120); do
    if [ "$(getprop sys.boot_completed)" = 1 ] &&
        [ "$(timeout 8 am get-started-user-state 0)" = RUNNING_UNLOCKED ]; then
        ready=true
        break
    fi
    sleep 2
done
$ready || fail boot_or_unlock
echo DIAG_BOOT_READY

timeout 10 input keyevent KEYCODE_WAKEUP
timeout 10 wm dismiss-keyguard

browser() {
    number=$1
    url=$2
    echo "=== TRY BROWSER2 $url ==="
    timeout 60 am start -W --user 0 -a android.intent.action.VIEW -d "$url" \
        -n org.chromium.webview_shell/.WebViewBrowserActivity > "$out/browser-start-$number.txt" 2>&1 ||
        fail "WebView start $url"
    cat "$out/browser-start-$number.txt"
    grep -q '^Status: ok' "$out/browser-start-$number.txt" || fail "WebView activity $url"
    sleep 20
    echo "BROWSER_CAPTURE $number"
    # Do not navigate away while the host is capturing this page. The host
    # also acknowledges in --no-capture mode.
    for i in $(seq 1 35); do
        [ -f "$out/capture-$number.ack" ] && break
        sleep 1
    done
    [ -f "$out/capture-$number.ack" ] || fail "capture acknowledgement $number"
    timeout 8 dumpsys window | grep -F mCurrentFocus
    timeout 15 uiautomator dump "$out/browser-window-$number.xml"
}

browser 1 https://example.com/
browser 2 https://www.google.com/
finish 0
