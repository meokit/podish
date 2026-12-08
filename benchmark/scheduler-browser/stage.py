#!/usr/bin/env python3
"""Stage a disposable Browser diagnostic source tree. Does not compile or start a browser."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess

p = argparse.ArgumentParser()
p.add_argument("--archive", type=Path, required=True, help="verified AArch64 1.5m WasmBlockJit libfibercpu.a")
p.add_argument("--sqlite", type=Path, required=True, help="matching prebuilt Browser libsqlite3.a")
p.add_argument("--out", type=Path, required=True, help="nonexistent external directory")
args = p.parse_args()
repo = Path(__file__).resolve().parents[2]
out = args.out.resolve()
if out == repo or repo in out.parents:
    raise SystemExit("stage outside the repository")
archives = {
    "Fiberish.X86/build_native/browser-wasm/net12.0/1.5m/aarch64/libfibercpu.a": args.archive.resolve(),
    "Podish.Browser/obj/sqlite-opfs/libsqlite3.a": args.sqlite.resolve(),
}
for src in archives.values():
    if not src.is_file() or not src.stat().st_size:
        raise SystemExit(f"Missing archive: {src}")
out.mkdir(parents=True, exist_ok=False)
projects = ["Fiberish.Core", "Fiberish.X86", "Fiberish.SilkFS",
            "Fiberish.FsName.Generator", "Podish.Logging.Generator"]
files = subprocess.check_output(["git", "ls-files", *projects], cwd=repo, text=True).splitlines()
files += ["Directory.Build.props", "global.json", "NuGet.Config",
          "Podish.Browser/BrowserSabInterop.cs", "Podish.Browser/BrowserEventDispatcher.cs",
          "Podish.Browser/native/sqlite/opfs_library.js"]
for name in files:
    src = repo / name
    if src.is_file():
        dst = out / name
        dst.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(src, dst)

def patch(rel, old, new):
    dst = out / rel
    s = dst.read_text()
    if s.count(old) != 1:
        raise ValueError(f"Unexpected hook site {rel}: {old}")
    dst.write_text(s.replace(old, new))

# Same observation hooks as the accepted Native harness; no policy modification.
patch("Fiberish.Core/Core/KernelScheduler.cs", "        if (ShouldUseForegroundQueue(task))\n",
      "        SchedulerBaselineTrace.Ready(task);\n        if (ShouldUseForegroundQueue(task))\n")
patch("Fiberish.Core/Core/KernelScheduler.cs", "                        task.RunSlice(instructionLimit);",
      """                        SchedulerBaselineTrace.Begin(task, instructionLimit);
                        try { task.RunSlice(instructionLimit); }
                        finally { SchedulerBaselineTrace.End(task); }""")
patch("Fiberish.Core/Core/FiberTask.cs", "#endif\n            BeginGuestCpuAccounting();\n            try",
      "#endif\n            SchedulerBaselineTrace.Guest(this);\n            BeginGuestCpuAccounting();\n            try")
# Only observation in the disposable source copy; measure the exact host
# yield and whole idle boundary without an extra managed await wrapper.
patch("Fiberish.Core/Core/KernelScheduler.cs", "                        await yieldToHost();",
      """                        var benchmarkYieldBegin = Stopwatch.GetTimestamp();
                        await yieldToHost();
                        SchedulerBaselineTrace.HostYield(benchmarkYieldBegin, Stopwatch.GetTimestamp());""")
patch("Fiberish.Core/Core/KernelScheduler.cs", "                    if (waitForInterrupt == null)\n                        WaitForEvent(waitTimeMs, infiniteWait);",
      """                    var benchmarkIdleBegin = Stopwatch.GetTimestamp();
                    if (waitForInterrupt == null)
                        WaitForEvent(waitTimeMs, infiniteWait);""")
patch("Fiberish.Core/Core/KernelScheduler.cs", "#if PODISH_BOOT_PROFILE\n                    bootProfile.RecordIdle(waitStart);",
      """                    SchedulerBaselineTrace.IdleWait(benchmarkIdleBegin, Stopwatch.GetTimestamp());
#if PODISH_BOOT_PROFILE
                    bootProfile.RecordIdle(waitStart);""")
shutil.copyfile(repo / "benchmark/scheduler-baseline/Trace.cs", out / "Fiberish.Core/Trace.cs")

bench = out / "benchmark/scheduler-browser"
bench.mkdir(parents=True)
src_bench = Path(__file__).resolve().parent
for name in ("BrowserBench.csproj", "BrowserBench.cs"):
    shutil.copyfile(src_bench / name, bench / name)
shutil.copytree(src_bench / "wwwroot", bench / "wwwroot")
for name in ("sab-ring.mjs", "interrupt-controller.mjs"):
    shutil.copyfile(repo / "Podish.Browser/frontend/public" / name, bench / "wwwroot" / name)
# Reuse exact native work/guest machine code and recorder instead of maintaining
# divergent ARM instruction arrays. Only make Program partial in the staged copy.
native = (repo / "benchmark/scheduler-baseline/Program.cs").read_text()
assert native.count("static class Program") == 1
native = native.replace("static class Program", "static partial class Program")
# Do not let the native CLI entry point start a host Thread in Browser.
# Its private native-only methods remain unreachable and can be trimmed.
start = native.index("    public static int Main(string[] args)")
end = native.index("    sealed class Scope", start)
native = native[:start] + "    public static int Main(string[] args) => 0;\n\n" + native[end:]
# Keep only the common fixture, real guest code and recorder. Native-only
# Fair/Io/Futex drivers are not compiled (notably Thread.Start/WaitOne).
start = native.index("    static object Fair(")
end = native.index("    struct IoRecord", start)
native = native[:start] + native[end:]
start = native.index("    static object Io(")
native = native[:start] + "}\n"
assert "thread.Start()" not in native and "new Thread(" not in native
# Browser publishes via the real SAB host; no native AutoResetEvent signal
# in the recorder is needed. The Browser-specific end hook announces parking.
old = "if (ReferenceEquals(task, Consumer) && task.Status == FiberTaskStatus.Waiting && Reads == 0)"
assert native.count(old) == 1
native = native.replace(old, "if (!OperatingSystem.IsBrowser() && ReferenceEquals(task, Consumer) && task.Status == FiberTaskStatus.Waiting && Reads == 0)")
(bench / "NativeWorkload.cs").write_text(native)
for dst, src in archives.items():
    target = out / dst
    target.parent.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(src, target)
manifest = {
    "commit": subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=repo, text=True).strip(),
    "cpu_archive": hashlib.sha256(args.archive.read_bytes()).hexdigest(),
    "sqlite_archive": hashlib.sha256(args.sqlite.read_bytes()).hexdigest(),
    "original_production_sha256": {name: hashlib.sha256((repo/name).read_bytes()).hexdigest()
                                    for name in files if (repo/name).is_file()},
    "staged_sources_sha256": {str(f.relative_to(out)): hashlib.sha256(f.read_bytes()).hexdigest()
                              for f in sorted(out.rglob("*")) if f.is_file()},
    "status": "staged_not_built_not_measured"
}
(out / "stage-manifest.json").write_text(json.dumps(manifest, indent=2) + "\n")
print(bench / "BrowserBench.csproj")
