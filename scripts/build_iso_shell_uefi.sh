#!/bin/bash
# build_iso_shell_uefi.sh
#
# One UEFI menu for everything, using the UEFI Shell as a launcher:
#   BIOS PCs : GRUB menu  -> Lubuntu, Windows Setup (wimboot), WinPE
#   UEFI PCs : UEFI Shell -> GRUB menu -> Lubuntu
#                                      -> "Windows (Setup / WinPE)": GRUB exits, the Shell then starts
#                                         the Windows boot manager from the disc (it gets a real filesystem)
#              Windows' own boot image is kept as a second UEFI entry (fallback).
#
# Needs: sudo apt install genisoimage xorriso grub-pc-bin grub-efi-amd64-bin mtools efi-shell-x64
# Run:   bash /mnt/d/BootScripts/build_iso_shell_uefi.sh
# Override: SRC=... ISO=... SHELL_EFI=... bash build_iso_shell_uefi.sh
set -euo pipefail

SRC="${SRC:-/mnt/c/BootDisk_Final}"
ISO="${ISO:-/mnt/e/Master_MultiBoot_BD_Shell.iso}"
HERE="$(cd "$(dirname "$0")" && pwd)"
SHELL_EFI="${SHELL_EFI:-/usr/share/efi-shell-x64/shellx64.efi}"
LABEL="${LABEL:-MULTIBOOT}"
BD_LIMIT=25025314816          # 25 GB BD-RE in bytes

for t in genisoimage xorriso grub-mkrescue mcopy mformat mmd; do
    command -v "$t" >/dev/null || { echo "ERROR: $t not found. Run: sudo apt install genisoimage xorriso grub-pc-bin grub-efi-amd64-bin mtools"; exit 1; }
done

[ -f "$SHELL_EFI" ] || { echo "ERROR: UEFI Shell not found at $SHELL_EFI. Run: sudo apt install efi-shell-x64"; exit 1; }
if [ -f "$HERE/grub_shell.cfg" ]; then cp "$HERE/grub_shell.cfg" "$SRC/boot/grub/grub.cfg"; echo "Installed grub_shell.cfg as the disc's GRUB menu."; fi
[ -f "$SRC/sources/install.swm" ] || { echo "ERROR: $SRC/sources/install.swm not found."; exit 1; }
[ -f "$SRC/boot/grub/grub.cfg" ]  || { echo "ERROR: $SRC/boot/grub/grub.cfg not found."; exit 1; }
[ -f "$SRC/boot/wimboot" ]        || { echo "ERROR: $SRC/boot/wimboot not found."; exit 1; }
if [ -d "$SRC/boot/grub/i386-pc" ] || [ -d "$SRC/boot/grub/x86_64-efi" ]; then
    echo "ERROR: stray GRUB modules in $SRC/boot/grub. Only grub.cfg belongs there."
    exit 1
fi

# Find the real upper/lower-case spelling of a top-level folder (so we never create a duplicate).
realcase() { ( cd "$SRC" && ls -1A | grep -ix "$1" | head -1 ) || true; }
BOOTDIR="$(realcase boot)"; BOOTDIR="${BOOTDIR:-boot}"
EFIDIR="$(realcase efi)";   EFIDIR="${EFIDIR:-efi}"

# Windows' UEFI boot image (prefer the one without the "press any key" prompt).
EFISYS=""
for name in efisys_noprompt.bin efisys.bin; do
    f="$(cd "$SRC" && find . -maxdepth 6 -ipath "./$EFIDIR/microsoft/boot/$name" 2>/dev/null | head -1 | sed 's#^\./##')"
    if [ -n "$f" ]; then EFISYS="$f"; break; fi
done
USE_WINDOWS_UEFI=1
if [ -z "$EFISYS" ]; then
    echo "NOTE: no efisys_noprompt.bin / efisys.bin found, so no native-Windows fallback entry."
    USE_WINDOWS_UEFI=0
fi

WORK="$(mktemp -d)"
trap 'chmod -R u+w "$WORK" 2>/dev/null || true; rm -rf "$WORK"' EXIT

echo "== 1/3  Generating GRUB boot files (BIOS + UEFI) =="
mkdir -p "$WORK/skel/boot/grub"
cp "$SRC/boot/grub/grub.cfg" "$WORK/skel/boot/grub/grub.cfg"
grub-mkrescue -o "$WORK/skel.iso" "$WORK/skel" >/dev/null 2>&1 \
    || { echo "ERROR: grub-mkrescue failed. Check: sudo apt install grub-pc-bin grub-efi-amd64-bin xorriso mtools"; exit 1; }

