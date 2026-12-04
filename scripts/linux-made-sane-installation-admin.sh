#!/usr/bin/env bash
# Copyright (c) 2026 LMS Developer. All rights reserved.
# Applicable licence and release scope: see LICENSE.md for details.
set -eu
[[ $EUID == 0 ]] || { echo "Run this command with sudo." >&2; exit 1; }
[[ ${1:-} != --supports-console-setup ]] || exit 0
case "${1:-}" in prepare|fresh|recover|recover-mfa|console-setup) ;; *) echo "Usage: $0 recover or recover-mfa" >&2; exit 2;; esac
mode=$1
release=${2:-/opt/linuxmadesane/ce/current}
config=${3:-/etc/linuxmadesane/ce/service.env}
service_user=${4:-linuxmadesane}
[[ $(id -u "$service_user") != 0 ]] || { echo "LMS needs an unprivileged service account." >&2; exit 1; }

# Open the controlling terminal here, before changing uid. stdin may be the installer pipe.
if [[ ${LMS_NONINTERACTIVE:-0} != 1 && ${DEBIAN_FRONTEND:-} != noninteractive ]] && { : </dev/tty; } 2>/dev/null; then
    exec </dev/tty >/dev/tty
else
    exec </dev/null
fi
if [[ "$mode" == console-setup && ! -t 0 ]]; then
    exit 0
fi
if [[ "$mode" == recover* && ! -t 0 ]]; then
    echo "Recovery requires a local privileged terminal." >&2
    exit 1
fi
if [[ "$mode" == recover* ]]; then
    logger -t linux-made-sane-security -- "Installation Administrator recovery requested by uid ${SUDO_UID:-0}"
fi

# Parse only the data locations; service.env is a systemd file, not shell code.
unset LMS_NATIVE_QR_PIPE
run_application() {
    runuser -u "$service_user" -- bash -c '
    set -eu
    cd "$2"
    while IFS= read -r line || [[ -n "$line" ]]; do
        case "$line" in
            ConnectionStrings__LinuxMadeSane=*|DataProtection__KeyDirectory=*|ASPNETCORE_URLS=*|Setup__RequireHttps=*|Setup__HttpsPort=*|AccessRecovery__ChallengePath=*) export "$line";;
        esac
    done < "$3"
    : "${ConnectionStrings__LinuxMadeSane:?Missing LMS database configuration}"
    exec ./LinuxMadeSane.Web installation-admin "$1"
' installation-admin "$mode" "$release" "$config"
}
if [[ "$mode" == console-setup && ${TERM:-} == linux && -t 1 && -x /usr/bin/python3 ]]; then
    # The private pipe carries the setup footer.
    set -o pipefail
    export LMS_NATIVE_QR_PIPE=1
    run_application 3>&1 >/dev/tty | /usr/bin/python3 -I /dev/fd/4 4<<'LMS_CONSOLE_RENDERER'
"""Render the install QR on the active Linux VT. Input is a private pipe."""
import array
import ctypes
import fcntl
import math
import os
from pathlib import Path
import struct
import sys
import textwrap


def layout(tty, cols, rows, qr_cols, qr_rows, labels, compact_vga=False):
    instructions = ("Or scan the QR code with your authenticator app.",
                    "Enter the six-digit code on the setup page linked above.")
    column = qr_cols + 2
    beside = column + max(map(len, (*labels, *instructions))) < cols
    right = [*labels, *instructions]
    if compact_vga and cols - column >= 20:
        right = [line for label in right for line in textwrap.wrap(label, cols - column - 1)]
        beside = len(right) <= qr_rows
    spare = 1 if compact_vga else 3
    above = [*labels, *instructions]
    header_rows = sum(math.ceil(len(label) / cols) for label in above)
    if header_rows + qr_rows + spare <= rows:
        beside = False
    elif not beside:
        above = labels
        header_rows = sum(math.ceil(len(label) / cols) for label in above)
    total = qr_rows if beside else header_rows + qr_rows
    if total + spare > rows:
        return False
    # Scroll once, then lay out the footer above two spare shell-prompt rows.
    os.write(tty, b"\r\n" * (total + 2) + f"\033[{total + 2}A".encode())
    if beside:
        for label in right:
            os.write(tty, f"\033[{column + 1}G{label}\r\n".encode())
        os.write(tty, f"\033[{total - len(right)}B".encode())
    else:
        for label in above:
            os.write(tty, label.encode() + b"\r\n")
        os.write(tty, f"\033[{qr_rows}B".encode())
    return True


