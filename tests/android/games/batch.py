#!/usr/bin/env python3
"""Serial admission sweep; a common framework boot blocker stops that backend."""
import argparse
import csv
import json
from pathlib import Path
import subprocess
import sys
from run import CATALOG, HERE, REPO, write_json

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--backend",choices=CATALOG["backends"],required=True)
    parser.add_argument("--out",type=Path,required=True)
    parser.add_argument("--apk-dir",type=Path,required=True)
    parser.add_argument("--priority",choices=["P0","P1","P2"],default="P0")
    parser.add_argument("--preflight-only",action="store_true")
    parser.add_argument("--dismiss-system-dialog",action="store_true")
    for name in ("build-tools","fixture","cli","dotnet","angle-dir","compositor","wwwroot","base-image","chrome","timeout","window-finder","zink-library","zink-driver"):
        parser.add_argument("--"+name)
    args=parser.parse_args()
    backend=CATALOG["backends"][args.backend]
    if backend["adapter"]=="native":
        required=["fixture","cli","dotnet","compositor","build_tools"]
        required+=["angle_dir"] if args.backend=="native-angle" else ["zink_library","zink_driver"]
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
    boot_blocker=None
    for game in CATALOG["games"]:
        if game["priority"]>args.priority:
            continue
        gid=game["id"]
        backend=CATALOG["backends"][args.backend]
        row={"game":gid,"backend":args.backend,"status":"NOT_RUN","reason":None,"artifacts":None}
        if backend.get("status")=="NOT_SUPPORTED":
            row["status"]="NOT_SUPPORTED"
        elif boot_blocker:
            row["reason"]=f"Shared framework gate blocked by {boot_blocker}"
        elif not backend["adapter"] or not game.get("sha256"):
            row["reason"]=game.get("status","Adapter or pinned APK not prepared")
        elif not (args.apk_dir/game["asset"]).is_file():
            row["reason"]="Pinned APK missing from supplied cache"
        else:
            target=out/gid
            cmd=[sys.executable,str(HERE/"run.py"),"--game",gid,"--backend",args.backend,
                 "--apk",str(args.apk_dir/game["asset"]),"--out",str(target)]
            if args.preflight_only:
                cmd.append("--preflight-only")
            if args.dismiss_system_dialog:
                cmd.append("--dismiss-system-dialog")
            for option in ("build-tools","fixture","cli","dotnet","angle-dir","compositor","wwwroot","base-image","chrome","timeout","window-finder","zink-library","zink-driver"):
                value=getattr(args,option.replace("-","_"))
                if value is not None:
                    cmd.extend(["--"+option,value])
            p=subprocess.run(cmd)
            row["artifacts"]=gid
            summary=target/"summary.json"
            if summary.exists():
                result=json.loads(summary.read_text())
                row.update(status=result["status"],reason=result["error"])
                if result["status"] in ("BLOCKED_AT_BOOT","OBSERVABILITY_BLOCKED") or result.get("shared_platform_fault"):
                    boot_blocker=gid
            else:
                row.update(status="RUNNER_ERROR",reason=f"runner exited {p.returncode} without summary")
        results.append(row)
        write_json(out/"summary.json",results)
        with (out/"summary.csv").open("w") as f:
            w=csv.DictWriter(f,fieldnames=list(row));w.writeheader();w.writerows(results)
    return int(any(row["status"] in ("RUNNER_ERROR","INTERRUPTED","BLOCKED_AT_BOOT","BLOCKED_AT_INSTALL","BLOCKED_AT_LAUNCH","BLOCKED_AT_SYSTEM_DIALOG","OBSERVABILITY_BLOCKED","FAIL_APP_CRASH","FAIL_APP_ANR") for row in results))
if __name__=="__main__":
    sys.exit(main())
