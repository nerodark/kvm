#!/bin/bash
# Builds the release binaries.
#
# Default: self-contained, trimmed, single-file binaries for linux-arm64 and linux-x64
# (no .NET runtime needed on the target). Works from any OS with the .NET 10 SDK.
#
# AOT=1 ./build.sh: Native AOT binary for the host architecture. Native AOT cannot
# cross-compile across OSes, so run this on a Linux host of the target architecture
# (e.g. on the arm64 SBC itself) with clang and zlib1g-dev installed.
set -e

mkdir -p bin

if [ "${AOT}" = "1" ]; then
  case "$(uname -m)" in
    aarch64) rid=linux-arm64; arch=arm64 ;;
    x86_64) rid=linux-x64; arch=amd64 ;;
    *) echo "Unsupported architecture: $(uname -m)" >&2; exit 1 ;;
  esac
  dotnet publish src/Kvm -c Release -r "$rid" -p:PublishAot=true -o "artifacts/$rid-aot"
  cp "artifacts/$rid-aot/kvm" "bin/kvm-static-linux-$arch"
  exit 0
fi

dotnet publish src/Kvm -c Release -r linux-arm64 -o artifacts/linux-arm64
dotnet publish src/Kvm -c Release -r linux-x64 -o artifacts/linux-x64

# Asset names kept compatible with site/install.sh and previous releases.
cp artifacts/linux-arm64/kvm bin/kvm-static-linux-arm64
cp artifacts/linux-x64/kvm bin/kvm-static-linux-amd64