mkdir -p "$WORK/assets"
xorriso -osirrox on:auto_chmod_on -indev "$WORK/skel.iso" \
    -extract /boot/grub "$WORK/assets/grub" \
    -extract /efi.img   "$WORK/assets/efi.img" \
    -extract /.disk     "$WORK/assets/disk" >/dev/null 2>&1 \
    || { echo "ERROR: could not extract GRUB boot files from the skeleton ISO."; exit 1; }
chmod -R u+w "$WORK"

# GRUB's 64-bit UEFI program, taken out of its little FAT image.
mcopy -i "$WORK/assets/efi.img" ::/EFI/BOOT/BOOTX64.EFI "$WORK/assets/grubx64.efi" \
    || { echo "ERROR: could not extract GRUB's EFI program."; exit 1; }

[ -f "$WORK/assets/grub/i386-pc/eltorito.img" ] || { echo "ERROR: eltorito.img missing from GRUB output."; exit 1; }
[ -d "$WORK/assets/grub/x86_64-efi" ]           || { echo "ERROR: x86_64-efi modules missing from GRUB output."; exit 1; }
[ -s "$WORK/assets/grubx64.efi" ]               || { echo "ERROR: grubx64.efi is empty."; exit 1; }

# Windows boot manager, copied to a private path so the Shell can start it from the disc's own filesystem.
WINLOADER=""
# Override with e.g.  WIN_EFI=efi/microsoft/boot/cdboot_noprompt.efi  (path inside the disc folder)
if [ -n "${WIN_EFI:-}" ]; then
    f="$(cd "$SRC" && find . -maxdepth 6 -ipath "./$WIN_EFI" 2>/dev/null | head -1 | sed 's#^\./##')"
    [ -n "$f" ] && WINLOADER="$SRC/$f" || { echo "ERROR: WIN_EFI=$WIN_EFI not found in $SRC."; exit 1; }
fi
# Default: the program inside Windows' own UEFI boot image (efisys*.bin) - the one that starts Windows from a disc.
if [ -z "$WINLOADER" ] && [ -n "$EFISYS" ]; then
    if mcopy -n -i "$SRC/$EFISYS" ::/EFI/BOOT/BOOTX64.EFI "$WORK/efisys_bootx64.efi" 2>/dev/null && [ -s "$WORK/efisys_bootx64.efi" ]; then
        WINLOADER="$WORK/efisys_bootx64.efi"
    fi
fi
for cand in "$EFIDIR/boot/bootx64.efi" "bootmgr.efi"; do
    [ -n "$WINLOADER" ] && break
    f="$(cd "$SRC" && find . -maxdepth 3 -ipath "./$cand" 2>/dev/null | head -1 | sed 's#^\./##')"
    if [ -n "$f" ]; then WINLOADER="$SRC/$f"; break; fi
done
[ -n "$WINLOADER" ] || { echo "ERROR: no efi/boot/bootx64.efi or bootmgr.efi found in $SRC."; exit 1; }
echo "Windows boot manager: $WINLOADER"

# Small FAT boot image: UEFI Shell + GRUB + the startup script.
# Order in which the Shell tries to start Windows (each try only returns if it failed):
#   4 = Windows' own boot image (the extra UEFI entry), run from there   1 = Windows program copied into the Shell's image
#   2 = same program from the disc   3 = bootmgr.efi on the disc (does not work on most PCs; stops the script)
WIN_ORDER="${WIN_ORDER:-4 1 2}"
TRY1=$(cat <<'T'
echo Starting Windows (try 1: from the boot image)...
for %e in fs0 fs1 fs2 fs3 fs4 fs5 fs6 fs7 fs8 fs9
  if exist %e:\efi\winfat\bootx64.efi then
    %e:\efi\winfat\bootx64.efi
    echo try 1 returned: %lasterror%
  endif
endfor
T
)
TRY2=$(cat <<'T'
echo Starting Windows (try 2: from the disc)...
for %f in fs0 fs1 fs2 fs3 fs4 fs5 fs6 fs7 fs8 fs9
  if exist %f:\efi\winboot\bootmgfw.efi then
    %f:\efi\winboot\bootmgfw.efi
    echo try 2 returned: %lasterror%
  endif
endfor
T
)
TRY4=$(cat <<'T'
echo Starting Windows (try 4: Windows boot image)...
for %h in fs0 fs1 fs2 fs3 fs4 fs5 fs6 fs7 fs8 fs9
  if exist %h:\efi\boot\bootx64.efi then
    if not exist %h:\efi\grubboot\grubx64.efi then
      %h:\efi\boot\bootx64.efi
      echo try 4 returned: %lasterror%
    endif
  endif
endfor
T
)
TRY3=$(cat <<'T'
echo Starting Windows (try 3: bootmgr.efi on the disc)...
for %g in fs0 fs1 fs2 fs3 fs4 fs5 fs6 fs7 fs8 fs9
  if exist %g:\bootmgr.efi then
    %g:\bootmgr.efi
    echo try 3 returned: %lasterror%
  endif
endfor
T
)
{
cat <<'NSHHEAD'
echo -off
echo Multi-boot disc: starting the GRUB menu...
for %d in fs0 fs1 fs2 fs3 fs4 fs5 fs6 fs7 fs8 fs9
  if exist %d:\efi\grubboot\grubx64.efi then
    %d:\efi\grubboot\grubx64.efi
  endif
endfor
NSHHEAD
for n in $WIN_ORDER; do
    case "$n" in 1) printf '%s\n' "$TRY1";; 2) printf '%s\n' "$TRY2";; 3) printf '%s\n' "$TRY3";; 4) printf '%s\n' "$TRY4";; esac
