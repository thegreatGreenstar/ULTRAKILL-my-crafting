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

ACTION_NAMES = frozenset(
    (
        "forward",
        "back",
        "left",
        "right",
        "jump",
        "dash",
        "slide",
        "slam",
        "fire",
        "alt_fire",
        "weapon_next",
        "weapon_prev",
        "weapon_1",
        "weapon_2",
        "weapon_3",
        "weapon_4",
        "weapon_5",
        "punch",
        "hook",
        "parry",
        "interact",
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
        "pause",
        "state",
        "hud",
        "effects",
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


def floor_div(value: int, divisor: int) -> int:
    """Floor division, rounding toward negative infinity as the protocol says."""
    return value // divisor


def negotiate_version(mine_min: int, mine_max: int, peer_min: int, peer_max: int) -> int:
    """Highest version inside both inclusive ranges."""
    low = max(mine_min, peer_min)
    high = min(mine_max, peer_max)
    if low > high:
        raise MessageError(
            "unsupported_version",
            f"peer range {peer_min}..{peer_max} does not intersect {mine_min}..{mine_max}",
        )
    return high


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


def parse_json_message(payload: bytes) -> dict[str, Any]:
    """Parse one control record payload after enforcing its size caps."""
    if len(payload) < MIN_JSON_PAYLOAD:
        raise MessageError("bad_record", f"JSON record is {len(payload)} bytes, below the minimum")
    if len(payload) > MAX_JSON_PAYLOAD:
        raise MessageError(
            "message_too_large", f"JSON record is {len(payload)} bytes, above the maximum"
        )
    return parse_json_object(payload)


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

    def optional_number(self, name: str, low: float, high: float) -> float | None:
        if name not in self.obj:
            return None
        return self.number(name, low, high)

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


def validate_hello_shape(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "hello")
    f.exact("t", "hello")
    token = f.string("token", exact_len=32)
    if not is_hex32(token):
        raise bad("hello.token is not 32 lowercase hex characters")
    f.exact("side", "ultrakill")
    protocol_min = f.uint("protocol_min", 1, 65535)
    protocol_max = f.uint("protocol_max", protocol_min, 65535)
    transport = f.choice("transport", ("shm", "tcp"))
    f.string("plugin", min_len=1, max_len=64)
    f.string("game", min_len=1, max_len=64)
    pid = f.uint("pid", 1, 4294967295)
    return {
        "token": token,
        "protocol_min": protocol_min,
        "protocol_max": protocol_max,
        "transport": transport,
        "pid": pid,
    }


def validate_hello(obj: dict[str, Any], expected_token: str) -> dict[str, Any]:
    info = validate_hello_shape(obj)
    if not hmac.compare_digest(info["token"], expected_token):
        raise MessageError("auth_failed", "hello token does not match the session token")
    return info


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


def validate_welcome_shape(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "welcome")
    f.exact("t", "welcome")
    f.exact("side", "horizon")
    protocol = f.uint("protocol", 1, 65535)
    session = f.hex32("session")
    transport = f.choice("transport", ("shm", "tcp"))
    frame = Fields(f.object("frame"), "welcome.frame")
    frame.exact("slot_count", SLOT_COUNT)
    frame.exact("slot_header_size", SLOT_HEADER_SIZE)
    stride = frame.uint("slot_stride", MIN_SLOT_STRIDE, MAX_SLOT_STRIDE)
    if stride % 64:
        raise bad("welcome.frame.slot_stride is not a multiple of 64")
    width = frame.uint("width_max", 1, MAX_PLANE_DIMENSION)
    height = frame.uint("height_max", 1, MAX_PLANE_DIMENSION)
    max_planes = frame.uint("max_planes", 1, MAX_PLANE_COUNT)
    expected = expected_slot_stride(width, height, max_planes)
    if stride != expected:
        raise bad(f"welcome.frame.slot_stride is {stride}, expected {expected}")
    if plane_payload_size(width, height, max_planes) > MAX_PLANE_BYTES:
        raise bad("welcome frame planes exceed the 4 MiB cap")
    result: dict[str, Any] = {
        "protocol": protocol,
        "session": session,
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
        if size != segment_size(stride):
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


def validate_welcome(
    obj: dict[str, Any],
    session: str,
    requested_transport: str,
    protocol_min: int,
    protocol_max: int,
) -> dict[str, Any]:
    info = validate_welcome_shape(obj)
    if info["protocol"] < protocol_min or info["protocol"] > protocol_max:
        raise MessageError(
            "unsupported_version",
            f"welcome protocol {info['protocol']} is outside the plugin range",
        )
    if info["session"] != session:
        raise MessageError("handshake_failed", "welcome session does not match the rendezvous file")
    if info["transport"] != requested_transport:
        raise MessageError("handshake_failed", "welcome transport does not match the request")
    return info


def ready_message(
    session: str, transport: str, mapping: dict[str, Any] | None = None
) -> dict[str, Any]:
    obj = {"t": "ready", "session": session, "transport": transport}
    if mapping is not None:
        obj["mapping"] = mapping
    return obj


def validate_ready_shape(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "ready")
    f.exact("t", "ready")
    session = f.hex32("session")
    transport = f.choice("transport", ("shm", "tcp"))
    mapping = None
    if transport == "shm":
        m = Fields(f.object("mapping"), "ready.mapping")
        dev = m.string("dev", min_len=1, max_len=20)
        ino = m.string("ino", min_len=1, max_len=20)
        size = m.uint("size", 0, 2**64 - 1)
        for name, value in (("dev", dev), ("ino", ino)):
            if not value.isdigit():
                raise bad(f"ready.mapping.{name} is not a decimal uint64")
        mapping = {"dev": dev, "ino": ino, "size": size}
    elif "mapping" in obj:
        raise bad("ready.mapping is present for a tcp transport")
    return {"session": session, "transport": transport, "mapping": mapping}


def validate_ready(obj: dict[str, Any], session: str, transport: str) -> dict[str, Any]:
    info = validate_ready_shape(obj)
    if info["session"] != session:
        raise MessageError("handshake_failed", "ready session does not match the welcome session")
    if info["transport"] != transport:
        raise MessageError("handshake_failed", "ready transport does not match the welcome transport")
    return info["mapping"] or {}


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


def pause_message(paused: bool) -> dict[str, Any]:
    return {"t": "pause", "paused": paused}


def validate_pause(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "pause")
    f.exact("t", "pause")
    return {"paused": f.boolean("paused")}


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
        if action not in ACTION_NAMES:
            raise bad(f"input.actions has unknown action {action!r}")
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
    for index, value in enumerate(rot):
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            raise bad("state.rot entry is not a number")
        if not math.isfinite(float(value)):
            raise bad("state.rot entry is not finite")
        bound = 90 if index == 1 else 180
        if not -bound <= float(value) <= bound:
            raise bad(f"state.rot entry {index} is outside -{bound}..{bound}")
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
        "stamina": 0.75,
        "hard_damage": 20.0,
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
    f.optional_number("stamina", 0, 1)
    f.optional_number("hard_damage", 0, 1000000)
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


EFFECT_KINDS = frozenset(
    (
        "nail",
        "rocket",
        "grenade",
        "coin",
        "harpoon",
        "black_hole",
        "gasoline",
        "blood",
        "explosion",
        "muzzle_flash",
        "beam",
        "poison_cloud",
    )
)


def validate_effects(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "effects")
    f.exact("t", "effects")
    seq = f.uint("seq", 1, 9007199254740991)
    world_id = f.uint("world_id", 1, 4294967295)
    items = f.array("items")
    if len(items) > 128:
        raise bad("effects.items has more than 128 entries")
    ids = set()
    for index, item in enumerate(items):
        if not isinstance(item, dict):
            raise bad(f"effects.items[{index}] is not an object")
        entry = Fields(item, f"effects.items[{index}]")
        effect_id = entry.uint("id", 1, 4294967295)
        if effect_id in ids:
            raise bad(f"effects.items[{index}].id is a duplicate")
        ids.add(effect_id)
        kind = item.get("kind")
        if kind not in EFFECT_KINDS:
            raise bad(f"effects.items[{index}].kind is unknown")
        for name in ("x", "y", "z"):
            entry.number(name, -30000000, 30000000)
        for name in ("rx", "ry", "rz", "rw"):
            entry.number(name, -1, 1)
        for name in ("vx", "vy", "vz"):
            entry.number(name, -10000, 10000)
        entry.number("scale", 0.001, 100)
        entry.uint("ttl_ms", 0, 300000)
        entry.boolean("stuck")
    return {"seq": seq, "world_id": world_id}


def validate_pointer(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "pointer")
    f.exact("t", "pointer")
    seq = f.uint("seq", 1, 9007199254740991)
    f.number("x", 0, 1)
    f.number("y", 0, 1)
    for name in ("visible", "left", "middle", "right"):
        f.boolean(name)
    return {"seq": seq}


def world_close_message(world_id: int) -> dict[str, Any]:
    return {"t": "world_close", "id": world_id}


def validate_world_close(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "world_close")
    f.exact("t", "world_close")
    return {"id": f.uint("id", 1, 4294967295)}


def player_message(world_id: int, pos: list[float], rot: list[float], sky_light: float) -> dict[str, Any]:
    return {
        "t": "player",
        "world_id": world_id,
        "pos": pos,
        "rot": rot,
        "sky_light": sky_light,
    }


def validate_player(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "player")
    f.exact("t", "player")
    world_id = f.uint("world_id", 1, 4294967295)
    for value in f.array("pos", length=3):
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            raise bad("player.pos entry is not a number")
        if not math.isfinite(float(value)) or abs(float(value)) > 30000000:
            raise bad("player.pos entry is outside the position range")
    rot = f.array("rot", length=2)
    for index, value in enumerate(rot):
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            raise bad("player.rot entry is not a number")
        bound = 180 if index == 0 else 90
        if not math.isfinite(float(value)) or abs(float(value)) > bound:
            raise bad("player.rot entry is outside the range")
    f.number("sky_light", 0, 1)
    f.optional_number("block_light", 0, 1)
    if "render_fps" in obj:
        f.uint("render_fps", 1, 1000)
    return {"world_id": world_id}


def section_unload_message(world_id: int, sections: list[list[int]]) -> dict[str, Any]:
    return {"t": "section_unload", "world_id": world_id, "sections": sections}


def validate_section_unload(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "section_unload")
    f.exact("t", "section_unload")
    world_id = f.uint("world_id", 1, 4294967295)
    entries = f.array("sections", max_len=256)
    seen: set[tuple[int, ...]] = set()
    for entry in entries:
        if not isinstance(entry, list) or len(entry) != 3:
            raise bad("section_unload entry is not three coordinates")
        for value in entry:
            if isinstance(value, bool) or not isinstance(value, int):
                raise bad("section_unload coordinate is not an integer")
            if not -2147483648 <= value <= 2147483647:
                raise bad("section_unload coordinate is outside int32")
        key = tuple(entry)
        if key in seen:
            raise bad("section_unload has a duplicate entry")
        seen.add(key)
    return {"world_id": world_id, "count": len(entries)}


def block_def_message(
    block_id: int,
    name: str,
    solid: bool = True,
    shape: str = "cube",
    boxes: list[list[float]] | None = None,
) -> dict[str, Any]:
    obj: dict[str, Any] = {
        "t": "block_def",
        "id": block_id,
        "name": name,
        "solid": solid,
        "shape": shape,
    }
    if boxes is not None:
        obj["boxes"] = boxes
    return obj


def validate_block_def(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "block_def")
    f.exact("t", "block_def")
    block_id = f.uint("id", 1, 4294967295)
    f.string("name", min_len=1, max_len=128)
    f.boolean("solid")
    shape = f.choice("shape", ("empty", "cube", "slab", "stairs", "fence", "custom"))
    boxes = f.array("boxes", max_len=16) if "boxes" in obj else None
    if boxes is None:
        if shape == "custom":
            raise bad("block_def.custom requires boxes")
    else:
        for box in boxes:
            if not isinstance(box, list) or len(box) != 6:
                raise bad("block_def box is not six numbers")
            for value in box:
                if isinstance(value, bool) or not isinstance(value, (int, float)):
                    raise bad("block_def box value is not a number")
                if not math.isfinite(float(value)) or not 0 <= float(value) <= 1:
                    raise bad("block_def box value is outside 0..1")
            if any(box[i] > box[i + 3] for i in range(3)):
                raise bad("block_def box has min greater than max")
    return {"id": block_id, "shape": shape}


class SectionInfo:
    __slots__ = ("world_id", "sx", "sy", "sz", "kind", "block_id", "palette", "cells")

    def __init__(
        self,
        world_id: int,
        sx: int,
        sy: int,
        sz: int,
        kind: int,
        block_id: int | None,
        palette: tuple[int, ...],
        cells: tuple[int, ...] = (),
    ) -> None:
        self.world_id = world_id
        self.sx = sx
        self.sy = sy
        self.sz = sz
        self.kind = kind
        self.block_id = block_id
        self.palette = palette
        self.cells = cells


def parse_section(data: bytes | memoryview) -> SectionInfo:
    """Check one kind 2 section payload without a world context."""
    if len(data) < 20:
        raise bad("section is shorter than its header")
    world_id, sx, sy, sz, kind, flags, reserved = struct.unpack_from("<IiiiBBH", data, 0)
    if world_id == 0:
        raise bad("section world id is zero")
    if flags != 0:
        raise bad(f"section flags {flags} are not zero")
    if reserved != 0:
        raise bad(f"section reserved field {reserved} is not zero")
    if kind == 0:
        if len(data) != 20:
            raise bad(f"empty section is {len(data)} bytes, expected 20")
        return SectionInfo(world_id, sx, sy, sz, kind, None, ())
    if kind == 1:
        if len(data) != 24:
            raise bad(f"uniform section is {len(data)} bytes, expected 24")
        (block_id,) = struct.unpack_from("<I", data, 20)
        return SectionInfo(world_id, sx, sy, sz, kind, block_id, (block_id,))
    if kind == 2:
        palette_count, palette_reserved = struct.unpack_from("<HH", data, 20)
        if not 1 <= palette_count <= 256:
            raise bad(f"palette count {palette_count} is outside 1..256")
        if palette_reserved != 0:
            raise bad("palette reserved field is not zero")
        expected = 24 + 4 * palette_count + 8192
        if len(data) != expected:
            raise bad(f"palette section is {len(data)} bytes, expected {expected}")
        palette = struct.unpack_from(f"<{palette_count}I", data, 24)
        if len(set(palette)) != len(palette):
            raise bad("palette has duplicate block ids")
        if sum(1 for entry in palette if entry == 0) > 1:
            raise bad("palette holds air more than once")
        cells = struct.unpack_from("<4096H", data, 24 + 4 * palette_count)
        if any(cell >= palette_count for cell in cells):
            raise bad("palette cell index is out of range")
        return SectionInfo(world_id, sx, sy, sz, kind, None, palette, cells)
    raise bad(f"unknown section kind {kind}")


def check_section_context(
    info: SectionInfo,
    world_id: int,
    min_y: int,
    max_y: int,
    known_block_ids: set[int],
) -> None:
    if info.world_id != world_id:
        raise bad(f"section world id {info.world_id} is not the open world {world_id}")
    low = floor_div(min_y, 16)
    high = floor_div(max_y, 16)
    if not low <= info.sy <= high:
        raise bad(f"section sy {info.sy} is outside {low}..{high}")
    for block_id in info.palette:
        if block_id != 0 and block_id not in known_block_ids:
            raise bad(f"section uses unknown block id {block_id}")


def pointer_message(seq: int, x: float, y: float, visible: bool) -> dict[str, Any]:
    return {
        "t": "pointer",
        "seq": seq,
        "x": x,
        "y": y,
        "visible": visible,
        "left": False,
        "middle": False,
        "right": False,
    }


def build_section(
    world_id: int,
    sx: int,
    sy: int,
    sz: int,
    kind: int,
    block_id: int = 0,
    palette: tuple[int, ...] = (),
    cells: tuple[int, ...] = (),
) -> bytes:
    header = struct.pack("<IiiiBBH", world_id, sx, sy, sz, kind, 0, 0)
    if kind == 0:
        return header
    if kind == 1:
        return header + struct.pack("<I", block_id)
    if kind == 2:
        if not 1 <= len(palette) <= 256:
            raise bad("palette size outside 1..256")
        if len(cells) != 4096:
            raise bad("palette section needs 4096 cells")
        if any(cell >= len(palette) for cell in cells):
            raise bad("cell index outside the palette")
        return (
            header
            + struct.pack("<HH", len(palette), 0)
            + struct.pack(f"<{len(palette)}I", *palette)
            + struct.pack("<4096H", *cells)
        )
    raise bad(f"unknown section kind {kind}")


_VALIDATORS = {
    "ready_ack": None,
    "ping": validate_ping,
    "pong": validate_pong,
    "error": validate_error,
    "bye": validate_bye,
    "input": validate_input,
    "input_reset": validate_input_reset,
    "pointer": validate_pointer,
    "focus": validate_focus,
    "state": validate_state,
    "hud": validate_hud,
    "effects": validate_effects,
    "world": validate_world,
    "world_close": validate_world_close,
    "player": validate_player,
    "section_unload": validate_section_unload,
    "block_def": validate_block_def,
    "switch": validate_switch,
    "switch_ack": validate_switch_ack,
}


def validate_message_shape(obj: dict[str, Any]) -> str:
    """Validate one message that needs no handshake context.

    ``hello`` and ``welcome`` are excluded because they depend on the token,
    session, transport and version range of the connection.
    """
    kind = type_of(obj)
    if kind == "hello":
        validate_hello_shape(obj)
        return kind
    if kind == "welcome":
        validate_welcome_shape(obj)
        return kind
    if kind == "ready":
        validate_ready_shape(obj)
        return kind
    if kind == "ready_ack":
        session = obj.get("session")
        if not is_hex32(session):
            raise bad("ready_ack.session is not 32 lowercase hex characters")
        return kind
    validator = _VALIDATORS.get(kind)
    if validator is not None:
        validator(obj)
    return kind


def validate_rendezvous(obj: dict[str, Any]) -> dict[str, Any]:
    f = Fields(obj, "rendezvous")
    f.exact("magic", "UKMC")
    f.exact("version", 1)
    protocol_min = f.uint("protocol_min", 1, 65535)
    protocol_max = f.uint("protocol_max", protocol_min, 65535)
    session = f.hex32("session")
    port = f.uint("port", 1, 65535)
    token = f.hex32("token")
    pid = f.uint("pid", 1, 4294967295)
    return {
        "protocol_min": protocol_min,
        "protocol_max": protocol_max,
        "session": session,
        "port": port,
        "token": token,
        "pid": pid,
    }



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


def parse_segment_header(data: bytes | memoryview) -> dict[str, Any]:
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
    checks = [
        (magic == SEGMENT_MAGIC, f"segment magic {magic!r}"),
        (version == SEGMENT_VERSION, f"segment version {version}"),
        (header_size == SEGMENT_HEADER_SIZE, f"segment header size {header_size}"),
        (endian_marker == ENDIAN_MARKER, f"endian marker {endian_marker:#x}"),
        (layout_version == LAYOUT_VERSION, f"layout version {layout_version}"),
        (slot_count == SLOT_COUNT, f"slot count {slot_count}"),
        (slot_header_size == SLOT_HEADER_SIZE, f"slot header size {slot_header_size}"),
        (reserved == 0, f"segment reserved {reserved}"),
    ]
    for ok, what in checks:
        if not ok:
            raise MessageError("frame_invalid", f"bad {what}")
    if not MIN_SLOT_STRIDE <= stride <= MAX_SLOT_STRIDE:
        raise MessageError("frame_invalid", f"slot stride {stride} is outside the range")
    if stride % 64:
        raise MessageError("frame_invalid", f"slot stride {stride} is not a multiple of 64")
    if size != segment_size(stride):
        raise MessageError("frame_invalid", f"segment size {size} is not 128 + 3 * slot stride")
    return {
        "slot_stride": stride,
        "segment_size": size,
        "session": session_id.hex(),
    }


def validate_segment_prefix(
    data: bytes | memoryview, session: str, slot_stride: int
) -> dict[str, Any]:
    info = parse_segment_header(data)
    if info["session"] != session:
        raise MessageError("frame_invalid", "segment session id does not match")
    if info["slot_stride"] != slot_stride:
        raise MessageError("frame_invalid", "segment slot stride does not match")
    if info["segment_size"] != segment_size(slot_stride):
        raise MessageError("frame_invalid", "segment size does not match 128 + 3 * slot_stride")
    if len(data) < MAILBOX_RESERVED_END:
        raise MessageError("frame_invalid", "segment prefix is shorter than 128 bytes")
    if any(data[68:MAILBOX_RESERVED_END]):
        raise MessageError("frame_invalid", "segment reserved bytes 68..127 are not zero")
    (word,) = struct.unpack_from("<I", data, MAILBOX_OFFSET)
    decode_mailbox(word)
    return info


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


def plane_bpp(purpose: int) -> int:
    return 1 if purpose == PURPOSE_STAIN else 4


def plane_format(purpose: int) -> int:
    return FORMAT_R8 if purpose == PURPOSE_STAIN else FORMAT_RGBA8


def plane_pattern(width: int, height: int, purpose: int, frame_id: int) -> bytes:
    """Deterministic plane bytes so both peers can verify what crossed the link."""
    bpp = plane_bpp(purpose)
    stride = align4(width * bpp)
    out = bytearray(stride * height)
    index = 0
    for y in range(height):
        for x in range(width):
            if purpose == PURPOSE_STAIN:
                out[index] = (x * 3 + y * 5 + frame_id) & 0xFF
                index += 1
            else:
                out[index] = (x * 7 + frame_id * 13) & 0xFF
                out[index + 1] = (y * 11 + frame_id * 3) & 0xFF
                out[index + 2] = ((x + y) * 5 + frame_id) & 0xFF
                out[index + 3] = 255
                index += 4
        index += stride - width * bpp
    return bytes(out)


def frame_pattern(width: int, height: int, frame_id: int) -> bytes:
    """The scene color plane, the one the mod uploads."""
    return plane_pattern(width, height, PURPOSE_COLOR, frame_id)


def build_slot(
    frame_id: int,
    width: int,
    height: int,
    slot_stride: int,
    purposes: tuple[int, ...] = (PURPOSE_COLOR,),
    origin: int = ORIGIN_TOP_LEFT,
    premultiplied: bool = False,
) -> bytes:
    if not 1 <= len(purposes) <= MAX_PLANE_COUNT:
        raise MessageError("frame_invalid", "plane count outside 1..3")
    if len(set(purposes)) != len(purposes) or PURPOSE_COLOR not in purposes:
        raise MessageError("frame_invalid", "plane purposes must be unique and include color")
    header = struct.pack(
        "<8sHHBBHQQ",
        FRAME_MAGIC,
        FRAME_VERSION,
        FRAME_HEADER_SIZE,
        len(purposes),
        0,
        0,
        frame_id,
        0,
    )
    offset = FRAME_HEADER_SIZE
    descriptors: list[bytes] = []
    images: list[tuple[int, bytes]] = []
    for purpose in purposes:
        bpp = plane_bpp(purpose)
        stride = align4(width * bpp)
        length = stride * height
        offset = align_up(offset, 4)
        flags = 1 if purpose == PURPOSE_COLOR and premultiplied else 0
        descriptors.append(
            struct.pack(
                "<IIIIIBBBBII",
                offset,
                length,
                width,
                height,
                stride,
                plane_format(purpose),
                origin,
                COLOR_SPACE_SRGB,
                purpose,
                flags,
                0,
            )
        )
        images.append((offset, plane_pattern(width, height, purpose, frame_id)))
        offset += length
    header += b"".join(descriptors) + b"\x00" * (32 * (MAX_PLANE_COUNT - len(purposes)))
    if len(header) != FRAME_HEADER_SIZE:  # pragma: no cover - constant check
        raise AssertionError("frame header size drifted")
    if offset > slot_stride:
        raise MessageError("frame_invalid", "planes do not fit the slot stride")
    image = bytearray(slot_stride)
    image[:FRAME_HEADER_SIZE] = header
    for start, pixels in images:
        image[start : start + len(pixels)] = pixels
    return bytes(image)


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
