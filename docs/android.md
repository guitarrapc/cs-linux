# Android as a guest

cs-linux runs Android from an ordinary arm64 container image: `cslinux run`
starts it, `adb` reaches it through a published port, and the display's page
shows it and takes touch and keys. There is no hypervisor and no emulator
image in it. It is for running an app or an instrumented test on a disposable
Android where there is no nested virtualization (a CI runner, a cloud
machine), and it is slow: see [below](#what-to-expect).

Checked with [redroid](https://github.com/remote-android/redroid-doc) 14
(`redroid/redroid:14.0.0_64only-latest`), a build of AOSP as a container image.
CI boots it daily on Linux x64 and arm64, installs an APK and opens an app
([compat-android.sh](../scripts/compat-android.sh)); the display's page and the
rest of this page were checked by hand on Linux x64 only.
Google's own system images are not container images, and have a licence to accept.

## Start it

```sh
cslinux run --as-init --cpus 4 -m 6144 -p 5555:5555 \
  redroid/redroid:14.0.0_64only-latest \
  qemu=1 androidboot.hardware=redroid androidboot.use_memfd=1 \
  androidboot.redroid_width=720 androidboot.redroid_height=1280 androidboot.redroid_dpi=320 \
  androidboot.redroid_gpu_mode=guest
adb connect 127.0.0.1:5555
```

- `--as-init`: Android's `init` does its work only as process 1.
- `--cpus`: two or more. The options Android needs (Binder, binderfs, DMA-BUF
  heaps, BPF, IPv6 and others) are in the SMP kernel only; the one-CPU kernel
  is kept small. With one CPU, Android ends after a minute without a message
  (exit code 129), and cslinux says why when it starts.
- `-m`: 6 GB leaves room for apps. Android itself used about 2 GB after boot.

`adb shell getprop sys.boot_completed` prints `1` once it has booted. Then
`adb shell`, `adb shell input`, `adb shell screencap` and `adb logcat` work as with a device.

## On the display's page

The image draws for a VNC server of its own, which `--display-vnc` shows on the
page. That server needs a GPU, and the display's page is one (`--gpu --gl`):

```sh
cslinux run --as-init --cpus 4 -m 6144 -p 5555:5555 \
  --display=720x1280 --gpu --gl --display-vnc 5900 --display-wait \
  redroid/redroid:14.0.0_64only-latest \
  qemu=1 androidboot.hardware=redroid androidboot.use_memfd=1 \
  androidboot.redroid_width=720 androidboot.redroid_height=1280 androidboot.redroid_dpi=320 \
  androidboot.redroid_gpu_mode=host androidboot.redroid_gpu_node=/dev/dri/renderD128 \
  androidboot.use_redroid_stream=1 androidboot.use_redroid_vnc=1
```

Open <http://127.0.0.1:6080/>, which `--display-wait` waits for, and keep the
page open: Android draws on its GPU, so closing or reloading it stops the
picture until Android is started again.

Taps and typing on the page reach Android through a device its input daemon
makes. That device can come up in the wrong place or with owners that keep
Android from opening it, since the daemon does not wait for its file. If taps
do nothing, give it to Android again:

```sh
adb root && adb connect 127.0.0.1:5555
adb shell 'cd /dev; mv input/event3 e || mv event3 e; chown root:input e; chmod 660 e; ln e input/event3'
```

## What to expect

On a 4-core cloud x64 machine with `--cpus 4`: `adb` answers after about 25
seconds, Android says it has booted after about 2 minutes, and the home screen
is there after 3 to 4. In the first minutes some of its services are slow
enough for "isn't responding" dialogs; choose "Wait". The process took about 7
GB of the host's memory with `-m 6144`.

With `--allow '*'` (or the hosts an app needs) Android's own Ethernet service
sets the network up, and apps have it. `adb install` of an 8 MB APK took 10
seconds. WebView (Chromium 125) loads pages and runs their JavaScript; its
first page took about 30 seconds.

The picture can come out torn while it moves, and many quick swipes in the
first minutes have made the launcher stop responding.

`--sandbox` refuses `--display`, so in the [sandbox](sandbox.md) there is only `adb`.

There is no sound: this image's audio driver is silent. Bluetooth's service
starts over and over, since there is no Bluetooth.
