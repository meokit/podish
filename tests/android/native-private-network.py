#!/usr/bin/env python3
"""Run the Native Android 13 private-network regression on a fresh fixture clone."""

import argparse
import json
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import time

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
sys.path.insert(0, str(HERE / "games"))
from native_launch import prepare, command
from run import native_window_capture, stop, valid_png


def read(path):
    return path.read_text(errors="replace") if path.is_file() else ""


def network_checks(connectivity, logcat):
    """Use the active default network, not a hard-coded Android network ID."""
    checks = []

    def check(name, passed, observed):
        checks.append(dict(name=name, passed=bool(passed), observed=observed))

    default = re.search(r"^Active default network:\s*(\d+)\s*$", connectivity, re.M)
    net_id = default[1] if default else None
    agent = next((line for line in connectivity.splitlines()
                  if net_id and f"NetworkAgentInfo{{network{{{net_id}}}" in line), "")
    interface = re.search(r"InterfaceName:\s*(\S+)", agent)
    transport = re.search(r"Transports:\s*(\S+)", agent)
    caps = re.search(r"Capabilities:\s*(\S+)", agent)
    addresses = re.search(r"LinkAddresses:\s*\[([^\]]*)\]", agent)
    routes = re.search(r"Routes:\s*\[([^\]]*)\]", agent)
    dns = re.search(r"DnsAddresses:\s*\[([^\]]*)\]", agent)

    check("active default Ethernet network",
          net_id and interface and interface[1] == "eth0" and transport
          and "ETHERNET" in transport[1].split("&") and "Ethernet CONNECTED" in agent,
          f"id={net_id or 'missing'}, interface={interface[1] if interface else 'missing'}, "
          f"transport={transport[1] if transport else 'missing'}")
    check("VALIDATED capability", caps and "VALIDATED" in caps[1].split("&"),
          f"id={net_id or 'missing'}, Capabilities: {caps[1] if caps else 'missing'}")
    check("eth0 address", interface and interface[1] == "eth0" and addresses
          and "10.88.0.2/24" in re.split(r"[\s,]+", addresses[1].strip()),
          addresses[1].strip() if addresses else "missing")
    check("default route", routes and re.search(r"\b0\.0\.0\.0/0\s*->\s*10\.88\.0\.1\s+eth0\b", routes[1]),
          routes[1].strip() if routes else "missing")
    check("DNS servers", dns and dns[1].strip(), dns[1].strip() if dns else "missing")

    monitor = [line for line in logcat.splitlines()
               if net_id and re.search(rf"\bD/NetworkMonitor/{net_id}\(", line)]
    for probe, success in (("DNS", r"\bOK\b"), ("HTTP", r"\bret=204\b"), ("HTTPS", r"\bret=204\b")):
        lines = [line.split(" request=", 1)[0] for line in monitor if f"PROBE_{probe} " in line]
        passing = [line for line in lines if re.search(success, line)]
        check(f"PROBE_{probe}", passing, " | ".join(passing or lines[-3:]) or "no matching probe")
    # The optional ConnectivityPacketTracker creates AF_PACKET/SOCK_RAW
    # sockets (not Internet TCP/UDP sockets). This diagnostic facility is
    # not implemented by Native and is outside the provisioning gate.
    packet_tracker = re.compile(
        r"\bE/ConnectivityPacketTracker\.eth0\(\s*\d+\): "
        r"android\.system\.ErrnoException: socket failed: EAFNOSUPPORT\b")
    known = [line for line in logcat.splitlines() if packet_tracker.search(line)]
    errors = [line for line in logcat.splitlines()
              if ("EAFNOSUPPORT" in line and not packet_tracker.search(line)) or
              (net_id and f"[{net_id} ETHERNET] validation failed" in line)]
    check("no Ethernet validation failed / unexpected EAFNOSUPPORT", logcat and not errors,
          " | ".join(errors[:3]) if errors else "none" if logcat else "logcat missing")
    check("known optional AF_PACKET diagnostic", logcat,
          f"{len(known)} occurrence(s): " + " | ".join(known[:3]) if known else "none")
    return checks


def path_arg(value):
    return Path(value).expanduser().resolve()


def require_path(path, label, *, directory=False, executable=False):
    if path is None or not (path.is_dir() if directory else path.is_file()):
        raise ValueError(f"missing {label}: {path or '(not supplied)'}")
    if executable and not os.access(path, os.X_OK):
        raise ValueError(f"{label} is not executable: {path}")


