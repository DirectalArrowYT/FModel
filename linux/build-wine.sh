#!/usr/bin/env bash
# Build the FModel GUI on Linux to run under Wine: cross-compile CUE4Parse-Natives.dll with zig,
# then publish a self-contained win-x64 FModel next to it.
#   linux/build-wine.sh [out dir]      (default: /mnt/OneForAll/FModel-wine)
set -euo pipefail

REPO=$(cd "$(dirname "$0")/.." && pwd)
OUT=${1:-/mnt/OneForAll/FModel-wine}
WORK=${TMPDIR:-/mnt/OneForAll/tmp}/fmodel-wine-build
ZIG=${ZIG:-$(ls -d /mnt/OneForAll/tools/zig-*/ 2>/dev/null | head -1)zig}
export TMPDIR=${TMPDIR:-/mnt/OneForAll/tmp}

mkdir -p "$WORK/bin"
for tool in cc c++; do
    printf '#!/bin/sh\nexec %s %s -target x86_64-windows-gnu "$@"\n' "$ZIG" "$tool" > "$WORK/bin/z$tool"
done
printf '#!/bin/sh\nexec %s ar "$@"\n' "$ZIG" > "$WORK/bin/zar"
printf '#!/bin/sh\nexec %s ranlib "$@"\n' "$ZIG" > "$WORK/bin/zranlib"
chmod +x "$WORK"/bin/*

# ACL trips a newer-clang diagnostic that MSVC doesn't have.
cmake -S "$REPO/CUE4Parse/CUE4Parse-Natives" -B "$WORK/natives" -G "Unix Makefiles" \
    -DCMAKE_SYSTEM_NAME=Windows -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_C_COMPILER="$WORK/bin/zcc" -DCMAKE_CXX_COMPILER="$WORK/bin/zc++" \
    -DCMAKE_AR="$WORK/bin/zar" -DCMAKE_RANLIB="$WORK/bin/zranlib" \
    -DCMAKE_CXX_FLAGS="-Wno-missing-template-arg-list-after-template-kw" > /dev/null
cmake --build "$WORK/natives" -j"$(nproc)" > /dev/null

dotnet publish "$REPO/FModel/FModel.csproj" -c Release -r win-x64 --self-contained \
    -p:EnableWindowsTargeting=true -p:PublishSingleFile=false -o "$OUT" | grep -E "error|->" || true
cp "$WORK/natives/CUE4Parse-Natives.dll" "$OUT/"
rm -f "$OUT/CUE4Parse-Natives.so"
echo "FModel for Wine: $OUT/FModel.exe (run linux/fmodel-wine.sh)"
