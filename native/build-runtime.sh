#!/bin/bash
# Builds the interpolation runtime the plugin runs: VapourSynth, MVTools and smoothmotion-interp,
# gathered into one folder that needs nothing from the system beyond glibc and libstdc++.
#
# Run it in a Debian 13 container, the release the official Jellyfin image and the Debian
# package are built on:
#
#   docker run --rm -v "$PWD:/src" -v /path/to/work:/work debian:trixie /src/native/build-runtime.sh
#
# Sources and intermediate builds go to $WORK (default /work/build); the runtime folder is
# $WORK/runtime. Steps whose output already exists are skipped.
set -euo pipefail

ZIMG_TAG=release-3.0.6
VAPOURSYNTH_TAG=R82
MVTOOLS_TAG=v29_2

HERE=$(cd "$(dirname "$0")" && pwd)
WORK=${WORK:-/work/build}
PREFIX=$WORK/prefix
VENV=$WORK/venv
RUNTIME=$WORK/runtime

export DEBIAN_FRONTEND=noninteractive
if ! command -v patchelf >/dev/null; then
    apt-get update -qq
    apt-get install -y -qq --no-install-recommends build-essential git ca-certificates meson ninja-build \
        pkg-config autoconf automake libtool nasm python3-dev python3-venv libfftw3-dev patchelf >/dev/null
fi

mkdir -p "$WORK/src"
cd "$WORK/src"
[ -d zimg ] || git clone -q --depth 1 --branch "$ZIMG_TAG" --recurse-submodules --shallow-submodules \
    https://github.com/sekrit-twc/zimg
[ -d vapoursynth ] || git clone -q --depth 1 --branch "$VAPOURSYNTH_TAG" https://github.com/vapoursynth/vapoursynth
[ -d mvtools ] || git clone -q --depth 1 --branch "$MVTOOLS_TAG" https://github.com/dubhater/vapoursynth-mvtools mvtools

# zimg is linked in statically, so the runtime does not carry it as a separate library.
if [ ! -f "$PREFIX/lib/libzimg.a" ]; then
    (cd zimg && ./autogen.sh && ./configure -q --prefix="$PREFIX" --disable-shared --enable-static --with-pic \
        && make -s -j"$(nproc)" && make -s install) >/dev/null
fi

# VapourSynth builds through meson-python and needs a newer Cython than Debian ships.
export PATH=$VENV/bin:$PATH PKG_CONFIG_PATH=$PREFIX/lib/pkgconfig
if [ ! -x "$VENV/bin/vspipe" ]; then
    python3 -m venv "$VENV"
    pip install -q "Cython>=3.3.0" meson-python meson ninja
    pip install -q --no-build-isolation ./vapoursynth
fi
VS_LIB=$(python -c 'import os, vapoursynth; print(os.path.dirname(vapoursynth.__file__))')

if [ ! -f "$VS_LIB/plugins/mvtools.so" ]; then
    # MVTools calls isfinite unqualified, which GCC 14's <cmath> no longer declares globally.
    sed -i -E 's/([^:a-zA-Z_])isfinite\(/\1std::isfinite(/g' mvtools/src/MVDepan.cpp
    pip install -q --no-build-isolation ./mvtools
fi

if [ ! -f "$HERE/smoothmotion-interp/main.cpp" ]; then
    # Called with the script alone, as the image build does first: the dependencies are built and cached.
    echo "dependencies built in $WORK"
    exit 0
fi

mkdir -p "$RUNTIME"
g++ -O2 -std=c++20 -Wall -Wextra -pthread -I vapoursynth/include \
    "$HERE/smoothmotion-interp/main.cpp" -o "$RUNTIME/smoothmotion-interp" \
    -L "$VS_LIB" -l:libvapoursynth.so.4 -Wl,-rpath,'$ORIGIN'
cp "$VS_LIB"/libvapoursynth.so.4 "$VS_LIB"/libvapoursynthfilters*.so "$VS_LIB/plugins/mvtools.so" "$RUNTIME/"
cp "$(readlink -f /usr/lib/x86_64-linux-gnu/libfftw3f.so.3)" "$RUNTIME/libfftw3f.so.3"
patchelf --set-rpath '$ORIGIN' "$RUNTIME/mvtools.so"

# Each library the runtime carries comes with its license.
mkdir -p "$RUNTIME/licenses"
cp zimg/COPYING "$RUNTIME/licenses/zimg"
cp vapoursynth/COPYING.LESSER "$RUNTIME/licenses/vapoursynth"
cp mvtools/LICENSE "$RUNTIME/licenses/mvtools"
cp /usr/share/doc/libfftw3-single3/copyright "$RUNTIME/licenses/fftw"
echo "runtime: $RUNTIME ($(du -sh "$RUNTIME" | cut -f1))"
