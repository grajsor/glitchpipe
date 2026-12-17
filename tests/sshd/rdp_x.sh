#!/usr/bin/env bash
# tests/sshd/rdp_x.sh - the remote X display's pointer and root paint, for the
# RDP move spike.
#
#   rdp_x.sh pointer       print one line "X Y": the root pointer
#   rdp_x.sh paint RRGGBB  fill the root window with that colour
#
# Runs as sshtest with its XAUTHORITY (sudo -u sshtest when not already), as
# rdp_size.sh does. Only python3 with ctypes on libX11.so.6 is used. stdout
# carries just pointer's one line; python's and sudo's messages go to stderr.
set -euo pipefail

. "$(dirname "${BASH_SOURCE[0]}")/rdp_display.sh"

if [[ -z $display ]]; then
  echo "rdp_x.sh: no sshtest X display" >&2
  exit 1
fi

mode=${1:-}
arg=${2:-}

python_script=$(cat <<'PY'
import ctypes
import re
import sys

mode = sys.argv[1]
arg = sys.argv[2] if len(sys.argv) > 2 else ""

x11 = ctypes.cdll.LoadLibrary("libX11.so.6")
x11.XOpenDisplay.argtypes = [ctypes.c_char_p]
x11.XOpenDisplay.restype = ctypes.c_void_p
x11.XDefaultRootWindow.argtypes = [ctypes.c_void_p]
x11.XDefaultRootWindow.restype = ctypes.c_ulong
x11.XQueryPointer.argtypes = [
    ctypes.c_void_p,
    ctypes.c_ulong,
    ctypes.POINTER(ctypes.c_ulong),
    ctypes.POINTER(ctypes.c_ulong),
    ctypes.POINTER(ctypes.c_int),
    ctypes.POINTER(ctypes.c_int),
    ctypes.POINTER(ctypes.c_int),
    ctypes.POINTER(ctypes.c_int),
    ctypes.POINTER(ctypes.c_uint),
]
x11.XQueryPointer.restype = ctypes.c_int
x11.XSetWindowBackground.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_ulong]
x11.XSetWindowBackground.restype = ctypes.c_int
x11.XClearWindow.argtypes = [ctypes.c_void_p, ctypes.c_ulong]
x11.XClearWindow.restype = ctypes.c_int
x11.XFlush.argtypes = [ctypes.c_void_p]
x11.XFlush.restype = ctypes.c_int
x11.XCloseDisplay.argtypes = [ctypes.c_void_p]
x11.XCloseDisplay.restype = ctypes.c_int

display = x11.XOpenDisplay(None)
if not display:
    sys.stderr.write("rdp_x.sh: cannot open the X display\n")
    sys.exit(1)

try:
    root = x11.XDefaultRootWindow(display)
    if mode == "pointer":
        root_return = ctypes.c_ulong()
        child_return = ctypes.c_ulong()
        root_x = ctypes.c_int()
        root_y = ctypes.c_int()
        win_x = ctypes.c_int()
        win_y = ctypes.c_int()
        mask = ctypes.c_uint()
        ok = x11.XQueryPointer(
            display, root,
            ctypes.byref(root_return), ctypes.byref(child_return),
            ctypes.byref(root_x), ctypes.byref(root_y),
            ctypes.byref(win_x), ctypes.byref(win_y), ctypes.byref(mask))
        if not ok:
            sys.stderr.write("rdp_x.sh: XQueryPointer failed\n")
            sys.exit(1)
        print(f"{root_x.value} {root_y.value}")
    elif mode == "paint":
        if not re.fullmatch(r"[0-9A-Fa-f]{6}", arg):
            sys.stderr.write("rdp_x.sh: paint needs RRGGBB\n")
            sys.exit(2)
        pixel = int(arg, 16)
        x11.XSetWindowBackground(display, root, pixel)
        x11.XClearWindow(display, root)
        x11.XFlush(display)
    else:
        sys.stderr.write(f"rdp_x.sh: unknown mode '{mode}'\n")
        sys.exit(2)
finally:
    x11.XCloseDisplay(display)
PY
)

if [[ $(id -un) == sshtest ]]; then
  printf '%s\n' "$python_script" | env DISPLAY="$display" XAUTHORITY=/home/sshtest/.Xauthority python3 - "$mode" "$arg"
else
  printf '%s\n' "$python_script" | sudo -u sshtest env DISPLAY="$display" XAUTHORITY=/home/sshtest/.Xauthority python3 - "$mode" "$arg"
fi
