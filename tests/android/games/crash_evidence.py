"""Relate actual Android fatal events to this trial's app process.

A crash in a stock system process alone is not a crash of the tested game.
Shared fault evidence additionally requires identical emulator PC/fault/LR
for app and stock processes; this identifies a platform triage lead only.
"""
import re

START = re.compile(r"\bStart proc (\d+):([^/\s]+)/")
SIGNAL = re.compile(r"Fatal signal (\d+) .*?fault addr (0x[0-9a-fA-F]+).*?in tid (\d+).*?, pid (\d+)")
FAULT = re.compile(r"\[FaultDiag\] TID=(\d+) page fault at (0x[0-9a-fA-F]+).*? PC=([0-9a-fA-F]+).*? LR=([0-9a-fA-F]+)")
FATAL_SIGNALS = {4,5,6,7,8,11}  # SIGTRAP can be an explicit fatal native assertion.

def analyze(guest_log, package, engine_lines=()):
    procs={}
    faults=[]
    related=[]
    for line in guest_log.splitlines():
        start=START.search(line)
        if start:
            procs[int(start[1])]=start[2]
        fatal=SIGNAL.search(line)
        if fatal and int(fatal[1]) in FATAL_SIGNALS:
            signal,addr,tid,pid=int(fatal[1]),int(fatal[2],16),int(fatal[3]),int(fatal[4])
            row={"package":procs.get(pid),"pid":pid,"tid":tid,"signal":signal,"address":hex(addr)}
            if row not in faults:
                faults.append(row)
            if row["package"]==package and row not in related:
                related.append(row)
        exited=re.search(r"Zygote.*Process (\d+) exited due to signal (\d+)",line)
        if exited and int(exited[2]) in FATAL_SIGNALS and procs.get(int(exited[1]))==package:
            pid=int(exited[1]);signal=int(exited[2])
            if not any(row.get("pid")==pid and row.get("signal")==signal for row in related):
                related.append({"package":package,"pid":pid,"signal":signal,"type":"zygote_fatal_exit"})
        runtime=re.search(r"AndroidRuntime.*Process: ([^,]+), PID: (\d+)",line)
        if runtime and runtime[1]==package:
            row={"package":package,"pid":int(runtime[2]),"type":"AndroidRuntime_fatal"}
            if row not in related:
                related.append(row)
        anr=re.search(r"\bANR in ([\w.]+)(?:\s|$|\()",line)
        if anr and anr[1]==package:
            row={"package":package,"type":"ANR"}
            if row not in related:
                related.append(row)
    signatures={}
    for line in engine_lines:
        m=FAULT.search(line)
        if m:
            signatures[(int(m[1]),hex(int(m[2],16)))]=(hex(int(m[3],16)),hex(int(m[4],16)))
    for row in faults:
        signature=signatures.get((row["tid"],row["address"]))
        if signature:
            row["pc"],row["lr"]=signature
    shared=[]
    for app in faults:
        if app["package"]!=package or "pc" not in app:
            continue
        for stock in faults:
            if not (stock.get("package") or "").startswith("com.android.") or "pc" not in stock:
                continue
            if all(app[key]==stock[key] for key in ("signal","address","pc","lr")):
                shared.append({"app":app,"stock":stock})
    return {"related_fatal_events":related,"shared_platform_faults":shared,
            "status":"FAIL_APP_CRASH" if any(row.get("type")!="ANR" for row in related) else
                     "FAIL_APP_ANR" if related else None}
