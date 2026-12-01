#!/bin/sh
# Build a clean package from the cf4ee31e native-source archive.
set -eu

archive=$1
workspace=$2
runtime=$3
output=$4
mkdir -p "$output/source" "$output/cli"
tar xzf "$archive" -C "$output/source"
export PATH="/opt/homebrew/opt/llvm@21/bin:/opt/homebrew/bin:$runtime/sdk11:$PATH"
cmake -S "$output/source/libfibercpu" -B "$output/build" -G Ninja -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_C_COMPILER=/opt/homebrew/opt/llvm@21/bin/clang \
    -DCMAKE_CXX_COMPILER=/opt/homebrew/opt/llvm@21/bin/clang++ -DPython3_EXECUTABLE=/opt/homebrew/bin/python3 \
    -DLLVM_DIR=/opt/homebrew/opt/llvm@21/lib/cmake/llvm -DFETCHCONTENT_BASE_DIR="$runtime/native-smp/_deps" \
    -DFIBERCPU_BAKING_PRESET=3m -DFIBERCPU_GUEST_I386=ON -DFIBERCPU_GUEST_AARCH64=ON \
    -DFIBERCPU_AARCH64_SMP=ON -DFIBERCPU_I386_SMP=ON -DFIBERCPU_ENABLE_LLVM_JIT=ON \
    -DFIBERCPU_TEST_AARCH64=ON -DFIBERCPU_TEST_I386_SMP=ON
cmake --build "$output/build" --parallel 12
ctest --test-dir "$output/build" --output-on-failure
cp -cR "$workspace/delivery-cli/." "$output/cli/"
cp -c "$output/build/libfibercpu.dylib" "$output/cli/libfibercpu.dylib.next"
mv "$output/cli/libfibercpu.dylib.next" "$output/cli/libfibercpu.dylib"
shasum -a 256 "$output/cli/libfibercpu.dylib"
