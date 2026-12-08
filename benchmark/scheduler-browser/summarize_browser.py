#!/usr/bin/env python3
"""Postprocess future Browser runs. No fabricated or inferred measurement samples."""
import argparse
from collections import defaultdict
import csv
import json
import math
from pathlib import Path
import statistics

def quant(v):
    v=sorted(v)
    return dict(n=len(v),min=v[0] if v else None,max=v[-1] if v else None,
                **{f"p{int(p*100)}":v[math.ceil(p*len(v))-1] if v else None for p in (.5,.95,.99)})

def stat(v):
    return dict(n=len(v),median=statistics.median(v) if v else None,min=min(v) if v else None,max=max(v) if v else None)

def write_csv(path, rows):
    if not rows: return
    keys=list(dict.fromkeys(k for r in rows for k in r))
    with path.open("w",newline="") as f:
        writer=csv.DictWriter(f,keys);writer.writeheader();writer.writerows(rows)

def summarize(root):
    manifest=[json.loads(line) for line in (root/"manifest.jsonl").read_text().splitlines()]
    groups=defaultdict(list); request_rows=[]; slice_rows=[]; shares=[]; failures=[]
    for meta in manifest:
        name=meta["name"]; spec=meta["spec"]; kind=spec["kind"]
        key="/".join(str(spec[k]) for k in ("kind","count","variant","trace","jit"))
        case={"ok":meta["ok"],"samples":defaultdict(list),"scalars":{},"clockOk":False,"anchorOk":False}
        groups[key].append(case)
        if not meta["ok"]: failures.append(dict(name=name,errors=meta["errors"]))
        raw=json.loads((root/(name+".json")).read_text())
        guest=raw.get("guest") or {}; host=raw.get("host") or {}
        # Preserve exact C# integer ticks using managedRaw rather than JS Number.
        m=json.loads(guest["managedRaw"]) if guest.get("managedRaw") else guest.get("managed")
        clock_ok=raw.get("clockQuality",{}).get("ok",False)
        case["clockOk"]=clock_ok
        f=m["frequency"] if m else None
        # Managed and emulator-worker JS timestamps share the guest realm. A
        # failed *page/worker* probe should not suppress local anchor stages.
        # Independently validate the pre/post Stopwatch bracket; never relax
        # the previously declared cross-realm gate.
        before=m.get("clockBefore") if m else None
        after=m.get("clockAfter") if m else None
        if f and before and after:
            drift=(after["loMs"]+after["hiMs"])/2-((before["loMs"]+before["hiMs"])/2+
                   (after["tick"]-before["tick"])*1000/f)
            anchor_ok=(0<=after["tick"]-before["tick"] and
                       0<=before["hiMs"]-before["loMs"]<=0.5 and
                       0<=after["hiMs"]-after["loMs"]<=0.5 and abs(drift)<=0.5)
        else:
            anchor_ok=False
        case["anchorOk"]=anchor_ok
        def internal(a,b): return (b-a)*1000/f if f and a and b else None
        def local_map_ms(t):
            if not anchor_ok or not t: return None
            a=m["clockBefore"]; return (a["loMs"]+a["hiMs"])/2+(t-a["tick"])*1000/f
        def map_ms(t):
            return local_map_ms(t) if clock_ok else None
        def diff(a,b): return b-a if a is not None and b is not None else None
        def record_sample(label,val):
            if val is not None: case["samples"][label].append(val)
        loads=[]; all_slices=m.get("slices",[]) if m else []
        if m:
            for r in all_slices:
                ready=internal(r["Ready"],r["Begin"])
                service=internal(r["Begin"],r["End"])
                slice_rows.append(dict(trial=name,**r,ready_ms=ready,wall_ms=service,
                                       guest_proxy_ms=r["ServiceNs"]/1e6))
                if meta["ok"]: record_sample("ready_wait",ready)
            if spec["trace"]:
                if kind=="fair":
                    # Same complete-runnable prefix as Native A0: before first terminal dispatch.
                    first_exit=min((r["Begin"] for r in all_slices if r["Exit"]),default=m["end"])
                    prefix=[r for r in all_slices if r["End"]<=first_exit]
                    loads=m["tasks"]
                    if meta["ok"]:
                        seen=set(); warm=[]
                        for row in prefix:
                            tid=row["Tid"]
                            if tid not in seen:
                                seen.add(tid)
                                record_sample("cold_guest_proxy",row["ServiceNs"]/1e6)
                            elif row["Quota"]==1_000_000:
                                warm.append(row)
                                record_sample("warm_full_quota_guest_proxy",row["ServiceNs"]/1e6)
                        slow={t["tid"] for t in loads if t["syscalls"]>0}
                        fast_cost=[r["ServiceNs"] for r in warm if r["Tid"] not in slow]
                        slow_cost=[r["ServiceNs"] for r in warm if r["Tid"] in slow]
                        if fast_cost and slow_cost and statistics.median(fast_cost)>0:
                            case["scalars"]["measured_warm_cost_ratio"]=statistics.median(slow_cost)/statistics.median(fast_cost)
                else:
                    # All CPU load worker services during IO window; consumer is not part of
                    # equal-weight CPU-load share calculation. Unscheduled workers get zero.
                    tids=set(m["loadTids"])
                    loads=[t for t in m["tasks"] if t["tid"] in tids]
                    prefix=[r for r in all_slices if r["Tid"] in tids]
                service_by_task=[sum((r["End"]-r["Begin"])*1000/f for r in prefix if r["Tid"]==t["tid"]) for t in loads]
                guest_by_task=[sum(r["ServiceNs"]/1e6 for r in prefix if r["Tid"]==t["tid"]) for t in loads]
                if sum(service_by_task)>0:
                    total=sum(service_by_task); gtotal=sum(guest_by_task); n=len(loads)
                    share=[100*x/total for x in service_by_task]
                    native_share=[100*x/gtotal if gtotal else None for x in guest_by_task]
                    if meta["ok"]:
                        case["scalars"].update(jain=total**2/(n*sum(x*x for x in service_by_task)),
                                               max_share_error_pp=max(abs(x-100/n) for x in share))
                    for i,t in enumerate(loads):
                        rows=[r for r in prefix if r["Tid"]==t["tid"]]
                        rem=min((r["Remaining"] for r in rows),default=spec["amount"] if kind=="fair" else 1_000_000_000)
                        work=(spec["amount"] if kind=="fair" else 1_000_000_000)-rem
                        shares.append(dict(trial=name,tid=t["tid"],foreground=t["foreground"],syscalls=t["syscalls"],
                            complete_prefix_dispatch=len(rows),loop_iterations=work,owner_wall_ms=service_by_task[i],
                            owner_share_pct=share[i],guest_proxy_ms=guest_by_task[i],guest_share_pct=native_share[i]))
            if meta["ok"]:
                run=internal(m["begin"],m["end"])
                if run is not None: case["scalars"]["run_ms"]=run
                if spec["trace"]:
                    case["scalars"]["dispatches"]=len(all_slices)
                    case["scalars"]["switches"]=sum(a["Tid"]!=b["Tid"] for a,b in zip(all_slices,all_slices[1:]))
                if kind=="fair" and run:
                    case["scalars"]["loops_per_s"]=spec["amount"]*spec["count"]*1000/run
        if kind=="fair": continue
        records=m.get("records",[]) if m else []
        host_rows=host.get("rows",[]); receives=host.get("receives",[])
        takes=guest.get("takes") or []; sent=guest.get("sent") or []
        def at(rows,i): return (rows[i] or {}) if i<len(rows) else {}
        for i in range(spec["amount"]):
            r=at(records,i); h=at(host_rows,i); t=at(takes,i); s=at(sent,i); hrecv=at(receives,i)
            # Host publish and host consumption are one realm, independent of
            # managed stopwatch mapping. Guest-local intervals likewise.
            publish=h.get("publishMs")
            ingress=map_ms(r.get("Ingress")); reply=map_ms(r.get("Reply"))
            local_ingress=local_map_ms(r.get("Ingress")); local_reply=local_map_ms(r.get("Reply"))
            receive=hrecv.get("receiveMs")
            irq=t.get("irqTakeMs") if not t.get("piggyback") else None
            vals={
                "publish_to_host_receive":diff(publish,receive),
                "publication_jitter":diff(h.get("dueMs"),publish),
                "publish_to_input_commit":diff(publish,h.get("committedMs")),
                "input_commit_to_signal":diff(h.get("committedMs"),h.get("signalMs")),
                "publish_to_irq":diff(publish,irq) if clock_ok else None,
                "irq_to_packet_read":diff(irq,t.get("packetReadMs")),
                "publish_to_packet_read":diff(publish,t.get("packetReadMs")) if clock_ok else None,
                "publish_to_managed_ingress":diff(publish,ingress),
                "packet_read_to_managed_ingress":diff(t.get("packetReadMs"),local_ingress),
                "publish_to_guest_reply":diff(publish,reply) if kind=="io" else None,
                "publish_to_callback_reply":diff(publish,reply) if kind=="callback" else None,
                "ingress_to_read":internal(r.get("Ingress"),r.get("Read")),
                "ingress_to_ready":internal(r.get("Ingress"),r.get("Ready")),
                "ready_to_guest":internal(r.get("Ready"),r.get("Guest")),
                "guest_to_reply":internal(r.get("Guest"),r.get("Reply")),
                "read_to_reply":internal(r.get("Read"),r.get("Reply")),
                "reply_to_output_commit":diff(local_reply,s.get("committedMs")),
                "output_commit_to_host_receive":diff(s.get("committedMs"),receive) if clock_ok else None,
                "timer_lateness":internal(r.get("Due"),r.get("Reply")) if kind=="timer" else None,
            }
            request_rows.append(dict(trial=name,index=i,kind=kind,n=spec["count"],variant=spec["variant"],
                ok=meta["ok"],clock_ok=clock_ok,guest_anchor_ok=anchor_ok,piggyback=t.get("piggyback"),inline=r.get("Inline"),
                host_due_ms=h.get("dueMs"),host_publish_ms=publish,host_input_commit_ms=h.get("committedMs"),
                host_signal_ms=h.get("signalMs"),host_receive_ms=receive,irq_take_ms=t.get("irqTakeMs"),
                packet_read_ms=t.get("packetReadMs"),output_commit_ms=s.get("committedMs"),
                **r,**{k+"_ms":v for k,v in vals.items()}))
            if meta["ok"]:
                for k,v in vals.items(): record_sample(k,v)
    summary={}
    for k,cases in sorted(groups.items()):
        scalars=set().union(*(c["scalars"].keys() for c in cases))
        metrics=set().union(*(c["samples"].keys() for c in cases))
        summary[k]=dict(trials=len(cases),success=sum(c["ok"] for c in cases),
            clock_good=sum(c["clockOk"] and c["ok"] for c in cases),
            guest_anchor_good=sum(c["anchorOk"] and c["ok"] for c in cases),
            scalars={m:stat([c["scalars"][m] for c in cases if m in c["scalars"]]) for m in sorted(scalars)},
            quantiles={m:quant([x for c in cases for x in c["samples"].get(m,[])]) for m in sorted(metrics)},
            trial_p99={m:stat([quant(c["samples"][m])["p99"] for c in cases if c["samples"].get(m)]) for m in sorted(metrics)})
    (root/"summary.json").write_text(json.dumps(dict(trials=len(manifest),failures=failures,groups=summary),indent=2)+"\n")
    write_csv(root/"requests.csv",request_rows)
    write_csv(root/"slices.csv",slice_rows)
    write_csv(root/"shares.csv",shares)
    print(f"trials={len(manifest)} failures={len(failures)}; raw failures and clock warnings retained")
    return 1 if failures else 0

if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("evidence",type=Path)
    raise SystemExit(summarize(parser.parse_args().evidence))
