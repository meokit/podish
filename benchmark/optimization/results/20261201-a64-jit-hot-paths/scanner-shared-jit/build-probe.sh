#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 5 ]]; then
    echo "usage: $0 CANDIDATE_SOURCE CANDIDATE_BUILD CLEAN_CLI_DIR PROBE_PATCH OUTPUT_CLI_DIR" >&2
    exit 2
fi

source=$1
build=$2
clean=$3
patch=$(cd "$(dirname "$4")" && pwd)/$(basename "$4")
output=$5

mkdir "$output"
cp -pR "$clean/." "$output/"
git -C "$source" apply --check "$patch"
git -C "$source" apply "$patch"
trap 'git -C "$source" apply --reverse "$patch"' EXIT
cmake --build "$build" --parallel 12 --target fibercpu
cp "$build/libfibercpu.dylib" "$output/libfibercpu.dylib"
shasum -a 256 "$patch" "$output/libfibercpu.dylib" "$output/Podish.Cli.dll" "$output/Fiberish.Core.dll"
