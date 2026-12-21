; position-independent loops; SysV: rdi=base, rsi=iters, rdx=mask(bytes-1, 8-aligned), rcx=tlb (soft only)
bits 64
global direct, soft
; direct: x = lcg; acc += [base + (x & mask)]; [base + ((x>>7)&mask)] = acc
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
; soft: same, but each access goes through a software TLB at rcx (4096 sets x 16 B: tag, host page base)
; guest va = 0x40000000 + offset; host address = page base + (va & 0xfff)
soft:
    mov r8, rdx
    push rbx
    push r12
    mov r12, rcx
    xor eax, eax
    mov r9, 0x9E3779B97F4A7C15
    mov r10, 12345
.l: imul r10, r9
    add r10, 1
    mov r11, r10
    shr r11, 20
    and r11, r8
    and r11, -8
    add r11, 0x40000000          ; guest va
    rorx rbx, r11, 12
    and ebx, 4095
    shl ebx, 4
    mov rcx, r11
    shr rcx, 12
    cmp rcx, [r12 + rbx]
    jne .miss
    mov rcx, [r12 + rbx + 8]
    and r11d, 0xfff
    add rax, [rcx + r11]
    mov r11, r10
    shr r11, 30
    and r11, r8
    and r11, -8
    add r11, 0x40000000
    rorx rbx, r11, 12
    and ebx, 4095
    shl ebx, 4
    mov rcx, r11
    shr rcx, 12
    cmp rcx, [r12 + rbx]
    jne .miss
    mov rcx, [r12 + rbx + 8]
    and r11d, 0xfff
    mov [rcx + r11], rax
    dec rsi
    jnz .l
    pop r12
    pop rbx
    ret
.miss: ud2
