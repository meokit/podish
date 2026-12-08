#!/usr/bin/env python3
"""Summarize every trial (including failures) and export plotting data."""
import argparse
import collections
import csv
import json
import math
import pathlib
import statistics

p = argparse.ArgumentParser()
p.add_argument("evidence", type=pathlib.Path, help="prepared directory containing trials/")
args = p.parse_args()
root = args.evidence / "trials"
man = [json.loads(l) for l in (root / "manifest.jsonl").read_text().splitlines()]
groups = collections.defaultdict(list)
fair_rows, share_rows, io_rows, slice_rows, futex_rows, failures = [], [], [], [], [], []

def quant(values):
    v = sorted(values)
    return dict(n=len(v), p50=v[math.ceil(.5*len(v))-1] if v else None,
                p95=v[math.ceil(.95*len(v))-1] if v else None,
                p99=v[math.ceil(.99*len(v))-1] if v else None,
                min=v[0] if v else None, max=v[-1] if v else None)

def jain(v):
    return sum(v)**2 / (len(v)*sum(x*x for x in v)) if sum(v) else None

def delta(r, a, b, f):
    return (r[b]-r[a])*1000/f if r.get(a) and r.get(b) else None

def stats(v):
    v = [x for x in v if x is not None]
    return dict(n=len(v), median=statistics.median(v) if v else None,
                min=min(v) if v else None, max=max(v) if v else None)

