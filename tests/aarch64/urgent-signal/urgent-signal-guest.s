    .text
    .p2align 2
start:
    mov w9, wzr
    mov w19, wzr
poll:
    ldar w11, [x22]
    cbnz w11, finish
    ldar w10, [x23]
    cmp w9, w10
    b.eq unblock
    mov w9, w10
    stlr w9, [x21]
unblock:
    cbnz w19, spin
    ldar w11, [x26]
    cbz w11, spin
    mov w19, #1
    mov x0, #1
    mov x1, x25
    mov x2, xzr
    mov x3, #8
    mov x8, #135
    svc #0
    cbnz x0, fail
spin:
    mov x12, x24
busy:
    subs x12, x12, #1
    b.ne busy
    b poll
finish:
    mov x0, #42
    b terminate
fail:
    mov x0, #1
terminate:
    mov x8, #93
    svc #0
    b .
    .balign 128
handler:
    stlr w0, [x20]
    ret
