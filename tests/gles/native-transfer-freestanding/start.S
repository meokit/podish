.text
.globl _start
.type _start,%function
_start:
    ldr x0, [sp]
    add x1, sp, #8
    bl main
    // exit(3) flushes the sample stream; no glibc startup assumptions.
    bl exit
