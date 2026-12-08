"""Use the existing Browser runtime and prepared hardware-display image."""
import csv
import functools
import http.server
import os
import json
import re
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import threading
import time

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
sys.path.insert(0, str(REPO/"scripts"))
from serve_browserwasm import CoopCoepHandler
from system_modal import immersive_ok_target
from browser_geometry import BROWSER_WIDTH, BROWSER_HEIGHT, BROWSER_SIZE

def browser(args, game, out, cfg, guest, probe_prepare=None, probe_hook=None, app_seconds=420,
            probe_receive=None):
    from playwright.sync_api import sync_playwright
    import psutil
    for option in ("wwwroot", "base_image", "chrome"):
        if not getattr(args,option):
            raise ValueError(f"--{option.replace('_','-')} required")
    from run import CATALOG, digest, write_json
    # Clone runtime, but do not inherit prior game/image stores or user profiles.
    root=out/"wwwroot"
    root.mkdir()
    for child in args.wwwroot.iterdir():
        if child.name in ("_framework","angle-webgpu","assets") or child.is_file():
            if child.is_dir():
                shutil.copytree(child,root/child.name)
            else:
                shutil.copy2(child,root/child.name)
    if probe_prepare:
        # Synthetic diagnostic only: caller may instrument this private
        # copied publish. The normal real-game runner supplies no hook.
        probe_prepare(root, cfg)
    script=out/"home-probe.sh"
    script.write_text(guest)
    with tarfile.open(out/"game-overlay.tar","w") as tar:
        for path,name,mode in ((script,"podish-desktop/home-probe.sh",0o755),(args.apk,"system/etc/podish-game.apk",0o644)):
            info=tar.gettarinfo(str(path),arcname=name)
            info.uid=info.gid=0;info.uname=info.gname="root";info.mode=mode
            with path.open("rb") as stream:
                tar.addfile(info,stream)
    subprocess.run([sys.executable,str(REPO/"android/append-framework-overlay.py"),str(args.base_image),
                    str(out/"game-overlay.tar"),str(root/"game-image")],check=True,timeout=120)
    assets=[root/"index.html",root/"angle-webgpu/angle-webgpu.wasm"]+list((root/"_framework").glob("dotnet.native*.wasm"))
    cfg.update(runtime_sha256={str(p.relative_to(root)):digest(p) for p in assets if p.is_file()},
               guest_script_sha256=digest(script),browser_version=subprocess.check_output([str(args.chrome),"--version"],text=True).strip(),
               base_image=str(args.base_image),base_image_sha256=digest(args.base_image),
               prepared_image_sha256=digest(root/"game-image/image.json"),wwwroot=str(args.wwwroot),
               display="legacy ANGLE WebGPU hardware path",browser_runtime_options="rawwasm=1&angleWebGpu=1", browser_observation="requires guest kmsg logger (PodishBootProfile)", chrome_omit_default_args=["--use-angle"],
               guest_config_from_source=json.loads((REPO/"spec/android/device-v1.json").read_text()),
               comparable_to_native=False)
    write_json(out/"config.json",cfg)
    with (out/"http.log").open("w") as http_log, (out/"console.log").open("w") as console, (out/"host.csv").open("w") as host:
        class Handler(CoopCoepHandler):
            def log_message(self,format,*values):
                http_log.write(format%values+"\n"); http_log.flush()
            def do_POST(self):
                if probe_receive is None:
                    self.send_error(405)
                    return
                probe_receive(self,out)
        server=http.server.ThreadingHTTPServer(("127.0.0.1",0),functools.partial(Handler,directory=str(root)))
        thread=threading.Thread(target=server.serve_forever,daemon=True)
        thread.start()
        started=time.monotonic()
        deadline=started+(args.timeout or CATALOG["defaults"]["browser_boot_seconds"])
        markers=[]
        milestones={}
        captured_at={}
        modal_xml=[]
        reading_modal=False
        modal_ready=False
        modal_attempted=False
        first=False
        done=False
        phase="boot"
        renderer_failed=False
        images=[]
        host_writer=csv.writer(host)
        host_writer.writerow(["elapsed_seconds","chrome_processes","sum_cpu_seconds","sum_rss_bytes"])
        rootproc=psutil.Process(os.getpid())
        def log(message):
            console.write(f"T+{time.monotonic()-started:.3f} {message}\n")
            console.flush()
        def receive(msg):
            nonlocal first, done, renderer_failed, reading_modal, modal_ready
            value=msg.text
            log(value)
            if "ANGLE GPU display initialization failed" in value:
                renderer_failed=True
            if "Android displayed its first WebGPU client target" in value:
                first=True
            if "[guest kmsg]" in value:
                # Strip only the logger prefix, never promote browser/UI text into guest evidence.
                body=value.split("[guest kmsg]",1)[1].lstrip()
                markers.append(body)
                if body=="GAME_ADMISSION SYSTEM_MODAL_XML_BEGIN":
                    reading_modal=True
                elif body=="GAME_ADMISSION SYSTEM_MODAL_XML_END":
                    reading_modal=False
                    modal_ready=True
                elif reading_modal and body.startswith("GAME_ADMISSION SYSTEM_MODAL_NODE "):
                    node=body.removeprefix("GAME_ADMISSION SYSTEM_MODAL_NODE ")
                    if node.endswith(">"):
                        modal_xml.append(node if node.endswith("/>") else node[:-1]+"/>")
                for line in body.splitlines():
                    if line.startswith("GAME_ADMISSION ") and line not in milestones:
                        milestones[line]=round(time.monotonic()-started,3)
            if "GAME_ADMISSION DONE" in value:
                done=True
        try:
            with sync_playwright() as p:
                b=p.chromium.launch(executable_path=str(args.chrome),headless=True,
                                    ignore_default_args=["--use-angle"],
                                    args=["--disable-background-networking","--no-first-run"])
                try:
                    page=b.new_page(viewport={"width":1440,"height":900},device_scale_factor=1)
                    page.set_default_timeout(15000)
                    page.on("console",receive)
                    page.on("pageerror",lambda exc:log(f"PAGE_ERROR {exc}"))
                    page.goto(f"http://127.0.0.1:{server.server_port}/?android=/game-image/image.json&rawwasm=1&angleWebGpu=1", timeout=60000)
                    canvas=page.get_by_label("Android desktop")
                    next_sample=0
                    while time.monotonic()<deadline:
                        if renderer_failed:
                            cfg["renderer_init_failed"]=True
                            break
                        if phase=="boot" and any("GAME_ADMISSION BOOT_READY" in m for m in markers):
                            phase="app";deadline=time.monotonic()+app_seconds
                        if first and not images:
                            target=out/"boot-frame.png"
                            canvas.screenshot(path=str(target),timeout=10000)
                            images.append(target)
                            captured_at[target.name]=round(time.monotonic()-started,3)
                        if time.monotonic()-started>=180 and not markers:
                            cfg["guest_observability_missing"]=True
                            break
                        if probe_hook and probe_hook(page,canvas,markers,images,captured_at,cfg,started):
                            log("GAME_HOST opt-in probe requested completion")
                            break
                        if args.dismiss_system_dialog and modal_ready and not modal_attempted:
                            modal_attempted=True
                            raw="<hierarchy>"+"\n".join(modal_xml)+"</hierarchy>"
                            (out/"system-modal.xml").write_text(raw)
                            point=immersive_ok_target(raw,*BROWSER_SIZE)
                            if point:
                                # Screenshot strictly before/after single real canvas tap.
                                pre=out/"system-modal-before.png"
                                canvas.screenshot(path=str(pre),timeout=10000)
                                images.append(pre);captured_at[pre.name]=round(time.monotonic()-started,3)
                                box=canvas.bounding_box()
                                if box:
                                    x,y=point
                                    canvas.click(position={"x":x*box["width"]/BROWSER_WIDTH,"y":y*box["height"]/BROWSER_HEIGHT},timeout=10000)
                                    cfg["system_modal_input"]={"source":"real Browser canvas single pointer",
                                                               "resource_id":"android:id/ok","guest_x":x,"guest_y":y,
                                                               "host_elapsed_seconds":round(time.monotonic()-started,3)}
                                    page.wait_for_timeout(2000)
                                    post=out/"system-modal-after.png"
                                    canvas.screenshot(path=str(post),timeout=10000)
                                    images.append(post);captured_at[post.name]=round(time.monotonic()-started,3)
                            else:
                                log("GAME_HOST recognized system modal button not found; no touch")
                        if done or any(re.search(r"GAME_ADMISSION INSTALL_RC=[1-9]",m) for m in markers):
                            break
                        if time.monotonic()>=next_sample:
                            count=cpu=rss=0
                            for proc in rootproc.children(recursive=True):
                                try:
                                    if "chrome" not in proc.name().lower() and "chromium" not in proc.name().lower():
                                        continue
                                    count+=1;times=proc.cpu_times();cpu+=times.user+times.system;rss+=proc.memory_info().rss
                                except (psutil.NoSuchProcess,psutil.AccessDenied):
                                    continue
                            host_writer.writerow([round(time.monotonic()-started,3),count,cpu,rss]);host.flush()
                            next_sample=time.monotonic()+20
                        page.wait_for_timeout(2000)
                    if first:
                        target=out/("end-admission.png" if phase=="app" else "end-boot.png")
                        canvas.screenshot(path=str(target),timeout=10000)
                        images.append(target)
                        captured_at[target.name]=round(time.monotonic()-started,3)
                    log("GAME_HOST trial ended")
                finally:
                    b.close()
        finally:
            server.shutdown();server.server_close();thread.join()
            cfg["host_observed_milestone_seconds"]=milestones
            cfg["capture_times_seconds"]=captured_at
            (out/"guest-markers.log").write_text("\n".join(markers)+"\n")
    return "\n".join(markers),images
