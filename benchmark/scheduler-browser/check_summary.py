#!/usr/bin/env python3
"""Schema/math unit fixture only, never a measured timing result."""
from pathlib import Path
from tempfile import TemporaryDirectory
import json
import subprocess
import sys

with TemporaryDirectory(prefix="scheduler-browser-summary-fixture-") as tmp:
    root=Path(tmp)
    spec=dict(kind="io",count=0,variant="5ms",trace=True,jit="exact",amount=1,seed=1)
    managed=dict(frequency=1000,begin=100,end=110,
        clockBefore=dict(tick=100,loMs=10,hiMs=10),clockAfter=dict(tick=110,loMs=20,hiMs=20),
        records=[dict(Due=0,Publish=0,Ingress=103,Read=104,Ready=105,Guest=106,Reply=107,Inline=0,WriteRc=8)],
        slices=[],tasks=[],loadTids=[])
    guest=dict(managedRaw=json.dumps(managed),takes=[dict(irqTakeMs=12,packetReadMs=12.5,piggyback=False)],
               sent=[dict(committedMs=17.5)])
    host=dict(rows=[dict(dueMs=10,publishMs=11)],receives=[dict(receiveMs=18)])
    manifest=[]
    for i,clock in enumerate((True,False)):
        name=f"fixture-{i}"
        raw=dict(spec=spec,ok=True,guest=guest,host=host,clockQuality=dict(ok=clock))
        (root/f"{name}.json").write_text(json.dumps(raw))
        manifest.append(dict(name=name,spec=spec,ok=True,errors=[]))
    # Failed case still contributes a planned raw row, not a latency sample.
    (root/"failure.json").write_text(json.dumps(dict(spec=spec,ok=False,errors=["fixture timeout"])))
    manifest.append(dict(name="failure",spec=spec,ok=False,errors=["fixture timeout"]))
    (root/"manifest.jsonl").write_text("".join(json.dumps(r)+"\n" for r in manifest))
    rc=subprocess.run([sys.executable,str(Path(__file__).with_name("summarize_browser.py")),str(root)]).returncode
    assert rc==1
    s=json.loads((root/"summary.json").read_text())
    g=next(iter(s["groups"].values()))
    assert g["trials"]==3 and g["success"]==2 and g["clock_good"]==1
    assert g["quantiles"]["publish_to_guest_reply"]["n"]==1
    assert g["quantiles"]["publish_to_guest_reply"]["p50"]==6
    assert g["quantiles"]["publish_to_host_receive"]["n"]==2
    assert g["quantiles"]["publish_to_host_receive"]["p50"]==7
    assert g["quantiles"]["ready_to_guest"]["n"]==2
    assert g["guest_anchor_good"]==2
    assert g["quantiles"]["packet_read_to_managed_ingress"]["n"]==2
    assert g["quantiles"]["reply_to_output_commit"]["n"]==2
    assert len((root/"requests.csv").read_text().splitlines())==4
print("PASS: schema fixture, cross-clock filtering, same-realm and failed-row preservation (not measured)")
