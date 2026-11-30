#!/bin/sh
set -eu

if [ "$#" -ne 3 ]; then
    echo "usage: sh $0 SCRATCH_SOURCE NATIVE_BUILD OUTPUT_JSON" >&2
    exit 2
fi

fixture=$(cd "$(dirname "$0")" && pwd)
source=$(cd "$1" && pwd)
native=$(cd "$2" && pwd)
output_dir=$(cd "$(dirname "$3")" && pwd)
output="$output_dir/$(basename "$3")"

clang -target aarch64-linux-gnu -c "$fixture/urgent-signal-guest.s" -o "$output.o"
llvm-objcopy -O binary --only-section=.text "$output.o" "$output.bin"
llvm-objdump -d "$output.o" > "$output.asm"

python3 - "$source" "$fixture" <<'PY'
from pathlib import Path
from shutil import copyfile
import sys

loader = Path(sys.argv[1]) / "Fiberish.Tests" / "Loader"
path = loader / "Elf64LoaderTests.cs"
code = path.read_text(encoding="utf-8")
original = "public class Elf64LoaderTests"
partial = "public partial class Elf64LoaderTests"
if code.count(original) == 1:
    path.write_text(code.replace(original, partial), encoding="utf-8")
elif code.count(partial) != 1:
    raise SystemExit("Could not locate the test class in the scratch checkout")
copyfile(Path(sys.argv[2]) / "UrgentIngressBenchmark.cs", loader / "UrgentIngressBenchmark.cs")
PY

cd "$source"
PODISH_INGRESS_CODE="$output.bin" PODISH_INGRESS_MEASUREMENT="$output" \
    FIBERCPU_LLVM_JIT="${FIBERCPU_LLVM_JIT:-0}" \
    dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release --nologo \
    -p:FiberGuestI386=false -p:FiberAArch64Smp=true -p:FiberishSkipNativeBuild=true \
    -p:NativeBuildDir="$native" --filter 'FullyQualifiedName~UrgentIngressFirstSignalInstructionBenchmark'