def preflight(args):
    require_path(args.fixture, "--fixture", directory=True)
    for name in ("android-state/.fiberpod/oci", "android-trial/fuse-connections",
                 "android-trial/services"):
        require_path(args.fixture / name, f"fixture {name}", directory=True)
    for name in ("android-trial/init", "android-trial/init.rc", "android-trial/boringssl.rc",
                 "android-trial/services/volumes.txt"):
        require_path(args.fixture / name, f"fixture {name}")
    if "/podish-desktop/home-probe.sh" not in read(args.fixture / "android-trial/init.rc"):
        raise ValueError("fixture init.rc does not start the Native home-probe.sh service")
    require_path(args.apk, "--apk")
    require_path(args.compositor, "--compositor framework binary")
    require_path(args.angle_dir, "--angle-dir", directory=True)
    for name in ("libEGL.dylib", "libGLESv2.dylib"):
        require_path(args.angle_dir / name, f"ANGLE {name}")
    require_path(args.dotnet, "dotnet (--dotnet or PATH)", executable=True)
    if not args.no_capture:
        require_path(args.window_finder, "--window-finder", executable=True)
        if not shutil.which("screencapture"):
            raise ValueError("missing macOS screencapture; use --no-capture to skip screenshots")
    if args.cli:
        require_path(args.cli / "Podish.Cli.dll", "--cli/Podish.Cli.dll")
    if args.out == args.fixture or args.fixture in args.out.parents:
        raise ValueError("--out must be outside the source fixture")
    if args.out.exists() and (not args.out.is_dir() or any(args.out.iterdir())):
        raise ValueError(f"--out must be new or empty (never overwrite a previous run): {args.out}")


