# kvm

KVM is a modern, simple remote KVM solution. Minimal dependencies, easy to set up, and designed for performance.

## Features

* Stream video and audio from the server's HDMI output
* Send keyboard and mouse events from a single-board computer (SBC) to the server
* Expose disk images to the server as if they were plugged via USB thumb drives
* Use all of it (screen, keyboard, mouse, sound) from any RDP client such as Windows Remote Desktop (`mstsc`)

## Known Bugs

* Framerate detection is broken. You can use `-f` as a workaround. 

## TODO

* ✅ Audio streaming
* ✅ Basic Auth
* ✅ Change resolution
* Use ttyd to access the kvm itself
* ✅ Performance improvements
* ✅ Better UX for mass storage
* SSL support
* Video/Audio demuxing
* Other pixel formats support

## Installation

You can build from source or get the prebuilt binaries from the [releases page](https://github.com/nerodark/kvm/releases)

Put it somewhere, run it, look at the options.

The binaries are self-contained .NET 10 single-file executables: no .NET runtime is needed on the KVM.
They do need a glibc-based Linux (Debian/Ubuntu/Armbian/Raspberry Pi OS…) and a few system libraries,
loaded only when the matching feature is used:

| Library | Debian/Ubuntu package | Used for |
|---|---|---|
| `libasound.so.2` | `libasound2` (`libasound2t64` on newer releases) | Audio capture (ALSA) |
| `libopus.so.0` | `libopus0` | Audio encoding |
| `libturbojpeg.so.0` | `libturbojpeg0` (`libturbojpeg` on some distros) | RDP video; re-encoding video when JPEG quality < 100 |
| `libssl.so` | `libssl3` (or `libssl1.1`, `libssl3t64`) | RDP (TLS); usually already installed |
| `dnsmasq`, `iproute2`, `kmod` | same names | USB Ethernet gadget DHCP, `ip` / `modprobe` |
| `bzip2`, `xz-utils`, `qemu-utils` | same names | Optional: uploading `.bz2`, `.xz` and `.qcow2` disk images (`.gz` and `.zip` are handled natively) |

```bash
sudo apt install libasound2 libopus0 libturbojpeg0 dnsmasq iproute2 kmod
```

## Usage

To setup a KVM you need:

* A SBC with an OTG port (the *kvm*). I use a Radxa Zero.
* A system you want to control (the *server*)
* A USB dongle to capture HDMI (these are super cheap)
* Misc cables and adapters

The white cable goes from the OTG port in the SBC to a regular USB port in the server.
Through this cable the server powers the SBC and the SBC sends keyboard and mouse events to the server.

The HDMI dongle is connected to a USB port in the SBC and captures the HDMI output from the server via
a normal HDMI cable.

You can ignore the black cable, that's monitor output for the SBC and you would normally not have it.

More details in [docs/handbook.md](docs/handbook.md).

No OTG port? A WCH CH9329 UART-to-USB-HID bridge can emulate the keyboard and mouse instead, and can also
drive a KVM switch's input selection: see [docs/ch9329.md](docs/ch9329.md).

## Audio device

Audio is captured from the ALSA device `hw:1,0` by default, which may not be your capture dongle. List the
devices that can record with:

```bash
arecord -l
```

For a line such as `card 3: UHD [USB3.0 UHD], device 0: ...`, the card's name is `UHD`:

```bash
sudo ./kvm -a plughw:CARD=UHD,DEV=0
```

The name stays the same if the card number changes, and `plughw` converts the sample rate and channel count if
needed. `arecord` is part of the `alsa-utils` package.

## Remote Desktop (RDP)

With `--enable-rdp`, KVM also listens on port 3389, so the server can be controlled with Windows Remote Desktop:

```bash
sudo KVM_USER=admin KVM_PASSWORD=secret ./kvm --enable-rdp  # then: mstsc /v:<address of the KVM>
```

* **Authentication**: when `KVM_USER` and `KVM_PASSWORD` are set, the RDP client must sign in with them
  (Network Level Authentication). Without them, **anybody who can reach the port controls the server**.
* **Certificate**: a self-signed one is created on first start as `kvm-rdp.pfx` in the working directory. The
  client warns about it the first time; the SHA-1 thumbprint is printed in the KVM log. Keep this file private.
* **Video**: `libturbojpeg0` is required (otherwise the session says so on screen). The session always has the
  resolution of the capture; enable *Smart sizing* in the client to scale it to the window. Only the parts of the
  screen that change are sent, with RemoteFX; frames are skipped, not queued, when the network is too slow. Clients
  without RemoteFX get a lossless codec that needs more bandwidth.
* **Audio**: the captured sound is sent as PCM (1.5 Mbit/s); choose *Do not play* in the client on a slow link.
* **Options**: `--rdp-port=PORT` changes the port, `--enable-rdp` turns the RDP server on (it is off by default), and `LOG_LEVEL=debug`
  logs the frame rate, throughput and encoding time every 5 seconds.

## Keyboard input and layouts

Physical keyboard input is sent as USB HID usage IDs rather than translated characters. This is important for non-US layouts: `KeyboardEvent.key` is layout-dependent, while `KeyboardEvent.code` identifies the physical key position.

KVM therefore supports physical keyboards using both US and Canadian French layouts without converting Canadian French characters through the US keymap. Right Alt / AltGr is sent as the HID right-Alt modifier, including Canadian French combinations such as `AltGr+2` for `@`. ISO `Non-US \` is also preserved.

The remote computer should use the keyboard layout that matches the physical keyboard being emulated (for example, US on the remote machine for a US layout, or Canadian French for a Canadian French layout).

## Development

KVM is written in C# on .NET 10 (LTS). It targets `linux-arm64` (and `linux-x64`); the code also builds,
runs and is tested on Windows/macOS for development, where the server starts in a degraded mode without
video or USB hardware (the web UI and API work, hardware features report themselves as unavailable).

### Requirements

* [.NET 10 SDK](https://dotnet.microsoft.com/download) (pinned through `global.json`)

### Build, test, run

```bash
dotnet build                     # builds Kvm.sln
dotnet test                      # runs the xUnit tests in tests/Kvm.Tests
dotnet run --project src/Kvm -- --help
```

On a development machine without capture hardware, keep the default `--hotplug-interval` (60): it lets
the server start and wait for a video device to show up.

### Publish for the KVM (linux-arm64)

```bash
dotnet publish src/Kvm -r linux-arm64 -o artifacts/linux-arm64
```

`dotnet publish` defaults to `linux-arm64` and produces a self-contained, trimmed, single-file
executable (`artifacts/linux-arm64/kvm`, ~14 MB) that can be cross-compiled from any OS. Use
`-r linux-x64` for x86-64 boards. `./build.sh` builds both and copies them to `bin/` with the release
asset names (`kvm-static-linux-arm64`, `kvm-static-linux-amd64`) expected by `site/install.sh`.

### Native AOT (optional)

The code is AOT-compatible (no reflection-based serialization, source-generated regexes, `System.Text.Json`
DOM only, `LibraryImport` P/Invoke) and builds without trimming/AOT warnings. Native AOT gives a faster start and a
smaller memory footprint, but it cannot be cross-compiled across operating systems, so run it on a Linux
host of the target architecture (for instance on the SBC itself) with `clang` and `zlib1g-dev` installed:

```bash
dotnet publish src/Kvm -r linux-arm64 -p:PublishAot=true -o artifacts/linux-arm64-aot
# or: AOT=1 ./build.sh
```

### Code layout

| Path | Role |
|---|---|
| `src/Kvm/Program.cs` | Startup: CLI, hardware detection, mode selection, server |
| `src/Kvm/Cli/` | docopt-compatible command line parser and validation |
| `src/Kvm/Kvm/` | `KvmManager` (central orchestrator, status, hotplug, input state), anti-idle jiggler |
| `src/Kvm/Web/` | Kestrel server, endpoints, Basic Auth, CORS, `/ws/input` protocol, embedded assets |
| `src/Kvm/Hid/` | HID keyboard/mouse report building, `/dev/hidgN` writes, CH9329 serial HID bridge |
| `src/Kvm/Usb/` | configfs USB composite gadget (HID, ECM, mass storage), hardware detection, disk images |
| `src/Kvm/Video/` | V4L2 (ioctl/mmap) MJPEG capture, device detection, MJPEG streaming, libturbojpeg re-encoding |
| `src/Kvm/Audio/` | ALSA capture, libopus encoding, pure C# Ogg/Opus muxer, `/audio.ogg` streaming |
| `src/Kvm/Rdp/` | RDP server: TLS/NLA, session, input, sound, changed-tile detection, RemoteFX and planar encoders |
| `src/Kvm/Native/` | libc bindings and native library name resolution |
| `assets/`, `templates/` | Web UI, embedded in the binary at build time (the few ECR tags in the templates are rendered by `TemplateRenderer`) |
| `tests/Kvm.Tests/` | Unit and HTTP/WebSocket tests (hardware replaced by fakes) |

### Differences from the previous Crystal version

The CLI options, HTTP endpoints, JSON responses, WebSocket protocol and web UI are unchanged. Internal
changes and fixes made during the rewrite:

* The Ogg/Opus muxer is pure C# instead of libogg. Each header is on its own page (as RFC 7845 requires)
  and every audio packet is flushed on its own page to minimise latency.
* JPEG re-encoding (quality < 100) uses libturbojpeg (YUV path) instead of the pure Crystal codec.
* The mass storage manager is actually instantiated (it never was, so storage endpoints always answered
  500), the selected image is passed to the gadget as an absolute path, and the attachment status is read
  from the `kvm_composite` gadget (it was read from a non-existent `odroidc2_composite` gadget).
* Uploads are streamed to disk (no size limit, no RAM-backed `/tmp` buffering); raw image uploads no longer
  answer 500 after succeeding; `.gz`/`.zip` are decompressed natively and other tools are run without a
  shell. Image names containing path separators are rejected.
* configfs teardown unlinks symlinks and `rmdir`s directories bottom-up (configfs attributes cannot be
  deleted), and the UDC / LUN are cleared by writing a newline.
* `dnsmasq` is started with `--keep-in-foreground` so the recorded PID is the real one and disabling the
  Ethernet gadget actually stops it (it used to daemonize, leaving an orphan behind).
* With the CH9329 backend, re-applying the USB gadget (selecting a disk image, toggling Ethernet) no longer
  overwrites the keyboard/mouse state: input stays on the CH9329.
* The anti-idle jiggler runs every 60 seconds, as documented (the Crystal code used 1 second).
* `--version` is supported; per-message WebSocket logging moved from info to debug level.

### Not tested on target hardware

The rewrite was built and tested mostly on Windows: unit tests, HTTP/WebSocket tests with fake hardware,
and a manual smoke test of the server (JIT and Native AOT builds) in degraded mode. The following could
not be exercised and should be validated on a real SBC before relying on it:

* Running the `linux-arm64` binary itself (it was cross-compiled, never executed on ARM64 Linux).
* V4L2 capture: struct layouts / ioctls (written for 64-bit Linux), MJPEG streaming, resolution, FPS and
  JPEG quality controls, device re-detection and hotplug.
* ALSA capture and libopus encoding (`/audio.ogg` in a browser); the Ogg muxer itself is unit-tested.
* libturbojpeg re-encoding.
* RDP on the SBC itself: speed on ARM, and with real captured video and sound. It was tested with the Windows 11
  Remote Desktop control and simulated video and sound (a `linux-x64` build was also run under WSL).
* USB gadget setup through configfs (HID keyboard/mouse, absolute mouse, mass storage, ECM), the
  `/dev/hidgN` writes, `dnsmasq`/`ip` integration and gadget cleanup.
* The CH9329 serial backend on a real bridge (`stty` configuration and tty writes); the frame encoding,
  report conversion and KVM input switching are unit-tested.
* Native AOT on linux-arm64 (AOT was validated with a win-x64 build only).
