#!/usr/bin/env bash
set -euo pipefail

if [[ $# -lt 3 ]]; then
    echo "Usage: $0 I386_ROOTFS AARCH64_ROOTFS DOTNET /absolute/path/to/Podish.Cli.dll" >&2
    exit 2
fi

source_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
i386_root="$(cd "$1" && pwd)"
arm_root="$(cd "$2" && pwd)"
shift 2
cli=("$@")
work_dir="$(mktemp -d)"
trap 'rm -rf -- "$work_dir"' EXIT
cd "$work_dir"

check_guest() {
    local arch="$1" elf_machine="$2" root="$3" register="$4"
    local inferior="/ptrace-inferior-$$"
    local gdb_log="gdb-$arch.log" strace_log="strace-$arch.log"
    "${CLANG:-clang}" --target="$arch-linux-gnu" -g -c "$source_dir/inferior.S" -o inferior.o
    "${LD_LLD:-ld.lld}" -m "$elf_machine" -e _start inferior.o -o "inferior-$arch"

    # Give each run its own writable overlay and bind mount the fixture.
    local run=("${cli[@]}" run --rm --rootfs "$root" -v "$work_dir/inferior-$arch:$inferior")
    "${run[@]}" /usr/bin/strace -f -e trace=getpid,write "$inferior" >"$strace_log" 2>&1 || { cat "$strace_log"; return 1; }
    grep -Eq 'getpid\(\)[[:space:]]*= [0-9]+' "$strace_log" || { cat "$strace_log"; return 1; }
    grep -Fq 'write(1, "ptrace ok\n", 10' "$strace_log" &&
        grep -Eq '\)[[:space:]]*= 10' "$strace_log" || { cat "$strace_log"; return 1; }
    grep -Fq '+++ exited with 0 +++' "$strace_log" || { cat "$strace_log"; return 1; }

    "${run[@]}" /usr/bin/gdb -nx -batch -ex 'set startup-with-shell off' -ex 'set disable-randomization off' \
        -ex 'break checkpoint' -ex run -ex stepi -ex "print \$$register" -ex continue \
        "$inferior" >"$gdb_log" 2>&1 || { cat "$gdb_log"; return 1; }
    grep -Eq 'Breakpoint [0-9]+,.*checkpoint' "$gdb_log" || { cat "$gdb_log"; return 1; }
    grep -Eq '^\$1 = 42[[:space:]]*$' "$gdb_log" || { cat "$gdb_log"; return 1; }
    grep -Fq 'exited normally' "$gdb_log" || { cat "$gdb_log"; return 1; }

    "${run[@]}" /usr/bin/strace -e trace=getpid -e inject=getpid:retval=42 "$inferior" \
        >"$strace_log" 2>&1 || { cat "$strace_log"; return 1; }
    grep -Eq 'getpid\(\)[[:space:]]*= 42 \(INJECTED\)' "$strace_log" || { cat "$strace_log"; return 1; }

    "${run[@]}" /usr/bin/strace -f -e trace=execve,wait4 /bin/sh -c '/bin/busybox true & wait' \
        >"$strace_log" 2>&1 || { cat "$strace_log"; return 1; }
    grep -Eq '^\[pid +[0-9]+\] execve\("/bin/busybox"' "$strace_log" || { cat "$strace_log"; return 1; }
    grep -Fq 'WEXITSTATUS(s) == 0' "$strace_log" || { cat "$strace_log"; return 1; }

    "${run[@]}" /bin/sh -c '
        /bin/busybox sleep 1 & pid=$!
        /bin/busybox sleep 0.05
        /usr/bin/strace -e trace=nanosleep,clock_nanosleep -p "$pid" || exit $?
        wait "$pid"
    ' >"$strace_log" 2>&1 || { cat "$strace_log"; return 1; }
    grep -Eq 'Process [0-9]+ attached' "$strace_log" || { cat "$strace_log"; return 1; }
    grep -Eq '(clock_)?nanosleep\(.*\)[[:space:]]*= 0' "$strace_log" || { cat "$strace_log"; return 1; }
    grep -Fq '+++ exited with 0 +++' "$strace_log" || { cat "$strace_log"; return 1; }

    "${run[@]}" /usr/bin/gdb -nx -batch -ex 'set disable-randomization off' \
        -ex starti -ex 'info auxv' -ex continue --args /bin/busybox true \
        >"$gdb_log" 2>&1 || { cat "$gdb_log"; return 1; }
    grep -Fq 'AT_ENTRY' "$gdb_log" || { cat "$gdb_log"; return 1; }
    grep -Fq 'exited normally' "$gdb_log" || { cat "$gdb_log"; return 1; }
    echo "$arch strace and GDB passed"
}

check_guest i386 elf_i386 "$i386_root" edi
check_guest aarch64 aarch64linux "$arm_root" x19
