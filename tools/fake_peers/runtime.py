# SPDX-License-Identifier: MIT
"""Filesystem, mapping and mailbox helpers for the fake peers.

The fake mod creates the private session directory, the rendezvous file and
the frame file exactly as docs/protocol.md describes, and both peers map the
frame file. Python has no atomic compare-and-swap, so the mailbox word is
updated under an advisory ``flock`` on the frame file. The word layout and the
producer/consumer state transitions are the protocol ones; only the CAS step is
serialized by the lock instead. See tools/fake_peers/README.md.
"""
from __future__ import annotations

import errno
import fcntl
import json
import mmap
import os
import stat
import struct
from typing import Any, Callable

from wire import (
    MAILBOX_OFFSET,
    MAILBOX_RESERVED_END,
    SLOT_COUNT,
    Fields,
    MessageError,
    decode_mailbox,
    encode_json,
    is_hex32,
    mailbox_word,
    parse_json_object,
    validate_segment_header,
)


class PeerError(Exception):
    """A local failure in a fake peer, with a short machine-readable code."""

    def __init__(self, code: str, detail: str) -> None:
        super().__init__(f"{code}: {detail}")
        self.code = code
        self.detail = detail


def log(message: str) -> None:
    import sys

    print(message, file=sys.stderr, flush=True)


def _check_owned_file(st: os.stat_result, what: str, mode: int | None = None) -> None:
    if not stat.S_ISREG(st.st_mode):
        raise PeerError("unsafe", f"{what} is not a regular file")
    if st.st_uid != os.geteuid():
        raise PeerError("unsafe", f"{what} is not owned by the current user")
    if mode is not None and stat.S_IMODE(st.st_mode) != mode:
        raise PeerError("unsafe", f"{what} has mode {stat.S_IMODE(st.st_mode):04o}, expected {mode:04o}")


def prepare_runtime_dir(path: str) -> int:
    """Create and validate the session directory, take its lock and clean it.

    Returns the lock file descriptor, which must stay open for the process
    lifetime.
    """
    os.makedirs(path, mode=0o700, exist_ok=True)
    st = os.lstat(path)
    if stat.S_ISLNK(st.st_mode) or not stat.S_ISDIR(st.st_mode):
        raise PeerError("unsafe", f"runtime dir {path} is not a plain directory")
    if st.st_uid != os.geteuid():
        raise PeerError("unsafe", "runtime dir is not owned by the current user")
    if stat.S_IMODE(st.st_mode) & 0o077 or stat.S_IMODE(st.st_mode) & 0o700 != 0o700:
        raise PeerError("unsafe", f"runtime dir mode {stat.S_IMODE(st.st_mode):04o} is not 0700")

    lock_path = os.path.join(path, "lock")
    fd = os.open(lock_path, os.O_RDWR | os.O_CREAT | os.O_CLOEXEC | os.O_NOFOLLOW, 0o600)
    _check_owned_file(os.fstat(fd), "lock file", 0o600)
    try:
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError as exc:
        os.close(fd)
        if exc.errno in (errno.EAGAIN, errno.EACCES):
            raise PeerError("busy", "another session holds the runtime directory lock") from exc
        raise

    for name in sorted(os.listdir(path)):
        if name in ("rendezvous.json", "rendezvous.json.tmp") or (
            name.startswith("frame-") and name.endswith(".bin")
        ):
            os.unlink(os.path.join(path, name))
    return fd


def write_rendezvous(path: str, data: dict[str, Any]) -> None:
    tmp = path + ".tmp"
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC | os.O_CLOEXEC | os.O_NOFOLLOW, 0o600)
    try:
        _check_owned_file(os.fstat(fd), "rendezvous temp file", 0o600)
        os.write(fd, encode_json(data))
        os.fsync(fd)
    finally:
        os.close(fd)
    os.replace(tmp, path)


def read_rendezvous(path: str, expected_uid: int | None = None) -> dict[str, Any]:
    uid = os.geteuid() if expected_uid is None else expected_uid
    try:
        fd = os.open(path, os.O_RDONLY | os.O_CLOEXEC | os.O_NOFOLLOW)
    except FileNotFoundError:
        raise
    try:
        st = os.fstat(fd)
        if not stat.S_ISREG(st.st_mode) or st.st_uid != uid or stat.S_IMODE(st.st_mode) != 0o600:
            raise PeerError("unsafe", "rendezvous file is not a 0600 regular file owned by the user")
        raw = os.read(fd, 65536)
        if os.read(fd, 1):
            raise PeerError("unsafe", "rendezvous file is larger than expected")
    finally:
        os.close(fd)
    obj = parse_json_object(raw)
    f = Fields(obj, "rendezvous")
    f.exact("magic", "UKMC")
    f.exact("version", 1)
    protocol_min = f.uint("protocol_min", 1, 65535)
    protocol_max = f.uint("protocol_max", protocol_min, 65535)
    session = f.hex32("session")
    port = f.uint("port", 1, 65535)
    token = f.hex32("token")
    pid = f.uint("pid", 1, 4294967295)
    if not is_hex32(session) or not is_hex32(token):
        raise MessageError("bad_message", "rendezvous session or token is not lowercase hex")
    return {
        "protocol_min": protocol_min,
        "protocol_max": protocol_max,
        "session": session,
        "port": port,
        "token": token,
        "pid": pid,
    }


