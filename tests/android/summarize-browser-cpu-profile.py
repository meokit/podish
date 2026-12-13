#!/usr/bin/env python3
"""Attribute Chrome owner Worker CPU profiles to the exact native Wasm symbol map.

V8 profiles sample the owner isolate, not the parallel background compilation
threads. Weighted wall samples in atomic.wait and instrumentation are reported
separately from application work. Guest dynamic modules are identified by
wasm:// URLs; stripped R2R method indices remain explicitly unattributed.
"""
import argparse
import collections
import json
from pathlib import Path
import re


def load_symbols(path):
    return {int(index): name for line in path.read_text().splitlines()
            if ":" in line for index, name in [line.split(":", 1)]}


def attribution(frame, symbols):
    name, url = frame.get("functionName", ""), frame.get("url", "")
    index = re.search(r"wasm-function\[(\d+)\]", name)
    if "dotnet.native." in url and ".wasm" in url and index:
        name = symbols.get(int(index[1]), name)
        if "BrowserIrqWait" in name:
            category = "IRQ wait"
        elif re.search(r"::CachedBlock\d+\(", name):
            category = "linked guest Wasm blocks"
        elif "TryLinkedBlockCache" in name:
            category = "linked block installation lookup"
        elif "ProfileEntry" in name or "ProfileGlobalWasmEntry" in name or "HotProfile" in name:
            category = "diagnostic hot counters"
        elif "ArmWasmJitBranch" in name or "TryChainBlock" in name or "ResolveBranchTargetSlow" in name:
            category = "guest branch/link dispatch"
        elif (name == "StaticHandlerDispatch" or "DispatchWrapper" in name or "IntegerLogic" in name or
              "LoadStoreLogic" in name or "MemoryOpGeneric" in name or
              ("BuildInteger" in name and "NativeIntegerBuilder" in name and "operator()" in name)):
            category = "threaded interpreter handlers"
        elif ("BlockEmitter" in name or "WasmCodeEmitter" in name or "CompileArmWasmBatch" in name or
              "ArmWasmBatchCache" in name or "WasmTablePool" in name):
            category = "JIT builder/cache"
        elif ("BuildInteger" in name or "BuildMemory" in name or "BuildBlock" in name or
              "Decode" in name or "FindBakedArm" in name or "BuildVector" in name or
              "cache_arm_block" in name or "lookup_arm_block" in name):
            category = "guest decode/cache lookup"
        elif "aarch64::Run(" in name or "RunArmEngine" in name or "FiberArmJitLeave" in name:
            category = "guest outer dispatch/run"
        elif "gc_heap" in name or "GCHeap" in name or "GCToEE" in name or "GCInterface" in name:
            category = "CoreCLR GC"
        elif any(x in name for x in ("memcpy", "memmove", "memset")):
            category = "memory copy/clear"
        elif "fiberish::" in name or "AArch64_" in name or "X86_" in name:
            category = "other guest native CPU/MMU"
        else:
            category = "other native runtime"
        return category, name
    if ".r2r." in url and ".wasm" in url:
        return "CoreCLR R2R managed (stripped)", name
    if url.startswith("wasm://") and index:
        return "generated guest Wasm JIT", name + " " + url
    if name in ("(idle)", "(root)", "(program)"):
        return "idle/unattributed", name
    if name == "(garbage collector)":
        return "V8 GC", name
    if ".js" in url or ".mjs" in url:
        return "JS host/interop", name + " " + url.rsplit("/", 1)[-1]
    return "other/unattributed", name


def summarize(path, symbols, grouped_jit=False):
    raw = json.loads(path.read_text())
    nodes = {n["id"]: n["callFrame"] for n in raw["nodes"]}
    category_times, leaf_times, jit_times = collections.Counter(), collections.Counter(), collections.Counter()
    for node_id, duration in zip(raw["samples"], raw["timeDeltas"]):
        category, name = attribution(nodes[node_id], symbols)
        category_times[category] += duration
        leaf_times[(category, name)] += duration
        if grouped_jit and category == "generated guest Wasm JIT":
            # Historical ordinal-dispatch builds only. Direct-entry batches
            # and single-block SMP modules both use function 0 for guest code.
            index = re.search(r"wasm-function\[(\d+)\]", name)
            if index:
                jit_times["ordinal dispatcher" if int(index[1]) == 0 else "block bodies"] += duration
    total = sum(category_times.values())
    excluded = {"IRQ wait", "idle/unattributed", "diagnostic hot counters"}
    work = total - sum(category_times[k] for k in excluded)
    return {
        "path": str(path), "samples": len(raw["samples"]), "wall_us": total,
        "work_us": work,
        "categories": [{"category": k, "ms": v/1000, "wall_percent": 100*v/total,
                        "work_percent": 100*v/work if k not in excluded and work else None}
                       for k, v in category_times.most_common()],
        "grouped_jit": [{"category": k, "ms": v/1000, "wall_percent": 100*v/total,
                         "jit_percent": 100*v/sum(jit_times.values())}
                        for k, v in jit_times.most_common()],
        "leaves": [{"category": c, "name": n, "ms": v/1000, "wall_percent": 100*v/total,
                    "work_percent": 100*v/work if c not in excluded and work else None}
                   for (c,n), v in leaf_times.most_common(40)]
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--symbols", type=Path, required=True)
    parser.add_argument("--out", type=Path)
    parser.add_argument("--grouped-jit", action="store_true",
                        help="Legacy profiles only: split function 0 from bodies in ordinal-dispatch builds. "
                             "Omit for direct-entry batches and SMP workers.")
    parser.add_argument("profiles", type=Path, nargs="+")
    args = parser.parse_args()
    symbols = load_symbols(args.symbols)
    reports = [summarize(path, symbols, args.grouped_jit) for path in args.profiles]
    if args.out: args.out.write_text(json.dumps(reports, indent=2) + "\n")
    for report in reports:
        print(f"\n{Path(report['path']).name}: {report['samples']} samples, wall={report['wall_us']/1e6:.2f}s")
        for row in report["categories"]:
            work = "-" if row["work_percent"] is None else f"{row['work_percent']:.1f}%"
            print(f"  {row['wall_percent']:5.1f}% wall / {work:>6} work  {row['category']}")
        for row in report["grouped_jit"]:
            print(f"    {row['wall_percent']:5.2f}% wall / {row['jit_percent']:5.1f}% JIT  {row['category']}")
        print("  Highest leaf functions:")
        for row in report["leaves"][:12]:
            print(f"  {row['wall_percent']:5.2f}% {row['name'][:160]}")


if __name__ == "__main__":
    main()
