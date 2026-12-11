#!/usr/bin/env python3
"""Paired same-runtime scheduler measurements; never mix clocks or phases."""
import argparse
from collections import defaultdict
import csv
import json
import math
from pathlib import Path
import statistics

def quant(values):
    a = sorted(values)
    if not a:
        return {"n": 0}
    return dict(n=len(a), median=statistics.median(a), min=a[0], max=a[-1],
                **{f"p{int(p*100)}": a[math.ceil(p*len(a))-1] for p in (.5,.95,.99)})

def measure(meta, raw):
    guest = raw["guest"]
    m = json.loads(guest["managedRaw"])
    spec = meta["spec"]
    freq = m["frequency"]
    ms = lambda ticks: ticks * 1000 / freq
    run = ms(m["end"] - m["begin"])
    yield_ms = [ms(v) for v in m["yieldTicks"]]
    idle_ms = [ms(v) for v in m["idleTicks"]]
    result = dict(run_ms=run, yield_count=len(yield_ms), yield_ms=sum(yield_ms),
                  idle_count=len(idle_ms), idle_ms=sum(idle_ms),
                  guest_service_ms=sum(t["cpuNs"] for t in m["tasks"])/1e6,
                  allocated_bytes=m["allocatedBytes"], gc0=m["gc0"], gc1=m["gc1"], gc2=m["gc2"])
    samples = dict(yield_ms=yield_ms, idle_ms=idle_ms)
    if "jsYieldMs" in guest:
        js = guest["jsYieldMs"]
        if len(js) != len(yield_ms): raise ValueError("yield measurement count mismatch")
        result["js_yield_ms"] = sum(js)
        result["yield_await_minus_js_ms"] = sum(yield_ms)-sum(js)
        samples["js_yield_ms"] = js
        samples["yield_await_minus_js_ms"] = [a-b for a,b in zip(yield_ms,js)]
    if spec["kind"] == "host":
        result.update(host_calls=m["hostCalls"], host_pending=m["hostPending"],
                      per_call_us=run*1000/m["hostCalls"], allocated_per_call=m["allocatedBytes"]/m["hostCalls"])
    if spec["kind"] == "fair":
        result["loops_per_s"] = spec["amount"] * spec["count"] * 1000 / run
        result["guest_instructions_per_s"] = result["loops_per_s"] * 128
    if spec["trace"]:
        slices = m["slices"]
        slice_ms = [ms(s["End"] - s["Begin"]) for s in slices]
        result.update(dispatches=len(slices), switches=sum(a["Tid"]!=b["Tid"] for a,b in zip(slices,slices[1:])),
                      slice_ms=sum(slice_ms), outside_slice_ms=run-sum(slice_ms),
                      residual_ms=run-sum(slice_ms)-sum(yield_ms)-sum(idle_ms))
        samples["slice_ms"] = slice_ms
        samples["ready_ms"] = [ms(s["Begin"]-s["Ready"]) for s in slices if s["Ready"] and s["Begin"] >= s["Ready"]]
        samples["guest_slice_service_ms"] = [s["ServiceNs"]/1e6 for s in slices]
        seen=set(); first=[]; later=[]
        for row in slices:
            if row["Tid"] not in seen:
                seen.add(row["Tid"]); first.append(row["ServiceNs"]/1e6)
            elif not row["Exit"] and row["Quota"]==1_000_000:
                later.append(row["ServiceNs"]/1e6)
        samples["first_guest_slice_ms"]=first; samples["later_full_guest_slice_ms"]=later
    if spec["kind"] in ("io","callback"):
        # Both endpoints in the independent host worker. Do not subtract
        # a managed timestamp from a host-worker timestamp.
        host = raw["host"]
        samples["host_roundtrip_ms"] = [r["receiveMs"]-r["publishMs"] for r in host["rows"]]
        samples["host_publication_jitter_ms"] = [r["publishMs"]-r["dueMs"] for r in host["rows"]]
        samples["managed_ingress_reply_ms"] = [ms(r["Reply"]-r["Ingress"]) for r in m["records"] if r["Ingress"] and r["Reply"]]
        samples["managed_ready_guest_ms"] = [ms(r["Guest"]-r["Ready"]) for r in m["records"] if r["Ready"] and r["Guest"]]
    elif spec["kind"] == "timer":
        samples["managed_timer_lateness_ms"] = [ms(r["Reply"]-r["Due"]) for r in m["records"] if r["Due"] and r["Reply"]]
    return result,samples

