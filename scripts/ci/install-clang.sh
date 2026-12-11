#!/bin/sh
# Install a usable C/C++ toolchain for the Native builds.
#
# clang-20 + libc++-20-dev are not guaranteed on every ubuntu-latest image, so
# probe from newest to oldest and install the matching libc++ package. The
# chosen binary is printed and its directory is prepended to GITHUB_PATH.
set -eu

if command -v clang++ >/dev/null 2>&1 && ! command -v apt-get >/dev/null 2>&1; then
    clang++ --version | head -1
    exit 0
fi

sudo apt-get update
sudo apt-get install -y cmake ninja-build

if apt-cache show clang-20 >/dev/null 2>&1; then
    sudo apt-get install -y clang-20 libc++-20-dev libc++abi-20-dev
    llvm_dir=/usr/lib/llvm-20/bin
elif apt-cache show clang-19 >/dev/null 2>&1; then
    sudo apt-get install -y clang-19 libc++-19-dev libc++abi-19-dev
    llvm_dir=/usr/lib/llvm-19/bin
elif apt-cache show clang-18 >/dev/null 2>&1; then
    sudo apt-get install -y clang-18 libc++-18-dev libc++abi-18-dev
    llvm_dir=/usr/lib/llvm-18/bin
else
    sudo apt-get install -y clang libc++-dev libc++abi-dev
    llvm_dir=/usr/bin
fi

if [ -n "${GITHUB_PATH:-}" ]; then
    echo "$llvm_dir" >> "$GITHUB_PATH"
fi
echo "Selected compiler directory: $llvm_dir"
"$llvm_dir/clang++" --version | head -1
