#!/usr/bin/env python3
"""Export the pinned official Godot demo in two isolated Android variants.

No existing editor profile, signing identity, device, or game save is used.
The downloaded source and archives must be the fixed versions in games.json.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tarfile
import zipfile

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
GAMES = {g["id"]: g for g in json.loads((HERE / "games.json").read_text())["games"]
         if g["id"] in ("godot-squash", "godot-tps")}
SEED = 49301
VERSION = "4.3-stable"
ACTIVITY = "com.godot.game.GodotApp"


def digest(path, algorithm="sha256"):
    with path.open("rb") as f:
        return hashlib.file_digest(f, algorithm).hexdigest()


def verify(path, expected, algorithm):
    if digest(path, algorithm) != expected:
        raise ValueError(f"Incorrect {algorithm} for {path.name}")


def run(command, log, env=None, timeout=180):
    with log.open("w") as output:
        subprocess.run([str(x) for x in command], stdout=output, stderr=subprocess.STDOUT,
                       timeout=timeout, check=True, env=env)


def replace_once(text, old, new):
    if text.count(old) != 1:
        raise ValueError(f"Expected one pinned source marker: {old!r}")
    return text.replace(old, new)


def prepare_project(game, archive, out, variant):
    tps = game["id"] == "godot-tps"
    slug = "tps" if tps else "squash"
    prefix = f"tps-demo-{game['demo_commit']}" if tps else f"godot-demo-projects-{game['demo_commit']}/{game['demo_path']}"
    with tarfile.open(archive) as source:
        source.extractall(out, members=(m for m in source if m.name == prefix or m.name.startswith(prefix + "/")), filter="data")
    project = out / prefix
    mobile = variant == "vulkan"
    renderer = "mobile" if mobile else "gl_compatibility"
    feature = "Mobile" if mobile else "GL Compatibility"
    configuration = project / "project.godot"
    original_feature = "4.3" if tps else "4.2"
    text = replace_once(configuration.read_text(), f'config/features=PackedStringArray("{original_feature}")',
                        f'config/features=PackedStringArray("4.3", "{feature}")')
    text = replace_once(text, "[rendering]\n", f'[rendering]\n\nrenderer/rendering_method="{renderer}"\n'
                        f'renderer/rendering_method.mobile="{renderer}"\n'
                        'textures/vram_compression/import_etc2_astc=true\n')
    if mobile:
        text = replace_once(text, "[rendering]\n", '[rendering]\n\nrendering_device/driver.android="vulkan"\n')
    if tps:
        # Both explicitly selected non-Forward+ variants lack FSR2.
        # Use a supported scaler instead of silently expecting Forward+
        # effects or letting the menu default override the renderer profile.
        text = replace_once(text, "scaling_3d/mode=2", "scaling_3d/mode=0")
        settings = project / "menu/settings.gd"
        settings.write_text(replace_once(settings.read_text(), "scale_filter = Viewport.SCALING_3D_MODE_FSR2,",
                                           "scale_filter = Viewport.SCALING_3D_MODE_BILINEAR,"))
    configuration.write_text(text)
    # This is the only gameplay change: the same seed for both exports.
    # A real RenderingDevice (null for GLES) and adapter API/version are
    # logged by the running engine, not inferred from project settings.
    guard = "not has_rd" if mobile else "has_rd"
    main = project / ("main/main.gd" if tps else "Main.gd")
    main_text = main.read_text()
    if tps:
        main_text = replace_once(main_text, "\trandomize()\n", "")
    main.write_text(replace_once(main_text, "func _ready():\n", f'''func _ready():
\tseed({SEED})
\tif OS.get_name() == "Android":
\t\tvar has_rd = RenderingServer.get_rendering_device() != null
\t\tprint("PODISH_GAME_RENDERER rd=", has_rd, " api=", RenderingServer.get_video_adapter_api_version(), " device=", RenderingServer.get_video_adapter_name())
\t\tif {guard}:
\t\t\tpush_error("PODISH_GAME_RENDERER_MISMATCH")
\t\t\tget_tree().quit(3)
\t\t\treturn
'''))
    package = f"org.podish.tests.{slug}.{variant}"
    display_name = "Godot TPS Test" if tps else "Squash the Creeps Test"
    (project / "export_presets.cfg").write_text(f'''[preset.0]

name="Android"
platform="Android"
runnable=true
export_filter="all_resources"
include_filter=""
exclude_filter=""
export_path=""
script_export_mode=2

[preset.0.options]

gradle_build/use_gradle_build=false
architectures/armeabi-v7a=false
architectures/arm64-v8a=true
architectures/x86=false
architectures/x86_64=false
version/code=1
version/name="{VERSION}"
package/unique_name="{package}"
package/name="{display_name}"
package/signed=true
screen/immersive_mode=true
''')
    return project, package, main


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--game",choices=GAMES,default="godot-squash")
    p.add_argument("--variant",action="append",choices=("gles","vulkan"),help="Default: both for Squash, GLES only for TPS")
    for name in ("engine", "templates", "source", "sdk", "java", "build-tools", "out"):
        p.add_argument("--" + name, type=lambda s: Path(s).expanduser().resolve(), required=True)
    a = p.parse_args()
    game = GAMES[a.game]
    slug = "tps" if a.game == "godot-tps" else "squash"
    requested = list(dict.fromkeys(a.variant or (["gles"] if slug == "tps" else ["gles", "vulkan"])))
    if a.out.is_relative_to(REPO):
        p.error("--out must be external")
    verify(a.engine, game["engine_macos_asset"]["sha512"], "sha512")
    verify(a.templates, game["export_templates"]["sha512"], "sha512")
    verify(a.source, game["demo_archive_sha256"], "sha256")
    a.out.mkdir(parents=True, exist_ok=False)
    subprocess.run(["ditto", "-x", "-k", str(a.engine), str(a.out)], check=True, timeout=120)
    (a.out / "_sc_").touch()
    binary = a.out / "Godot.app/Contents/MacOS/Godot"
    version = subprocess.check_output([str(binary), "--version"], text=True, timeout=30).strip()
    if version != "4.3.stable.official.77dcf97d8":
        raise ValueError(f"Unexpected Godot version {version}")
    editor = a.out / "editor_data"
    template_dir = editor / "export_templates/4.3.stable"
    template_dir.mkdir(parents=True)
    with zipfile.ZipFile(a.templates) as source:
        if source.read("templates/version.txt").strip() != b"4.3.stable":
            raise ValueError("Incorrect template version")
        for name in ("android_debug.apk", "android_release.apk"):
            with source.open("templates/" + name) as stream, (template_dir / name).open("wb") as target:
                shutil.copyfileobj(stream, target)
    signing = editor / "keystores/debug.keystore"
    signing.parent.mkdir()
    # Public test-only signing password, unique local certificate, never a user identity.
    run([a.java / "bin/keytool", "-genkeypair", "-keystore", signing, "-alias", "androiddebugkey",
         "-keyalg", "RSA", "-keysize", "2048", "-validity", "3650", "-storepass", "android",
         "-keypass", "android", "-dname", "CN=Podish Game Test, O=Local Test, C=US"], a.out / "keytool.log")
    (editor / "editor_settings-4.3.tres").write_text(
        '[gd_resource type="EditorSettings" format=3]\n\n[resource]\n'
        f'export/android/java_sdk_path = {json.dumps(str(a.java))}\n'
        f'export/android/android_sdk_path = {json.dumps(str(a.sdk))}\n'
        f'export/android/debug_keystore = {json.dumps(str(signing))}\n'
        'export/android/debug_keystore_user = "androiddebugkey"\n'
        'export/android/debug_keystore_pass = "android"\n'
        'export/android/shutdown_adb_on_exit = false\n')
    env = os.environ.copy()
    # Export only. Do not connect to the user's existing adb daemon.
    env["ADB_SERVER_SOCKET"] = "tcp:127.0.0.1:1"
    env["JAVA_HOME"] = str(a.java)
    variants = []
    for variant in requested:
        project, package, main_script = prepare_project(game, a.source, a.out / variant, variant)
        # First editor scan can attempt to load resources before import has
        # completed. Require a second clean import and successful export.
        run([binary, "--headless", "--editor", "--path", project, "--import", "--quit"],
            a.out / f"{variant}-import-initial.log", env, timeout=600 if slug == "tps" else 180)
        log = a.out / f"{variant}-import.log"
        run([binary, "--headless", "--editor", "--path", project, "--import", "--quit"], log, env, timeout=600 if slug == "tps" else 180)
        if "ERROR:" in log.read_text(errors="replace"):
            raise ValueError(f"Resource import errors in {log}")
        apk = a.out / f"{slug}-{variant}.apk"
        run([binary, "--headless", "--path", project, "--export-debug", "Android", apk],
            a.out / f"{variant}-export.log", env, timeout=600 if slug == "tps" else 180)
        sig = a.out / f"{variant}-signature.txt"
        badging = a.out / f"{variant}-badging.txt"
        run([a.build_tools / "apksigner", "verify", "--min-sdk-version", "33", "--max-sdk-version", "33",
             "--print-certs", apk], sig, env)
        run([a.build_tools / "aapt2", "dump", "badging", apk], badging, env)
        fingerprint = re.search(r"certificate SHA-256 digest: ([0-9a-f]{64})", sig.read_text())
        if not fingerprint:
            raise ValueError("Missing local test signer")
        metadata = badging.read_text()
        for expected in (f"name='{package}'", f"versionName='{VERSION}'",
                         f"launchable-activity: name='{ACTIVITY}'", "native-code: 'arm64-v8a'"):
            if expected not in metadata:
                raise ValueError(f"Missing {expected}")
        if int(re.search(r"^minSdkVersion:'(\d+)'", metadata, re.M)[1]) > 33:
            raise ValueError("Minimum SDK exceeds API 33")
        variants.append({"variant": variant, "package": package, "activity": ACTIVITY,
                         "version": VERSION, "asset": apk.name, "sha256": digest(apk),
                         "signer_sha256": fingerprint[1],
                         "project_sha256": digest(project / "project.godot"),
                         "main_script_sha256": digest(main_script),
                         "status": "APK_PREFLIGHT_PASS_NOT_RUNTIME",
                         **({"settings_script_sha256": digest(project / "menu/settings.gd")} if slug == "tps" else {})})
    (a.out / "export-manifest.json").write_text(json.dumps({
        "schema": 1, "game": game["id"], "engine": version,
        "engine_sha512": game["engine_macos_asset"]["sha512"],
        "templates_sha512": game["export_templates"]["sha512"],
        "demo_commit": game["demo_commit"], "demo_archive_sha256": game["demo_archive_sha256"],
        "seed": SEED, "variants": variants, "export_script_sha256": digest(Path(__file__))
    }, indent=2) + "\n")
    print(a.out / "export-manifest.json")


if __name__ == "__main__":
    main()
