#!/usr/bin/env python3
"""Build an observation-only external copy of Fiberish.Core against existing native/test dependencies.
Never writes the repo or input artifact directory. Requires a matching native Release output.
"""
import argparse
import hashlib
import pathlib
import shutil
import subprocess
import xml.sax.saxutils as xml

parser = argparse.ArgumentParser()
parser.add_argument("--artifacts", required=True, type=pathlib.Path,
                    help="matching Fiberish.Tests/bin/Release/net12.0 directory")
parser.add_argument("--generator", required=True, type=pathlib.Path,
                    help="matching Fiberish.FsName.Generator.dll")
parser.add_argument("--logging-generator", required=True, type=pathlib.Path)
parser.add_argument("--dotnet", required=True, type=pathlib.Path)
parser.add_argument("--out", required=True, type=pathlib.Path)
args = parser.parse_args()
repo = pathlib.Path(__file__).resolve().parents[2]
out = args.out.resolve()
out.mkdir(parents=True, exist_ok=False)
artifacts = args.artifacts.resolve()
core = out / "core"
app = out / "app"
core.mkdir()
app.mkdir()
sources = subprocess.check_output(["git", "ls-files", "--cached", "--others", "--exclude-standard", "Fiberish.Core"], cwd=repo, text=True).splitlines()
for name in sources:
    # Match the native Compile items in Fiberish.Core.csproj.
    if name.endswith(".cs") and name != "Fiberish.Core/Core/KernelScheduler.BrowserSync.cs":
        target = core / pathlib.Path(name).relative_to("Fiberish.Core")
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(repo / name, target)

def patch(path, old, new):
    p = core / path
    s = p.read_text()
    if s.count(old) != 1:
        raise ValueError(f"Expected exactly one hook site: {path}: {old}")
    p.write_text(s.replace(old, new))

# Same call/control flow, quota and status semantics. Null sink allows overhead controls.
patch("Core/KernelScheduler.cs", "        StampReady(task, IsInteractiveDispatch(task));\n",
      "        SchedulerBaselineTrace.Ready(task);\n        StampReady(task, IsInteractiveDispatch(task));\n")
patch("Core/KernelScheduler.cs", "                        task.RunSlice(instructionLimit);",
      """                        SchedulerBaselineTrace.Begin(task, instructionLimit);
                        try { task.RunSlice(instructionLimit); }
                        finally { SchedulerBaselineTrace.End(task); }""")
# Actual native-entry point (distinct from managed continuation-only dispatch).
patch("Core/FiberTask.cs", "#endif\n            BeginGuestCpuAccounting();\n            try",
      "#endif\n            SchedulerBaselineTrace.Guest(this);\n            BeginGuestCpuAccounting();\n            try")
patch("Syscalls/SyscallHandlers.Thread.cs", "        return woken;\n    }\n\n    private ValueTask<int> FutexWait",
      "        if (engine.Owner is FiberTask traceTask) SchedulerBaselineTrace.FutexWake(traceTask, woken);\n        return woken;\n    }\n\n    private ValueTask<int> FutexWait")
shutil.copyfile(repo / "benchmark/scheduler-baseline/Trace.cs", core / "Trace.cs")

def ref(name, path):
    return f'<Reference Include="{xml.escape(name)}"><HintPath>{xml.escape(str(path))}</HintPath></Reference>'

deps = ["Fiberish.X86", "Fiberish.SilkFS", "LibObjectFile", "Microsoft.Extensions.Logging"]
# Logging.Abstractions may be shared framework or an artifact, depending on SDK.
if (artifacts / "Microsoft.Extensions.Logging.Abstractions.dll").exists():
    deps.append("Microsoft.Extensions.Logging.Abstractions")
references = "".join(ref(n, artifacts / (n + ".dll")) for n in deps)
props = """<TargetFramework>net12.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings>
<Nullable>enable</Nullable><AllowUnsafeBlocks>true</AllowUnsafeBlocks>
<DefineConstants>FIBER_GUEST_AARCH64;FIBER_GUEST_I386</DefineConstants>
<EnableDefaultCompileItems>true</EnableDefaultCompileItems>
<UseSharedCompilation>false</UseSharedCompilation>"""
# FrameworkReference supplies Logging.Abstractions on SDKs with package pruning.
framework = '<FrameworkReference Include="Microsoft.AspNetCore.App" />'
(core / "Fiberish.Core.csproj").write_text(f'''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>{props}</PropertyGroup><ItemGroup>
{references}{framework}<Analyzer Include="{xml.escape(str(args.generator.resolve()))}"/><Analyzer Include="{xml.escape(str(args.logging_generator.resolve()))}"/>
</ItemGroup></Project>''')
shutil.copyfile(repo / "benchmark/scheduler-baseline/Program.cs", app / "Program.cs")
(app / "Podish.Benchmarks.csproj").write_text(f'''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>{props}
<OutputType>Exe</OutputType><AssemblyName>Podish.Benchmarks</AssemblyName>
</PropertyGroup><ItemGroup>{references}{framework}<ProjectReference Include="../core/Fiberish.Core.csproj"/>
</ItemGroup></Project>''')
# Pin SDK; copy only metadata (never edit earlier evidence).
shutil.copyfile(repo / "global.json", out / "global.json")
with (out / "build.log").open("w") as log:
    subprocess.run([str(args.dotnet.resolve()), "build", str(app / "Podish.Benchmarks.csproj"),
                    "-c", "Release", "-m:1", "--nologo"], cwd=out, stdout=log,
                   stderr=subprocess.STDOUT, check=True)
bin_dir = app / "bin/Release/net12.0"
for path in artifacts.iterdir():
    if path.suffix in (".dylib", ".so") or path.name == "fibercpu.dll":
        shutil.copyfile(path, bin_dir / path.name)
with (out / "artifacts.sha256").open("w") as f:
    for path in sorted(bin_dir.iterdir()):
        if path.is_file():
            f.write(f"{hashlib.sha256(path.read_bytes()).hexdigest()}  {path.name}\n")
print(bin_dir / "Podish.Benchmarks.dll")
