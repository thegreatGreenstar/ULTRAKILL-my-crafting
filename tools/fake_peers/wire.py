# SPDX-License-Identifier: MIT
"""Wire helpers for the fake Horizon and fake ULTRAKILL peers.

This is an independent test implementation of the version 1 contract in
docs/protocol.md, not production code. It covers TCP record framing, strict
JSON parsing, the handshake messages, the segment and frame headers and the
mailbox word. The Rust and C# libraries under protocol/ stay the shipped
implementations; sharing no code with them keeps this harness an independent
check, as the fixture generator already is.

The peers are POSIX-only: the shared mapping uses mmap and the mailbox
stand-in uses an advisory file lock, see tools/fake_peers/README.md.
"""
from __future__ import annotations

import hmac
import json
import math
import socket
import struct
from typing import Any, NoReturn

PROTOCOL_VERSION = 1

RECORD_MAGIC = b"UKMC"
RECORD_HEADER_SIZE = 12
KIND_JSON = 1
KIND_SECTION = 2
KIND_FRAME = 3
MAX_JSON_PAYLOAD = 16384
MIN_JSON_PAYLOAD = 2
MAX_SECTION_PAYLOAD = 9240
MIN_SECTION_PAYLOAD = 20

SEGMENT_MAGIC = b"UKMCSEG1"
SEGMENT_VERSION = 1
SEGMENT_HEADER_SIZE = 64
ENDIAN_MARKER = 0x01020304
LAYOUT_VERSION = 1
SLOT_COUNT = 3
SLOT_HEADER_SIZE = 128
SLOT0_OFFSET = 128
MAILBOX_OFFSET = 64
MAILBOX_RESERVED_END = 128

FRAME_MAGIC = b"UKMCFR01"
FRAME_VERSION = 1
FRAME_HEADER_SIZE = 128
MAX_PLANE_BYTES = 4194304
MAX_SLOT_STRIDE = 4194432
MAX_PLANE_DIMENSION = 1024
MAX_PLANE_COUNT = 3
MIN_SLOT_STRIDE = 192

FORMAT_RGBA8 = 1
FORMAT_R8 = 2
ORIGIN_TOP_LEFT = 0
ORIGIN_BOTTOM_LEFT = 1
COLOR_SPACE_SRGB = 0
PURPOSE_COLOR = 1
PURPOSE_STAIN = 2
PURPOSE_OIL = 3

ERROR_CODES = frozenset(
    (
        "auth_failed",
        "unsupported_version",
        "transport_unavailable",
        "mapping_mismatch",
        "handshake_failed",
        "busy",
        "unknown_message",
        "bad_message",
        "message_too_large",
        "bad_record",
        "frame_invalid",
        "display_failed",
        "timeout",
        "protocol_error",
        "internal_error",
        "shutting_down",
    )
)

KNOWN_TYPES = frozenset(
    (
        "hello",
        "welcome",
        "ready",
        "ready_ack",
        "ping",
        "pong",
        "error",
        "bye",
        "input",
        "input_reset",
        "pointer",
        "focus",
        "state",
        "hud",
        "world",
        "world_close",
        "player",
        "section_unload",
        "block_def",
        "switch",
        "switch_ack",
    )
)


class MessageError(Exception):
    """A protocol violation with the error code a peer would report."""

    def __init__(self, code: str, detail: str) -> None:
        if code not in ERROR_CODES:
            raise ValueError(f"unknown protocol error code {code!r}")
        super().__init__(f"{code}: {detail}")
        self.code = code
        self.detail = detail


def bad(detail: str) -> "MessageError":
    return MessageError("bad_message", detail)


def align4(value: int) -> int:
    return (value + 3) & ~3


