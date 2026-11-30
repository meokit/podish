#!/bin/bash
# Build the upstream static library in a fresh container, then check it.
set -euo pipefail

input=/benchmark
compiler=/usr/local/bin/aarch64-linux-gnu-gcc
archiver=/usr/bin/ar

if [[ ${1-} == trace-cc ]]; then
    shift
    source=${!#}
    if [[ $source != *.c || " $* " != *" -c "* ]]; then
        exec "$compiler" "$@"
    fi
    log="$PODISH_ZSTD_CC_EVENTS/$BASHPID"
    printf 'cc-event=start,%s,%s,%s\n' "$EPOCHREALTIME" "$BASHPID" "${source##*/}" > "$log"
    status=0
    "$compiler" "$@" || status=$?
    printf 'cc-event=end,%s,%s,%s\n' "$EPOCHREALTIME" "$BASHPID" "${source##*/}" >> "$log"
    exit "$status"
fi

jobs=${1:?Specify the number of Make jobs}
[[ $jobs == 1 || $jobs == 4 ]]
[[ ${2-} == '' || ${2-} == trace ]]
export LC_ALL=C
unset MAKEFLAGS MFLAGS MAKEOVERRIDES MAKEFILES CPPFLAGS ASFLAGS LDFLAGS MOREFLAGS
export CFLAGS=-O3

work=/tmp/podish-zstd-benchmark
mkdir "$work"
printf '%s  %s\n' eb33e51f49a15e023950cd7825ca74a4a2b43db8354825ac24fc1b7ee09e6fa3 \
    "$input/zstd-1.5.7.tar.gz" | sha256sum --check
tar -xzf "$input/zstd-1.5.7.tar.gz" -C "$work"
library="$work/zstd-1.5.7/lib"

[[ $("$compiler" -dumpfullversion) == 13.5.0 ]]
[[ -x $archiver ]]
printf 'gcc=%s %s\n' "$("$compiler" -dumpmachine)" "$("$compiler" -dumpfullversion)"
printf 'jobs=%s\n' "$jobs"
cc=$compiler
if [[ ${2-} == trace ]]; then
    export PODISH_ZSTD_CC_EVENTS="$work/cc-events"
    mkdir "$PODISH_ZSTD_CC_EVENTS"
    cc="/bin/bash $input/smp-zstd-build.sh trace-cc"
fi

TIMEFORMAT='make-time=%R %U %S'
printf '%s\n' make-start
if ! time make -C "$library" -j"$jobs" CC="$cc" AR="$archiver" libzstd.a > "$work/make.log" 2>&1; then
    cat "$work/make.log"
    exit 1
fi
printf '%s\n' make-finish
cat "$work/make.log"
printf 'c-translation-units=%s\n' "$(grep -c '^CC ' "$work/make.log")"
printf 'archive-sha256=%s\n' "$(sha256sum "$library/libzstd.a" | cut -d ' ' -f 1)"
"$compiler" -Wall -Wextra -Werror -O2 -I"$library" "$input/smp-zstd-roundtrip.c" \
    "$library/libzstd.a" -o "$work/roundtrip"
"$work/roundtrip"
if [[ ${2-} == trace ]]; then
    cat "$PODISH_ZSTD_CC_EVENTS"/*
fi
