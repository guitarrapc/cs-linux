bits 64
org 0x100000
start:
    mov rsp, 0x80000
    mov rdi, 0x40000000
    mov rsi, [0x500]       ; iters
    mov rdx, [0x508]       ; mask
    call direct
    mov [0x510], rax
    mov al, 0
    out 0x10, al           ; done with the loop
    mov ecx, [0x518]       ; exits to make
.e: out 0x11, al
    dec ecx
    jnz .e
    hlt
direct:
    mov r8, rdx
    xor eax, eax
    mov r9, 0x9E3779B97F4A7C15
    mov r10, 12345
.l: imul r10, r9
    add r10, 1
    mov r11, r10
    shr r11, 20
    and r11, r8
    and r11, -8
    add rax, [rdi + r11]
    mov r11, r10
    shr r11, 30
    and r11, r8
    and r11, -8
    mov [rdi + r11], rax
    dec rsi
    jnz .l
    ret