def run_trial(args, checks):
    out = args.out
    trial_root = out / "trial"
    guest_output = trial_root / "android-trial/output"
    engine_log = trial_root / "android-trial/engine.log"
    proc = None

    def check(name, passed, observed):
        checks.append(dict(name=name, passed=bool(passed), observed=str(observed)))

    env = {key: value for key, value in os.environ.items() if not key.startswith("PODISH_")}
    env.update(DOTNET_ROOT=str(args.dotnet.parent),
               PODISH_SHARED_GPU="1", PODISH_HOST_GL_ANDROID_READER="1",
               PODISH_HOST_GL_BACKEND="angle", PODISH_ANGLE_DIR=str(args.angle_dir),
               PODISH_ANDROID_STRICT_IDENTITY_CAPS="1")
    env["PATH"] = str(args.dotnet.parent) + os.pathsep + env.get("PATH", "")
    try:
        cli = args.cli or out / "cli"
        if args.publish:
            publish = [str(args.dotnet), "publish", "Podish.Cli/Podish.Cli.csproj",
                       "-c", "Release", "-o", str(cli), "-p:FiberGuestI386=false",
                       "-p:FibercpuBakingPreset=3m", "-p:AArch64Jit=ON"]
            print("Publishing Native AArch64 JIT CLI; see publish.log", flush=True)
            with (out / "publish.log").open("w") as log:
                subprocess.run(publish, cwd=REPO, env=env, stdout=log,
                               stderr=subprocess.STDOUT, check=True)
            require_path(cli / "Podish.Cli.dll", "published CLI")

        state, trial, volumes = prepare(args.fixture, trial_root, args.apk,
                                       read(HERE / "native-private-network-guest.sh"))
        # prepare() appends the game APK mount; the WebView is already in
        # the fixture. Preserve every original stock read-only mount.
        expected = ["--volume", f"{args.apk}:/system/etc/podish-game.apk:ro"]
        if volumes[-2:] != expected:
            raise ValueError("Unexpected Native prepare() APK mount")
        cmd = [str(args.dotnet), *command(cli / "Podish.Cli.dll", trial, volumes[:-2],
                                         args.compositor)]
        (out / "command.json").write_text(json.dumps(cmd, indent=2) + "\n")
        (out / "run-config.json").write_text(json.dumps({
            "fixture": str(args.fixture), "cwd": str(state), "timeout": args.timeout,
            "capture": not args.no_capture,
            "environment": {key: value for key, value in env.items() if key.startswith("PODISH_")},
        }, indent=2) + "\n")
        print(f"Booting Native private network; artifacts: {out}", flush=True)
        captures = {}
        boot_ready = False
        completion = None
        with (out / "boot.log").open("w") as log:
            proc = subprocess.Popen(cmd, cwd=state, env=env, stdout=log,
                                    stderr=subprocess.STDOUT, start_new_session=True)
            deadline = time.monotonic() + args.timeout
            try:
                while time.monotonic() < deadline:
                    progress = read(guest_output / "net-diag.log")
                    if not boot_ready and "DIAG_BOOT_READY" in progress.splitlines():
                        boot_ready = True
                        print("Guest boot completed; user 0 unlocked", flush=True)
                    for i in (1, 2):
                        if i in captures or f"BROWSER_CAPTURE {i}" not in progress.splitlines():
                            continue
                        if args.no_capture:
                            captures[i] = "skipped (--no-capture)"
                        else:
                            name = f"browser-{i}.png"
                            captured = native_window_capture(proc.pid, out, args.window_finder, name)
                            captures[i] = str(captured) if captured and valid_png(captured) else None
                        # The guest waits here so page 2 cannot race page 1's capture.
                        (guest_output / f"capture-{i}.ack").touch()
                    completion = read(guest_output / "probe.exit").strip()
                    if completion:
                        break
                    if proc.poll() is not None:
                        break
                    time.sleep(1)
                check("boot / user unlocked", boot_ready, "DIAG_BOOT_READY" if boot_ready else "not observed")
                guest_failure = " | ".join(line for line in progress.splitlines()
                                            if line.startswith("DIAG_FAIL "))
                if completion:
                    observed = f"probe.exit={completion}"
                elif proc.poll() is not None:
                    observed = f"CLI exited {proc.returncode}"
                else:
                    observed = f"timeout after {args.timeout}s"
                if guest_failure:
                    observed += f"; {guest_failure}"
                check("guest diagnostic exit", completion == "0", observed)
                if completion == "0" and not args.no_capture:
                    captured = native_window_capture(proc.pid, out, args.window_finder, "browser-final.png")
                    check("final screenshot", captured and valid_png(captured),
                          str(captured) if captured else "capture failed; see capture-browser-final.log")
            finally:
                stop(proc)
                proc = None

        progress = read(guest_output / "net-diag.log")
        for i, url in ((1, "https://example.com/"), (2, "https://www.google.com/")):
            check(f"WebView {url} ready for capture", f"BROWSER_CAPTURE {i}" in progress.splitlines(),
                  f"BROWSER_CAPTURE {i}" if f"BROWSER_CAPTURE {i}" in progress.splitlines()
                  else "marker missing; see net-diag.log")
            check(f"WebView screenshot {i}", args.no_capture or bool(captures.get(i)),
                  "skipped (--no-capture)" if args.no_capture else
                  captures.get(i) or f"missing/invalid PNG; see capture-browser-{i}.log")
        connectivity = read(guest_output / "connectivity.txt")
        logcat = read(guest_output / "logcat-final.txt")
        check("final connectivity dump", connectivity, "connectivity.txt" if connectivity else "missing/empty")
        check("final logcat dump", logcat, "logcat-final.txt" if logcat else "missing/empty")
        checks.extend(network_checks(connectivity, logcat))
    finally:
        if proc is not None:
            stop(proc)
        # Always retain guest diagnostics and engine log, including failed boots.
        # Only the disposable clone is discarded by default.
        if guest_output.exists():
            shutil.copytree(guest_output, out / "guest")
        if engine_log.is_file():
            shutil.copy2(engine_log, out / "engine.log")
        if not args.keep_state and trial_root.exists():
            shutil.rmtree(trial_root)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--fixture", type=path_arg, required=True)
    parser.add_argument("--out", type=path_arg, required=True, help="new or empty artifact directory")
    cli = parser.add_mutually_exclusive_group(required=True)
    cli.add_argument("--cli", type=path_arg, help="directory containing a JIT-enabled Podish.Cli.dll")
    cli.add_argument("--publish", action="store_true", help="publish the Native JIT CLI into --out/cli")
    parser.add_argument("--dotnet", type=path_arg, default=shutil.which("dotnet"))
    parser.add_argument("--apk", type=path_arg, required=True, help="existing APK required by the shared fixture preparer (not mounted)")
    parser.add_argument("--compositor", type=path_arg, required=True, help="PodishCompositor framework executable")
    parser.add_argument("--angle-dir", type=path_arg, required=True, help="host ANGLE library directory")
    parser.add_argument("--window-finder", type=path_arg, help="compiled macOS surfaceflinger-window helper")
    parser.add_argument("--timeout", type=int, default=420, help="guest boot + diagnostic deadline in seconds")
    parser.add_argument("--keep-state", action="store_true", help="also retain the disposable trial clone")
    parser.add_argument("--no-capture", action="store_true", help="skip host window screenshots")
    args = parser.parse_args()
    if args.timeout <= 0:
        parser.error("--timeout must be positive")
    try:
        preflight(args)
        args.out.mkdir(parents=True, exist_ok=True)
    except (OSError, ValueError) as exc:
        parser.error(str(exc))

    # Treat termination like Ctrl-C so run_trial's finally stops the owned CLI.
    def interrupted(signum, frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, interrupted)
    start = time.monotonic()
    checks = []
    try:
        run_trial(args, checks)
    except (Exception, KeyboardInterrupt) as exc:
        checks.append(dict(name="runner", passed=False,
                           observed=str(exc) or type(exc).__name__))
    elapsed = round(time.monotonic() - start, 2)
    passed = bool(checks) and all(check["passed"] for check in checks)
    for check in checks:
        print(f"{'ok' if check['passed'] else 'FAIL':4}  {check['name']}  {check['observed']}")
    summary = {"passed": passed, "elapsed_seconds": elapsed, "checks": checks,
               "visual_review_required": not args.no_capture}
    (args.out / "summary.json").write_text(json.dumps(summary, indent=2) + "\n")
    print(f"{'PASS' if passed else 'FAIL'}  ({elapsed:.2f}s)  artifacts: {args.out}")
    if not args.no_capture:
        print("Review browser-1.png and browser-2.png for actual rendered page content.")
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
