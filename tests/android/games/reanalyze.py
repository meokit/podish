#!/usr/bin/env python3
"""Re-evaluate captured real admission logs without modifying any raw artifacts."""
import argparse
import csv
import json
from pathlib import Path
from run import REPO, classify, digest, read, valid_png, write_json, host_runtime_failure
from crash_evidence import analyze

def reanalyze(path):
    cfg=json.loads((path/"config.json").read_text())
    original=json.loads((path/"summary.json").read_text())
    game=cfg["game"]
    backend=cfg["backend"]
    status=original["status"]
    crash={"related_fatal_events":[],"shared_platform_faults":[],"status":None}
    images=list(path.glob("*.png"))
    if backend.startswith("native-"):
        trial=path/"android-trial"
        log=read(trial/"output/runner.log")
        if log:
            status=classify(log,game["package"])
            with (trial/"engine.log").open(errors="replace") as lines:
                crash=analyze(read(trial/"output/logcat.txt"),game["package"],lines)
        images+=list((trial/"output").glob("*.png"))
    elif backend=="browser-angle":
        log=read(path/"guest-markers.log")
        if "GAME_ADMISSION PROBE_STARTED" in log:
            status=classify(log,game["package"])
            crash=analyze(log,game["package"])
        else:
            console=read(path/"console.log")
            if "Android displayed its first WebGPU client target" in console and "[guest kmsg]" not in console:
                status="OBSERVABILITY_BLOCKED"
    if crash["status"] and status not in ("BLOCKED_AT_BOOT","BLOCKED_AT_INSTALL"):
        status=crash["status"]
    host_failure=host_runtime_failure(path,cfg,log) if backend.startswith("native-") else None
    if host_failure:
        status="BLOCKED_AT_HOST_RUNTIME"
    captures=[{"path":str(p.relative_to(path)),"sha256":digest(p),"status":"needs_review"}
              for p in images if valid_png(p)]
    failed=[str(p.relative_to(path)) for p in images if not valid_png(p)]
    if status=="ADMISSION_ONLY" and captures:
        status="CAPTURES_PENDING_QA"
    return {"run":str(path),"game":game["id"],"backend":backend,"recorded_status":original["status"],
            "current_status":status,"crash_evidence":crash,"host_runtime_failure":host_failure,"capture_review":"NEEDS_REVIEW" if captures else "NOT_CAPTURED",
            "captures":captures,"failed_captures":failed,"gameplay_fps":None,"compatibility_pass":False}

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--run",type=Path,action="append",required=True)
    p.add_argument("--out",type=Path,required=True,help="New external result directory")
    a=p.parse_args()
    out=a.out.resolve()
    if out.is_relative_to(REPO):
        p.error("--out must be outside repository")
    out.mkdir(parents=True,exist_ok=False)
    rows=[reanalyze(path.resolve()) for path in a.run]
    write_json(out/"results.json",rows)
    with (out/"results.csv").open("w") as f:
        fields=["run","game","backend","recorded_status","current_status","capture_review","gameplay_fps","compatibility_pass"]
        w=csv.DictWriter(f,fieldnames=fields,extrasaction="ignore");w.writeheader();w.writerows(rows)
    for row in rows:
        print(row["backend"],Path(row["run"]).name,row["current_status"])

if __name__=="__main__":
    main()
