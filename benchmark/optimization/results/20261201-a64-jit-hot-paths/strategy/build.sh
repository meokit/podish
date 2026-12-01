#!/bin/bash
set -euo pipefail

scratch=$1
integration=$2
deps=$3
phase=$4
here=$(cd "$(dirname "$0")" && pwd)
export PATH="/opt/homebrew/opt/llvm@21/bin:/opt/homebrew/bin:$PATH"

case "$phase" in
    release)
        cp -cR "$integration/src" "$scratch/src"
        (cd "$scratch/src" && git apply --check "$here/strategy.patch" && git apply "$here/strategy.patch")
        cmake -S "$scratch/src/libfibercpu" -B "$scratch/build" -G Ninja -DCMAKE_BUILD_TYPE=Release \
            -DCMAKE_C_COMPILER=/opt/homebrew/opt/llvm@21/bin/clang \
            -DCMAKE_CXX_COMPILER=/opt/homebrew/opt/llvm@21/bin/clang++ -DPython3_EXECUTABLE=/opt/homebrew/bin/python3 \
            -DLLVM_DIR=/opt/homebrew/opt/llvm@21/lib/cmake/llvm \
            -DFETCHCONTENT_SOURCE_DIR_SIMDE="$deps/simde-src" \
            -DFETCHCONTENT_SOURCE_DIR_UNORDERED_DENSE="$deps/unordered_dense-src" \
            -DFIBERCPU_BAKING_PRESET=3m -DFIBERCPU_GUEST_I386=ON -DFIBERCPU_GUEST_AARCH64=ON \
            -DFIBERCPU_AARCH64_SMP=ON -DFIBERCPU_I386_SMP=ON -DFIBERCPU_ENABLE_LLVM_JIT=ON \
            -DFIBERCPU_TEST_AARCH64=ON -DFIBERCPU_TEST_I386_SMP=ON
        ;;
    profile)
        diagnostics=${5:?path to GCC diagnostics.patch}
        (cd "$scratch/src" && git apply --check "$diagnostics" && git apply "$diagnostics")
        ;;
    *) printf 'Unknown build phase %s\n' "$phase" >&2; exit 2 ;;
esac

cmake --build "$scratch/build" --parallel 12
ctest --test-dir "$scratch/build" --output-on-failure
cp -cR "$integration/candidate-cli" "$scratch/$phase-cli"
cp "$scratch/build/libfibercpu.dylib" "$scratch/$phase-cli/libfibercpu.dylib.next"
mv "$scratch/$phase-cli/libfibercpu.dylib.next" "$scratch/$phase-cli/libfibercpu.dylib"
shasum -a256 "$scratch/$phase-cli/Podish.Cli.dll" "$scratch/$phase-cli/Fiberish.Core.dll" \
    "$scratch/$phase-cli/libfibercpu.dylib"
