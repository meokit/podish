#!/usr/bin/env python3
"""Serial admission sweep; a common platform blocker stops that backend."""
import argparse
import csv
import json
from pathlib import Path
import subprocess
import sys
from run import CATALOG, HERE, REPO, write_json, LOCAL_EXPORT_SLUGS

def stops_backend(result):
    return result["status"] in ("BLOCKED_AT_BOOT", "OBSERVABILITY_BLOCKED", "BLOCKED_AT_HOST_RUNTIME") or bool(result.get("shared_platform_fault"))

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--backend",choices=CATALOG["backends"],required=True)
    parser.add_argument("--out",type=Path,required=True)
    parser.add_argument("--apk-dir",type=Path,required=True)
    parser.add_argument("--priority",choices=["P0","P1","P2"],default="P0")
    parser.add_argument("--game",action="append",choices=[g["id"] for g in CATALOG["games"]],
                        help="Limit the sweep to selected game(s) within --priority")
    parser.add_argument("--preflight-only",action="store_true")
    parser.add_argument("--dismiss-system-dialog",action="store_true")
    parser.add_argument("--fs-backend",choices=("overlay-tmpfs","overlay-silkfs"))
    for name in ("build-tools","fixture","cli","dotnet","angle-dir","compositor","wwwroot","base-image","chrome","timeout","window-finder","observe-after-admission","zink-library","zink-driver","vulkan-driver","vulkan-hal","local-export-manifest","native-memory-mib"):
        parser.add_argument("--"+name)
    args=parser.parse_args()
    backend=CATALOG["backends"][args.backend]
    if backend["adapter"]=="native":
        required=["fixture","cli","dotnet","compositor","build_tools"]
        required+=["angle_dir","vulkan_driver","vulkan_hal"] if args.backend=="native-vulkan" else ["angle_dir"] if args.backend=="native-angle" else ["zink_library","zink_driver"]
    elif backend["adapter"]=="browser":
        required=["wwwroot","base_image","chrome","build_tools"]
    else:
        required=[]
    if args.preflight_only and backend["adapter"]:
        required=["build_tools"]
    missing=[opt.replace("_","-") for opt in required if not getattr(args,opt)]
    if missing:
        parser.error("Missing backend arguments: "+", ".join("--"+opt for opt in missing))
    out=args.out.resolve()
    if out.is_relative_to(REPO):
        parser.error("--out must be outside repository")
    out.mkdir(parents=True,exist_ok=False)
    results=[]
    export_game=None
    if args.local_export_manifest:
        export_game=json.loads(Path(args.local_export_manifest).read_text()).get("game")
    boot_blocker=None
    for game in CATALOG["games"]:
        if game["priority"]>args.priority or (args.game and game["id"] not in args.game):
            continue
        gid=game["id"]
        backend=CATALOG["backends"][args.backend]
        row={"game":gid,"backend":args.backend,"status":"NOT_RUN","reason":None,"artifacts":None}
        local = gid in LOCAL_EXPORT_SLUGS and gid == export_game
        variant = "vulkan" if args.backend=="native-vulkan" else "gles"
        apk = (Path(args.local_export_manifest).resolve().parent / f"{LOCAL_EXPORT_SLUGS[gid]}-{variant}.apk") if local else args.apk_dir / game.get("asset","")
        if backend.get("status")=="NOT_SUPPORTED":
            row["status"]="NOT_SUPPORTED"
        elif args.backend=="native-vulkan" and not local:
            row["reason"]="Direct Vulkan renderer requires the pinned local export"
        elif args.backend=="native-zink" and gid in LOCAL_EXPORT_SLUGS and not args.preflight_only:
            row.update(status="NOT_SUPPORTED",reason="Godot Compatibility requires GLES3; native Zink currently negotiates GLES2 only")
        elif boot_blocker:
            row["reason"]=f"Shared backend gate blocked by {boot_blocker}"
        elif not backend["adapter"] or (not game.get("sha256") and not local):
            row["reason"]=game.get("status","Adapter or pinned APK not prepared")
        elif not apk.is_file():
            row["reason"]="Pinned APK missing from supplied cache"
        else:
            target=out/gid
            cmd=[sys.executable,str(HERE/"run.py"),"--game",gid,"--backend",args.backend,
                 "--apk",str(apk),"--out",str(target)]
            if local:
                cmd.extend(["--local-export-manifest",args.local_export_manifest])
            if args.preflight_only:
                cmd.append("--preflight-only")
            if args.fs_backend:
                cmd.extend(["--fs-backend", args.fs_backend])
            if args.dismiss_system_dialog:
                cmd.append("--dismiss-system-dialog")
            for option in ("build-tools","fixture","cli","dotnet","angle-dir","compositor","wwwroot","base-image","chrome","timeout","window-finder","observe-after-admission","zink-library","zink-driver","vulkan-driver","vulkan-hal","local-export-manifest","native-memory-mib"):
                if option=="local-export-manifest":
                    continue
                value=getattr(args,option.replace("-","_"))
                if value is not None:
                    cmd.extend(["--"+option,value])
            p=subprocess.run(cmd)
            row["artifacts"]=gid
            summary=target/"summary.json"
            if summary.exists():
                result=json.loads(summary.read_text())
                row.update(status=result["status"],reason=result["error"])
                if stops_backend(result):
                    boot_blocker=f"{gid} ({result['status']})"
            else:
                row.update(status="RUNNER_ERROR",reason=f"runner exited {p.returncode} without summary")
        results.append(row)
        write_json(out/"summary.json",results)
        with (out/"summary.csv").open("w") as f:
            w=csv.DictWriter(f,fieldnames=list(row));w.writeheader();w.writerows(results)
    return int(any(row["status"] in ("RUNNER_ERROR","INTERRUPTED","BLOCKED_AT_BOOT","BLOCKED_AT_INSTALL","BLOCKED_AT_RENDERER","BLOCKED_AT_HOST_RUNTIME","BLOCKED_AT_LAUNCH","BLOCKED_AT_SYSTEM_DIALOG","OBSERVABILITY_BLOCKED","FAIL_APP_CRASH","FAIL_APP_ANR") for row in results))
if __name__=="__main__":
    sys.exit(main())
