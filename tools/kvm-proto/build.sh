#!/bin/sh
# Builds the KVM prototype bench (needs nasm, gcc, python3).
set -e
cd "$(dirname "$0")"
nasm -f elf64 loops.asm -o loops.o
nasm -f bin guest.asm -o guest.bin
python3 -c "b=open('guest.bin','rb').read(); open('guest.h','w').write('unsigned char guest_bin[]={'+','.join(str(x) for x in b)+'};\nunsigned int guest_bin_len=%d;\n'%len(b))"
gcc -O2 -o kvmbench kvmbench.c loops.o -z noexecstack
