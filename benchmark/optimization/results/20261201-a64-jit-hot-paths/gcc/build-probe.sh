#!/usr/bin/env bash
set -euo pipefail
D=$(cd "$(dirname "$0")" && pwd -P)
if [[ $# -ne 2 ]]; then
    echo "Usage: bash $0 INTEGRATION_DIR RUNTIME_DIR" >&2
    exit 2
fi
I=$(cd "$1" && pwd)
R=$(cd "$2" && pwd)
export PATH="/opt/homebrew/opt/llvm@21/bin:/opt/homebrew/bin:$R/sdk11:$HOME/.orbstack/bin:$PATH"
if [[ ! -d "$D/src" ]]; then
    cp -cR "$I/src" "$D/src"
fi
if ! GIT_CEILING_DIRECTORIES="$D" git -C "$D/src" apply --reverse --check "$D/arm-path-probe.patch" 2>/dev/null; then
    GIT_CEILING_DIRECTORIES="$D" git -C "$D/src" apply "$D/arm-path-probe.patch"
fi
cmake -S "$D/src/libfibercpu" -B "$D/build" -G Ninja -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_C_COMPILER=/opt/homebrew/opt/llvm@21/bin/clang \
    -DCMAKE_CXX_COMPILER=/opt/homebrew/opt/llvm@21/bin/clang++ -DPython3_EXECUTABLE=/opt/homebrew/bin/python3 \
    -DLLVM_DIR=/opt/homebrew/opt/llvm@21/lib/cmake/llvm \
    -DFETCHCONTENT_SOURCE_DIR_SIMDE="$R/native-smp/_deps/simde-src" \
    -DFETCHCONTENT_SOURCE_DIR_UNORDERED_DENSE="$R/native-smp/_deps/unordered_dense-src" \
    -DFIBERCPU_BAKING_PRESET=3m -DFIBERCPU_GUEST_I386=ON -DFIBERCPU_GUEST_AARCH64=ON \
    -DFIBERCPU_AARCH64_SMP=ON -DFIBERCPU_I386_SMP=ON -DFIBERCPU_ENABLE_LLVM_JIT=ON \
    -DFIBERCPU_TEST_AARCH64=ON -DFIBERCPU_TEST_I386_SMP=ON
cmake --build "$D/build" --parallel 12
if [[ ! -d "$D/cli" ]]; then cp -cR "$I/candidate-cli" "$D/cli"; fi
cp -c "$D/build/libfibercpu.dylib" "$D/cli/libfibercpu.dylib.next"
mv "$D/cli/libfibercpu.dylib.next" "$D/cli/libfibercpu.dylib"
shasum -a256 "$I/approved.patch" "$I/candidate-cli/libfibercpu.dylib" "$D/arm-path-probe.patch" \
    "$D/cli/libfibercpu.dylib" "$D/cli/Podish.Cli.dll"
ctest --test-dir "$D/build" --output-on-failure
