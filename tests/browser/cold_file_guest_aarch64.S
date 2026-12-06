.global _start
.section .text
_start:
    mov x0, #17                     // clone(SIGCHLD, 0, 0, 0, 0)
    mov x1, #0
    mov x2, #0
    mov x3, #0
    mov x4, #0
    mov x8, #220
    svc #0
    cmp x0, #0
    b.lt fail
    b.eq child
    mov x19, x0
    mov x0, #0                      // stdin synchronization
    adr x1, buffer
    mov x2, #1
    mov x8, #63
    svc #0
    cmp x0, #1
    b.ne fail
#ifdef TEST_KILL
    mov x0, x19
    mov x1, #9
    mov x8, #129
    svc #0
    cbnz x0, fail
#endif
    adr x1, fast_path
    bl open_file
    adr x1, buffer
    mov x2, #4
    mov x8, #63
    svc #0
    cmp x0, #4
    b.ne fail
    adr x1, buffer
    ldr w2, [x1]
    movz w3, #0x4146
    movk w3, #0x5453, lsl #16       // FAST
    cmp w2, w3
    b.ne fail
    adr x1, fast_message
    mov x2, #fast_length
    bl emit
    mov x0, x19
    adr x1, buffer
    mov x2, #0
    mov x3, #0
    mov x8, #260                    // wait4
    svc #0
    cmp x0, x19
    b.ne fail
    adr x1, buffer
    ldr w2, [x1]
#ifdef TEST_KILL
    cmp w2, #9
#else
    cmp w2, #0
#endif
    b.ne fail
    b done

child:
    adr x1, slow_path
    bl open_file
#if defined(TEST_MMAP) || defined(TEST_KILL) || defined(TEST_PUSHA)
    mov x4, x0                     // mmap(fd)
    mov x20, x0
    mov x0, #0
    mov x1, #4096
#ifdef TEST_PUSHA
    mov x2, #3
#else
    mov x2, #1
#endif
    mov x3, #2                     // MAP_PRIVATE
    mov x5, #0
    mov x8, #222
    svc #0
    cmn x0, #4095
    b.cs fail
    mov x21, x0
    mov x0, x20                    // close before first fault
    mov x8, #57
    svc #0
    cbnz x0, fail
    mov x1, x21
#ifdef TEST_PUSHA
    mov x2, #0x1234
    mov x3, #0x5678
    stp x2, x3, [x1, #16]         // first touch is a multi-store
    ldp x4, x5, [x1, #16]
    cmp x2, x4
    b.ne fail
    cmp x3, x5
    b.ne fail
#endif
#else
    adr x1, buffer
    mov x2, #4
    mov x8, #63
    svc #0
    cmp x0, #4
    b.ne fail
    adr x1, buffer
#endif
    ldr w2, [x1]
    movz w3, #0x4c53
    movk w3, #0x574f, lsl #16      // SLOW
    cmp w2, w3
    b.ne fail
    adr x1, slow_message
    mov x2, #slow_length
    bl emit
done:
    mov x0, #0
    b exit
fail:
    mov x0, #1
exit:
    mov x8, #93
    svc #0
open_file:
    mov x0, #-100
    mov x2, #0
    mov x3, #0
    mov x8, #56                    // openat
    svc #0
    cmp x0, #0
    b.lt fail
    ret
emit:
    mov x0, #1
    mov x8, #64
    svc #0
    ret
.section .rodata
fast_path: .asciz "/fast"
slow_path: .asciz "/slow"
fast_message: .ascii "FAST completed\n"
.set fast_length, . - fast_message
slow_message: .ascii "SLOW completed\n"
.set slow_length, . - slow_message
.section .bss
.balign 8
buffer: .skip 8
