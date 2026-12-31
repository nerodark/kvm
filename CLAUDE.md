# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

KVM is a modern remote KVM (Keyboard, Video, Mouse) solution written in C# on .NET 10 (LTS). It provides
low-latency video/audio streaming from a server's HDMI output and keyboard/mouse/storage emulation via the
Linux USB gadget framework. The production target is `linux-arm64` (SBCs with an OTG port). It operates in
three modes:

- **Full KVM Mode**: Video + Audio + Input + Storage (requires USB OTG port)
- **Video Streaming Mode**: Video + Audio only (no USB hardware required)
- **Input Mode**: Keyboard/mouse only via USB gadget (no video capture required)

## Development Commands

```bash
dotnet build                                              # build Kvm.sln (warnings are errors)
dotnet test                                               # xUnit tests in tests/Kvm.Tests
dotnet run --project src/Kvm -- --help                     # run locally (degraded mode without hardware)
dotnet publish src/Kvm -r linux-arm64 -o artifacts/linux-arm64   # self-contained single-file binary
./build.sh                                                # release binaries for linux-arm64 and linux-x64 into bin/
dotnet publish src/Kvm -r linux-arm64 -p:PublishAot=true   # Native AOT, only on a Linux arm64 host
```

## Architecture

`KvmManager` (`src/Kvm/Kvm/KvmManager.cs`) is the central orchestrator; hardware access goes through
interfaces so it can be replaced by fakes in tests:

- `IUsbGadget` / `UsbCompositeGadget` (`src/Kvm/Usb/`): configfs composite gadget (HID keyboard, relative and
  absolute mouse, ECM ethernet + dnsmasq, mass storage); `HardwareDetector` (`IHardwareProbe`);
  `MassStorageManager` (disk images in `./disk-images`)
- `IHidTransport` (`src/Kvm/Hid/`): writes to `/dev/hidgN`; `HidKeyboard` / `HidMouse` build the reports;
  `Ch9329` is the alternative serial HID backend (`--ch9329-device`), selected in `KvmManager`
- `IVideoCapture` / `VideoCapture` (`src/Kvm/Video/`): V4L2 mmap MJPEG capture (`V4l2Device`), fan-out to
  MJPEG HTTP clients, libturbojpeg re-encoding (`JpegRecoder`)
- `IAudioStreamer` / `AudioStreamer` (`src/Kvm/Audio/`): ALSA → libopus → pure C# `OggOpusMuxer`
- `KvmServer` (`src/Kvm/Web/`): Kestrel minimal endpoints, Basic Auth (`KVM_USER`/`KVM_PASSWORD`), CORS,
  embedded `assets/` and `templates/`; `InputSocketHandler` implements the `/ws/input` protocol;
  `WebSocketHub` broadcasts device notifications
- `RdpServer` (`src/Kvm/Rdp/`): accepts clients (TLS, and NLA when `KVM_USER`/`KVM_PASSWORD` are set); one `RdpSession`
  each. `RdpFrameHub` decodes the newest JPEG once to a pooled, reference-counted `YuvFrame`, only on demand;
  `TileTracker` finds the changed 64x64 tiles; `RfxVideoEncoder` (or `PlanarVideoEncoder`) encodes them; `SendPacer`
  skips frames on slow links; `RdpSound` sends PCM. Constraints of `mstsc`, found by testing: it only offers RemoteFX
  *Image*; TS_RFX_CHANNELS must always hold the full desktop size; each image must cover its whole destination
  rectangle; it never sends frame acknowledgements
- `CliParser` (`src/Kvm/Cli/`): docopt-compatible options with the same defaults and validation messages

## Code Style Requirements

- **AOT/trimming compatible**: no reflection-based JSON serialization (use `System.Text.Json.Nodes` /
  `JsonDocument`), `[GeneratedRegex]`, `[LibraryImport]` for native calls; `dotnet build` must stay warning-free
- **Native libraries** are referenced by short names (`libc`, `asound`, `opus`, `turbojpeg`) resolved in
  `NativeLibraries`; they must only be loaded when the feature is used so the app runs without them
- **Nullable reference types** are enabled; avoid the null-forgiving operator in production code
- **Descriptive parameter names** in lambdas (avoid single letters)
- **Pico.css** for web interface styling; the web UI (`assets/`, `templates/`) is shared with the original
  Crystal implementation and its HTTP/WebSocket contract must stay compatible

## Hardware Requirements

- **USB OTG port** with the `libcomposite` kernel module (auto-loaded when possible)
- **V4L2 MJPEG device**: most cheap HDMI capture dongles work
- **Root privileges** for USB gadget and device access
- Runtime libraries: `libasound2`, `libopus0`, `libturbojpeg0`, optionally `dnsmasq`

## Verification Workflow

1. `dotnet build` (no warnings)
2. `dotnet test`
3. `dotnet publish src/Kvm -r linux-arm64 -o artifacts/linux-arm64`
4. `dotnet run --project src/Kvm -- --help`