for m in man:
    name = m["name"]
    try:
        if m["rc"] != 0:
            raise ValueError(f"process rc={m['rc']}")
        d = json.loads((root / (name + ".json")).read_text())
    except (OSError, ValueError) as e:
        failures.append(dict(name=name, reason=str(e)))
        continue
    kind, n, var, amount, trace = m["case"]
    key = f"{kind}/{n}/{var}/{trace}"
    f = d["frequency"]
    ms = lambda a: a*1000/f
    wall = ms(d["end"]-d["begin"])
    rows = d["slices"]
    for row in rows:
        slice_rows.append(dict(trial=name, **row, ready_ms=delta(row,"Ready","Begin",f),
                               wall_ms=ms(row["End"]-row["Begin"]), cpu_proxy_ms=row["ServiceNs"]/1e6))
    case = dict(trial=name, rep=m["rep"], kind=kind, n=n, variant=var, trace=trace,
                run_ms=wall, host_child_cpu_ms=m["host_child_cpu_s"]*1000,
                chrome_cpu=max(m["start_activity"]["cpu"]["chrome"],m["end_activity"]["cpu"]["chrome"]),
                compiler_cpu=max(m["start_activity"]["cpu"]["compiler"],m["end_activity"]["cpu"]["compiler"]),
                dispatch=len(rows), switches=sum(a["Tid"]!=b["Tid"] for a,b in zip(rows,rows[1:])))
    groups[key].append(case)
    if kind == "fair":
        tasks = d["tasks"]
        complete = all(t["exited"] and t["exit"]==0 for t in tasks)
        case.update(complete=complete, total_work=amount*n if complete else None,
                    throughput=amount*n*1000/wall if complete else None)
        if not complete:
            failures.append(dict(name=name,reason="worker timeout/nonzero guest exit"))
        if trace=="trace":
            tids=[t["tid"] for t in tasks]
            # End before first terminal dispatch begins: all workers still active/runnable;
            # excludes retirement and final partial slices. No truncation by equal work count.
            first_exit = min((r["Begin"] for r in rows if r["Exit"]), default=d["end"])
            prefix = [r for r in rows if r["End"] <= first_exit]
            services = [sum(ms(r["End"]-r["Begin"]) for r in prefix if r["Tid"]==tid) for tid in tids]
            guest = [sum(r["ServiceNs"]/1e6 for r in prefix if r["Tid"]==tid) for tid in tids]
            shares = [100*x/sum(services) for x in services]
            shares_g = [100*x/sum(guest) for x in guest]
            counts = [sum(r["Tid"]==tid for r in prefix) for tid in tids]
            progress = [amount-min([r["Remaining"] for r in prefix if r["Tid"]==tid]+[amount]) for tid in tids]
            ready = [ms(r["Begin"]-r["Ready"]) for r in rows if r["Ready"]]
            common_ready = [ms(r["Begin"]-r["Ready"]) for r in prefix if r["Ready"]]
            # Full 10M quota nonexit rows; first row for each task cold vs later.
            firsts, warm = {}, []
            for r in prefix:
                if r["Tid"] not in firsts:
                    firsts[r["Tid"]] = r
                elif r["Quota"] == 10_000_000:
                    warm.append(r)
            warm_cost = [r["ServiceNs"]/1e6 for r in warm]
            slow = {t["tid"] for t in tasks if t["syscalls"] > 0}
            ratio = (statistics.median(r["ServiceNs"] for r in warm if r["Tid"] in slow) /
                     statistics.median(r["ServiceNs"] for r in warm if r["Tid"] not in slow)
                     if slow and any(r["Tid"] in slow for r in warm) and any(r["Tid"] not in slow for r in warm) else None)
            case.update(prefix_ms=ms(first_exit-d["begin"]), prefix_dispatch=len(prefix),
                        shares=shares, guest_shares=shares_g,
                        jain=jain(services), guest_jain=jain(guest),
                        max_share_error=max(abs(x-100/n) for x in shares),
                        min_share=min(shares), max_share=max(shares), counts=counts, progress=progress,
                        cost_ratio=ratio, slow_group_share=sum(shares[i] for i,t in enumerate(tasks) if t["syscalls"]>0) if slow else None, ready_samples=ready, common_ready_samples=common_ready,
                        ready_max=max(ready), cold_samples=[r["ServiceNs"]/1e6 for r in firsts.values()],
                        warm_samples=warm_cost,
                        quotas=dict(collections.Counter(str(r["Quota"]) for r in rows)))
            for i,t in enumerate(tasks):
                share_rows.append(dict(trial=name,tid=t["tid"],foreground=t["foreground"],syscalls=t["syscalls"],
                    prefix_dispatch=counts[i],prefix_work=progress[i],wall_share=shares[i],
                    native_proxy_share=shares_g[i],prefix_wall_ms=services[i],
                    prefix_native_proxy_ms=guest[i],total_native_proxy_ms=t["cpuNs"]/1e6))
        # Keep per-run summaries compact; detailed sample distributions in raw JSON.
        fair_rows.append({k:v for k,v in case.items() if k not in
                          ("ready_samples","common_ready_samples","cold_samples","warm_samples")})
    elif kind in ("io","callback","timer"):
        complete = d["replies"]==amount and not d["publisherError"] and (kind!="io" or
                   d["reads"]==amount and d["consumerExited"] and d["consumerExit"]==0 and
                   all(r["WriteRc"]==8 for r in d["records"]))
        if not complete:
            failures.append(dict(name=name,reason=f"responses={d['replies']}/{amount}; consumer exit={d['consumerExit']}"))
        samples=collections.defaultdict(list)
        blocked=inline=0
        for i,r in enumerate(d["records"]):
            values = {
                "publish_delay":delta(r,"Due","Publish",f) if kind!="timer" else None,
                "ingress":delta(r,"Publish","Ingress",f) if kind!="timer" else None,
                "ingress_read":delta(r,"Ingress","Read",f),
                "read_reply":delta(r,"Read","Reply",f),
                "e2e":delta(r,"Publish","Reply",f) if kind!="timer" else delta(r,"Due","Reply",f),
                "ingress_reply":delta(r,"Ingress","Reply",f),
                "ingress_ready":delta(r,"Ingress","Ready",f),
                "ready_guest":delta(r,"Ready","Guest",f),
                "guest_reply":delta(r,"Guest","Reply",f),
            }
            if kind=="io" and r["Reply"]:
                if r["Inline"]: inline+=1
                else: blocked+=1
            for k,v in values.items():
                if v is not None: samples[k].append(v)
            if values["e2e"] is not None and kind=="io":
                samples["e2e_first" if i==0 else "e2e_after_first"].append(values["e2e"])
            io_rows.append(dict(trial=name,index=i,kind=kind,n=n,variant=var,**r,
                                **{k+"_ms":v for k,v in values.items()}))
        case.update(complete=complete, replies=d["replies"], expected=amount, blocked=blocked, inline=inline,
                    samples=dict(samples))
    elif kind == "futex":
        wakes=d["wakes"]
        complete=all(t["exited"] and t["exit"]==0 for t in d["tasks"]) and len(wakes)==2*amount
        if not complete: failures.append(dict(name=name,reason="futex incomplete"))
        # Raw syscall wake return timestamps include the real positive wake yield request.
        # Consecutive alternating wakes: comparable handoff intervals, not I/O response.
        intervals=[ms(b["tick"]-a["tick"]) for a,b in zip(wakes,wakes[1:]) if a["tid"]!=b["tid"]]
        positive=[ms(b["tick"]-a["tick"]) for a,b in zip(wakes,wakes[1:])
                  if a["tid"]!=b["tid"] and a["count"]>0]
        zero=[ms(b["tick"]-a["tick"]) for a,b in zip(wakes,wakes[1:])
              if a["tid"]!=b["tid"] and a["count"]==0]
        roundtrips=[ms(c["tick"]-a["tick"]) for a,b,c in zip(wakes,wakes[1:],wakes[2:]) if a["tid"]==c["tid"]!=b["tid"]]
        nonoverlap=[ms(c["tick"]-a["tick"]) for a,c in zip(wakes[::2],wakes[2::2]) if a["tid"]==c["tid"]]
        case.update(complete=complete,wakes=len(wakes),positive=sum(w["count"]>0 for w in wakes),
                    samples={"handoff":intervals,"positive_handoff":positive,"zero_wake_next":zero,"roundtrip":roundtrips,"nonoverlap_roundtrip":nonoverlap})
        for i,w in enumerate(wakes):
            futex_rows.append(dict(trial=name,index=i,**w))

