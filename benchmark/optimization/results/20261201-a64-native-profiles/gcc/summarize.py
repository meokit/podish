#!/usr/bin/env python3
"""Summarize GCC profiles from the OrbStack perf and macOS sample tools."""

import argparse
from collections import Counter, defaultdict
import csv
from dataclasses import dataclass, field
import json
from pathlib import Path, PurePosixPath
import re


PERF = re.compile(r"\s*(\S+)\s+(\d+)/\d+\s+[\d.]+:\s+\d+ cpu-clock:u:\s+([0-9a-f]+) (.*) \((.*)\)$")
THREAD = re.compile(r"^    (\d+) Thread_(\d+)(.*)$")
FRAME = re.compile(r"^    \+([ !:|+]*) (\d+) (.*?)\s+\(in ([^)]*)\)")
PASS_TIME = re.compile(r"^ (.+?)\s*:\s+([\d.]+)\s+\(\s*\d+%\)\s+([\d.]+)\s+\(\s*\d+%\)\s+([\d.]+)\s+\(\s*\d+%\)\s+(\S+)")
TOTAL_TIME = re.compile(r"^ TOTAL\s*:\s+([\d.]+)\s+([\d.]+)\s+([\d.]+)\s+(\S+)", re.M)
ASSEMBLY = "2c84254f7c04026567dc614742fdeeac42a787c9c7b5065a250841628b81f1e9"


@dataclass
class Frame:
    depth: int
    samples: int
    function: str
    image: str
    children: list = field(default_factory=list)


def native_profile(path):
    processes = Counter()
    images = Counter()
    cc1_ips = Counter()
    cc1_pids = set()
    for line in path.read_text().splitlines():
        match = PERF.fullmatch(line)
        if not match:
            raise ValueError(f"unexpected perf row {line!r}")
        process, pid, pc, _, image = match.groups()
        processes[process] += 1
        image = PurePosixPath(image).name
        images[image] += 1
        if image == "cc1":
            cc1_ips[int(pc, 16)] += 1
            cc1_pids.add(pid)
    return processes, images, cc1_ips, cc1_pids


def sample_threads(path):
    stacks = []
    for line in path.read_text().splitlines():
        if line.startswith("Sort by top of stack"):
            break
        if header := THREAD.match(line):
            samples, tid, name = header.groups()
            root = Frame(0, int(samples), f"{tid}{name}", "thread")
            stacks.append(root)
            parents = [root]
        elif frame := FRAME.match(line):
            indent, samples, name, image = frame.groups()
            node = Frame(len(indent), int(samples), name, image)
            while len(parents) > 1 and parents[-1].depth >= node.depth:
                parents.pop()
            parents[-1].children.append(node)
            parents.append(node)
    return stacks


def leaf_stacks(frame, path=()):
    path += (frame,)
    self_samples = frame.samples - sum(child.samples for child in frame.children)
    if self_samples < 0:
        raise ValueError(f"unbalanced sample counts for {frame.function}")
    if self_samples:
        yield path, self_samples
    for child in frame.children:
        yield from leaf_stacks(child, path)


def short_name(name):
    if wrapper := re.search(r"DispatchWrapper<&[^<]*?detail::(\w+)(?:<|\()", name):
        return f"DispatchWrapper::{wrapper[1]}"
    return name.replace("(anonymous namespace)", "anonymous namespace").split("(", 1)[0]


