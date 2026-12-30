#!/bin/sh
# Apply pending board fixes only for the duration of the build. Never reset
# the submodule or reverse a change that was already in the checkout.
set -eu
patch_dir=$(cd "$(dirname "$0")/Patches" && pwd)
src=$1
shift
lock=$src/.mirage-build-lock
mkdir "$lock" || { echo "Cannot lock QEMU sources at $lock" >&2; exit 1; }
applied=
patch_crlf=
# MSYS2 的 Git 配置可能与检出子模块的 Windows Git 不同。
apply_qemu_patch() {
    if [ -n "${patch_crlf:-}" ]; then
        git -c core.autocrlf="$patch_crlf" -C "$src" apply "$@"
    else
        git -C "$src" apply "$@"
    fi
}
restore_sources() {
    for name in $applied; do
        apply_qemu_patch --reverse "$patch_dir/$name"
    done
    rmdir "$lock"
}
trap restore_sources EXIT
trap 'exit 1' HUP INT TERM
patches="qemu-n67-panel.patch qemu-hynitron-wake.patch"
if [ "${MIRAGE_QEMU_WINDOWS:-}" = 1 ]; then
    case "$(git -C "$src" ls-files --eol -- hw/arm/bes_board.c)" in
        *w/crlf*) patch_crlf=true ;;
        *w/lf*) patch_crlf=false ;;
    esac
    patches="$patches qemu-windows-boot.patch qemu-windows-display.patch qemu-windows-bluetooth.patch qemu-windows-nand.patch qemu-windows-latency.patch qemu-windows-panel.patch qemu-windows-io.patch"
fi
for name in $patches; do
    if apply_qemu_patch --reverse --check "$patch_dir/$name" 2>/dev/null; then
        continue
    fi
    apply_qemu_patch "$patch_dir/$name"
    applied="$name $applied"
done
"$@"
