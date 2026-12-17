# The shell commands profiled for the release binaries' static PGO (scripts/pgo.sh): process
# creation, pipes, file system walks, small files, sha256sum and a shell loop. scripts/pgo.sh runs
# it in the guest with --jit=block, and on a third of the work ($1 = 3) with --jit=none and
# with --cpus 2.
n=${1:-1}
i=0; while [ $i -lt $((1000 / n)) ]; do /bin/true; i=$((i+1)); done
i=0; while [ $i -lt $((30 / n)) ]; do find / >/dev/null 2>&1; i=$((i+1)); done
dd if=/dev/zero bs=64k count=$((10000 / n)) 2>/dev/null | cat > /dev/null
i=0; while [ $i -lt 100 ]; do echo $i > /tmp/f$i; cat /tmp/f$i >/dev/null; rm /tmp/f$i; i=$((i+1)); done
dd if=/dev/zero bs=1M count=$((4 / (n > 1 ? 2 : 1))) 2>/dev/null | sha256sum
i=0; while [ $i -lt 20000 ]; do i=$((i+1)); done
echo WORKLOAD-DONE