done
cat <<'NSHTAIL'
echo Could not start Windows. Press any key to return to the firmware menu.
pause
NSHTAIL
} > "$WORK/startup.nsh"
:<<'NSH'
NSH
sed -i 's/$/\r/' "$WORK/startup.nsh"
dd if=/dev/zero of="$WORK/shellboot.img" bs=1M count=16 2>/dev/null
mformat -i "$WORK/shellboot.img" ::
mmd -i "$WORK/shellboot.img" ::/EFI ::/EFI/BOOT ::/EFI/GRUBBOOT ::/EFI/WINFAT
mcopy -i "$WORK/shellboot.img" "$SHELL_EFI"            ::/EFI/BOOT/BOOTX64.EFI
mcopy -i "$WORK/shellboot.img" "$WORK/assets/grubx64.efi" ::/EFI/GRUBBOOT/grubx64.efi
mcopy -i "$WORK/shellboot.img" "$WINLOADER"            ::/EFI/WINFAT/bootx64.efi
mcopy -i "$WORK/shellboot.img" "$WORK/startup.nsh"     ::/startup.nsh

# Extra files to add to the disc without touching $SRC.
GRAFTS=(
    "$BOOTDIR/grub/i386-pc=$WORK/assets/grub/i386-pc"
    "$BOOTDIR/grub/x86_64-efi=$WORK/assets/grub/x86_64-efi"
    "$BOOTDIR/grub/fonts=$WORK/assets/grub/fonts"
    "$EFIDIR/grub/grubx64.efi=$WORK/assets/grubx64.efi"     # started from the Windows boot menu
    "shellboot.img=$WORK/shellboot.img"
    "$EFIDIR/winboot/bootmgfw.efi=$WINLOADER"
    "efi.img=$WORK/assets/efi.img"                           # kept so GRUB-only UEFI boot still exists as a fallback file
)
# GRUB's own EFI program looks for a marker file named after the build; include it so it finds the disc cleanly.
if [ -d "$WORK/assets/disk" ]; then
    for f in "$WORK"/assets/disk/*; do
        [ -f "$f" ] && GRAFTS+=(".disk/$(basename "$f")=$f")
    done
fi

if [ "$USE_WINDOWS_UEFI" -eq 1 ]; then
    UEFI_OPTS=( -eltorito-alt-boot -e shellboot.img -no-emul-boot -eltorito-alt-boot -efi-boot "$EFISYS" -no-emul-boot )
    echo "UEFI boot images: 1) Shell+GRUB+Windows launcher  2) Windows native ($EFISYS)"
else
    UEFI_OPTS=( -eltorito-alt-boot -e shellboot.img -no-emul-boot )
    echo "UEFI boot image : GRUB (fallback)"
fi

echo "== 2/3  Building the ISO (this takes a while) =="
rm -f "$ISO"

genisoimage \
    -o "$ISO" \
    -V "$LABEL" \
    -R -J -joliet-long \
    -udf \
    -allow-limited-size \
    -iso-level 3 \
    -b "$BOOTDIR/grub/i386-pc/eltorito.img" -no-emul-boot -boot-load-size 4 -boot-info-table \
    "${UEFI_OPTS[@]}" \
    -graft-points \
    "/=$SRC" \
    "${GRAFTS[@]}"

echo "== 3/3  Checking the result =="
SIZE=$(stat -c%s "$ISO")
ls -lh "$ISO"
if [ "$SIZE" -gt "$BD_LIMIT" ]; then
    echo "WARNING: the ISO is larger than a 25 GB BD-RE ($SIZE bytes). Remove something before burning."
else
    echo "Size OK for a 25 GB BD-RE ($SIZE of $BD_LIMIT bytes)."
fi

echo
echo "Boot entries (expect one BIOS and two UEFI):"
xorriso -indev "$ISO" -report_el_torito plain 2>/dev/null | grep -E 'El Torito (catalog|boot img|img path)' || true
echo
echo "GRUB program for the Windows boot menu:"
xorriso -indev "$ISO" -find "/$EFIDIR/grub" -name '*.efi' 2>/dev/null | head -3 || true
echo
echo "Done. Test in QEMU in BIOS and UEFI mode before burning."
