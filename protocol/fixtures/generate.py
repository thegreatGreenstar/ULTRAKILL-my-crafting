#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Generate the shared protocol fixtures.

The fixtures are data files read by both the Rust and the C# test suites, so
neither implementation can define the expected bytes. This script is a third,
independent description of the version 1 contract in docs/protocol.md: it
builds every payload from explicit fields with the standard library only.

Run ``python3 generate.py`` from this directory to rewrite the JSON files.
Each case is one of:

    {
      "name": "...",              unique case name
      "type": "json|record|section|segment_header|mailbox|slot|rendezvous|version",
      "valid": true|false,
      "payload_text": "...",      one payload source: UTF-8 text,
      "payload_hex": "...",         raw bytes,
      "payload_repeat": {"byte": 32, "count": 16385},
      "slot_stride": 1024,        record kind 3 only
      "limits": {...},            slot cases only
      "expect": {...},            extra checks for valid cases
      "round_trip": false,        when re-encoding drops ignored fields
      "error": "bad_message",     expected code for invalid cases
      "why": "..."
    }
"""

from __future__ import annotations

import copy
import json
import struct
from pathlib import Path

OUT = Path(__file__).resolve().parent

SESSION = "0123456789abcdef0123456789abcdef"
TOKEN = "fedcba9876543210fedcba9876543210"

MAX_SAFE = 9007199254740991


def text(value) -> str:
    """Canonical UTF-8 JSON text: sorted keys, no whitespace, unescaped UTF-8."""
    return json.dumps(value, separators=(",", ":"), ensure_ascii=False, sort_keys=True)


def at(value, path, new):
    """Set a dotted path in a nested dict/list and return the same value."""
    keys = path.split(".")
    target = value
    for key in keys[:-1]:
        target = target[int(key)] if isinstance(target, list) else target[key]
    last = keys[-1]
    if isinstance(target, list):
        target[int(last)] = new
    else:
        target[last] = new
    return value


def case(name, type_, valid, payload=None, error=None, expect=None, why="", **extra):
    entry = {"name": name, "type": type_, "valid": valid}
    if payload is not None:
        if isinstance(payload, bytes):
            entry["payload_hex"] = payload.hex()
        elif isinstance(payload, str):
            entry["payload_text"] = payload
        elif isinstance(payload, dict) and "repeat" in payload:
            entry["payload_repeat"] = payload["repeat"]
        else:
            raise TypeError(f"{name}: bad payload {payload!r}")
    if error is not None:
        entry["error"] = error
    if expect is not None:
        entry["expect"] = expect
    if why:
        entry["why"] = why
    entry.update(extra)
    return entry


def write(name, cases):
    path = OUT / name
    path.write_text(json.dumps(cases, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"{path.name}: {len(cases)} cases")


# ---------------------------------------------------------------------------
# JSON control messages
# ---------------------------------------------------------------------------

HELLO = {
    "t": "hello",
    "token": TOKEN,
    "side": "ultrakill",
    "protocol_min": 1,
    "protocol_max": 1,
    "transport": "shm",
    "plugin": "0.1.0",
    "game": "1.0.0",
    "pid": 4242,
}

WELCOME_SHM = {
    "t": "welcome",
    "side": "horizon",
    "protocol": 1,
    "session": SESSION,
    "transport": "shm",
    "frame": {
        "slot_count": 3,
        "slot_header_size": 128,
        "slot_stride": 704,
        "width_max": 8,
        "height_max": 8,
        "max_planes": 3,
        "file": f"frame-{SESSION}.bin",
        "size": 128 + 3 * 704,
        "dev": "66306",
        "ino": "1234567",
    },
    "heartbeat_ms": 1000,
    "timeout_ms": 3000,
    "mod": "0.1.0",
}

WELCOME_TCP = {
    "t": "welcome",
    "side": "horizon",
    "protocol": 1,
    "session": SESSION,
    "transport": "tcp",
    "frame": {
        "slot_count": 3,
        "slot_header_size": 128,
        "slot_stride": 704,
        "width_max": 8,
        "height_max": 8,
        "max_planes": 3,
    },
    "heartbeat_ms": 1000,
    "timeout_ms": 3000,
    "mod": "0.1.0",
}

WELCOME_MINIMAL = {
    "t": "welcome",
    "side": "horizon",
    "protocol": 1,
    "session": SESSION,
    "transport": "tcp",
    "frame": {
        "slot_count": 3,
        "slot_header_size": 128,
        "slot_stride": 192,
        "width_max": 1,
        "height_max": 1,
        "max_planes": 1,
    },
    "heartbeat_ms": 100,
    "timeout_ms": 200,
    "mod": "0.1.0",
}

READY_SHM = {
    "t": "ready",
    "session": SESSION,
    "transport": "shm",
    "mapping": {"dev": "66306", "ino": "1234567", "size": 128 + 3 * 704},
}

READY_TCP = {"t": "ready", "session": SESSION, "transport": "tcp"}

READY_ACK = {"t": "ready_ack", "session": SESSION}
PING = {"t": "ping", "id": 7, "ts": 123456}
PONG = {"t": "pong", "id": 7, "ts": 123456}
ERROR = {"t": "error", "code": "bad_message", "message": "hello.plugin: too long"}
ERROR_UNSUPPORTED = {
    "t": "error",
    "code": "unsupported_version",
    "min": 1,
    "max": 2,
    "message": "supported versions 1 to 2",
}
BYE = {"t": "bye", "reason": "shutdown"}

INPUT = {
    "t": "input",
    "seq": 1,
    "move": [0.5, -1.0],
    "look": [12.5, -3.0],
    "wheel": -2,
    "actions": ["forward", "jump", "weapon_1"],
}
INPUT_RESET = {"t": "input_reset", "seq": 4, "reason": "focus_lost"}
POINTER = {
    "t": "pointer",
    "seq": 2,
    "x": 0.25,
    "y": 0.75,
    "visible": True,
    "left": True,
    "middle": False,
    "right": False,
}
FOCUS = {"t": "focus", "focused": True, "playing": True}
PAUSE = {"t": "pause", "paused": True}
STATE = {
    "t": "state",
    "seq": 10,
    "world_id": 3,
    "mode": "v1",
    "pos": [1.5, -64.25, 200.0],
    "rot": [90.0, 10.0, 0.0],
    "fov": 70.0,
    "feet": [1.5, -65.25, 200.0],
    "velocity": [0.0, 1.5, -2.0],
    "on_ground": True,
}
HUD = {
    "t": "hud",
    "seq": 5,
    "visible": True,
    "health": 100.0,
    "max_health": 100.0,
    "style": {"rank": "S", "meter": 0.5, "score": 1234},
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
    "notice": {"text": "", "ttl_ms": 0},
}
HUD_VITALS = {**HUD, "stamina": 0.75, "hard_damage": 20.0}
EFFECTS = {
    "t": "effects",
    "seq": 12,
    "world_id": 3,
    "items": [
        {
            "id": 101,
            "kind": "nail",
            "x": 1.5,
            "y": -64.0,
            "z": 200.5,
            "rx": 0.0,
            "ry": 0.0,
            "rz": 0.0,
            "rw": 1.0,
            "vx": 0.0,
            "vy": 0.0,
            "vz": 0.0,
            "scale": 1.0,
            "ttl_ms": 0,
            "stuck": True,
        },
        {
            "id": 102,
            "kind": "rocket",
            "x": 1.0,
            "y": -63.5,
            "z": 205.0,
            "rx": 0.0,
            "ry": 0.7071068,
            "rz": 0.0,
            "rw": 0.7071068,
            "vx": 0.0,
            "vy": 4.0,
            "vz": -30.0,
            "scale": 1.0,
            "ttl_ms": 8000,
            "stuck": False,
        },
        {
            "id": 103,
            "kind": "gasoline",
            "x": 2.25,
            "y": -65.0,
            "z": 198.0,
            "rx": 0.0,
            "ry": 0.0,
            "rz": 0.0,
            "rw": 1.0,
            "vx": 0.0,
            "vy": 0.0,
            "vz": 0.0,
            "scale": 1.5,
            "ttl_ms": 0,
            "stuck": True,
        },
    ],
}
EFFECTS_DUPLICATE_ID = copy.deepcopy(EFFECTS)
EFFECTS_DUPLICATE_ID["items"][1]["id"] = 101
WORLD = {
    "t": "world",
    "id": 3,
    "dimension": "minecraft:overworld",
    "min_y": -64,
    "max_y": 320,
    "at": [0.0, 64.0, 0.0],
}
WORLD_CLOSE = {"t": "world_close", "id": 3}
PLAYER = {
    "t": "player",
    "world_id": 3,
    "pos": [1.0, 2.0, 3.0],
    "rot": [45.0, -10.0],
    "sky_light": 0.5,
}
PLAYER_BLOCK_LIGHT = {**PLAYER, "block_light": 0.25}
SECTION_UNLOAD = {"t": "section_unload", "world_id": 3, "sections": [[0, 0, 0], [-1, 2, 3]]}
BLOCK_DEF = {"t": "block_def", "id": 5, "name": "minecraft:stone", "solid": True, "shape": "cube"}
BLOCK_DEF_BOXES = {
    "t": "block_def",
    "id": 6,
    "name": "minecraft:oak_stairs",
    "solid": True,
    "shape": "custom",
    "boxes": [[0.0, 0.0, 0.0, 1.0, 0.5, 1.0], [0.0, 0.5, 0.0, 0.5, 1.0, 1.0]],
}
SWITCH = {"t": "switch", "seq": 1, "v1": True, "reason": "toggle"}
SWITCH_ACK_OK = {"t": "switch_ack", "seq": 1, "v1": True, "ok": True}
SWITCH_ACK_FAIL = {
    "t": "switch_ack",
    "seq": 2,
    "v1": False,
    "ok": False,
    "error": "inject failed",
}


def json_cases():
    cases = []

    def valid(name, message, why="", expect=None, round_trip=True):
        extra = {} if round_trip else {"round_trip": False}
        cases.append(
            case(name, "json", True, text(message), expect=expect, why=why, **extra)
        )

    def invalid(name, message, error, why=""):
        payload = message if isinstance(message, (str, bytes)) else text(message)
        cases.append(case(name, "json", False, payload, error=error, why=why))

    valid("hello/shm", HELLO)
    valid("hello/tcp", at(copy.deepcopy(HELLO), "transport", "tcp"))
    valid("welcome/shm", WELCOME_SHM)
    valid("welcome/tcp", WELCOME_TCP)
    valid("ready/shm", READY_SHM)
    valid("ready/tcp", READY_TCP)
    valid("ready_ack", READY_ACK)
    valid("ping", PING)
    valid("pong", PONG)
    valid("error", ERROR)
    valid("bye", BYE)
    valid("input", INPUT)
    valid("input_reset", INPUT_RESET)
    valid("pointer", POINTER)
    valid("focus", FOCUS)
    valid("pause", PAUSE)
    valid("state", STATE)
    valid("hud", HUD)
    valid("hud/vitals", HUD_VITALS)
    valid("effects", EFFECTS)
    invalid("effects/duplicate-id", EFFECTS_DUPLICATE_ID, "bad_message", why="effect ids are unique")
    valid("world", WORLD)
    valid("world_close", WORLD_CLOSE)
    valid("player", PLAYER)
    valid("player/block-light", PLAYER_BLOCK_LIGHT)
    valid("section_unload", SECTION_UNLOAD)
    valid("block_def", BLOCK_DEF)
    valid("switch", SWITCH)
    valid("switch_ack/ok", SWITCH_ACK_OK)
    valid("switch_ack/fail", SWITCH_ACK_FAIL)

    cases.append(
        case(
            "json/unknown-field-ignored",
            "json",
            True,
            text({**FOCUS, "future": {"nested": [1, 2]}}),
            expect={"t": "focus", "focused": True},
            why="unknown object fields are ignored",
            round_trip=False,
        )
    )
    cases.append(
        case(
            "json/error-omits-empty-message",
            "json",
            True,
            text({"t": "error", "code": "busy", "message": ""}),
            error=None,
        )
    )

    # Field and range failures.
    invalid("hello/uppercase-token", at(copy.deepcopy(HELLO), "token", TOKEN.upper()), "bad_message")
    invalid("hello/wrong-side", at(copy.deepcopy(HELLO), "side", "horizon"), "bad_message")
    invalid("hello/empty-plugin", at(copy.deepcopy(HELLO), "plugin", ""), "bad_message")
    invalid("hello/long-plugin", at(copy.deepcopy(HELLO), "plugin", "x" * 65), "message_too_large")
    invalid("hello/pid-zero", at(copy.deepcopy(HELLO), "pid", 0), "bad_message")
    invalid(
        "hello/empty-range",
        at(at(copy.deepcopy(HELLO), "protocol_min", 3), "protocol_max", 2),
        "bad_message",
    )
    invalid("hello/unknown-transport", at(copy.deepcopy(HELLO), "transport", "udp"), "bad_message")

    welcome = copy.deepcopy(WELCOME_SHM)
    at(welcome, "frame.slot_count", 2)
    invalid("welcome/slot-count", welcome, "bad_message")
    welcome = copy.deepcopy(WELCOME_SHM)
    at(welcome, "frame.slot_stride", 700)
    invalid("welcome/slot-stride", welcome, "bad_message")
    welcome = copy.deepcopy(WELCOME_SHM)
    at(welcome, "frame.size", 999)
    invalid("welcome/size", welcome, "bad_message")
    welcome = copy.deepcopy(WELCOME_SHM)
    at(welcome, "frame.file", "frame-0000.bin")
    invalid("welcome/file", welcome, "bad_message")
    welcome = copy.deepcopy(WELCOME_TCP)
    at(welcome, "frame.file", "frame-x.bin")
    invalid("welcome/tcp-with-file", welcome, "bad_message")
    invalid("welcome/heartbeat", at(copy.deepcopy(WELCOME_SHM), "heartbeat_ms", 99), "bad_message")
    invalid("welcome/timeout", at(copy.deepcopy(WELCOME_SHM), "timeout_ms", 1999), "bad_message")
    invalid("welcome/max-planes", at(copy.deepcopy(WELCOME_SHM), "frame.max_planes", 0), "bad_message")
    welcome = copy.deepcopy(WELCOME_SHM)
    at(welcome, "frame.width_max", 1024)
    at(welcome, "frame.height_max", 1024)
    at(welcome, "frame.slot_stride", 4194432)
    at(welcome, "frame.size", 128 + 3 * 4194432)
    invalid("welcome/plane-budget", welcome, "bad_message")

    invalid("ready/missing-mapping", at(copy.deepcopy(READY_SHM), "mapping", None), "bad_message")
    # A null mapping is wrong shape; also cover a tcp ready carrying a mapping.
    ready = copy.deepcopy(READY_TCP)
    ready["mapping"] = {"dev": "1", "ino": "2", "size": 2240}
    invalid("ready/tcp-with-mapping", ready, "bad_message")
    invalid("ready/session", at(copy.deepcopy(READY_SHM), "session", "abc"), "bad_message")
    invalid("ready_ack/session", at(copy.deepcopy(READY_ACK), "session", "z" * 32), "bad_message")
    invalid("ping/ts-over-max", at(copy.deepcopy(PING), "ts", MAX_SAFE + 1), "bad_message")
    invalid("error/message-too-long", at(copy.deepcopy(ERROR), "message", "x" * 257), "message_too_large")
    invalid("bye/reason-too-long", at(copy.deepcopy(BYE), "reason", "x" * 65), "message_too_large")
    invalid("input/look-range", at(copy.deepcopy(INPUT), "look.0", 3601.0), "bad_message")
    invalid("input/move-range", at(copy.deepcopy(INPUT), "move.1", 1.5), "bad_message")
    invalid("input/seq-zero", at(copy.deepcopy(INPUT), "seq", 0), "bad_message")
    invalid(
        "input/duplicate-actions",
        at(copy.deepcopy(INPUT), "actions", ["jump", "jump"]),
        "bad_message",
    )
    invalid(
        "input/too-many-actions",
        at(copy.deepcopy(INPUT), "actions", ["forward"] * 33),
        "message_too_large",
    )
    invalid("input/unknown-action", at(copy.deepcopy(INPUT), "actions", ["teleport"]), "bad_message")
    invalid("pointer/x-range", at(copy.deepcopy(POINTER), "x", 1.5), "bad_message")
    invalid("state/fov-range", at(copy.deepcopy(STATE), "fov", 180.0), "bad_message")
    invalid("state/roll-range", at(copy.deepcopy(STATE), "rot.2", 361.0), "bad_message")
    invalid("state/world-id-zero", at(copy.deepcopy(STATE), "world_id", 0), "bad_message")
    invalid("hud/weapon-slot", at(copy.deepcopy(HUD), "weapon.slot", 0), "bad_message")
    invalid("hud/ammo", at(copy.deepcopy(HUD), "weapon.ammo", -2), "bad_message")
    invalid("hud/rank", at(copy.deepcopy(HUD), "style.rank", "AAAAA"), "message_too_large")
    invalid("hud/stamina-range", at(copy.deepcopy(HUD_VITALS), "stamina", 1.5), "bad_message")
    invalid("hud/hard-damage-range", at(copy.deepcopy(HUD_VITALS), "hard_damage", -1.0), "bad_message")
    invalid("world/max-y", at(copy.deepcopy(WORLD), "max_y", -65), "bad_message")
    invalid("world/dimension", at(copy.deepcopy(WORLD), "dimension", ""), "bad_message")
    invalid("world_close/id-zero", at(copy.deepcopy(WORLD_CLOSE), "id", 0), "bad_message")
    invalid("player/sky-light", at(copy.deepcopy(PLAYER), "sky_light", 1.5), "bad_message")
    invalid(
        "section_unload/duplicate",
        at(copy.deepcopy(SECTION_UNLOAD), "sections", [[0, 0, 0], [0, 0, 0]]),
        "bad_message",
    )
    invalid("block_def/shape", at(copy.deepcopy(BLOCK_DEF), "shape", "sphere"), "bad_message")
    invalid("switch/seq-zero", at(copy.deepcopy(SWITCH), "seq", 0), "bad_message")
    invalid(
        "switch_ack/ok-with-error",
        {**SWITCH_ACK_OK, "error": "nope"},
        "bad_message",
    )
    invalid(
        "switch_ack/fail-without-error",
        {k: v for k, v in SWITCH_ACK_FAIL.items() if k != "error"},
        "bad_message",
    )

    # Message-level and JSON-level failures.
    invalid("message/unknown-type", '{"t":"nope"}', "unknown_message")
    invalid("message/missing-type", '{"focused":true}', "bad_message")
    invalid("message/not-an-object", "[1,2,3]", "bad_message")
    invalid(
        "json/duplicate-keys",
        '{"t":"focus","t":"focus","focused":true,"playing":false}',
        "bad_message",
    )
    invalid(
        "json/duplicate-nested-keys",
        '{"t":"hud","seq":1,"health":1.0,"max_health":1.0,"style":{"rank":"","rank":"S","meter":0.0,"score":0},"weapon":{"slot":1,"name":"","variation":0,"alt":false,"ammo":0,"max_ammo":0},"arm":"","parry":{"warning":false,"window_ms":0},"notice":{"text":"","ttl_ms":0}}',
        "bad_message",
    )
    cases.append(
        case(
            "json/bom",
            "json",
            False,
            b"\xef\xbb\xbf" + text(FOCUS).encode(),
            error="bad_message",
            why="a byte-order mark is not allowed",
        )
    )
    cases.append(
        case(
            "json/invalid-utf8",
            "json",
            False,
            b'{"t":"bye","reason":"\xff"}',
            error="bad_message",
            why="payload is not valid UTF-8",
        )
    )
    invalid(
        "json/deep-nesting",
        '{"t":"focus","focused":true,"playing":false,"x":{"a":{"b":{"c":{}}}}}',
        "bad_message",
    )
    invalid("json/trailing-data", text(FOCUS) + " {}", "bad_message")
    cases.append(
        case(
            "json/oversize",
            "json",
            False,
            {"repeat": {"byte": 32, "count": 16385}},
            error="message_too_large",
            why="JSON payload cap is 16384 bytes",
        )
    )

    # The revised contract: structured version errors, f64 positions,
    # normalized angles, exact integer syntax, block collision boxes and air.
    valid("error/unsupported-version", ERROR_UNSUPPORTED)
    valid("block_def/custom-boxes", BLOCK_DEF_BOXES)
    valid(
        "state/angle-boundaries",
        at(at(at(copy.deepcopy(STATE), "rot.0", 180.0), "rot.1", 90.0), "rot.2", 180.0),
    )
    valid(
        "player/angle-boundaries",
        at(at(copy.deepcopy(PLAYER), "rot.0", -180.0), "rot.1", -90.0),
    )
    valid("ping/id-wraps", {"t": "ping", "id": 4294967295, "ts": MAX_SAFE})
    valid("welcome/minimal-slot-stride", WELCOME_MINIMAL)

    invalid(
        "error/unsupported-without-range",
        {"t": "error", "code": "unsupported_version", "message": "x"},
        "bad_message",
    )
    invalid(
        "error/range-on-other-code",
        {"t": "error", "code": "busy", "min": 1, "max": 2, "message": "x"},
        "bad_message",
    )
    invalid(
        "error/max-below-min",
        {"t": "error", "code": "unsupported_version", "min": 3, "max": 2, "message": "x"},
        "bad_message",
    )
    invalid("state/yaw-range", at(copy.deepcopy(STATE), "rot.0", 180.5), "bad_message")
    invalid("state/pitch-range", at(copy.deepcopy(STATE), "rot.1", 90.5), "bad_message")
    invalid("player/yaw-range", at(copy.deepcopy(PLAYER), "rot.0", 181.0), "bad_message")
    invalid(
        "block_def/custom-without-boxes",
        at(copy.deepcopy(BLOCK_DEF), "shape", "custom"),
        "bad_message",
    )
    invalid(
        "block_def/boxes-too-many",
        at(copy.deepcopy(BLOCK_DEF), "boxes", [[0.0, 0.0, 0.0, 1.0, 1.0, 1.0]] * 17),
        "message_too_large",
    )
    invalid(
        "block_def/boxes-range",
        at(copy.deepcopy(BLOCK_DEF), "boxes", [[0.0, 0.0, 0.0, 1.5, 1.0, 1.0]]),
        "bad_message",
    )
    invalid(
        "block_def/boxes-order",
        at(copy.deepcopy(BLOCK_DEF), "boxes", [[0.5, 0.0, 0.0, 0.25, 1.0, 1.0]]),
        "bad_message",
    )
    invalid("ping/id-fraction", '{"t":"ping","id":1.0,"ts":1}', "bad_message")
    invalid("ping/ts-exponent", '{"t":"ping","id":1,"ts":1e2}', "bad_message")
    invalid(
        "pointer/x-after-conversion",
        at(copy.deepcopy(POINTER), "x", 1.0000001),
        "bad_message",
    )
    welcome = copy.deepcopy(WELCOME_SHM)
    at(welcome, "frame.slot_stride", 128)
    at(welcome, "frame.size", 128 + 3 * 128)
    invalid("welcome/slot-stride-below-min", welcome, "bad_message")

    ready = copy.deepcopy(READY_TCP)
    ready["mapping"] = None
    invalid("ready/tcp-with-null-mapping", ready, "bad_message", "null is a type error, not an absent field")
    invalid("block_def/null-boxes", at(copy.deepcopy(BLOCK_DEF), "boxes", None), "bad_message")
    invalid(
        "error/null-range",
        {"t": "error", "code": "busy", "min": None, "max": None, "message": "x"},
        "bad_message",
    )

    return cases


# ---------------------------------------------------------------------------
# Records
# ---------------------------------------------------------------------------

RECORD_MAGIC = b"UKMC"


def record(kind, payload, magic=RECORD_MAGIC, flags=0, reserved=0, length=None):
    if length is None:
        length = len(payload)
    return (
        magic
        + bytes([kind, flags])
        + struct.pack("<H", reserved)
        + struct.pack("<I", length)
        + payload
    )


def record_cases():
    focus = text(FOCUS).encode()
    section = section_bytes(kind=0)
    frame = bytes(1024)
    tcp = {"transport": "tcp", "slot_stride": 1024}
    return [
        case(
            "record/json",
            "record",
            True,
            record(1, focus),
            expect={"kind": "json", "payload_hex": focus.hex()},
        ),
        case(
            "record/section",
            "record",
            True,
            record(2, section),
            expect={"kind": "section", "payload_hex": section.hex()},
        ),
        case(
            "record/frame",
            "record",
            True,
            record(3, frame),
            expect={"kind": "frame", "payload_hex": frame.hex()},
            **tcp,
        ),
        case("record/bad-magic", "record", False, record(1, focus, magic=b"UKMX"), error="bad_record"),
        case("record/bad-kind", "record", False, record(5, focus), error="bad_record"),
        case("record/nonzero-flags", "record", False, record(1, focus, flags=1), error="bad_record"),
        case("record/nonzero-reserved", "record", False, record(1, focus, reserved=1), error="bad_record"),
        case("record/json-oversize", "record", False, record(1, b" " * 16385), error="message_too_large"),
        case("record/json-too-short", "record", False, record(1, b" "), error="bad_record"),
        case("record/section-too-short", "record", False, record(2, bytes(19)), error="bad_record"),
        case("record/truncated", "record", False, record(1, focus)[:-1], error="bad_record"),
        case(
            "record/frame-on-shm",
            "record",
            False,
            record(3, frame),
            transport="shm",
            slot_stride=1024,
            error="bad_record",
            why="kind 3 is only valid when the negotiated transport is tcp",
        ),
        case(
            "record/frame-without-stride",
            "record",
            False,
            record(3, frame),
            transport="tcp",
            error="bad_record",
        ),
        case(
            "record/frame-too-short",
            "record",
            False,
            record(3, frame[:-1]),
            transport="tcp",
            slot_stride=1024,
            error="bad_record",
        ),
        case(
            "record/frame-too-long",
            "record",
            False,
            record(3, frame + b"\0"),
            transport="tcp",
            slot_stride=1024,
            error="message_too_large",
        ),
    ]



# ---------------------------------------------------------------------------
# Binary block sections
# ---------------------------------------------------------------------------

SECTION_HEADER = struct.Struct("<IiiiBBH")
PALETTE_CELLS = [index % 2 for index in range(4096)]


def section_bytes(
    world_id=1,
    sx=0,
    sy=0,
    sz=0,
    kind=0,
    block_id=7,
    palette=(3, 5),
    cells=None,
    flags=0,
    reserved=0,
    palette_reserved=0,
    palette_count=None,
):
    if cells is None:
        cells = PALETTE_CELLS
    head = SECTION_HEADER.pack(world_id, sx, sy, sz, kind, flags, reserved)
    if kind == 0:
        return head
    if kind == 1:
        return head + struct.pack("<I", block_id)
    if kind == 2:
        count = len(palette) if palette_count is None else palette_count
        body = struct.pack("<H", count) + struct.pack("<H", palette_reserved)
        body += b"".join(struct.pack("<I", entry) for entry in palette)
        body += b"".join(struct.pack("<H", cell) for cell in cells)
        return head + body
    return head + bytes(16)


def section_cases():
    empty = section_bytes(world_id=1, sx=-1, sy=2, sz=-3, kind=0)
    uniform = section_bytes(world_id=2, sx=1, sy=-2, sz=3, kind=1, block_id=9)
    uniform_air = section_bytes(world_id=2, kind=1, block_id=0)
    palette = section_bytes(world_id=3, kind=2, palette=(3, 5))
    palette_air = section_bytes(world_id=3, kind=2, palette=(0, 5))
    cases = [
        case("section/empty", "section", True, empty),
        case("section/uniform", "section", True, uniform),
        case("section/uniform-air", "section", True, uniform_air),
        case("section/palette", "section", True, palette),
        case("section/palette-with-air", "section", True, palette_air),
    ]

    def invalid(name, payload, why=""):
        cases.append(case(name, "section", False, payload, error="bad_message", why=why))

    broken = bytearray(empty)
    broken.append(0)
    invalid("section/empty-extra-byte", bytes(broken))
    broken = bytearray(empty)
    broken[17] = 1
    invalid("section/flags", bytes(broken))
    broken = bytearray(empty)
    broken[18] = 1
    invalid("section/reserved", bytes(broken))
    broken = bytearray(empty)
    broken[16] = 3
    invalid("section/unknown-kind", bytes(broken))
    broken = bytearray(empty)
    broken[0:4] = struct.pack("<I", 0)
    invalid("section/world-id-zero", bytes(broken))
    invalid("section/palette-count-zero", section_bytes(kind=2, palette_count=0))
    invalid(
        "section/palette-count-high",
        section_bytes(kind=2, palette=(1,), palette_count=2),
    )
    invalid("section/palette-reserved", section_bytes(kind=2, palette_reserved=1))
    invalid("section/palette-duplicate", section_bytes(kind=2, palette=(4, 4)))
    invalid("section/palette-two-airs", section_bytes(kind=2, palette=(0, 0)))
    invalid(
        "section/palette-cell-high",
        section_bytes(kind=2, palette=(4,), cells=[1] * 4096),
    )
    invalid("section/palette-truncated", palette[:-1])
    return cases



# ---------------------------------------------------------------------------
# Frame slots
# ---------------------------------------------------------------------------

FRAME_HEADER = struct.Struct("<8sHHBBHQQ")
PLANE = struct.Struct("<IIIIIBBBBII")


def plane(
    offset=128,
    width=2,
    height=2,
    fmt=1,
    purpose=1,
    origin=0,
    color_space=0,
    flags=0,
    reserved=0,
    stride=None,
    byte_length=None,
):
    bpp = 4 if fmt == 1 else 1
    if stride is None:
        stride = (width * bpp + 3) // 4 * 4
    if byte_length is None:
        byte_length = stride * height
    return PLANE.pack(
        offset,
        byte_length,
        width,
        height,
        stride,
        fmt,
        origin,
        color_space,
        purpose,
        flags,
        reserved,
    )


def frame_header(
    frame_id=1,
    planes=(),
    plane_count=None,
    magic=b"UKMCFR01",
    version=1,
    header_size=128,
    flags=0,
    reserved=0,
    reserved2=0,
):
    count = len(planes) if plane_count is None else plane_count
    body = b"".join(planes) + bytes(32) * (3 - len(planes))
    return FRAME_HEADER.pack(
        magic, version, header_size, count, flags, reserved, frame_id, reserved2
    ) + body


def slot(header, stride=1024):
    assert len(header) == 128
    return header + bytes(stride - 128)


LIMITS = {"width_max": 8, "height_max": 8, "max_planes": 3, "slot_stride": 1024}


def frame_cases():
    limits = {"width_max": 4, "height_max": 2, "max_planes": 3, "slot_stride": 1024}
    color = plane(offset=128, width=4, height=2)
    stain = plane(offset=160, width=4, height=2, fmt=2, purpose=2)
    oil = plane(offset=168, width=4, height=2, purpose=3)
    cases = [
        case(
            "slot/one-color-plane",
            "slot",
            True,
            slot(frame_header(planes=(color,))),
            limits=limits,
            expect={"frame_id": 1, "plane_count": 1, "color_width": 4, "color_height": 2},
        ),
        case(
            "slot/three-planes",
            "slot",
            True,
            slot(frame_header(frame_id=9, planes=(color, stain, oil))),
            limits=limits,
            expect={"frame_id": 9, "plane_count": 3},
        ),
        case(
            "slot/bottom-left",
            "slot",
            True,
            slot(frame_header(planes=(plane(offset=128, width=4, height=2, origin=1),))),
            limits=limits,
        ),
    ]

    def invalid(name, payload, why="", limits=limits):
        cases.append(
            case(
                name,
                "slot",
                False,
                payload,
                limits=limits,
                error="frame_invalid",
                why=why,
            )
        )

    invalid("slot/bad-magic", slot(frame_header(planes=(color,), magic=b"UKMCFR02")))
    invalid("slot/version", slot(frame_header(planes=(color,), version=2)))
    invalid("slot/header-size", slot(frame_header(planes=(color,), header_size=127)))
    invalid("slot/flags", slot(frame_header(planes=(color,), flags=1)))
    invalid("slot/reserved", slot(frame_header(planes=(color,), reserved=1)))
    invalid("slot/reserved2", slot(frame_header(planes=(color,), reserved2=1)))
    invalid("slot/frame-id-zero", slot(frame_header(frame_id=0, planes=(color,))))
    invalid("slot/plane-count-zero", slot(frame_header(planes=(), plane_count=0)))
    invalid(
        "slot/plane-count-high",
        slot(frame_header(planes=(color,), plane_count=4)),
    )
    invalid(
        "slot/plane-count-above-max",
        slot(frame_header(planes=(color, stain))),
        limits={"width_max": 4, "height_max": 2, "max_planes": 1, "slot_stride": 1024},
    )
    invalid(
        "slot/unused-descriptor",
        slot(frame_header(planes=(color,))[:-64] + bytes([1]) + bytes(31) + bytes(32)),
    )
    invalid("slot/no-color-plane", slot(frame_header(planes=(stain,))))
    invalid(
        "slot/duplicate-purpose",
        slot(frame_header(planes=(color, plane(offset=160, width=4, height=2, purpose=1)))),
    )
    invalid("slot/offset-low", slot(frame_header(planes=(plane(offset=127, width=4, height=2),))))
    invalid("slot/offset-unaligned", slot(frame_header(planes=(plane(offset=129, width=4, height=2),))))
    invalid("slot/stride", slot(frame_header(planes=(plane(offset=128, width=4, height=2, stride=4),))))
    invalid(
        "slot/byte-length",
        slot(frame_header(planes=(plane(offset=128, width=4, height=2, byte_length=31),))),
    )
    invalid(
        "slot/width-differs",
        slot(frame_header(planes=(plane(offset=128, width=3, height=2),))),
    )
    invalid(
        "slot/height-differs",
        slot(frame_header(planes=(plane(offset=128, width=4, height=1),))),
    )
    invalid(
        "slot/width-over-1024",
        slot(frame_header(planes=(plane(offset=128, width=1025, height=1),))),
        limits={"width_max": 1024, "height_max": 2, "max_planes": 3, "slot_stride": 1024},
    )
    invalid("slot/linear-color-space", slot(frame_header(planes=(plane(offset=128, width=4, height=2, color_space=1),))))
    invalid("slot/r8-color", slot(frame_header(planes=(plane(offset=128, width=4, height=2, fmt=2, purpose=1),))))
    invalid(
        "slot/rgba-stain",
        slot(frame_header(planes=(color, plane(offset=160, width=4, height=2, fmt=1, purpose=2)))),
    )
    invalid(
        "slot/outside-slot",
        slot(frame_header(planes=(plane(offset=1000, width=4, height=2),))),
    )
    invalid(
        "slot/offset-overflow",
        slot(frame_header(planes=(plane(offset=0xFFFFFFF0, width=4, height=2),))),
    )
    invalid(
        "slot/overlap",
        slot(frame_header(planes=(color, plane(offset=136, width=4, height=2, purpose=3)))),
    )
    invalid("slot/plane-flags", slot(frame_header(planes=(plane(offset=128, width=4, height=2, flags=2),))))
    invalid(
        "slot/plane-flags-r8",
        slot(frame_header(planes=(stain, plane(offset=160, width=4, height=2, fmt=2, purpose=2, flags=1)))),
    )
    invalid("slot/plane-reserved", slot(frame_header(planes=(plane(offset=128, width=4, height=2, reserved=1),))))
    invalid(
        "slot/stride-below-min",
        slot(frame_header(planes=(plane(offset=128, width=1, height=1),)), stride=128),
        limits={"width_max": 1, "height_max": 1, "max_planes": 3, "slot_stride": 128},
    )
    return cases



# ---------------------------------------------------------------------------
# Segment header and mailbox
# ---------------------------------------------------------------------------

SEGMENT = struct.Struct("<8sHHIIIIIQ16sQ")


def segment_bytes(
    magic=b"UKMCSEG1",
    version=1,
    header_size=64,
    endian=0x01020304,
    layout=1,
    slot_count=3,
    slot_header_size=128,
    slot_stride=1024,
    segment_size=None,
    session=bytes(range(16)),
    reserved=0,
):
    if segment_size is None:
        segment_size = 128 + 3 * slot_stride
    return SEGMENT.pack(
        magic,
        version,
        header_size,
        endian,
        layout,
        slot_count,
        slot_header_size,
        slot_stride,
        segment_size,
        session,
        reserved,
    )


def segment_cases():
    good = segment_bytes()
    cases = [case("segment/valid", "segment_header", True, good)]

    def invalid(name, payload, why=""):
        cases.append(case(name, "segment_header", False, payload, error="frame_invalid", why=why))

    invalid("segment/bad-magic", segment_bytes(magic=b"UKMCSEG2"))
    invalid("segment/version", segment_bytes(version=2))
    invalid("segment/header-size", segment_bytes(header_size=63))
    invalid("segment/endian", segment_bytes(endian=0x04030201))
    invalid("segment/layout", segment_bytes(layout=2))
    invalid("segment/slot-count", segment_bytes(slot_count=2))
    invalid("segment/slot-header", segment_bytes(slot_header_size=127))
    invalid("segment/stride-units", segment_bytes(slot_stride=1000))
    invalid("segment/stride-range", segment_bytes(slot_stride=64, segment_size=128 + 3 * 64))
    invalid("segment/size", segment_bytes(segment_size=1))
    invalid("segment/reserved", segment_bytes(reserved=1))
    return cases


def segment_prefix_cases():
    stride = 1024
    session = SESSION
    size = 128 + 3 * stride
    header = segment_bytes(slot_stride=stride, session=bytes.fromhex(session))

    def prefix():
        return header + struct.pack("<I", 0) + bytes(60)

    expected = {"session": session, "slot_stride": stride, "segment_size": size}
    cases = [case("segment/prefix-valid", "segment_prefix", True, prefix(), **expected)]

    def invalid(name, payload, why="", **overrides):
        fields = {**expected, **overrides}
        cases.append(
            case(name, "segment_prefix", False, payload, error="frame_invalid", why=why, **fields)
        )

    broken = bytearray(prefix())
    broken[100] = 1
    invalid("segment/prefix-reserved-bytes", bytes(broken))
    broken = bytearray(prefix())
    broken[64] = 1 << 5
    invalid("segment/prefix-mailbox-bits", bytes(broken))
    invalid("segment/prefix-session", prefix(), session="f" * 32)
    invalid("segment/prefix-stride", prefix(), slot_stride=704)
    invalid("segment/prefix-size", prefix(), segment_size=999)
    return cases


def mailbox_cases():
    cases = [
        case(
            "mailbox/initial",
            "mailbox",
            True,
            struct.pack("<I", 0),
            expect={"front": 0, "back": 0, "new": False},
        ),
        case(
            "mailbox/taken",
            "mailbox",
            True,
            struct.pack("<I", 0b0110),  # front 2, back 1
            expect={"front": 2, "back": 1, "new": False},
        ),
        case(
            "mailbox/published",
            "mailbox",
            True,
            struct.pack("<I", 0b01_0110),  # front 2, back 1, NEW
            expect={"front": 2, "back": 1, "new": True},
        ),
        case(
            "mailbox/front-three",
            "mailbox",
            False,
            struct.pack("<I", 0b11),
            error="frame_invalid",
        ),
        case(
            "mailbox/back-three",
            "mailbox",
            False,
            struct.pack("<I", 0b1100),
            error="frame_invalid",
        ),
        case(
            "mailbox/reserved",
            "mailbox",
            False,
            struct.pack("<I", 1 << 5),
            error="frame_invalid",
        ),
    ]
    return cases


# ---------------------------------------------------------------------------
# Rendezvous file
# ---------------------------------------------------------------------------

RENDEZVOUS = {
    "magic": "UKMC",
    "version": 1,
    "protocol_min": 1,
    "protocol_max": 1,
    "session": SESSION,
    "port": 32123,
    "token": TOKEN,
    "pid": 1234,
}


def rendezvous_cases():
    cases = [case("rendezvous/valid", "rendezvous", True, text(RENDEZVOUS))]

    def invalid(name, value, why=""):
        payload = value if isinstance(value, str) else text(value)
        cases.append(case(name, "rendezvous", False, payload, error="bad_message", why=why))

    invalid("rendezvous/magic", at(copy.deepcopy(RENDEZVOUS), "magic", "NOPE"))
    invalid("rendezvous/version", at(copy.deepcopy(RENDEZVOUS), "version", 2))
    invalid("rendezvous/range", at(at(copy.deepcopy(RENDEZVOUS), "protocol_min", 3), "protocol_max", 2))
    invalid("rendezvous/session", at(copy.deepcopy(RENDEZVOUS), "session", SESSION.upper()))
    invalid("rendezvous/port", at(copy.deepcopy(RENDEZVOUS), "port", 0))
    invalid("rendezvous/pid", at(copy.deepcopy(RENDEZVOUS), "pid", 0))
    invalid(
        "rendezvous/duplicate-key",
        '{"magic":"UKMC","magic":"UKMC","version":1,"protocol_min":1,"protocol_max":1,'
        '"session":"' + SESSION + '","port":1,"token":"' + TOKEN + '","pid":1}',
    )
    return cases


# ---------------------------------------------------------------------------
# Version negotiation
# ---------------------------------------------------------------------------


def version_cases():
    return [
        case("version/one", "version", True, range=(1, 1), peer=(1, 1), expect={"negotiated": 1}),
        case("version/highest", "version", True, range=(1, 3), peer=(2, 5), expect={"negotiated": 3}),
        case("version/disjoint", "version", True, range=(1, 2), peer=(3, 4), expect={"negotiated": None}),
        case("version/zero", "version", False, range=(0, 1), peer=(1, 1), error="unsupported_version"),
        case("version/empty", "version", False, range=(2, 1), peer=(1, 1), error="unsupported_version"),
        case("version/peer-empty", "version", False, range=(1, 1), peer=(5, 4), error="unsupported_version"),
    ]


def main():
    write("json_messages.json", json_cases())
    write("records.json", record_cases())
    write("sections.json", section_cases())
    write("frames.json", frame_cases())
    write(
        "segment.json",
        segment_cases() + segment_prefix_cases() + mailbox_cases(),
    )
    write("rendezvous.json", rendezvous_cases())
    write("versions.json", version_cases())


if __name__ == "__main__":
    main()
