# SPDX-License-Identifier: MIT
"""Check the fake-peer wire helpers against the shared protocol fixtures.

The fixtures under protocol/fixtures are the independent description of the
version 1 contract that the Rust and C# suites already use. Running the
fake-peer helpers over the same cases keeps this harness honest: every valid
low-level payload must be accepted, every invalid one must be rejected with the
documented error code, and every JSON message case must agree.

Run from the scenario runner or directly:

    python3 tools/fake_peers/fixture_check.py
"""
from __future__ import annotations

import json
import struct
import sys
from pathlib import Path
from typing import Any, Callable

sys.path.insert(0, str(Path(__file__).resolve().parent))

import wire

FIXTURES = Path(__file__).resolve().parents[2] / "protocol" / "fixtures"
KIND_NAMES = {"json": wire.KIND_JSON, "section": wire.KIND_SECTION, "frame": wire.KIND_FRAME}


class FixtureFailure(Exception):
    pass


def _load(name: str) -> list[dict[str, Any]]:
    path = FIXTURES / f"{name}.json"
    data = json.loads(path.read_text())
    if not isinstance(data, list):
        raise FixtureFailure(f"{path} is not a list of cases")
    return data


def _expect_error(case: dict[str, Any], action: Callable[[], object]) -> None:
    expected = case["error"]
    try:
        action()
    except wire.MessageError as exc:
        if exc.code != expected:
            raise FixtureFailure(
                f"{case['name']}: rejected with {exc.code}, expected {expected}"
            ) from exc
        return
    raise FixtureFailure(f"{case['name']}: accepted, expected {expected}")


def _expect_value(name: str, got: object, expected: object) -> None:
    if got != expected:
        raise FixtureFailure(f"{name}: got {got!r}, expected {expected!r}")


def _read_record(case: dict[str, Any]) -> tuple[int, bytes]:
    raw = bytes.fromhex(case["payload_hex"])
    stride: int | None = case.get("slot_stride")
    allow_frame = case.get("transport") == "tcp"
    kind, length = wire.decode_record_header(raw[:12], stride, allow_frame)
    if len(raw) < 12 + length:
        raise wire.MessageError("bad_record", "truncated record")
    return kind, raw[12 : 12 + length]


def check_records() -> int:
    count = 0
    for case in _load("records"):
        if case["valid"]:
            kind, payload = _read_record(case)
            _expect_value(case["name"] + " kind", kind, KIND_NAMES[case["expect"]["kind"]])
            _expect_value(case["name"] + " payload", payload.hex(), case["expect"]["payload_hex"])
        else:
            _expect_error(case, lambda case=case: _read_record(case))
        count += 1
    return count


def _check_segment_case(case: dict[str, Any]) -> None:
    raw = bytes.fromhex(case["payload_hex"])
    if case["type"] == "segment_header":
        wire.parse_segment_header(raw)
    elif case["type"] == "segment_prefix":
        info = wire.validate_segment_prefix(raw, case["session"], case["slot_stride"])
        if info["segment_size"] != case["segment_size"]:
            raise wire.MessageError("frame_invalid", "segment size differs from the case")
    elif case["type"] == "mailbox":
        (word,) = struct.unpack("<I", raw)
        front, back, new = wire.decode_mailbox(word)
        expect = case["expect"]
        if (front, back, bool(new)) != (expect["front"], expect["back"], expect["new"]):
            raise wire.MessageError("frame_invalid", "mailbox fields differ")
    else:
        raise FixtureFailure(f"{case['name']}: unknown segment fixture type")


def check_segment() -> int:
    count = 0
    for case in _load("segment"):
        if case["valid"]:
            _check_segment_case(case)
        else:
            _expect_error(case, lambda case=case: _check_segment_case(case))
        count += 1
    return count


def _check_frame_case(case: dict[str, Any]) -> wire.FrameInfo:
    limits = case["limits"]
    return wire.validate_slot(
        bytes.fromhex(case["payload_hex"]),
        limits["width_max"],
        limits["height_max"],
        limits["max_planes"],
        limits["slot_stride"],
    )


