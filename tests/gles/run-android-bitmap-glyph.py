#!/usr/bin/env python3
"""Normal signed synthetic Activity on the existing disposable native fixture."""
import argparse
import os
from pathlib import Path
import subprocess
import sys
import time
import zipfile

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "android/games"))
from native_launch import prepare, command
from run import guest_script, stop, read, write_json, digest

PKG = "org.podish.tests.glyph"
ACTIVITY = PKG + ".AndroidBitmapGlyphProbe"


def build(out, sdk):
    work = out / "build"
    work.mkdir()
    classes = work / "classes"
    classes.mkdir()
    jar = sdk / "platforms/android-33/android.jar"
    bt = sdk / "build-tools/35.0.0"
    manifest = work / "AndroidManifest.xml"
    manifest.write_text(f'''<manifest xmlns:android="http://schemas.android.com/apk/res/android" package="{PKG}">
      <uses-sdk android:minSdkVersion="33" android:targetSdkVersion="33"/>
      <application android:label="Synthetic glyph probe">
        <activity android:name=".{ACTIVITY.rsplit(".",1)[1]}" android:exported="true"/>
      </application>
    </manifest>''')
    def run(*argv):
        subprocess.run(list(map(str, argv)), check=True, timeout=60)
    run("javac", "-source", "8", "-target", "8", "-cp", jar, "-d", classes,
        HERE / "AndroidBitmapGlyphProbe.java")
    run(bt / "d8", "--lib", jar, "--min-api", "33", "--output", work,
        classes / PKG.replace(".", "/") / "AndroidBitmapGlyphProbe.class")
    unsigned = work / "unsigned.apk"
    run(bt / "aapt2", "link", "-I", jar, "--manifest", manifest, "-o", unsigned)
    with zipfile.ZipFile(unsigned, "a") as z:
        z.write(work / "classes.dex", "classes.dex")
    aligned = work / "aligned.apk"
    run(bt / "zipalign", "-f", "4", unsigned, aligned)
    key = work / "test.keystore"
    # Disposable synthetic test identity, never a user/account key.
    run("keytool", "-genkeypair", "-keystore", key, "-storepass", "android",
        "-keypass", "android", "-alias", "test", "-keyalg", "RSA", "-keysize", "2048",
        "-validity", "30", "-dname", "CN=Synthetic Podish test")
    apk = out / "glyph-probe.apk"
    run(bt / "apksigner", "sign", "--ks", key, "--ks-pass", "pass:android",
        "--key-pass", "pass:android", "--out", apk, aligned)
    run(bt / "apksigner", "verify", "--min-sdk-version", "33", "--max-sdk-version", "33", apk)
    return apk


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
    apk = build(a.out, a.sdk)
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
