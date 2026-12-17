# The display, sound, GPU and video

What `cslinux --display` and its companions (`--sound`, `--gpu`, `--gl`, `--va`, `--display=window`) give the guest, and the library's `MachineConfig.Display`, `Gpu`, `Gl`, `Va`, `Sound`, `Wayland` and `Shm`. The options are listed in [cli.md](cli.md#options).

With `--display`, cslinux prints the page's address
(`http://127.0.0.1:6080/`): open it in a browser to see the guest's
framebuffer and to type and point in it. Keys go to the guest's console
until a guest program opens the keyboard. With `--sound`, the page plays
what the guest plays once you click the picture or press a key in it
(browsers start sound only then). The page answers only to its
own address and origin, so other web sites cannot drive the guest. On
unkernel's Debian image, `glimmer` is a small game on the display, and X
with the fbdev and evdev drivers uses it as it is
(`/etc/X11/xorg.conf.d/10-kw-fb.conf`):

```sh
cslinux --distro debian -m 1024 --display --sound -c glimmer
```

With `--gl`, the page runs the guest's GL commands on the browser's
WebGL2 (virglrenderer compiled to wasm, `virgl.mjs` and `virgl.wasm`
from unkernel's release, downloaded once and checked against pinned
digests) and sends the results back, so a GL program under X draws with
the host's GPU while the guest CPU only issues commands. The program
asks for it with `GALLIUM_DRIVER=virpipe`; only one page renders at a
time, and GL programs wait while no page is open (`glxgears` is in Debian's
`mesa-utils`):

```sh
cslinux --distro debian -m 2048 --display --gl \
  -c 'sudo X :0 & sleep 5; DISPLAY=:0 GALLIUM_DRIVER=virpipe glxgears'
```

