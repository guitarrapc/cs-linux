#!/usr/bin/env bash
# Runs the package as Lambda Web Functions would, in a container cut to a Web Function's
# environment: Amazon Linux 2023, Node.js 24 starting index.js, the package read-only in
# /var/task, a 512 MB /tmp, 2 GB of memory, 2 CPUs, a user other than root, no capabilities, no
# HOME. Checks the page, concurrent requests and the 1 s shutdown, and reports cold starts.
# Usage: samples/LambdaWebFunction/smoke-test.sh   (needs dotnet, docker, curl, zip; RID as package.sh,
#        default this host's: a Web Function's arm64 needs an arm64 host)
set -euo pipefail
cd "$(dirname "$0")"
case $(uname -m) in aarch64 | arm64) arch=arm64 ;; *) arch=x64 ;; esac
export RID=${RID:-linux-$arch}
runs=${RUNS:-3}
./package.sh
pkg=$PWD/out/$RID

# Node.js as the nodejs24.x runtime has it: the official build, in /var/lang.
node_version=${NODE_VERSION:-v24.24.0}
node_dir=$PWD/out/node-$node_version-linux-$arch
if [[ ! -x $node_dir/bin/node ]]; then
  curl -fsSL "https://nodejs.org/dist/$node_version/node-$node_version-linux-$arch.tar.xz" | tar -xJ -C out
fi

name=cslinux-lambda-smoke
port=${PORT:-13000}
lambda() { # extra docker args... -> starts the function, prints nothing
  docker rm -f $name >/dev/null 2>&1 || true
  docker run -d --name $name --read-only --tmpfs /tmp:rw,size=512m,mode=1777 \
    --memory 2g --memory-swap 2g --cpus 2 --user 993:990 --cap-drop ALL --security-opt no-new-privileges \
    -v "$pkg:/var/task:ro" -v "$node_dir:/var/lang:ro" -w /var/task \
    -e AWS_LAMBDA_HTTP_ENDPOINT=0.0.0.0:3000 -e AWS_LAMBDA_FUNCTION_MEMORY_SIZE=2048 \
    -p 127.0.0.1:$port:3000 "$@" amazonlinux:2023 /var/lang/bin/node index.js >/dev/null
}
first200() { # -> ms from now to the first 200
  local start end
  start=$(date +%s%N)
  for _ in $(seq 1 2000); do
    curl -fsS -o /dev/null "http://127.0.0.1:$port/" 2>/dev/null && break
    sleep 0.005
  done
  end=$(date +%s%N)
  curl -fsS -o /dev/null "http://127.0.0.1:$port/" || { docker logs $name; exit 1; }
  echo $(((end - start) / 1000000))
}
trap 'docker rm -f $name >/dev/null 2>&1 || true' EXIT
docker pull -q amazonlinux:2023 >/dev/null

for mode in snapshot boot; do
  env=()
  [[ $mode == boot ]] && env=(-e CSLINUX_LAMBDA_SNAPSHOT=0)
  for i in $(seq 1 "$runs"); do
    lambda "${env[@]}"
    ms=$(first200)
    ready=$(docker logs $name 2>&1 | grep -o 'ready: .*')
    echo "$mode cold start $i: first 200 after $ms ms from docker run ($ready)"
  done

  page=$(curl -fsS "http://127.0.0.1:$port/")
  [[ $page == *'It works!'* ]] || { echo "::error::unexpected page: $page"; exit 1; }
  # Many requests at once, as a Web Function's environment takes them.
  seq 1 64 | xargs -P 16 -I{} curl -fsS -o /dev/null -w '%{http_code}\n' "http://127.0.0.1:$port/" | sort | uniq -c
  curl -fsS -o /dev/null -w "$mode warm request: %{time_total}s\n" "http://127.0.0.1:$port/"
  echo "$mode memory: $(docker stats --no-stream --format '{{.MemUsage}}' $name)"
  # Lambda gives a process 1 s after SIGTERM.
  start=$(date +%s%N)
  docker stop -t 1 $name >/dev/null
  code=$(docker inspect -f '{{.State.ExitCode}}' $name)
  echo "$mode stop: exit $code after $((($(date +%s%N) - start) / 1000000)) ms"
  [[ $code == 0 ]] || { docker logs $name; echo "::error::exit $code after SIGTERM"; exit 1; }
  docker logs $name 2>&1 | grep -E 'cslinux-lambda' || true
done
