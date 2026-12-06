#!/usr/bin/env python3
"""Normal signed synthetic Activity on the existing disposable native fixture."""
import argparse
import os
from pathlib import Path
import subprocess
import sys
import time
from android_probe_apk import build_probe

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "android/games"))
from native_launch import prepare, command
from run import guest_script, stop, read, write_json, digest

PKG = "org.podish.tests.glyph"
ACTIVITY = PKG + ".AndroidBitmapGlyphProbe"


def main():
    p = argparse.ArgumentParser(description=__doc__)
    for name in ("out","sdk","fixture","cli","dotnet","compositor","angle-dir","zink-library","zink-driver"):
        p.add_argument("--"+name, type=lambda s:Path(s).expanduser().resolve(), required=name not in ("angle-dir","zink-library","zink-driver"))
    p.add_argument("--backend", choices=("native-angle","native-zink"), required=True)
    a = p.parse_args()
    if a.backend == "native-angle" and not a.angle_dir or a.backend == "native-zink" and not (a.zink_library and a.zink_driver):
        p.error("Backend libraries required")
    if a.out.is_relative_to(HERE.parents[1]):
        p.error("Use a new external artifact directory")
    a.out.mkdir(parents=True)
    apk = build_probe(a.out, a.sdk, PKG, ACTIVITY, HERE / "AndroidBitmapGlyphProbe.java", "glyph-probe.apk")
    script = guest_script({"package":PKG,"activity":ACTIVITY}, a.backend, observe_seconds=15)
    script = script.replace("emit DONE", """timeout 15 logcat -d -v brief -s PodishGlyphProbe:V
emit DONE""")
    state, trial, volumes = prepare(a.fixture, a.out/"trial", apk, script)
    cmd = [str(a.dotnet), *command(a.cli, trial, volumes, a.compositor)]
    env = {k:v for k,v in os.environ.items() if not k.startswith("PODISH_")}
    env.update(DOTNET_ROOT=str(a.dotnet.parent), PODISH_SHARED_GPU="1",
               PODISH_HOST_GL_ANDROID_READER="1")
    if a.backend == "native-angle":
        env.update(PODISH_HOST_GL_BACKEND="angle", PODISH_ANGLE_DIR=str(a.angle_dir))
    else:
        env.update(PODISH_HOST_GL_BACKEND="zink", PODISH_HOST_ZINK_LIBRARY=str(a.zink_library),
                   PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY=str(a.zink_driver))
    write_json(a.out/"config.json", {"backend":a.backend,"command":cmd,"apk_sha256":digest(apk),
                                    "guest_script_sha256":digest(trial/"output/home-probe.sh")})
    with (a.out/"boot.log").open("w") as f:
        proc=subprocess.Popen(cmd, cwd=state, env=env, stdout=f, stderr=subprocess.STDOUT, start_new_session=True)
        try:
            deadline=time.monotonic()+480
            while proc.poll() is None and time.monotonic()<deadline:
                r=read(trial/"output/runner.log")
                if "GAME_ADMISSION DONE" in r or "GAME_ADMISSION INSTALL_RC=1" in r:
                    break
                time.sleep(2)
            result=read(trial/"output/runner.log")
            early_exit=proc.poll()
        finally:
            stop(proc)
    if early_exit is not None or "GAME_ADMISSION DONE" not in result:
        print("BLOCKED: guest probe did not complete; see raw logs")
        return 1
    passed="PROBE_PASS: actual Android bitmap glyph GLES2 mipmapped upload and draw" in result and "PROBE_FAIL" not in result
    print("PASS" if passed else "FAIL" , "actual synthetic Activity glyph probe; see runner.log")
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