With `--gpu --gl` the guest's virtio-gpu has virgl 3D: the stock
virtio_gpu DRM driver and Mesa's `virgl` driver send their commands to
the page (unkernel's GpuRenderer on the same virglrenderer), which also
presents the scanout, so frames never cross the socket. X's modesetting
driver renders with glamor there and GL programs need no environment
variable. The renderer's state lives in the page: open it before GL
programs start (capsets fail at once while no page is open, and Mesa
falls back to software), and restart them after reloading it. Debian's
image uses fbdev for X by default; for modesetting, point X at a
configuration directory with a `Driver "modesetting"` device:

```sh
cslinux --distro debian -m 2048 --display --gpu --gl \
  -c 'mkdir /tmp/x; printf "Section \"Device\"\n Identifier \"g\"\n Driver \"modesetting\"\nEndSection\n" > /tmp/x/ms.conf;
      cp /etc/X11/xorg.conf.d/20-kw-input.conf /tmp/x; sudo X :0 -configdir /tmp/x & sleep 5; DISPLAY=:0 glxgears'
```

With `--va`, programs that decode with VA-API (ffmpeg's and mpv's
`vaapi` hwaccel) hand each picture to the page, whose WebCodecs decoder
(in hardware where the browser has one) sends it back. A 360p VP9 clip
of 600 frames took 36.7 s to decode in software in the guest and 7.3 s
through `--va` (cloud x64 host, `--jit=block`, headless Chromium's software
decoder; `ffmpeg` and `vainfo` installed from Debian):

```sh
cslinux --distro debian -m 2048 --display --va \
  -c 'vainfo --display drm; ffmpeg -hwaccel vaapi -i clip.webm -f null -'
```

Browsers use `--va` too when they composite with the virtio-gpu's GL.
Chromium does so on Wayland (as unkernel runs it), for example under the
`cage` kiosk compositor (`cage`, `chromium`, `udev`, `libva2` and
`libva-drm2` installed from Debian; the image starts no udev daemon, and
libinput finds the display's keyboard, mouse and tablet only through one;
without libva, Chromium decodes on the guest's CPU). A 720p VP9 clip
(30 fps) played at 0.1x real time with Chromium's software decoder,
showing about 0.3 frames per second; with `--gpu --gl --va` it plays at
0.85x, showing about 11 frames per second on one CPU, and at real time
showing about 23 with `--cpus 2` (same host as above; the viewer was headless Chromium, decoding
and compositing in software). Install them once on a data disk, and
every later boot with it has them. `--display-wait` holds the boot until the
page is open, so that cage and Chromium find the page's GL and decoder:

```sh
cslinux --distro debian --data gui.img --allow '*' \
  -c 'sudo apt-get update && sudo apt-get install -y --no-install-recommends cage chromium udev libva2 libva-drm2'
cslinux --distro debian --data gui.img -m 3500 --cpus 2 --display=1280x720 --gpu --gl --va --sound --display-wait -c '
  export XDG_RUNTIME_DIR=/tmp/xdg LIBSEAT_BACKEND=noop WLR_RENDERER=gles2 \
         WLR_NO_HARDWARE_CURSORS=1
  mkdir -p -m 700 $XDG_RUNTIME_DIR
  sudo /usr/lib/systemd/systemd-udevd --daemon; sudo udevadm trigger; sudo udevadm settle
  sudo -E cage -- chromium --no-sandbox --ozone-platform=wayland \
    --hardware-video-device-path=/dev/dri/renderD128 \
    --enable-features=VaapiVideoDecoder,VaapiIgnoreDriverChecks,VaapiVideoDecodeLinuxGL,AcceleratedVideoDecodeLinuxGL \
    file:///tmp/clip.html'
```

Chromium plays sound through ALSA (it finds no PulseAudio), so with
`--sound` the page plays it once you click the picture.

On an Apple M4 Mac mini (viewer in the host's Chrome, `--cpus 4`), 60 fps
VP9 from a web server played at about 59 frames per second at 720p and
1080p. YouTube played (480p AV1, about 27 frames per second) but stopped
signed-out sessions at 1:00 of the video: its servers stop sending media
to this Chromium, whatever the network path (the host's Chrome with the
guest's user agent is stopped too). Install `fonts-noto-cjk` for Chinese,
Japanese and Korean text.

Signed out, YouTube stops some videos 40 to 60 s in for this client even
when its attestation token arrives in time; signed in to a Google account
in the guest's Chrome (profile kept on a `-v` mount, `--user-data-dir`),
every video tried played to the end: 1080p30 and forced 720p60 at full
frame rate, real time, under 1% dropped (Apple M4 Mac mini, `--cpus 4`,
`--jit=block`, Chrome for Testing 159 for linux-arm64 with
`--js-flags=--jitless`, which starts pages sooner in the guest, and
`--blink-settings=preferredColorScheme=1`, which saves YouTube's reload
for its dark theme).

The page's counters are in its DevTools console as `cslinux.va.stats`
and `cslinux.gpu.stats`.

With `--display=window`, there is no screen and no compositor in the
guest: each Wayland app's window is a window of its own in the page,
which you move, resize, focus and type in there, as with WSLg. The
guest's init starts [wland](https://github.com/pithings/wland)'s relay
(`wlandr`, in unkernel's Debian image) for the image's user; it is the
Wayland server the apps connect to, and it forwards their protocol over
vsock to wland's compositor (WebAssembly, bundled) in the page. An
app's shared-memory buffer is not copied into the stream: the relay
exports it through kwshm (`MachineConfig.Shm`), and the page reads the
damaged rectangles straight from the guest's pages. With `--gpu --gl`, a
GL app's buffer is a virtio-gpu resource that the page's renderer
already holds, so its picture never leaves the browser's GPU. X apps get
windows too through xwayland-satellite once Xwayland is installed.
Plain commands from a login shell are in the Wayland session; elsewhere
`wland CMD` starts CMD in it (`sudo /usr/lib/kw/bin/wland CMD` for root):

```sh
cslinux --distro debian --data gui.img --allow '*' \
  -c 'sudo apt-get update && sudo apt-get install -y foot weston'
cslinux --distro debian --data gui.img -m 3000 --cpus 2 --display=window --gpu --gl --display-wait \
  -c 'wland weston-simple-egl & wland foot'
```

The keyboard layout the apps get follows the browser's language (`jp`
for Japanese, else `us`). The window list is `cslinux.wland.windows()`
in the page's DevTools console.

[Back to the README](../README.md)
