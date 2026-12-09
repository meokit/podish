#!/usr/bin/env python3
"""Strictly aggregate complete serial/peer transfer captures."""
import argparse
import csv
import json
import math
import re
import statistics
from collections import defaultdict
from pathlib import Path

ROW = re.compile(
    r"^TRANSFER phase=(serial|peer) op=(\w+) bytes=(\d+) rep=(\d+) "
    r"api_us=(\d+) settled_us=(\d+) peer=(\d+) gap_us=(\d+)$"
)
MODES = ("default", "coop", "sync")


def expected():
    groups = {}
    for phase in ("serial", "peer"):
        for op in ("geterror", "clearcolor"):
            groups[phase, op, 0] = 24
        for op in ("teximage", "texsub"):
            for n, reps in ((262144, 5), (4194304, 5), (20736000, 3), (67108864, 3)):
                groups[phase, op, n] = reps
        for n in (65536, 262144, 4194304, 16777216):
            groups[phase, "readpixels", n] = 5
        for target in ("vbo", "pbo"):
            for op in ("data", "sub", "mapread"):
                for n in (65536, 4194304, 16777216):
                    groups[phase, f"{target}_{op}", n] = 5
            for op in ("unmap", "flush"):
                groups[phase, f"{target}_{op}", 4194304] = 5
    return groups


def read_capture(path):
    log = path.read_text().replace("\r", "")
    if log.count("TRANSFER_CAPTURE_BEGIN") != 1 or log.count("TRANSFER_CAPTURE_END") != 1:
        raise ValueError(f"{path}: missing/duplicate capture")
    body = log.split("TRANSFER_CAPTURE_BEGIN\n", 1)[1].split("\nTRANSFER_CAPTURE_END", 1)[0]
    if "PASS: actual Browser transfer benchmark wire" not in body:
        raise ValueError(f"{path}: missing Guest success")
    rows = {}
    for line in body.splitlines():
        if not line.startswith("TRANSFER phase="):
            continue
        m = ROW.fullmatch(line)
        if not m:
            raise ValueError(f"{path}: malformed record")
        phase, op, n, rep, api, settled, peer, gap = m.groups()
        key = (phase, op, int(n), int(rep))
        if key in rows:
            raise ValueError(f"{path}: duplicate record {key}")
        rec = tuple(map(int, (api, settled, peer, gap)))
        if rec[0] <= 0 or rec[1] < rec[0] or (phase == "serial" and (rec[2] or rec[3])):
            raise ValueError(f"{path}: invalid timing {key} {rec}")
        rows[key] = rec
    required = {(*k, i) for k, n in expected().items() for i in range(n)}
    if set(rows) != required:
        raise ValueError(f"{path}: incomplete keys, missing {sorted(required - set(rows))[:8]}")
    count = re.search(r"^TRANSFER_COUNT (\d+)$", body, re.M)
    if not count or int(count.group(1)) != len(rows):
        raise ValueError(f"{path}: record count mismatch")
    return rows


def percentile(values, p):
    return sorted(values)[max(0, math.ceil(len(values) * p) - 1)]


def summarize(records, size):
    api, settled, peer, gap = map(list, zip(*(values for _, values in records)))
    warm = [values for rep, values in records if rep]
    payload = size * len(records) / (1024 * 1024)
    return {
        "samples": len(records),
        "api_p50_us": statistics.median(api),
        "api_p95_us": percentile(api, .95),
        "api_max_us": max(api),
        "settled_p50_us": statistics.median(settled),
        "settled_p95_us": percentile(settled, .95),
        "api_mib_s": payload * 1e6 / sum(api) if size else None,
        "settled_mib_s": payload * 1e6 / sum(settled) if size else None,
        "warm_api_p50_us": statistics.median(v[0] for v in warm),
        "warm_settled_p50_us": statistics.median(v[1] for v in warm),
        "peer_progress_percent": 100 * sum(n > 0 for n in peer) / len(peer),
        "peer_p50_count": statistics.median(peer),
        "peer_gap_p50_us": statistics.median(gap),
        "peer_gap_p95_us": percentile(gap, .95),
    }


