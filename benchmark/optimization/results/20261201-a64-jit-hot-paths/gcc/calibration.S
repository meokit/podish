.text
.global _start
_start:
    mov x0, #0
    adrp x1, values
    add x1, x1, :lo12:values
    mov x2, #4096
    add x3, x1, #1, lsl #12
    sub x3, x3, #4
cal_first:
cal_load:
    ldr x4, [x1]
    sub x2, x2, #1
cal_cond:
    tbz x2, #0, cal_store
cal_fallthrough:
    add x0, x0, #1
cal_store:
    str x4, [x1, #8]
cal_replay:
    ldr x5, [x3]
cal_back:
    cbnz x2, cal_first
cal_last:
    cmp x0, #2048
    b.ne fail
    cmp x4, #42
    b.ne fail
    ldr x6, =0x0123456789abcdef
    cmp x5, x6
    b.ne fail
    ldr x7, [x1, #8]
    cmp x7, #42
    b.ne fail
    mov x0, #0
    b done
fail:
    mov x0, #97
done:
    mov x8, #93
    svc #0

.data
.balign 4096
values:
    .quad 42, 0
    .skip 4076
    .long 0x89abcdef, 0x01234567
    .skip 4092
