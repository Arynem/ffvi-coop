#!/usr/bin/env python3
"""Four virtual Xbox 360 controllers for testing. Reads lines from a FIFO:
   PAD BUTTON [SECONDS]   e.g. "1 a", "2 left 0.5"   (dpad, buttons and triggers)"""
import fcntl, os, struct, sys, threading, time
KEYS = dict(a=0x130, b=0x131, x=0x133, y=0x134, lb=0x136, rb=0x137, back=0x13a, start=0x13b, rs=0x13e)
AXES = dict(lt=2, rt=5)
HATS = dict(left=(0x10, -1), right=(0x10, 1), up=(0x11, -1), down=(0x11, 1))
def make(n):
    fd = os.open("/dev/uinput", os.O_WRONLY | os.O_NONBLOCK)
    io = lambda req, v: fcntl.ioctl(fd, req, v)
    for ev in (1, 3): io(0x40045564, ev)
    for k in [*KEYS.values(), 0x13c, 0x13d, 0x13e]: io(0x40045565, k)
    for ax in (0, 1, 2, 3, 4, 5, 0x10, 0x11):
        lo, hi = (-1, 1) if ax >= 0x10 else (0, 255) if ax in (2, 5) else (-32768, 32767)
        io(0x40045567, ax)
        io(0x401c5504, struct.pack("<H2x6i", ax, 0, lo, hi, 0, 0, 0))
    io(0x405c5503, struct.pack("<4H80sI", 3, 0x45e, 0x28e, 0x110, f"Microsoft X-Box 360 pad {n}".encode(), 0))
    io(0x5501, 0)
    return fd
def emit(fd, t, c, v): os.write(fd, struct.pack("<qqHHi", 0, 0, t, c, v) + struct.pack("<qqHHi", 0, 0, 0, 0, 0))
def press(fd, b, sec):
    t, c, v = (3, *HATS[b]) if b in HATS else (3, AXES[b], 255) if b in AXES else (1, KEYS[b], 1)
    emit(fd, t, c, v); time.sleep(sec); emit(fd, t, c, 0)
pads = {str(n): make(n) for n in (1, 2, 3, 4)}
fifo = sys.argv[1]
if not os.path.exists(fifo): os.mkfifo(fifo)
# Opened read-write so the FIFO never closes between writers and loses lines.
for line in os.fdopen(os.open(fifo, os.O_RDWR), "r"):
    p = line.split()
    if p: threading.Thread(target=press, args=(pads[p[0]], p[1], float(p[2]) if len(p) > 2 else 0.12)).start()