def write_csv(filename, rows):
    if not rows: return
    keys=list(dict.fromkeys(k for row in rows for k in row))
    with (root/filename).open("w",newline="") as f:
        w=csv.DictWriter(f,keys);w.writeheader();w.writerows(rows)

summary={}
for key, cases in sorted(groups.items()):
    kind=cases[0]["kind"]
    out=dict(trials=len(cases),complete=sum(c["complete"] for c in cases),
             run_ms=stats([c["run_ms"] for c in cases]), dispatch=stats([c["dispatch"] for c in cases]),
             switches=stats([c["switches"] for c in cases]),
             chrome_cpu=stats([c["chrome_cpu"] for c in cases]),compiler_cpu=stats([c["compiler_cpu"] for c in cases]))
    if kind=="fair":
        for k in ("throughput","jain","guest_jain","max_share_error","min_share","max_share","cost_ratio",
                  "prefix_ms","prefix_dispatch","ready_max","slow_group_share"):
            out[k]=stats([c.get(k) for c in cases])
        for k in ("ready_samples","common_ready_samples","cold_samples","warm_samples"):
            out[k]=quant([v for c in cases for v in c.get(k,[])])
        out["quota_counts"]=dict(sum((collections.Counter(c.get("quotas",{})) for c in cases),collections.Counter()))
        out["per_trial_shares"]=[c.get("shares") for c in cases]
        out["per_trial_counts"]=[c.get("counts") for c in cases]
    else:
        for k in ("replies","expected","inline","blocked","wakes","positive"):
            out[k]=sum(c.get(k,0) for c in cases)
        metrics=set(k for c in cases for k in c["samples"])
        out["quantiles"]={k:quant([v for c in cases for v in c["samples"].get(k,[])]) for k in sorted(metrics)}
        out["per_trial_p99"]={k:stats([quant(c["samples"].get(k,[]))["p99"] for c in cases]) for k in sorted(metrics)}
    summary[key]=out
(root/"summary.json").write_text(json.dumps(dict(trials=len(man),failures=failures,groups=summary),indent=2)+"\n")
write_csv("fair-trials.csv",fair_rows)
write_csv("fair-shares.csv",share_rows)
write_csv("slices.csv",slice_rows)
write_csv("requests.csv",io_rows)
write_csv("futex-wakes.csv",futex_rows)
print(f"Trials: {len(man)}; failures: {len(failures)}; cases: {len(summary)}")
for failure in failures: print(failure)
