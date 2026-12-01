#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C LANG=C TZ=UTC

gcc=/usr/local/bin/aarch64-linux-gnu-gcc
command=${1:?use prepare or run}
shift
case "$command" in
    prepare)
        archive=$(realpath "${1:?provide the pinned zlib archive}")
        output=$(realpath -m "${2:?provide the shared preprocessed output path}")
        work=$(mktemp -d)
        trap 'rm -rf -- "$work"' EXIT
        tar -xzf "$archive" -C "$work"
        cd "$work/zlib-1.3.1"
        CC="$gcc" CFLAGS='-O3 -save-temps=obj' ./configure --static
        make -j1 deflate.o
        cp deflate.i "$output"
        sha256sum "$output"
        ;;
    run)
        source=${1:?provide the shared preprocessed input path}
        phase=${2:?provide syntax or optimize}
        jobs=${3:?provide the number of copies to compile concurrently}
        [[ $jobs == 1 || $jobs == 4 ]]
        [[ $phase == syntax || $phase == optimize ]]
        work=$(mktemp -d)
        trap 'rm -rf -- "$work"' EXIT
        cc1=$($gcc -print-prog-name=cc1)
        sha256sum "$source"
        flags=(-quiet -fpreprocessed "$source" -O3 -frandom-seed=deflate)
        if [[ ${CC1_TIME_REPORT:-0} == 1 ]]; then flags+=(-ftime-report); fi

        compile() {
            if [[ $phase == syntax ]]; then
                "$cc1" "${flags[@]}" -fsyntax-only
            else
                "$cc1" "${flags[@]}" -o "$work/deflate-$1.s"
            fi
        }

        run_copies() {
            if [[ $jobs == 1 ]]; then
                compile 1
                return
            fi
            local index status=0 pid
            local pids=()
            for ((index = 1; index <= jobs; index++)); do
                compile "$index" &
                pids+=("$!")
            done
            for pid in "${pids[@]}"; do
                wait "$pid" || status=1
            done
            return "$status"
        }

        TIMEFORMAT="cc1-${phase}-j${jobs}=%3R %3U %3S"
        time run_copies
        if [[ $phase == optimize ]]; then
            (cd "$work" && sha256sum ./*.s)
        fi
        ;;
    *)
        printf '%s\n' "unknown action $command" >&2
        exit 2
        ;;
esac
