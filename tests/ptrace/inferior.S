.text
.global _start, checkpoint
_start:
#if defined(__aarch64__)
    mov x8, #172 // getpid
    svc #0
    bl checkpoint
    mov x0, #1
    adr x1, message
    mov x2, #10
    mov x8, #64 // write
    svc #0
    mov x0, #0
    mov x8, #93 // exit
    svc #0
checkpoint:
    mov x19, #42
    ret
#else
    mov $20, %eax // getpid
    int $0x80
    call checkpoint
    mov $1, %ebx
    mov $message, %ecx
    mov $10, %edx
    mov $4, %eax // write
    int $0x80
    xor %ebx, %ebx
    mov $1, %eax // exit
    int $0x80
checkpoint:
    mov $42, %edi
    ret
#endif
message:
    .ascii "ptrace ok\n"
