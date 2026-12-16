#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Security checks for the UKMC frame mapping design.

Opt-in probe (UKMC_PROBES=1 is not needed for this script, it is plain Python).
It proves on the host what can be proven before the mod exists: tmpfs backing,
private permissions, O_NOFOLLOW, identity checks against path replacement,
MADV_DONTDUMP and mlock, SIGBUS on truncation, strict header validation and a
token-based localhost handshake.

Usage: python3 security_checks.py
Exit code 0 when every check passes.
"""
import ctypes
import errno
import hmac
import mmap
import os
import resource
import signal
import socket
import struct
import sys
import threading
import time

TMPFS_MAGIC = 0x01021994
MADV_DONTDUMP = 16
MCL_CURRENT = 1
PAGE = os.sysconf("SC_PAGE_SIZE")


class Statfs(ctypes.Structure):
    _fields_ = [
        ("f_type", ctypes.c_long),
        ("f_bsize", ctypes.c_long),
        ("f_blocks", ctypes.c_ulong),
        ("f_bfree", ctypes.c_ulong),
        ("f_bavail", ctypes.c_ulong),
        ("f_files", ctypes.c_ulong),
        ("f_ffree", ctypes.c_ulong),
        ("f_fsid", ctypes.c_int * 2),
        ("f_namelen", ctypes.c_long),
        ("f_frsize", ctypes.c_long),
        ("f_flags", ctypes.c_long),
        ("f_spare", ctypes.c_long * 4),
    ]


libc = ctypes.CDLL(None, use_errno=True)
RESULTS = []


def check(name, fn):
    try:
        detail = fn()
        RESULTS.append((name, "PASS", detail or ""))
    except Exception as error:  # noqa: BLE001 - a probe reports every failure
        RESULTS.append((name, "FAIL", repr(error)))


def workdir():
    path = "/dev/shm/ukmc-sec-%d" % os.getpid()
    os.makedirs(path, mode=0o700, exist_ok=True)
    os.chmod(path, 0o700)
    return path


def private_permissions():
    path = workdir()
    target = os.path.join(path, "frame.bin")
    fd = os.open(target, os.O_RDWR | os.O_CREAT | os.O_CLOEXEC, 0o600)
    os.close(fd)
    dir_mode = os.stat(path).st_mode & 0o777
    file_mode = os.stat(target).st_mode & 0o777
    assert dir_mode == 0o700, oct(dir_mode)
    assert file_mode == 0o600, oct(file_mode)
    return "dir=0700 file=0600"


def tmpfs_backing():
    path = workdir()
    buf = Statfs()
    if libc.statfs(path.encode(), ctypes.byref(buf)) != 0:
        raise OSError(ctypes.get_errno(), "statfs")
    assert buf.f_type == TMPFS_MAGIC, hex(buf.f_type)
    return "f_type=0x%x tmpfs" % buf.f_type


def symlink_refused():
    path = workdir()
    target = os.path.join(path, "target.bin")
    link = os.path.join(path, "link.bin")
    with open(target, "wb") as handle:
        handle.write(b"x")
    if os.path.lexists(link):
        os.unlink(link)
    os.symlink(target, link)
    try:
        os.open(link, os.O_RDWR | os.O_NOFOLLOW)
    except OSError as error:
        assert error.errno == errno.ELOOP, error
        return "O_NOFOLLOW refused a symlink with ELOOP"
    raise AssertionError("symlink was followed")


def replacement_detected():
    path = workdir()
    target = os.path.join(path, "identity.bin")
    with open(target, "wb") as handle:
        handle.write(b"first")
    first = os.open(target, os.O_RDWR)
    before = os.fstat(first)
    replacement = os.path.join(path, "identity.new")
    with open(replacement, "wb") as handle:
        handle.write(b"second")
    os.rename(replacement, target)
    second = os.open(target, os.O_RDWR)
    after = os.fstat(second)
    os.close(first)
    os.close(second)
    assert (before.st_dev, before.st_ino) != (after.st_dev, after.st_ino)
    return "st_ino %d -> %d, a handshake would reject the swap" % (before.st_ino, after.st_ino)


def smaps_vmflags(address):
    with open("/proc/self/smaps") as handle:
        inside = False
        for line in handle:
            if line[0].isdigit() and "-" in line.split()[0]:
                start, end = (int(part, 16) for part in line.split()[0].split("-"))
                inside = start <= address < end
            elif inside and line.startswith("VmFlags:"):
                return line.split(":", 1)[1].split()
    return []


def mlock_and_dontdump():
    path = workdir()
    target = os.path.join(path, "lock.bin")
    size = 2 * 1024 * 1024
    fd = os.open(target, os.O_RDWR | os.O_CREAT, 0o600)
    os.ftruncate(fd, size)
    mapping = mmap.mmap(fd, size, mmap.MAP_SHARED, mmap.PROT_READ | mmap.PROT_WRITE)
    address = ctypes.addressof(ctypes.c_char.from_buffer(mapping))
    if libc.madvise(ctypes.c_void_p(address), ctypes.c_size_t(size), MADV_DONTDUMP) != 0:
        raise OSError(ctypes.get_errno(), "madvise")
    locked = libc.mlock(ctypes.c_void_p(address), ctypes.c_size_t(size)) == 0
    flags = smaps_vmflags(address)
    soft, hard = resource.getrlimit(resource.RLIMIT_MEMLOCK)
    mapping.close()
    os.close(fd)
    assert "dd" in flags, flags
    if locked:
        assert "lo" in flags, flags
        return "MADV_DONTDUMP=dd, mlock=lo, rlimit=%d" % soft
    return "MADV_DONTDUMP=dd, mlock refused (rlimit=%d), design must warn" % soft


def sigbus_on_truncate():
    path = workdir()
    target = os.path.join(path, "truncate.bin")
    fd = os.open(target, os.O_RDWR | os.O_CREAT, 0o600)
    os.ftruncate(fd, PAGE)
    mapping = mmap.mmap(fd, PAGE, mmap.MAP_SHARED, mmap.PROT_READ | mmap.PROT_WRITE)
    mapping[0:1] = b"a"
    ready_r, ready_w = os.pipe()
    go_r, go_w = os.pipe()
    pid = os.fork()
    if pid == 0:
        os.close(ready_w)
        os.close(go_w)
        os.close(ready_r)
        os.read(go_r, 1)
        try:
            mapping[0:1] = b"b"
            os._exit(0)
        except Exception:  # noqa: BLE001 - a child probe
            os._exit(2)
    os.close(ready_r)
    os.close(go_r)
    os.write(ready_w, b"r")
    os.close(ready_w)
    os.ftruncate(fd, 0)
    os.write(go_w, b"g")
    os.close(go_w)
    _, status = os.waitpid(pid, 0)
    mapping.close()
    os.close(fd)
    if not os.WIFSIGNALED(status):
        raise AssertionError("child exited normally, no SIGBUS")
    assert os.WTERMSIG(status) == signal.SIGBUS, os.WTERMSIG(status)
    return "write past EOF died with SIGBUS"


def header_validation():
    MAX_SIDE = 1024
    MAX_BYTES = 4 << 20

    def parse(blob):
        if len(blob) < 108 + 8 or blob[:8] != b"UKMCFRM1" or blob[-8:] != b"UKMCEND!":
            raise ValueError("magic")
        version, width, height, fmt, order = struct.unpack_from("<IIIII", blob, 8)
        if version != 1 or fmt != 1 or order not in (0, 1):
            raise ValueError("version or format")
        if width == 0 or height == 0 or width > MAX_SIDE or height > MAX_SIDE:
            raise ValueError("size")
        if width * height * 4 > MAX_BYTES:
            raise ValueError("budget")
        if len(blob) != 108 + width * height * 4 + 8:
            raise ValueError("length")
        return width, height

    good = (b"UKMCFRM1" + struct.pack("<IIIIIQQ", 1, 1024, 576, 1, 0, 1, 0)
            + bytes(64) + bytes(1024 * 576 * 4) + b"UKMCEND!")
    assert parse(good) == (1024, 576)
    bad = []
    for label, blob in [
        ("huge width", good[:12] + struct.pack("<I", 0xFFFFFFFF) + good[16:]),
        ("huge height", good[:16] + struct.pack("<I", 0xFFFFFFFF) + good[20:]),
        ("short pixels", good[:-8 - 16] + good[-8:]),
        ("bad footer", good[:-8] + b"BROKEN!!"),
        ("bad version", good[:8] + struct.pack("<I", 2) + good[12:]),
    ]:
        try:
            parse(blob)
        except ValueError:
            bad.append(label)
    assert len(bad) == 5, bad
    return "accepted 1024x576, rejected %s" % ", ".join(bad)


def token_handshake():
    token = os.urandom(16)
    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    listener.bind(("127.0.0.1", 0))
    listener.listen(2)
    host, port = listener.getsockname()
    assert host == "127.0.0.1", host

    def serve():
        for _ in range(2):
            connection, _ = listener.accept()
            with connection:
                received = connection.recv(64).strip()
                expected = token.hex().encode()
                connection.sendall(b"OK" if hmac.compare_digest(received, expected) else b"DENY")

    thread = threading.Thread(target=serve)
    thread.start()

    def ask(candidate):
        with socket.create_connection((host, port), timeout=5) as client:
            client.sendall(candidate)
            return client.recv(16)

    wrong = ask(b"0" * 32)
    right = ask(token.hex().encode())
    thread.join()
    listener.close()
    assert wrong == b"DENY", wrong
    assert right == b"OK", right
    return "bound 127.0.0.1, wrong token DENY, right token OK"


def limits():
    core = open("/proc/sys/kernel/core_pattern").read().strip()
    swap = open("/proc/swaps").read().strip().splitlines()[1:]
    return "core_pattern=%s, swap=%s" % (core, "; ".join(swap) or "none")


def main():
    check("tmpfs backing", tmpfs_backing)
    check("private permissions", private_permissions)
    check("symlink refused", symlink_refused)
    check("path replacement detected", replacement_detected)
    check("mlock and MADV_DONTDUMP", mlock_and_dontdump)
    check("SIGBUS on truncation", sigbus_on_truncate)
    check("strict header validation", header_validation)
    check("token handshake", token_handshake)
    print("local limits: " + limits())
    width = max(len(name) for name, _, _ in RESULTS)
    for name, status, detail in RESULTS:
        print("%-*s  %s  %s" % (width, name, status, detail))
    return 0 if all(status == "PASS" for _, status, _ in RESULTS) else 1


if __name__ == "__main__":
    sys.exit(main())