def summarize(root):
    manifest=[json.loads(line) for line in (root/"manifest.jsonl").read_text().splitlines()]
    groups=defaultdict(list); pairs=defaultdict(dict); hostpairs=defaultdict(dict); failures=[]; rows=[]
    for meta in manifest:
        raw=json.loads((root/(meta["name"]+".json")).read_text())
        spec=meta["spec"]
        key="/".join(str(spec[k]) for k in ("phase","kind","count","variant","trace","mode"))
        if not meta["ok"]:
            failures.append(dict(name=meta["name"],errors=meta["errors"],spec=spec))
            continue
        scalars,samples=measure(meta,raw)
        record=dict(name=meta["name"],spec=spec,scalars=scalars,samples=samples,
                    clock_ok=raw.get("clockQuality",{}).get("ok",False))
        groups[key].append(record)
        pairkey=(spec["phase"],spec["kind"],spec["count"],spec["variant"],spec["trace"],spec["pair"])
        pairs[pairkey][spec["mode"]]=record
        if spec["kind"]=="host": hostpairs[(spec["count"],spec["pair"])][spec["variant"]+"/"+spec["mode"]]=scalars
        rows.append(dict(name=meta["name"],**spec,**scalars,clock_ok=record["clock_ok"]))
    summary={}
    for key,trials in sorted(groups.items()):
        scalar_keys=set().union(*(r["scalars"].keys() for r in trials))
        sample_keys=set().union(*(r["samples"].keys() for r in trials))
        summary[key]=dict(trials=len(trials),clock_good=sum(t["clock_ok"] for t in trials),
                          scalars={k:quant([r["scalars"][k] for r in trials if k in r["scalars"]]) for k in sorted(scalar_keys)},
                          samples={k:quant([v for r in trials for v in r["samples"].get(k,[])]) for k in sorted(sample_keys)})
    paired=defaultdict(lambda:defaultdict(list)); pair_rows=[]
    for key,modes in sorted(pairs.items()):
        if set(modes)!={"sync","cooperative"}: continue
        a,b=modes["sync"]["scalars"],modes["cooperative"]["scalars"]
        group="/".join(map(str,key[:-1]))
        row=dict(phase=key[0],kind=key[1],count=key[2],variant=key[3],trace=key[4],pair=key[5])
        for metric in a.keys()&b.keys():
            delta=b[metric]-a[metric]
            paired[group][metric+"_delta"].append(delta)
            row[metric+"_delta"]=delta
            if a[metric]:
                pct=delta/a[metric]*100
                paired[group][metric+"_pct"].append(pct)
                row[metric+"_pct"]=pct
        pair_rows.append(row)
    hostdelta=defaultdict(lambda:defaultdict(list))
    for (count,_),arms in hostpairs.items():
        baseline=arms.get("plain/sync")
        if not baseline or len(arms)!=4: continue
        for arm,values in arms.items():
            for metric in ("per_call_us","allocated_per_call","run_ms","yield_count","idle_count"):
                hostdelta[f"{count}/{arm}"][metric+"_delta"].append(values[metric]-baseline[metric])
    report=dict(planned=len(manifest),success=len(rows),failures=failures,groups=summary,
                host_paired={k:{m:quant(v) for m,v in g.items()} for k,g in hostdelta.items()},
                paired={k:{m:quant(v) for m,v in sorted(g.items())} for k,g in sorted(paired.items())})
    (root/"overhead-summary.json").write_text(json.dumps(report,indent=2)+"\n")
    for name,data in [("overhead-trials.csv",rows),("overhead-pairs.csv",pair_rows)]:
        if data:
            fields=list(dict.fromkeys(k for r in data for k in r))
            with (root/name).open("w",newline="") as f:
                writer=csv.DictWriter(f,fieldnames=fields);writer.writeheader();writer.writerows(data)
    print(f"{len(rows)}/{len(manifest)} valid trials; {len(pair_rows)} complete pairs; {len(failures)} failures preserved")
    return 1 if failures else 0

if __name__=="__main__":
    p=argparse.ArgumentParser();p.add_argument("root",type=Path);a=p.parse_args()
    raise SystemExit(summarize(a.root))