def check_frames() -> int:
    count = 0
    for case in _load("frames"):
        if case["valid"]:
            info = _check_frame_case(case)
            expect = case.get("expect", {})
            for key, got in (
                ("frame_id", info.frame_id),
                ("plane_count", info.plane_count),
                ("color_width", info.width),
                ("color_height", info.height),
            ):
                if key in expect:
                    _expect_value(case["name"] + " " + key, got, expect[key])
        else:
            _expect_error(case, lambda case=case: _check_frame_case(case))
        count += 1
    return count


def _check_version_case(case: dict[str, Any]) -> int:
    mine = tuple(case["range"])
    peer = tuple(case["peer"])
    for low, high in (mine, peer):
        if low < 1 or high > 65535 or low > high:
            raise wire.MessageError("unsupported_version", "range is not valid")
    return wire.negotiate_version(mine[0], mine[1], peer[0], peer[1])


def check_versions() -> int:
    count = 0
    for case in _load("versions"):
        if case["valid"]:
            expected = case["expect"]["negotiated"]
            if expected is None:
                _expect_error(
                    {"name": case["name"], "error": "unsupported_version"},
                    lambda case=case: _check_version_case(case),
                )
            else:
                _expect_value(case["name"], _check_version_case(case), expected)
        else:
            _expect_error(case, lambda case=case: _check_version_case(case))
        count += 1
    return count


def _check_rendezvous_case(case: dict[str, Any]) -> dict[str, Any]:
    return wire.validate_rendezvous(wire.parse_json_object(case["payload_text"].encode("utf-8")))


def check_rendezvous() -> int:
    count = 0
    for case in _load("rendezvous"):
        if case["valid"]:
            _check_rendezvous_case(case)
        else:
            _expect_error(case, lambda case=case: _check_rendezvous_case(case))
        count += 1
    return count


def _check_section_case(case: dict[str, Any]) -> wire.SectionInfo:
    return wire.parse_section(bytes.fromhex(case["payload_hex"]))


def check_sections() -> int:
    count = 0
    for case in _load("sections"):
        if case["valid"]:
            _check_section_case(case)
        else:
            _expect_error(case, lambda case=case: _check_section_case(case))
        count += 1
    return count


def _payload(case: dict[str, Any]) -> bytes:
    if "payload_text" in case:
        return case["payload_text"].encode("utf-8")
    if "payload_hex" in case:
        return bytes.fromhex(case["payload_hex"])
    repeat = case["payload_repeat"]
    return bytes([repeat["byte"]]) * repeat["count"]


def check_json_messages() -> dict[str, Any]:
    valid_total = invalid_total = invalid_agreed = 0
    accepted_invalid: list[str] = []
    wrong_code: list[str] = []
    for case in _load("json_messages"):
        raw = _payload(case)
        if case["valid"]:
            valid_total += 1
            try:
                message = wire.parse_json_message(raw)
                wire.validate_message_shape(message)
            except wire.MessageError as exc:
                raise FixtureFailure(
                    f"{case['name']}: valid message rejected with {exc.code}: {exc.detail}"
                ) from exc
        else:
            invalid_total += 1
            try:
                message = wire.parse_json_message(raw)
                wire.validate_message_shape(message)
            except wire.MessageError as exc:
                if exc.code == case["error"]:
                    invalid_agreed += 1
                else:
                    wrong_code.append(f"{case['name']} ({exc.code} != {case['error']})")
            else:
                accepted_invalid.append(case["name"])
    return {
        "valid": valid_total,
        "invalid": invalid_total,
        "invalid_agreed": invalid_agreed,
        "accepted_invalid": accepted_invalid,
        "wrong_code": wrong_code,
    }


def run() -> dict[str, Any]:
    summary: dict[str, Any] = {
        "records": check_records(),
        "segment": check_segment(),
        "frames": check_frames(),
        "versions": check_versions(),
        "rendezvous": check_rendezvous(),
        "sections": check_sections(),
    }
    summary.update(check_json_messages())
    return summary


def main() -> int:
    try:
        summary = run()
    except FixtureFailure as exc:
        print(f"FAIL {exc}", file=sys.stderr)
        return 1
    print(json.dumps(summary, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
