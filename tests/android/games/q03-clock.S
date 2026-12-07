// Standalone Linux AArch64 CLOCK_MONOTONIC sampler, used only in test guests.
// Writes a single ASCII timestamp in nanoseconds to stdout, with no libc.
.global _start
.text
_start:
    sub sp, sp, #64
    mov x0, #1                    // CLOCK_MONOTONIC
    mov x1, sp
    mov x8, #113                  // __NR_clock_gettime
    svc #0
    cbnz x0, fail
    ldp x0, x1, [sp]             // struct timespec { sec, nsec }
    mov x2, #0xca00
    movk x2, #0x3b9a, lsl #16    // 1000000000
    madd x0, x0, x2, x1
    add x1, sp, #63
    mov w3, #10
    strb w3, [x1]
    mov x2, #1
digits:
    udiv x4, x0, x3
    msub x5, x4, x3, x0
    add w5, w5, #48
    strb w5, [x1, #-1]!
    add x2, x2, #1
    mov x0, x4
    cbnz x0, digits
    mov x0, #1                    // STDOUT_FILENO
    mov x8, #64                   // __NR_write
    svc #0
    cmp x0, x2
    b.ne fail
    mov x0, #0
    b exit
fail:
    mov x0, #1
exit:
    mov x8, #93                   // __NR_exit
    svc #0