def create_frame_file(path: str, size: int) -> int:
    fd = os.open(
        path, os.O_RDWR | os.O_CREAT | os.O_EXCL | os.O_CLOEXEC | os.O_NOFOLLOW, 0o600
    )
    try:
        os.ftruncate(fd, size)
        st = os.fstat(fd)
        _check_owned_file(st, "frame file", 0o600)
        if st.st_size != size:
            raise PeerError("unsafe", f"frame file is {st.st_size} bytes, expected {size}")
    except BaseException:
        os.close(fd)
        raise
    return fd


def open_frame_file(path: str, expected_size: int) -> int:
    fd = os.open(path, os.O_RDWR | os.O_CLOEXEC | os.O_NOFOLLOW)
    try:
        st = os.fstat(fd)
        _check_owned_file(st, "frame file", 0o600)
        if st.st_size != expected_size:
            raise PeerError("unsafe", f"frame file is {st.st_size} bytes, expected {expected_size}")
    except BaseException:
        os.close(fd)
        raise
    return fd


_MLOCKED: dict[int, tuple[Any, int, int]] = {}


def _try_mlock(mm: mmap.mmap) -> tuple[bool, str]:
    try:
        import ctypes
        import ctypes.util

        libc = ctypes.CDLL(ctypes.util.find_library("c") or "libc.so.6", use_errno=True)
        view = ctypes.c_char.from_buffer(mm)
        address = ctypes.addressof(view)
        del view
        result = libc.mlock(ctypes.c_void_p(address), ctypes.c_size_t(len(mm)))
        if result != 0:
            return False, os.strerror(ctypes.get_errno())
        _MLOCKED[id(mm)] = (libc, address, len(mm))
        return True, ""
    except Exception as exc:  # pragma: no cover - depends on the host limits
        return False, str(exc)


def map_frame(fd: int, size: int) -> mmap.mmap:
    mm = mmap.mmap(fd, size)
    try:
        mm.madvise(mmap.MADV_DONTDUMP)
    except (AttributeError, OSError):
        pass
    locked, reason = _try_mlock(mm)
    if not locked:
        log(f"[fake-peer] mlock not available, continuing unlocked: {reason}")
    return mm


def unmap_frame(mm: mmap.mmap) -> None:
    held = _MLOCKED.pop(id(mm), None)
    if held is not None:
        import ctypes

        libc, address, length = held
        libc.munlock(ctypes.c_void_p(address), ctypes.c_size_t(length))
    mm.close()


class Mailbox:
    """The three-slot mailbox word, serialized with flock instead of a CAS."""

    def __init__(self, mm: mmap.mmap, fd: int) -> None:
        self.mm = mm
        self.fd = fd

    def _locked(self) -> None:
        fcntl.flock(self.fd, fcntl.LOCK_EX)

    def _unlocked(self) -> None:
        fcntl.flock(self.fd, fcntl.LOCK_UN)

    def _load(self) -> tuple[int, int, int]:
        word = struct.unpack_from("<I", self.mm, MAILBOX_OFFSET)[0]
        return decode_mailbox(word)

    def _store(self, front: int, back: int, new: int) -> None:
        struct.pack_into("<I", self.mm, MAILBOX_OFFSET, mailbox_word(front, back, new))

    def initialise(self) -> None:
        self._locked()
        try:
            self._store(0, 0, 0)
        finally:
            self._unlocked()

    def producer_publish(self, write_slot: Callable[[int], None]) -> int:
        """Choose a free slot, write it, then publish back/NEW.

        ``write_slot(slot)`` writes the complete slot image. The choice and the
        publish each read the word under the lock, which is the retry the
        protocol's compare-and-swap loop performs.
        """
        self._locked()
        try:
            front, back, _ = self._load()
            slot = (front + 1) % SLOT_COUNT if front == back else SLOT_COUNT - front - back
        finally:
            self._unlocked()
        write_slot(slot)
        self._locked()
        try:
            front, _, _ = self._load()
            self._store(front, slot, 1)
        finally:
            self._unlocked()
        return slot

    def consumer_take(self) -> int | None:
        self._locked()
        try:
            front, back, new = self._load()
            if not new:
                return None
            self._store(back, back, 0)
            return back
        finally:
            self._unlocked()

    def wait_new_clear(self, timeout: float) -> bool:
        """Harness pacing: wait until the consumer has taken the last frame."""
        import time

        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            self._locked()
            try:
                _, _, new = self._load()
            finally:
                self._unlocked()
            if not new:
                return True
            time.sleep(0.001)
        return False

    def check_reserved(self) -> None:
        for offset in range(MAILBOX_OFFSET + 4, MAILBOX_RESERVED_END):
            if self.mm[offset]:
                raise MessageError("frame_invalid", "segment reserved bytes 68..127 are not zero")


def write_segment_prefix(mm: mmap.mmap, session: str, slot_stride: int) -> None:
    from wire import build_segment_header

    mm[0:64] = build_segment_header(session, slot_stride)
    mm[64:128] = b"\x00" * 64


def check_segment_prefix(mm: mmap.mmap, session: str, slot_stride: int) -> None:
    validate_segment_header(mm[:128], session, slot_stride)


def dump_summary(summary: dict[str, Any]) -> None:
    import sys

    print(json.dumps(summary, sort_keys=True), flush=True)
    sys.stdout.flush()
