#!/usr/bin/env bash
# Android (redroid, a build of AOSP as an arm64 container image; docs/android.md): boots it without
# a display, waits until it says that it has booted, installs an APK, and opens Settings through
# adb. It needs options of the SMP kernel (Binder, dma-buf heaps, BPF, IPv6) and tagged data
# addresses, which nothing else in the tests uses together. Needs adb and about 8 GB of memory.
#   scripts/compat-android.sh <path to cslinux> [cslinux options, e.g. --jit=block --cpus 4]
# CSLINUX_COMPAT_ANDROID: another image. CSLINUX_COMPAT_ANDROID_BOOT: seconds it may take to boot (default 900).
set -euo pipefail
bin="${1:?usage: compat-android.sh <cslinux> [options]}"
shift
image="${CSLINUX_COMPAT_ANDROID:-redroid/redroid:14.0.0_64only-latest}"
work=$(mktemp -d)
port=5555
"$bin" run --as-init -m 6144 -p $port:5555 "$@" "$image" \
	qemu=1 androidboot.hardware=redroid androidboot.use_memfd=1 \
	androidboot.redroid_width=720 androidboot.redroid_height=1280 androidboot.redroid_dpi=320 \
	androidboot.redroid_gpu_mode=guest > "$work/log" 2>&1 < /dev/null &
pid=$!
trap 'kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; rm -rf "$work"' EXIT

fail() {
	echo "compat-android: $*" >&2
	tail -40 "$work/log" >&2
	timeout 30 adb -s 127.0.0.1:$port logcat -d -b crash,system '*:E' 2>/dev/null | tail -60 >&2 || true
	exit 1
}
guest() { timeout 120 adb -s 127.0.0.1:$port shell "$@" | tr -d '\r'; }

start=$SECONDS
until [ "$(guest getprop sys.boot_completed 2>/dev/null || true)" = 1 ]; do
	kill -0 "$pid" 2>/dev/null || fail "cslinux ended before Android had booted"
	[ $((SECONDS - start)) -lt "${CSLINUX_COMPAT_ANDROID_BOOT:-900}" ] || fail "Android did not boot in time"
	timeout 20 adb connect 127.0.0.1:$port > /dev/null 2>&1 || true
	sleep 5
done
echo "compat-android: booted in $((SECONDS - start)) s"
guest settings put global hide_error_dialogs 1

apk=$(guest pm path com.android.gallery3d | sed -n 's/^package://p')
[ -n "$apk" ] || fail "no gallery app in the image"
timeout 120 adb -s 127.0.0.1:$port pull "$apk" "$work/app.apk" > /dev/null || fail "adb pull"
timeout 300 adb -s 127.0.0.1:$port install -r "$work/app.apk" > "$work/install" 2>&1 || { cat "$work/install" >&2; fail "adb install"; }
guest pm path com.android.gallery3d | grep '^package:/data/app/' > /dev/null || fail "the installed app is not the one in use"
echo "compat-android: installed an APK"

guest am start -W -a android.settings.SETTINGS > "$work/am" || true
for _ in $(seq 60); do
	# Not grep -q: it ends before dumpsys has written everything, which pipefail takes for a failure.
	if guest dumpsys window 2>/dev/null | grep 'mCurrentFocus=.*com.android.settings/' > /dev/null; then
		echo "compat-android: Settings is open"
		exit 0
	fi
	sleep 3
done
cat "$work/am" >&2
fail "Settings did not open"
