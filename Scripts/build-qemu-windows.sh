#!/bin/sh
# Build qemu-system-arm.exe from the qemu-miwear submodule on Windows and
# stage it for the Windows package: the exe, the MinGW DLLs it loads and
# pc-bios/keymaps (LaunchPlan passes that directory with -L for VNC).
#
# Runs in an MSYS2 MINGW64 or UCRT64 shell with these packages:
#   pacman -S --needed make git diffutils \
#     $MINGW_PACKAGE_PREFIX-{gcc,glib2,pixman,python,meson,ninja,pkgconf,sbc}
#
# usage: Scripts/build-qemu-windows.sh [DEST]   (default .build/windows/wpf-stage)
#   QEMU_BUILD_DIR   build directory (default External/qemu-miwear/build-windows)
set -e
ROOT=$(cd "$(dirname "$0")/.." && pwd)
SRC=$ROOT/External/qemu-miwear
BUILD=${QEMU_BUILD_DIR:-$SRC/build-windows}
DEST=${1:-$ROOT/.build/windows/wpf-stage}

if [ -e "$DEST" ]; then
    echo "Choose a new QEMU staging directory: $DEST" >&2
    exit 1
fi

if [ -z "$MSYSTEM_PREFIX" ]; then
    echo "run this in an MSYS2 MINGW64 or UCRT64 shell" >&2
    exit 1
fi
if [ ! -f "$SRC/configure" ]; then
    echo "qemu-miwear submodule missing: git submodule update --init External/qemu-miwear" >&2
    exit 1
fi

mkdir -p "$BUILD"
cd "$BUILD"
if [ ! -f build.ninja ]; then
    "$SRC/configure" \
        --target-list=arm-softmmu \
        --without-default-features \
        --enable-system --enable-tcg --enable-vnc --enable-pixman \
        --disable-werror --disable-debug-info --enable-strip
fi
MIRAGE_QEMU_WINDOWS=1 sh "$ROOT/Scripts/with-qemu-patches.sh" "$SRC" make -j"$(nproc)" qemu-system-arm.exe

mkdir -p "$DEST/pc-bios"
cp qemu-system-arm.exe "$DEST/"
# 递归收集 PE 导入表中的 MinGW 依赖，避免 ldd 漏掉间接加载的 DLL。
copy_dependencies() {
    objdump -p "$1" | awk '/DLL Name:/ {print $3}' | while read -r dll; do
        if [ -f "$MSYSTEM_PREFIX/bin/$dll" ] && [ ! -f "$DEST/$dll" ]; then
            cp "$MSYSTEM_PREFIX/bin/$dll" "$DEST/"
            copy_dependencies "$DEST/$dll"
        fi
    done
}
copy_dependencies "$DEST/qemu-system-arm.exe"
cp "$MSYSTEM_PREFIX/bin/libsbc-1.dll" "$DEST/"
copy_dependencies "$DEST/libsbc-1.dll"
cp "$MSYSTEM_PREFIX/share/licenses/sbc/LICENSE" "$DEST/LICENSE-sbc.txt"
cp -R "$SRC/pc-bios/keymaps" "$DEST/pc-bios/"
"$DEST/qemu-system-arm.exe" --version
echo "staged $(ls "$DEST" | wc -l) files in $DEST"