def align_up(value: int, multiple: int) -> int:
    return ((value + multiple - 1) // multiple) * multiple


def is_hex32(value: object) -> bool:
    return (
        isinstance(value, str)
        and len(value) == 32
        and all(c in "0123456789abcdef" for c in value)
    )


# ---------------------------------------------------------------------------
# Records


class Record:
    __slots__ = ("kind", "payload")

    def __init__(self, kind: int, payload: bytes) -> None:
        self.kind = kind
        self.payload = payload

    def __repr__(self) -> str:  # pragma: no cover - debugging aid
        return f"Record(kind={self.kind}, length={len(self.payload)})"


def encode_record(kind: int, payload: bytes) -> bytes:
    return struct.pack("<4sBBHI", RECORD_MAGIC, kind, 0, 0, len(payload)) + payload


def _length_bounds(kind: int, slot_stride: int | None, allow_frame: bool) -> tuple[int, int]:
    if kind == KIND_JSON:
        return MIN_JSON_PAYLOAD, MAX_JSON_PAYLOAD
    if kind == KIND_SECTION:
        return MIN_SECTION_PAYLOAD, MAX_SECTION_PAYLOAD
    if kind == KIND_FRAME:
        if not allow_frame:
            raise MessageError("bad_record", "frame record on a non-frame context")
        if slot_stride is None:
            raise MessageError("bad_record", "frame record without a negotiated slot_stride")
        return slot_stride, slot_stride
    raise MessageError("bad_record", f"unknown record kind {kind}")


def decode_record_header(
    header: bytes, slot_stride: int | None = None, allow_frame: bool = False
) -> tuple[int, int]:
    if len(header) != RECORD_HEADER_SIZE:
        raise MessageError("bad_record", "short record header")
    magic, kind, flags, reserved, length = struct.unpack("<4sBBHI", header)
    if magic != RECORD_MAGIC:
        raise MessageError("bad_record", f"record magic {magic!r} is not UKMC")
    if flags != 0:
        raise MessageError("bad_record", f"record flags {flags} are not zero")
    if reserved != 0:
        raise MessageError("bad_record", f"record reserved field {reserved} is not zero")
    low, high = _length_bounds(kind, slot_stride, allow_frame)
    if length < low:
        raise MessageError("bad_record", f"record length {length} is below the {kind} minimum {low}")
    if length > high:
        raise MessageError(
            "message_too_large", f"record length {length} is above the {kind} maximum {high}"
        )
    return kind, length


class RecordStream:
    """Buffered TCP record reader that survives short reads and timeouts."""

    def __init__(
        self, sock: socket.socket, slot_stride: int | None = None, allow_frame: bool = False
    ) -> None:
        self.sock = sock
        self.slot_stride = slot_stride
        self.allow_frame = allow_frame
        self.buffer = b""
        self.header: tuple[int, int] | None = None

    def reset_context(self, slot_stride: int | None = None, allow_frame: bool | None = None) -> None:
        if slot_stride is not None:
            self.slot_stride = slot_stride
        if allow_frame is not None:
            self.allow_frame = allow_frame

    def read(self, timeout: float | None = None) -> Record | None:
        """Read one record, or return None when the timeout expires."""
        self.sock.settimeout(timeout)
        while True:
            if self.header is None and len(self.buffer) >= RECORD_HEADER_SIZE:
                self.header = decode_record_header(
                    self.buffer[:RECORD_HEADER_SIZE], self.slot_stride, self.allow_frame
                )
            if self.header is not None:
                kind, length = self.header
                total = RECORD_HEADER_SIZE + length
                if len(self.buffer) >= total:
                    payload = self.buffer[RECORD_HEADER_SIZE:total]
                    self.buffer = self.buffer[total:]
                    self.header = None
                    return Record(kind, payload)
            try:
                chunk = self.sock.recv(65536)
            except TimeoutError:
                return None
            except OSError as exc:
                raise MessageError("protocol_error", f"control socket read failed: {exc}") from exc
            if not chunk:
                if self.buffer:
                    raise MessageError("bad_record", "control connection ended inside a record")
                return None
            self.buffer += chunk


def send_record(sock: socket.socket, kind: int, payload: bytes) -> None:
    sock.sendall(encode_record(kind, payload))


# ---------------------------------------------------------------------------
# JSON


def _check_json_value(value: object, depth: int) -> None:
    if depth > 4:
        raise bad("JSON nesting is deeper than four levels")
    if isinstance(value, dict):
        for key, item in value.items():
            if not isinstance(key, str):
                raise bad("JSON object key is not a string")
            _check_json_value(item, depth + 1)
    elif isinstance(value, list):
        for item in value:
            _check_json_value(item, depth + 1)
    elif isinstance(value, float):
        if not math.isfinite(value):
            raise bad("JSON number is not finite")


def parse_json_object(payload: bytes) -> dict[str, Any]:
    try:
        text = payload.decode("utf-8")
    except UnicodeDecodeError as exc:
        raise bad(f"JSON payload is not UTF-8: {exc}") from exc
    if text.startswith("\ufeff"):
        raise bad("JSON payload starts with a BOM")

    def reject_constant(token: str) -> NoReturn:
        raise bad(f"JSON constant {token} is not allowed")

    def unique_pairs(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
        result = {}
        for key, value in pairs:
            if key in result:
                raise bad(f"duplicate JSON key {key!r}")
            result[key] = value
        return result

    try:
        value = json.loads(
            text, parse_constant=reject_constant, object_pairs_hook=unique_pairs
        )
    except MessageError:
        raise
    except json.JSONDecodeError as exc:
        raise bad(f"JSON payload is not one complete object: {exc}") from exc
    if not isinstance(value, dict):
        raise bad("JSON payload is not an object")
    _check_json_value(value, 1)
    return value


def encode_json(obj: dict[str, Any]) -> bytes:
    return json.dumps(obj, separators=(",", ":"), ensure_ascii=False, allow_nan=False).encode(
        "utf-8"
    )


# ---------------------------------------------------------------------------
# Field checks used by the message validators


class Fields:
    def __init__(self, obj: object, where: str) -> None:
        if not isinstance(obj, dict):
            raise bad(f"{where} is not a JSON object")
        self.obj: dict[str, Any] = obj
        self.where = where

    def _get(self, name: str) -> Any:
        if name in self.obj:
            return self.obj[name]
        raise bad(f"{self.where}.{name} is missing")

    def exact(self, name: str, expected: Any) -> Any:
        value = self._get(name)
        if value != expected or type(value) is not type(expected):
            raise bad(f"{self.where}.{name} is {value!r}, expected {expected!r}")
        return value

    def choice(self, name: str, choices: tuple[str, ...] | frozenset[str]) -> str:
        value = self._get(name)
        if not isinstance(value, str) or value not in choices:
            raise bad(f"{self.where}.{name} is {value!r}, expected one of {sorted(choices)}")
        return value

    def string(
        self,
        name: str,
        min_len: int = 0,
        max_len: int | None = None,
        exact_len: int | None = None,
    ) -> str:
        value = self._get(name)
        if not isinstance(value, str):
            raise bad(f"{self.where}.{name} is not a string")
        length = len(value.encode("utf-8"))
        if exact_len is not None and length != exact_len:
            raise bad(f"{self.where}.{name} has {length} bytes, expected {exact_len}")
        if length < min_len:
            raise bad(f"{self.where}.{name} is shorter than {min_len} bytes")
        if max_len is not None and length > max_len:
            raise MessageError(
                "message_too_large", f"{self.where}.{name} is longer than {max_len} bytes"
            )
        return value

    def hex32(self, name: str) -> str:
        value = self.string(name, exact_len=32)
        if not is_hex32(value):
            raise bad(f"{self.where}.{name} is not 32 lowercase hex characters")
        return value

    def uint(self, name: str, low: int, high: int) -> int:
        value = self._get(name)
        if isinstance(value, bool) or not isinstance(value, int):
            raise bad(f"{self.where}.{name} is not an integer")
        if value < low or value > high:
            raise bad(f"{self.where}.{name} is {value}, outside {low}..{high}")
        return value

    def number(self, name: str, low: float, high: float) -> float:
        value = self._get(name)
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            raise bad(f"{self.where}.{name} is not a number")
        number = float(value)
        if not math.isfinite(number):
            raise bad(f"{self.where}.{name} is not finite")
        if number < low or number > high:
            raise bad(f"{self.where}.{name} is {number}, outside {low}..{high}")
        return number

    def boolean(self, name: str) -> bool:
        value = self._get(name)
        if not isinstance(value, bool):
            raise bad(f"{self.where}.{name} is not a boolean")
        return value

    def array(
        self,
        name: str,
        length: int | None = None,
        min_len: int = 0,
        max_len: int | None = None,
    ) -> list[Any]:
        value = self._get(name)
        if not isinstance(value, list):
            raise bad(f"{self.where}.{name} is not an array")
        if length is not None and len(value) != length:
            raise bad(f"{self.where}.{name} has {len(value)} entries, expected {length}")
        if len(value) < min_len:
            raise bad(f"{self.where}.{name} has fewer than {min_len} entries")
        if max_len is not None and len(value) > max_len:
            raise MessageError(
                "message_too_large", f"{self.where}.{name} has more than {max_len} entries"
            )
        return value

    def object(self, name: str) -> dict[str, Any]:
        value = self._get(name)
        if not isinstance(value, dict):
            raise bad(f"{self.where}.{name} is not an object")
        return value


# ---------------------------------------------------------------------------
# Messages


def type_of(obj: dict[str, Any]) -> str:
    value = obj.get("t")
    if not isinstance(value, str):
        raise bad("message has no string t field")
    if value not in KNOWN_TYPES:
        raise MessageError("unknown_message", f"unknown message type {value!r}")
    return value


def hello_message(
    token: str,
    transport: str,
    pid: int,
    protocol_min: int = PROTOCOL_VERSION,
    protocol_max: int = PROTOCOL_VERSION,
    plugin: str = "fake-ultrakill 1",
    game: str = "ULTRAKILL fake",
) -> dict[str, Any]:
    return {
        "t": "hello",
        "token": token,
        "side": "ultrakill",
        "protocol_min": protocol_min,
        "protocol_max": protocol_max,
        "transport": transport,
        "plugin": plugin,
        "game": game,
        "pid": pid,
    }


def validate_hello(obj: dict[str, Any], expected_token: str) -> dict[str, Any]:
    f = Fields(obj, "hello")
    f.exact("t", "hello")
    token = f.string("token", exact_len=32)
    if not is_hex32(token):
        raise MessageError("auth_failed", "hello token is not 32 lowercase hex characters")
    if not hmac.compare_digest(token, expected_token):
        raise MessageError("auth_failed", "hello token does not match the session token")
    f.exact("side", "ultrakill")
    protocol_min = f.uint("protocol_min", 1, 65535)
    protocol_max = f.uint("protocol_max", protocol_min, 65535)
    transport = f.choice("transport", ("shm", "tcp"))
    f.string("plugin", min_len=1, max_len=64)
    f.string("game", min_len=1, max_len=64)
    pid = f.uint("pid", 1, 4294967295)
    return {
        "protocol_min": protocol_min,
        "protocol_max": protocol_max,
        "transport": transport,
        "pid": pid,
    }


def welcome_message(
    session: str,
    transport: str,
    slot_stride: int,
    width: int,
    height: int,
    max_planes: int,
    heartbeat_ms: int,
    timeout_ms: int,
    mod: str = "fake-horizon 1",
    file_name: str | None = None,
    segment_size: int | None = None,
    dev: int | None = None,
    ino: int | None = None,
    protocol: int = PROTOCOL_VERSION,
) -> dict[str, Any]:
    frame = {
        "slot_count": SLOT_COUNT,
        "slot_header_size": SLOT_HEADER_SIZE,
        "slot_stride": slot_stride,
        "width_max": width,
        "height_max": height,
        "max_planes": max_planes,
    }
    if transport == "shm":
        frame.update(
            {
                "file": file_name or f"frame-{session}.bin",
                "size": segment_size,
                "dev": str(dev),
                "ino": str(ino),
            }
        )
    return {
        "t": "welcome",
        "side": "horizon",
        "protocol": protocol,
        "session": session,
        "transport": transport,
        "frame": frame,
        "heartbeat_ms": heartbeat_ms,
        "timeout_ms": timeout_ms,
        "mod": mod,
    }


def validate_welcome(
    obj: dict[str, Any],
    session: str,
    requested_transport: str,
    protocol_min: int,
    protocol_max: int,
) -> dict[str, Any]:
    f = Fields(obj, "welcome")
    f.exact("t", "welcome")
    f.exact("side", "horizon")
    protocol = f.uint("protocol", 1, 65535)
    if protocol < protocol_min or protocol > protocol_max:
        raise MessageError("unsupported_version", f"welcome protocol {protocol} is outside the plugin range")
    got_session = f.hex32("session")
    if got_session != session:
        raise MessageError("handshake_failed", "welcome session does not match the rendezvous file")
    transport = f.choice("transport", ("shm", "tcp"))
    if transport != requested_transport:
        raise MessageError("handshake_failed", "welcome transport does not match the request")
    frame = Fields(f.object("frame"), "welcome.frame")
    frame.exact("slot_count", SLOT_COUNT)
    frame.exact("slot_header_size", SLOT_HEADER_SIZE)
    stride = frame.uint("slot_stride", MIN_SLOT_STRIDE, MAX_SLOT_STRIDE)
    if stride % 64:
        raise bad("welcome.frame.slot_stride is not a multiple of 64")
    width = frame.uint("width_max", 1, MAX_PLANE_DIMENSION)
    height = frame.uint("height_max", 1, MAX_PLANE_DIMENSION)
    max_planes = frame.uint("max_planes", 1, MAX_PLANE_COUNT)
    expected_stride = expected_slot_stride(width, height, max_planes)
    if stride != expected_stride:
        raise bad(
            f"welcome.frame.slot_stride is {stride}, expected {expected_stride} from the plane sizes"
        )
    result = {
        "protocol": protocol,
        "transport": transport,
        "slot_stride": stride,
        "width": width,
        "height": height,
        "max_planes": max_planes,
    }
    if transport == "shm":
        file_name = frame.string("file", min_len=1, max_len=64)
        if file_name != f"frame-{session}.bin":
            raise bad("welcome.frame.file is not frame-<session>.bin")
        size = frame.uint("size", 0, 2**64 - 1)
        if size != SLOT0_OFFSET + SLOT_COUNT * stride:
            raise bad("welcome.frame.size does not match 128 + 3 * slot_stride")
        dev = frame.string("dev", min_len=1, max_len=20)
        ino = frame.string("ino", min_len=1, max_len=20)
        for name, value in (("dev", dev), ("ino", ino)):
            if not value.isdigit():
                raise bad(f"welcome.frame.{name} is not a decimal uint64")
        result.update({"size": size, "dev": dev, "ino": ino, "file": file_name})
    else:
        for name in ("file", "size", "dev", "ino"):
            if name in obj["frame"]:
                raise bad(f"welcome.frame.{name} is present for a tcp transport")
    heartbeat = f.uint("heartbeat_ms", 100, 5000)
    timeout = f.uint("timeout_ms", 2 * heartbeat, 30000)
    f.string("mod", min_len=1, max_len=64)
    result.update({"heartbeat_ms": heartbeat, "timeout_ms": timeout})
    return result


def ready_message(
    session: str, transport: str, mapping: dict[str, Any] | None = None
) -> dict[str, Any]:
    obj = {"t": "ready", "session": session, "transport": transport}
    if mapping is not None:
        obj["mapping"] = mapping
    return obj


def validate_ready(obj: dict[str, Any], session: str, transport: str) -> dict[str, Any]:
    f = Fields(obj, "ready")
    f.exact("t", "ready")
    got_session = f.hex32("session")
    if got_session != session:
        raise MessageError("handshake_failed", "ready session does not match the welcome session")
    got_transport = f.choice("transport", ("shm", "tcp"))
    if got_transport != transport:
        raise MessageError("handshake_failed", "ready transport does not match the welcome transport")
    result = {}
    if transport == "shm":
        mapping = Fields(f.object("mapping"), "ready.mapping")
        result["dev"] = mapping.string("dev", min_len=1, max_len=20)
        result["ino"] = mapping.string("ino", min_len=1, max_len=20)
        result["size"] = mapping.uint("size", 0, 2**64 - 1)
        for name in ("dev", "ino"):
            if not result[name].isdigit():
                raise bad(f"ready.mapping.{name} is not a decimal uint64")
    elif "mapping" in obj:
        raise bad("ready.mapping is present for a tcp transport")
    return result


def ready_ack_message(session: str) -> dict[str, Any]:
    return {"t": "ready_ack", "session": session}


def validate_ready_ack(obj: dict[str, Any], session: str) -> None:
    f = Fields(obj, "ready_ack")
    f.exact("t", "ready_ack")
    got_session = f.hex32("session")
    if got_session != session:
        raise MessageError("handshake_failed", "ready_ack session does not match")


def error_message(
    code: str, message: str = "", low: int | None = None, high: int | None = None
) -> dict[str, Any]:
    obj = {"t": "error", "code": code, "message": message}
    if code == "unsupported_version":
        obj["min"] = low
        obj["max"] = high
    return obj


def validate_error(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "error")
    f.exact("t", "error")
    code = f.choice("code", ERROR_CODES)
    f.string("message", max_len=256)
    result = {"code": code}
    if code == "unsupported_version":
        low = f.uint("min", 1, 65535)
        high = f.uint("max", low, 65535)
        result.update({"min": low, "max": high})
    else:
        for name in ("min", "max"):
            if name in obj:
                raise bad(f"error.{name} is present for code {code}")
    return result


def bye_message(reason: str = "link test complete") -> dict[str, Any]:
    return {"t": "bye", "reason": reason}


def validate_bye(obj: dict[str, Any]) -> None:
    f = Fields(obj, "bye")
    f.exact("t", "bye")
    f.string("reason", max_len=64)


def ping_message(ident: int, ts: int) -> dict[str, Any]:
    return {"t": "ping", "id": ident, "ts": ts}


def pong_message(ident: int, ts: int) -> dict[str, Any]:
    return {"t": "pong", "id": ident, "ts": ts}


def validate_ping(obj: dict[str, Any]) -> tuple[int, int]:
    f = Fields(obj, "ping")
    f.exact("t", "ping")
    return f.uint("id", 0, 4294967295), f.uint("ts", 0, 9007199254740991)


def validate_pong(obj: dict[str, Any]) -> tuple[int, int]:
    f = Fields(obj, "pong")
    f.exact("t", "pong")
    return f.uint("id", 0, 4294967295), f.uint("ts", 0, 9007199254740991)


def validate_error_or_bye(obj: dict[str, Any]) -> str:
    kind = type_of(obj)
    if kind == "error":
        validate_error(obj)
        return "error"
    validate_bye(obj)
    return "bye"


def focus_message(focused: bool, playing: bool) -> dict[str, Any]:
    return {"t": "focus", "focused": focused, "playing": playing}


def validate_focus(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "focus")
    f.exact("t", "focus")
    return {"focused": f.boolean("focused"), "playing": f.boolean("playing")}


def world_message(
    world_id: int, dimension: str, min_y: int, max_y: int, at: list[float]
) -> dict[str, Any]:
    return {
        "t": "world",
        "id": world_id,
        "dimension": dimension,
        "min_y": min_y,
        "max_y": max_y,
        "at": at,
    }


def validate_world(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "world")
    f.exact("t", "world")
    world_id = f.uint("id", 1, 4294967295)
    f.string("dimension", min_len=1, max_len=64)
    min_y = f.uint("min_y", -4096, 4096)
    max_y = f.uint("max_y", min_y, 4096)
    at = f.array("at", length=3)
    for value in at:
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            raise bad("world.at entry is not a number")
        if not math.isfinite(float(value)) or abs(float(value)) > 30000000:
            raise bad("world.at entry is outside the position range")
    return {"id": world_id, "min_y": min_y, "max_y": max_y}


def switch_message(seq: int, v1: bool, reason: str) -> dict[str, Any]:
    return {"t": "switch", "seq": seq, "v1": v1, "reason": reason}


def validate_switch(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "switch")
    f.exact("t", "switch")
    seq = f.uint("seq", 1, 9007199254740991)
    v1 = f.boolean("v1")
    f.choice("reason", ("link_ready", "toggle", "fallback"))
    return {"seq": seq, "v1": v1}


def switch_ack_message(
    seq: int, v1: bool, ok: bool = True, error: str | None = None
) -> dict[str, Any]:
    obj = {"t": "switch_ack", "seq": seq, "v1": v1, "ok": ok}
    if error is not None:
        obj["error"] = error
    return obj


def validate_switch_ack(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "switch_ack")
    f.exact("t", "switch_ack")
    seq = f.uint("seq", 1, 9007199254740991)
    v1 = f.boolean("v1")
    ok = f.boolean("ok")
    if ok:
        if "error" in obj:
            raise bad("switch_ack.error is present when ok is true")
    else:
        f.string("error", min_len=1, max_len=128)
        if v1:
            raise bad("switch_ack reports v1 mode on failure")
    return {"seq": seq, "v1": v1, "ok": ok}


def input_message(
    seq: int, move: list[float], look: list[float], wheel: int, actions: list[str]
) -> dict[str, Any]:
    return {
        "t": "input",
        "seq": seq,
        "move": move,
        "look": look,
        "wheel": wheel,
        "actions": actions,
    }


def validate_input(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "input")
    f.exact("t", "input")
    seq = f.uint("seq", 1, 9007199254740991)
    move = f.array("move", length=2)
    look = f.array("look", length=2)
    for name, values, bound in (("move", move, 1), ("look", look, 3600)):
        for value in values:
            if isinstance(value, bool) or not isinstance(value, (int, float)):
                raise bad(f"input.{name} entry is not a number")
            if not math.isfinite(float(value)) or abs(float(value)) > bound:
                raise bad(f"input.{name} entry is outside the range")
    f.uint("wheel", -2147483648, 2147483647)
    actions = f.array("actions", max_len=32)
    if len(set(actions)) != len(actions):
        raise bad("input.actions has duplicate entries")
    for action in actions:
        if not isinstance(action, str):
            raise bad("input.actions entry is not a string")
    return {"seq": seq}


def input_reset_message(seq: int, reason: str) -> dict[str, Any]:
    return {"t": "input_reset", "seq": seq, "reason": reason}


def validate_input_reset(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "input_reset")
    f.exact("t", "input_reset")
    seq = f.uint("seq", 1, 9007199254740991)
    f.choice(
        "reason",
        ("focus_lost", "screen_open", "switch_to_steve", "world_unload", "link_ready", "shutdown"),
    )
    return {"seq": seq}


def state_message(seq: int, world_id: int, mode: str) -> dict[str, Any]:
    return {
        "t": "state",
        "seq": seq,
        "world_id": world_id,
        "mode": mode,
        "pos": [1.5, 64.0, -2.25],
        "rot": [12.5, -3.0, 0.0],
        "fov": 70.0,
        "feet": [1.5, 63.0, -2.25],
        "velocity": [0.0, -1.5, 2.0],
        "on_ground": False,
    }


def validate_state(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "state")
    f.exact("t", "state")
    seq = f.uint("seq", 1, 9007199254740991)
    world_id = f.uint("world_id", 1, 4294967295)
    mode = f.choice("mode", ("v1", "steve"))
    for name in ("pos", "feet", "velocity"):
        values = f.array(name, length=3)
        for value in values:
            if isinstance(value, bool) or not isinstance(value, (int, float)):
                raise bad(f"state.{name} entry is not a number")
            if not math.isfinite(float(value)):
                raise bad(f"state.{name} entry is not finite")
    rot = f.array("rot", length=3)
    for value in rot:
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            raise bad("state.rot entry is not a number")
        if not math.isfinite(float(value)):
            raise bad("state.rot entry is not finite")
    f.number("fov", 1, 179)
    f.boolean("on_ground")
    return {"seq": seq, "world_id": world_id, "mode": mode}


def hud_message(seq: int, visible: bool) -> dict[str, Any]:
    return {
        "t": "hud",
        "seq": seq,
        "visible": visible,
        "health": 100.0,
        "max_health": 100.0,
        "style": {"rank": "D", "meter": 0.5, "score": 42},
        "weapon": {
            "slot": 1,
            "name": "Revolver",
            "variation": 0,
            "alt": False,
            "ammo": 6,
            "max_ammo": 6,
        },
        "arm": "Feedbacker",
        "parry": {"warning": False, "window_ms": 0},
        "notice": {"text": "fake peer", "ttl_ms": 1000},
    }


def validate_hud(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "hud")
    f.exact("t", "hud")
    seq = f.uint("seq", 1, 9007199254740991)
    visible = f.boolean("visible")
    f.number("health", 0, 1000000)
    f.number("max_health", 0.001, 1000000)
    style = Fields(f.object("style"), "hud.style")
    style.string("rank", max_len=4)
    style.number("meter", 0, 1)
    style.uint("score", 0, 4294967295)
    weapon = Fields(f.object("weapon"), "hud.weapon")
    weapon.uint("slot", 1, 5)
    weapon.string("name", max_len=32)
    weapon.uint("variation", 0, 255)
    weapon.boolean("alt")
    weapon.uint("ammo", -1, 2147483647)
    weapon.uint("max_ammo", -1, 2147483647)
    f.string("arm", max_len=16)
    parry = Fields(f.object("parry"), "hud.parry")
    parry.boolean("warning")
    parry.uint("window_ms", 0, 4294967295)
    notice = Fields(f.object("notice"), "hud.notice")
    notice.string("text", max_len=128)
    notice.uint("ttl_ms", 0, 4294967295)
    return {"seq": seq, "visible": visible}


# ---------------------------------------------------------------------------
# Frame geometry


def plane_payload_size(width: int, height: int, max_planes: int) -> int:
    rgba = width * height * 4
    r8 = align4(width) * height
    total = rgba
    if max_planes >= 2:
        total += r8
    if max_planes >= 3:
        total += rgba
    return total


def expected_slot_stride(width: int, height: int, max_planes: int) -> int:
    return align_up(SLOT_HEADER_SIZE + plane_payload_size(width, height, max_planes), 64)


def segment_size(slot_stride: int) -> int:
    return SLOT0_OFFSET + SLOT_COUNT * slot_stride


def slot_offset(slot: int, slot_stride: int) -> int:
    if slot < 0 or slot >= SLOT_COUNT:
        raise MessageError("frame_invalid", f"slot {slot} is outside 0..2")
    return SLOT0_OFFSET + slot * slot_stride


# ---------------------------------------------------------------------------
# Segment header and mailbox


def build_segment_header(session: str, slot_stride: int) -> bytes:
    size = segment_size(slot_stride)
    header = struct.pack(
        "<8sHHIIIIIQ16sQ",
        SEGMENT_MAGIC,
        SEGMENT_VERSION,
        SEGMENT_HEADER_SIZE,
        ENDIAN_MARKER,
        LAYOUT_VERSION,
        SLOT_COUNT,
        SLOT_HEADER_SIZE,
        slot_stride,
        size,
        bytes.fromhex(session),
        0,
    )
    if len(header) != SEGMENT_HEADER_SIZE:  # pragma: no cover - constant check
        raise AssertionError("segment header size drifted")
    return header


def validate_segment_header(
    data: bytes | memoryview, session: str, slot_stride: int
) -> dict[str, Any]:
    if len(data) < SEGMENT_HEADER_SIZE:
        raise MessageError("frame_invalid", "segment is shorter than its header")
    (
        magic,
        version,
        header_size,
        endian_marker,
        layout_version,
        slot_count,
        slot_header_size,
        stride,
        size,
        session_id,
        reserved,
    ) = struct.unpack_from("<8sHHIIIIIQ16sQ", data, 0)
    expected_size = segment_size(slot_stride)
    checks = [
        (magic == SEGMENT_MAGIC, f"segment magic {magic!r}"),
        (version == SEGMENT_VERSION, f"segment version {version}"),
        (header_size == SEGMENT_HEADER_SIZE, f"segment header size {header_size}"),
        (endian_marker == ENDIAN_MARKER, f"endian marker {endian_marker:#x}"),
        (layout_version == LAYOUT_VERSION, f"layout version {layout_version}"),
        (slot_count == SLOT_COUNT, f"slot count {slot_count}"),
        (slot_header_size == SLOT_HEADER_SIZE, f"slot header size {slot_header_size}"),
        (stride == slot_stride, f"slot stride {stride}"),
        (size == expected_size, f"segment size {size}"),
        (session_id == bytes.fromhex(session), "segment session id"),
        (reserved == 0, f"segment reserved {reserved}"),
    ]
    for ok, what in checks:
        if not ok:
            raise MessageError("frame_invalid", f"bad {what}")
    if any(data[68:MAILBOX_RESERVED_END]):
        raise MessageError("frame_invalid", "segment reserved bytes 68..127 are not zero")
    return {"size": size, "slot_stride": stride}


def mailbox_word(front: int, back: int, new: int) -> int:
    if not 0 <= front <= 2 or not 0 <= back <= 2:
        raise MessageError("frame_invalid", f"mailbox slot out of range front={front} back={back}")
    if new not in (0, 1):
        raise MessageError("frame_invalid", f"mailbox NEW flag {new}")
    return front | (back << 2) | (new << 4)


def decode_mailbox(word: int) -> tuple[int, int, int]:
    if word >> 5:
        raise MessageError("frame_invalid", f"mailbox reserved bits are set: {word:#010x}")
    front = word & 0b11
    back = (word >> 2) & 0b11
    new = (word >> 4) & 1
    if front == 3 or back == 3:
        raise MessageError("frame_invalid", f"mailbox slot 3 is invalid: front={front} back={back}")
    return front, back, new


# ---------------------------------------------------------------------------
# Frame slot


def frame_pattern(width: int, height: int, frame_id: int) -> bytes:
    """Deterministic RGBA8 scene plane so both peers can verify the pixels."""
    out = bytearray(width * height * 4)
    index = 0
    for y in range(height):
        for x in range(width):
            out[index] = (x * 7 + frame_id * 13) & 0xFF
            out[index + 1] = (y * 11 + frame_id * 3) & 0xFF
            out[index + 2] = ((x + y) * 5 + frame_id) & 0xFF
            out[index + 3] = 255
            index += 4
    return bytes(out)


def build_color_slot(frame_id: int, width: int, height: int, slot_stride: int) -> bytes:
    stride = align4(width * 4)
    length = stride * height
    if FRAME_HEADER_SIZE + length > slot_stride:
        raise MessageError("frame_invalid", "color plane does not fit the slot stride")
    header = struct.pack(
        "<8sHHBBHQQ", FRAME_MAGIC, FRAME_VERSION, FRAME_HEADER_SIZE, 1, 0, 0, frame_id, 0
    )
    plane = struct.pack(
        "<IIIIIBBBBII",
        FRAME_HEADER_SIZE,
        length,
        width,
        height,
        stride,
        FORMAT_RGBA8,
        ORIGIN_TOP_LEFT,
        COLOR_SPACE_SRGB,
        PURPOSE_COLOR,
        0,
        0,
    )
    header += plane + b"\x00" * 64
    if len(header) != FRAME_HEADER_SIZE:  # pragma: no cover - constant check
        raise AssertionError("frame header size drifted")
    payload = header + frame_pattern(width, height, frame_id)
    return payload + b"\x00" * (slot_stride - len(payload))


class FrameInfo:
    __slots__ = ("frame_id", "plane_count", "color_offset", "color_length", "width", "height")

    def __init__(
        self,
        frame_id: int,
        plane_count: int,
        color_offset: int,
        color_length: int,
        width: int,
        height: int,
    ) -> None:
        self.frame_id = frame_id
        self.plane_count = plane_count
        self.color_offset = color_offset
        self.color_length = color_length
        self.width = width
        self.height = height


def validate_slot(
    data: bytes | memoryview, width: int, height: int, max_planes: int, slot_stride: int
) -> FrameInfo:
    if len(data) < slot_stride:
        raise MessageError("frame_invalid", "slot is shorter than slot_stride")
    (
        magic,
        version,
        header_size,
        plane_count,
        flags,
        reserved,
        frame_id,
        reserved2,
    ) = struct.unpack_from("<8sHHBBHQQ", data, 0)
    if magic != FRAME_MAGIC:
        raise MessageError("frame_invalid", f"frame magic {magic!r}")
    if version != FRAME_VERSION:
        raise MessageError("frame_invalid", f"frame version {version}")
    if header_size != FRAME_HEADER_SIZE:
        raise MessageError("frame_invalid", f"frame header size {header_size}")
    if not 1 <= plane_count <= max_planes:
        raise MessageError("frame_invalid", f"plane count {plane_count} outside 1..{max_planes}")
    if flags != 0:
        raise MessageError("frame_invalid", f"frame flags {flags}")
    if reserved != 0:
        raise MessageError("frame_invalid", f"frame reserved {reserved}")
    if frame_id < 1:
        raise MessageError("frame_invalid", f"frame id {frame_id}")
    if reserved2 != 0:
        raise MessageError("frame_invalid", f"frame reserved2 {reserved2}")

    ranges: list[tuple[int, int]] = []
    purposes: set[int] = set()
    color: tuple[int, int] | None = None
    total = 0
    for index in range(MAX_PLANE_COUNT):
        fields = struct.unpack_from("<IIIIIBBBBII", data, 32 + index * 32)
        offset, byte_length, plane_width, plane_height, stride, fmt, origin, color_space, purpose, plane_flags, plane_reserved = fields
        if index >= plane_count:
            if any(fields):
                raise MessageError("frame_invalid", f"plane descriptor {index} is nonzero past plane_count")
            continue
        if plane_reserved != 0:
            raise MessageError("frame_invalid", f"plane {index} reserved field")
        if purpose not in (PURPOSE_COLOR, PURPOSE_STAIN, PURPOSE_OIL):
            raise MessageError("frame_invalid", f"plane {index} purpose {purpose}")
        if purpose in purposes:
            raise MessageError("frame_invalid", f"duplicate plane purpose {purpose}")
        purposes.add(purpose)
        if origin not in (ORIGIN_TOP_LEFT, ORIGIN_BOTTOM_LEFT):
            raise MessageError("frame_invalid", f"plane {index} origin {origin}")
        if color_space != COLOR_SPACE_SRGB:
            raise MessageError("frame_invalid", f"plane {index} color space {color_space}")
        if fmt == FORMAT_RGBA8:
            bpp = 4
            if purpose == PURPOSE_STAIN:
                raise MessageError("frame_invalid", "stain plane must be R8")
        elif fmt == FORMAT_R8:
            bpp = 1
            if purpose != PURPOSE_STAIN:
                raise MessageError("frame_invalid", "R8 plane must be the stain purpose")
        else:
            raise MessageError("frame_invalid", f"plane {index} format {fmt}")
        if plane_flags & ~1:
            raise MessageError("frame_invalid", f"plane {index} flags {plane_flags}")
        if plane_flags & 1 and fmt != FORMAT_RGBA8:
            raise MessageError("frame_invalid", "premultiplied flag on an R8 plane")
        if plane_width != width or plane_height != height:
            raise MessageError(
                "frame_invalid",
                f"plane {index} is {plane_width}x{plane_height}, expected {width}x{height}",
            )
        if stride != align4(plane_width * bpp):
            raise MessageError("frame_invalid", f"plane {index} stride {stride}")
        if byte_length != stride * plane_height:
            raise MessageError("frame_invalid", f"plane {index} byte length {byte_length}")
        if offset < FRAME_HEADER_SIZE or offset % 4:
            raise MessageError("frame_invalid", f"plane {index} offset {offset}")
        if offset + byte_length > slot_stride:
            raise MessageError("frame_invalid", f"plane {index} ends past slot_stride")
        if byte_length > MAX_PLANE_BYTES:
            raise MessageError("frame_invalid", f"plane {index} is over the plane cap")
        total += byte_length
        ranges.append((offset, offset + byte_length))
        if purpose == PURPOSE_COLOR:
            color = (offset, byte_length)
    if PURPOSE_COLOR not in purposes:
        raise MessageError("frame_invalid", "frame has no scene color plane")
    ranges.sort()
    for (_, previous_end), (next_start, _) in zip(ranges, ranges[1:]):
        if next_start < previous_end:
            raise MessageError("frame_invalid", "planes overlap")
    if total > MAX_PLANE_BYTES:
        raise MessageError("frame_invalid", "plane bytes exceed the frame cap")
    assert color is not None
    return FrameInfo(frame_id, plane_count, color[0], color[1], width, height)