def main():
    p = argparse.ArgumentParser()
    p.add_argument("evidence", type=Path)
    p.add_argument("--rounds", type=int, default=3)
    p.add_argument("--out", type=Path)
    p.add_argument("--run-map", type=Path, help="JSON mapping expected run names to kept retry names")
    p.add_argument("--pbo", action="store_true", help="also summarize separate PBO image timing probes")
    args = p.parse_args()
    grouped = defaultdict(list)
    raw = []
    run_map = json.loads(args.run_map.read_text()) if args.run_map else {}
    for mode in MODES:
        for r in range(1, args.rounds + 1):
            name = f"{mode}-r{r}"
            name = run_map.get(name, name)
            if (args.evidence / f"{name}.exit").read_text().strip() != "0":
                raise ValueError(f"failed runner: {name}")
            for (phase, op, n, rep), rec in read_capture(args.evidence / name / "console.log").items():
                grouped[mode, phase, op, n].append((rep, rec))
                raw.append(dict(mode=mode, round=r, phase=phase, op=op, bytes=n, rep=rep,
                                api_us=rec[0], settled_us=rec[1], peer=rec[2], gap_us=rec[3]))
    rows = [dict(mode=mode, phase=phase, op=op, bytes=n, **summarize(records, n))
            for (mode, phase, op, n), records in sorted(grouped.items())]
    out = args.out or args.evidence
    out.mkdir(parents=True, exist_ok=True)
    for name, data in (("samples.csv", raw), ("summary.csv", rows)):
        with (out / name).open("w", newline="") as f:
            writer = csv.DictWriter(f, fieldnames=list(data[0]))
            writer.writeheader()
            writer.writerows(data)
    (out / "summary.json").write_text(json.dumps(rows, indent=2) + "\n")
    mix = defaultdict(list)
    for rec in raw:
        if not rec["bytes"]:
            continue
        kind = "readback" if rec["op"] == "readpixels" or rec["op"].endswith("mapread") else "upload"
        mix[rec["mode"], rec["phase"], kind].append(rec)
    aggregates = []
    for (mode, phase, kind), records in sorted(mix.items()):
        payload = sum(r["bytes"] for r in records) / (1024 ** 3)
        aggregates.append(dict(mode=mode, phase=phase, kind=kind, samples=len(records),
                               payload_gib=payload,
                               api_gib_s=payload * 1e6 / sum(r["api_us"] for r in records),
                               settled_gib_s=payload * 1e6 / sum(r["settled_us"] for r in records)))
    with (out / "aggregate.csv").open("w", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=list(aggregates[0]))
        writer.writeheader()
        writer.writerows(aggregates)
    if args.pbo:
        samples = defaultdict(list)
        pbo_row = re.compile(r"(PBO_(?:IMAGE|SUBIMAGE|ALLOCATED_IMAGE|ALLOCATED_SUBIMAGE)) bytes=(\d+) elapsed_us=(\d+)")
        expected_pbo = {"PBO_IMAGE", "PBO_SUBIMAGE", "PBO_ALLOCATED_IMAGE", "PBO_ALLOCATED_SUBIMAGE"}
        for mode in MODES:
            for r in range(1, args.rounds + 1):
                name = f"pbo-{mode}-r{r}"
                if (args.evidence / f"{name}.exit").read_text().strip() != "0":
                    raise ValueError(f"failed PBO runner: {name}")
                log = (args.evidence / name / "console.log").read_text()
                if "PASS: actual Browser PBO image snapshot and padded wire" not in log:
                    raise ValueError(f"missing PBO Guest pass: {name}")
                found = {}
                for op, n, value in pbo_row.findall(log):
                    if int(n) != 4194304 or (op in found and found[op] != int(value)):
                        raise ValueError(f"invalid PBO timing: {name}")
                    found[op] = int(value)
                if set(found) != expected_pbo:
                    raise ValueError(f"incomplete PBO timing: {name}")
                for op, value in found.items():
                    samples[mode, op].append(value)
        pbo = [dict(mode=mode, op=op, samples_us=values, median_us=statistics.median(values))
               for (mode, op), values in sorted(samples.items())]
        (out / "pbo-summary.json").write_text(json.dumps(pbo, indent=2) + "\n")
    print(f"{len(raw)} verified samples, {len(rows)} groups")


if __name__ == "__main__":
    main()
