#!/usr/bin/env sh
# Build the single-file NativeAOT executable: artifacts/<rid>/mjb
#   ./build.sh                 # host platform
#   ./build.sh linux-arm64     # cross-compile from linux-x64 (needs clang + aarch64 sysroot/binutils)
#   ./build.sh osx-arm64       # on a Mac
set -eu
cd "$(dirname "$0")"

host_rid() {
    os=$(uname -s); arch=$(uname -m)
    case "$os" in Linux) os=linux ;; Darwin) os=osx ;; *) echo "unsupported OS $os" >&2; exit 1 ;; esac
    case "$arch" in x86_64|amd64) arch=x64 ;; aarch64|arm64) arch=arm64 ;; *) echo "unsupported arch $arch" >&2; exit 1 ;; esac
    echo "$os-$arch"
}

rid=${1:-$(host_rid)}
extra=""
if [ "$rid" != "$(host_rid)" ] && [ "$rid" = "linux-arm64" ]; then
    # NativeAOT links with clang --target; only symbol stripping needs the cross objcopy.
    extra="-p:ObjCopyName=aarch64-linux-gnu-objcopy"
fi

dotnet publish src/MicroJitBench -c Release -r "$rid" -o "artifacts/$rid" $extra
ls -l "artifacts/$rid"