def host_profile(path):
    result = {}
    for thread in sample_threads(path):
        stacks = list(leaf_stacks(thread))
        worker = any("CompilationPool::CompilationPool" in node.function for stack, _ in stacks for node in stack)
        lane = ".NET Long Task" in thread.function or "Podish vCPU" in thread.function
        if not (worker or lane):
            continue
        categories = Counter()
        leaves = Counter()
        gvn = 0
        for stack, count in stacks:
            leaf = stack[-1]
            names = [node.function for node in stack]
            idle = leaf.function in {"__psynch_cvwait", "__semwait_signal", "__workq_kernreturn"}
            if idle:
                category = "condition_or_semaphore_wait"
            elif worker:
                in_gvn = any("PassModel<llvm::Function, llvm::GVNPass," in name for name in names)
                if in_gvn:
                    gvn += count
                if any("OptimizeLLVMFunction" in name for name in names):
                    category = "llvm_ir_optimization"
                elif any("PassManagerImpl::run" in name or "ConcurrentIRCompiler" in name for name in names):
                    category = "llvm_machine_codegen"
                else:
                    category = "compiler_other"
            elif any("aarch64::RunCooperative" in name for name in names):
                if leaf.image == "<unknown binary>":
                    category = "dispatcher_anonymous_callee"
                elif any("FiberArmJitTraceExecution" in name for name in names):
                    category = "dispatcher_instrumentation"
                else:
                    category = "dispatcher_named_frames"
            else:
                category = "runtime_outside_dispatcher"
            categories[category] += count
            if not idle:
                leaves[short_name(leaf.function)] += count
        result[thread.function] = {
            "role": "llvm compiler" if worker else "guest execution thread",
            "observations": thread.samples,
            "categories": dict(categories),
            "gvn_inclusive_observations": gvn,
            "top_nonwaiting_leaves": dict(leaves.most_common(12)),
        }
    return result


def scheduler_profile(path):
    installs = Counter()
    other = Counter()
    for row in csv.reader(path.open(newline="")):
        if row[0] == "arm_region_install":
            installs[int(row[1])] += 1
        elif row[0] == "worker_cpu_ns":
            other[row[0]] += int(row[1])
        else:
            other[row[0]] += 1
    return installs, other


def guest_symbols(path):
    result = []
    for line in path.read_text().splitlines():
        match = re.match(r"([0-9a-f]+) ([0-9a-f]+) [TWtw] (.+)$", line)
        if match:
            start, size, name = match.groups()
            start, size = int(start, 16), int(size, 16)
            if size:
                result.append((start, start + size, name))
    return sorted(result)


def text_bounds(path):
    match = re.search(r"\] +\.text +PROGBITS +([0-9a-f]+) +[0-9a-f]+ +([0-9a-f]+)", path.read_text())
    if not match:
        raise ValueError(f"cannot locate cc1 .text in {path}")
    start, size = (int(value, 16) for value in match.groups())
    return start, start + size


def describe(ips, symbols):
    import bisect

    starts = [start for start, _, _ in symbols]
    names = Counter()
    for ip, samples in ips.items():
        i = bisect.bisect_right(starts, ip) - 1
        if i >= 0 and ip < symbols[i][1]:
            names[symbols[i][2]] += samples
        else:
            names["unresolved"] += samples
    return names


def retired_profile(path):
    totals = {}
    recipes = defaultdict(Counter)
    publications = Counter()
    for row in csv.reader(path.open(newline="")):
        if row[0] == "total":
            totals[row[1]] = int(row[2])
        if row[0] == "compile" and row[1] != "recipe":
            _, recipe, outcome, _, _, _, _, prepare, codegen, link, _ = row
            record = recipes[f"{recipe}_{outcome}"]
            record["count"] += 1
            record["prepare_cpu_ns"] += int(prepare)
            record["codegen_cpu_ns"] += int(codegen)
            record["link_cpu_ns"] += int(link)
        if row[0] == "publish" and row[1] != "root":
            publications[row[-1]] += 1
    if not totals:
        raise ValueError(f"missing retirement totals in {path}")
    return {"instructions": totals,
            "compilations": {key: dict(value) for key, value in recipes.items()},
            "publication_outcomes": dict(publications)}