def framebuffer_qr(tty, vc, number, cols, rows, matrix, labels):
    mapping = array.array("I", [number, 0])
    with open("/dev/fb0", "rb", buffering=0) as first:
        fcntl.ioctl(first, 0x460F, mapping)  # FBIOGET_CON2FBMAP
    with open(f"/dev/fb{mapping[1]}", "r+b", buffering=0) as fb:
        info = bytearray(160)
        fixed = bytearray(128)
        fcntl.ioctl(fb, 0x4600, info)  # FBIOGET_VSCREENINFO
        fcntl.ioctl(fb, 0x4602, fixed)  # FBIOGET_FSCREENINFO
        width, height, _, _, xoff, yoff, depth, grayscale = struct.unpack_from("=8I", info)
        # fb_fix_screeninfo contains an architecture-sized unsigned long.
        offset = 16 + ctypes.sizeof(ctypes.c_ulong)
        length, kind, _, visual = struct.unpack_from("=4I", fixed, offset)
        stride = struct.unpack_from("=I", fixed, offset + 24)[0]
        if kind or visual != 2 or grayscale or depth not in (16, 24, 32):
            return False
        cell_height = height // rows
        side = len(matrix)
        scale = min(4, width // side, ((rows - 5) * cell_height) // side)
        if scale < 2 or not cell_height:
            return False
        pixels = scale * side
        reserved = math.ceil(pixels / cell_height)
        unit = depth // 8
        black = bytes(unit)
        white = bytes([255]) * unit
        if not layout(tty, cols, rows, math.ceil(pixels / max(1, width // cols)), reserved, labels):
            return False
        cursor = os.pread(vc, 4, 0)
        if len(cursor) != 4 or cursor[3] < reserved:
            return False
        top = (cursor[3] - reserved) * cell_height + yoff
        if (xoff + pixels) * unit > stride or (top + pixels - 1) * stride + (xoff + pixels) * unit > length:
            return False
        for index, row in enumerate(matrix):
            scan = b"".join((black if bit == 49 else white) * scale for bit in row)
            for repeat in range(scale):
                at = (top + index * scale + repeat) * stride + xoff * unit
                if os.pwrite(fb.fileno(), scan, at) != len(scan):
                    return False
        return True


def font_qr(tty, vc, cols, rows, matrix, labels):
    # Text-mode VGA has no framebuffer. Read the loaded glyph bitmaps and use
    # the actual half-block slot directly, independent of the Unicode map.
    side = len(matrix)
    lines = (side + 1) // 2
    if side >= cols or lines + 3 > rows:
        return False
    bitmap = ctypes.create_string_buffer(512 * 32 * 4)
    request = struct.pack("@IIIIIP", 1, 0, 32, 32, 512, ctypes.addressof(bitmap))
    result = fcntl.ioctl(tty, 0x4B72, request)  # KDFONTOP / KD_FONT_OP_GET
    _, _, width, height, count, _ = struct.unpack("@IIIIIP", result)
    if width != 8 or not 2 <= height <= 32 or count > 512:
        return False
    # In 80x50 VGA mode the font cells are already approximately square.
    # One coloured cell per module preserves the QR aspect ratio.
    if height <= width + 2 and side < cols and side < rows:
        if layout(tty, cols, rows, side, side, labels, compact_vga=True):
            header = os.pread(vc, 4, 0)
            if len(header) == 4 and header[1] == cols and header[3] >= side:
                for y, row in enumerate(matrix):
                    cells = b"".join(b" \x00" if bit == 49 else b" \x70" for bit in row)
                    at = 4 + (header[3] - side + y) * cols * 2
                    if os.pwrite(vc, cells, at) != len(cells):
                        return False
                return True
    for index in range(count):
        shape = bitmap[index * 32:index * 32 + height]
        half = height // 2
        if shape == bytes([255]) * half + bytes(height - half):
            upper = True
            break
        if shape == bytes(half) + bytes([255]) * (height - half):
            upper = False
            break
    else:
        return False
    if not layout(tty, cols, rows, side, lines, labels):
        return False
    header = os.pread(vc, 4, 0)
    if len(header) != 4 or header[1] != cols or header[3] < lines:
        return False
    for line in range(lines):
        cells = bytearray()
        for x in range(side):
            top = matrix[line * 2][x] == 49
            bottom = line * 2 + 1 < side and matrix[line * 2 + 1][x] == 49
            if top == bottom:
                cells.extend((32, 0 if top else 0x70))
            else:
                attr = 0x70 if top == upper else 0x07
                cells.extend((index % 256, attr | (8 if index >= 256 else 0)))
        at = 4 + (header[3] - lines + line) * cols * 2
        if os.pwrite(vc, cells, at) != len(cells):
            return False
    return True


def local_console_number(output):
    device = array.array("I", [0])
    fcntl.ioctl(output, 0x80045432, device)  # TIOCGDEV resolves /dev/tty
    terminal = device[0]
    if os.major(terminal) == 4 and 1 <= os.minor(terminal) <= 63:
        return os.minor(terminal)

    # sudo's use_pty interposes a PTY even when launched at the VM console.
    # Follow only a sudo ancestor that owns this PTY master and whose own
    # controlling terminal is a real VT. A remote SSH PTY has no such owner.
    if not 136 <= os.major(terminal) <= 143:
        return None
    pid = os.getppid()
    while pid > 1:
        proc = Path("/proc") / str(pid)
        fields = (proc / "stat").read_text().rsplit(")", 1)[1].split()
        pid, outer = int(fields[1]), int(fields[4])
        if outer == terminal:
            continue
        if os.major(outer) != 4 or not 1 <= os.minor(outer) <= 63:
            return None
        if not (proc / "exe").samefile("/usr/bin/sudo"):
            return None
        for fd in (proc / "fd").iterdir():
            if fd.stat().st_rdev == os.makedev(5, 2):
                info = (proc / "fdinfo" / fd.name).read_text().splitlines()
                if f"tty-index:\t{os.minor(terminal)}" in info:
                    return os.minor(outer)
        break
    return None


def render(matrix, labels):
    number = local_console_number(sys.stdout.fileno())
    if number is None:
        return False
    with open(f"/dev/tty{number}", "r+b", buffering=0) as console:
        return render_on_console(console.fileno(), number, matrix, labels)


def render_on_console(tty, number, matrix, labels):
    active = struct.unpack("=3H", fcntl.ioctl(tty, 0x5603, bytes(6)))[0]
    if number != active:
        return False
    cols, rows = os.get_terminal_size(tty)
    if cols < 1 or rows < 6:
        return False
    with open(f"/dev/vcsa{number}", "r+b", buffering=0) as screen:
        try:
            if framebuffer_qr(tty, screen.fileno(), number, cols, rows, matrix, labels):
                return True
        except OSError:
            pass
        return font_qr(tty, screen.fileno(), cols, rows, matrix, labels)


def main():
    stream = sys.stdin.buffer
    labels = [stream.readline(512).strip().decode("ascii", errors="replace") for _ in range(2)]
    if not any(labels):
        return
    if not all(label.isprintable() for label in labels):
        raise SystemExit("Invalid setup footer.")
    bits = stream.read(177 * 177 + 1)
    side = math.isqrt(len(bits))
    if not 29 <= side <= 177 or side * side != len(bits) or any(bit not in b"01" for bit in bits):
        print(*labels, sep="\n")
        print("Unable to display the QR. Enter the setup code at the URL above.")
        return
    matrix = [bits[i:i + side] for i in range(0, len(bits), side)]
    try:
        if render(matrix, labels):
            return
    except (OSError, ValueError, struct.error):
        pass
    # Text-only virtual consoles can still use the original solid-cell QR.
    print(*labels, sep="\n")
    width, height = os.get_terminal_size()
    if side * 2 < width and side + 4 <= height:
        for row in matrix:
            sys.stdout.write("".join("\033[40m  " if bit == 49 else "\033[47m  " for bit in row) + "\033[0m\n")
    else:
        print("QR unavailable on this display. Enter the setup code at the URL above.")


if __name__ == "__main__":
    main()
LMS_CONSOLE_RENDERER
else
    run_application
fi