def workload(directory, name, symbols):
    processes, images, ips, pids = native_profile(directory / f"native-{name}-perf-samples.txt")
    installs, other = scheduler_profile(directory / f"{name}-scheduler.csv")
    pages = Counter()
    for ip, samples in ips.items():
        pages[ip & -4096] += samples
    output = {
        "native": {
            "process_samples": dict(processes),
            "image_samples": dict(images),
            "samples_by_cc1_symbol_top40": dict(describe(ips, symbols).most_common(40)),
            "cc1_pids": len(pids),
            "cc1_pages": len(pages),
        },
        "podish_scheduler": {
            **other,
            "region_installs": installs.total(),
            "distinct_install_pages": len(installs),
            "native_cc1_pages_with_install": len(installs.keys() & pages.keys()),
            "native_cc1_samples_on_pages_with_install": sum(pages[page] for page in installs),
        },
        "native_cc1_top_pages": [[hex(page), count, installs[page]] for page, count in pages.most_common(40)],
        "mac_sample": host_profile(directory / f"podish-{name}.sample"),
    }
    if (guest_pc_path := directory / f"{name}-guest-pc.csv").exists():
        guest_ips = Counter()
        syscalls = defaultdict(lambda: [0, 0])
        for row in csv.reader(guest_pc_path.open(newline="")):
            if row[0] == "pc":
                guest_ips[int(row[1], 16)] += 1
            elif row[0] == "syscall":
                number, duration = map(int, row[1:])
                syscalls[number][0] += 1
                syscalls[number][1] += duration
        start, end = text_bounds(directory / "native-cc1-sections.txt")
        guest_cc1_ips = {ip: count for ip, count in guest_ips.items() if start <= ip < end}
        guest_cc1_pages = Counter()
        for ip, count in guest_cc1_ips.items():
            guest_cc1_pages[ip & -4096] += count
        native_text = {ip: count for ip, count in ips.items() if start <= ip < end}
        native_names = describe(native_text, symbols)
        guest_names = describe(guest_cc1_ips, symbols)
        common = {symbol: [native_names[symbol], count] for symbol, count in guest_names.most_common()
                  if symbol in native_names and symbol != "unresolved"}
        output["podish_guest_pc"] = {
            "all_process_observations": guest_ips.total(),
            "cc1_text_range_observations": sum(guest_cc1_ips.values()),
            "native_cc1_text_range_observations": sum(native_text.values()),
            "cc1_symbol_samples_top40": dict(guest_names.most_common(40)),
            "native_and_guest_cc1_common_symbols_top40": dict(list(common.items())[:40]),
            "native_and_guest_cc1_top_pages": [
                [hex(page), pages[page], guest_cc1_pages[page]] for page, _ in guest_cc1_pages.most_common(40)
            ],
            "syscall_count_and_synchronous_host_cpu_ns": dict(sorted(syscalls.items())),
        }
    if (retired_path := directory / f"{name}-retired.csv").exists():
        output["instrumented_coverage"] = retired_profile(retired_path)
    return output


def phase_report(path):
    report = path.read_text()
    if f"{ASSEMBLY}  ./deflate-1.s" not in report:
        raise ValueError(f"unverified assembly in {path}")
    phases = {}
    for line in report.splitlines():
        if match := PASS_TIME.match(line):
            name, *times = match.groups()
            phases[name] = [*map(float, times[:3]), times[3]]
    total = TOTAL_TIME.search(report)
    duration = re.search(r"^cc1-optimize-j1=([\d.]+) ([\d.]+) ([\d.]+)$", report, re.M)
    if not (total and duration):
        raise ValueError(f"incomplete phase report in {path}")
    return {"bash_wall_user_system_s": list(map(float, duration.groups())),
            "total_user_system_wall_ggc": [*map(float, total.groups()[:3]), total[4]],
            "passes_user_system_wall_ggc": phases}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--phase-output", type=Path)
    args = parser.parse_args()
    nm_path = args.directory / "native-cc1-dynsym.txt"
    symbols = guest_symbols(nm_path) if nm_path.exists() else []
    result = {name: workload(args.directory, name, symbols) for name in ("cc1", "zlib")}
    for name in ("cc1-repeat", "cc1-workers4", "zlib-workers4"):
        if (capture := args.directory / f"{name}-retired.csv").exists():
            result[f"{name.replace('-', '_')}_instrumented_coverage"] = retired_profile(capture)
    args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    if args.phase_output:
        runs = []
        for index in range(1, 4):
            runs.append({key: phase_report(args.directory / f"ftime-{label}-pair-{index}.log")
                         for key, label in (("native", "native"), ("podish_fmul", "candidate"))})
        artifact = (args.directory / "ftime-package-sha.txt").read_text().split()[0]
        test_log = (args.directory / "ftime-ctest.log").read_text()
        passed = re.search(r"100% tests passed, 0 tests failed out of (\d+)", test_log)
        if not passed:
            raise ValueError("the FMUL package test result did not pass")
        phases = {"assembly_sha256": ASSEMBLY, "podish_native_library_sha256": artifact,
                  "podish_native_ctest_passed": int(passed[1]), "repetitions": runs}
        args.phase_output.write_text(json.dumps(phases, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
