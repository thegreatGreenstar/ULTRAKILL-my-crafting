#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Fake ULTRAKILL plugin peer: control client and frame producer.

It discovers the session through the rendezvous file, connects to the fake
Horizon mod, performs the handshake, handles every mod-to-plugin message,
sends test state and HUD snapshots and publishes generated frames into the
shared mailbox or as TCP frame records. ``--fault`` injects one malformed
step so the mod's rejection path can be tested.

Usage example:

    python3 tools/fake_peers/fake_ultrakill.py --runtime-dir /tmp/ukmc-fake
"""
from __future__ import annotations

import argparse
import json
import mmap
import os
import socket
import struct
import sys
import time
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))

import runtime
import wire
import physics
from runtime import Mailbox, PeerError
from wire import MessageError, RecordStream

HANDSHAKE_TIMEOUT = 5.0

PRE_HELLO_FAULTS = frozenset(
    {"record-magic", "record-flags", "record-reserved", "record-kind", "record-oversize", "bad-json"}
)
HELLO_FAULTS = frozenset({"hello-side", "hello-range"})
READY_FAULTS = frozenset({"ready-session", "missing-mapping", "mapping-on-tcp"})
SESSION_FAULTS = frozenset({"frame-on-shm"})
ALL_FAULTS = PRE_HELLO_FAULTS | HELLO_FAULTS | READY_FAULTS | SESSION_FAULTS


def log(message: str) -> None:
    print(f"[fake-ultrakill] {message}", file=sys.stderr, flush=True)


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Fake ULTRAKILL plugin peer")
    parser.add_argument("--runtime-dir", required=True)
    parser.add_argument("--transport", choices=("shm", "tcp"), default="shm")
    parser.add_argument("--frames", type=int, default=5)
    parser.add_argument("--frame-gap", type=int, default=1)
    parser.add_argument("--plane-set", choices=("color", "stain", "all"), default="color")
    parser.add_argument("--origin", type=int, choices=(0, 1), default=0)
    parser.add_argument("--premultiplied", action="store_true")
    parser.add_argument("--token-override", default=None)
    parser.add_argument("--protocol-min", type=int, default=wire.PROTOCOL_VERSION)
    parser.add_argument("--protocol-max", type=int, default=wire.PROTOCOL_VERSION)
    parser.add_argument("--mapping-dev-override", default=None)
    parser.add_argument("--mapping-ino-override", default=None)
    parser.add_argument("--mapping-size-override", type=int, default=None)
    parser.add_argument("--fault", choices=sorted(ALL_FAULTS), default=None)
    parser.add_argument("--expect-error", default=None)
    parser.add_argument("--physics", choices=("none", "drop"), default="none")
    parser.add_argument("--discovery-timeout", type=float, default=10.0)
    parser.add_argument("--pace", choices=("on", "off"), default="on")
    return parser.parse_args(argv)


class FakeUltrakill:
    def __init__(self, args: argparse.Namespace) -> None:
        self.args: argparse.Namespace = args
        self.summary: dict[str, Any] = {
            "role": "fake-ultrakill",
            "status": "FAIL",
            "transport": args.transport,
            "frames_sent": 0,
            "last_frame_id": 0,
            "switch_acks": 0,
            "pongs": 0,
            "rejected": None,
            "sections_loaded": 0,
            "sections_unloaded": 0,
            "worlds": 0,
            "inputs": 0,
            "input_resets": 0,
            "mode_changes": 0,
            "planes": 0,
            "origin": args.origin,
            "premultiplied": args.premultiplied,
            "messages": {},
            "physics": {},
        }
        self.rendezvous: dict[str, Any] | None = None
        self.sock: socket.socket | None = None
        self.stream: RecordStream | None = None
        self.frame_fd: int | None = None
        self.mapping: mmap.mmap | None = None
        self.mailbox: Mailbox | None = None
        self.slot_stride: int | None = None
        self.width: int | None = None
        self.height: int | None = None
        self.max_planes: int | None = None
        self.world_id: int | None = None
        self.world_min_y: int = -64
        self.world_max_y: int = 320
        self.block_ids: dict[int, dict[str, Any]] = {}
        self.sections: dict[tuple[int, int, int], wire.SectionInfo] = {}
        self.mode: str = "steve"
        self.frame_id: int = 0
        self.link_closed: bool = False

    @property
    def plane_purposes(self) -> tuple[int, ...]:
        return {
            "color": (wire.PURPOSE_COLOR,),
            "stain": (wire.PURPOSE_COLOR, wire.PURPOSE_STAIN),
            "all": (wire.PURPOSE_COLOR, wire.PURPOSE_STAIN, wire.PURPOSE_OIL),
        }[self.args.plane_set]

    def count(self, kind: str) -> None:
        self.summary["messages"][kind] = self.summary["messages"].get(kind, 0) + 1

    def discover(self) -> dict[str, Any]:
        path = os.path.join(self.args.runtime_dir, "rendezvous.json")
        deadline = time.monotonic() + self.args.discovery_timeout
        while True:
            try:
                return runtime.read_rendezvous(path)
            except FileNotFoundError:
                if time.monotonic() >= deadline:
                    raise PeerError("discovery", f"no rendezvous file at {path}")
                time.sleep(0.05)

    def send_json(self, obj: dict[str, Any]) -> None:
        sock = self.sock
        assert sock is not None
        wire.send_record(sock, wire.KIND_JSON, wire.encode_json(obj))
        log(f"-> {obj['t']}")

    def read_json(self, timeout: float = HANDSHAKE_TIMEOUT) -> dict[str, Any]:
        stream = self.stream
        assert stream is not None
        record = stream.read(timeout)
        if record is None:
            raise PeerError("timeout", "no record from the mod")
        if record.kind != wire.KIND_JSON:
            raise MessageError("bad_record", f"expected a JSON record, got kind {record.kind}")
        return wire.parse_json_message(record.payload)

    def run(self) -> int:
        try:
            rendezvous = self.discover()
            self.rendezvous = rendezvous
            log(f"rendezvous session={rendezvous['session']} port={rendezvous['port']}")
            self.sock = socket.create_connection(
                ("127.0.0.1", rendezvous["port"]), timeout=HANDSHAKE_TIMEOUT
            )
            self.stream = RecordStream(self.sock)
            fault = self.args.fault
            if fault in PRE_HELLO_FAULTS:
                self.send_bad_record(fault)
                return self.handle_error(self.read_json())
            token = self.args.token_override or rendezvous["token"]
            hello = wire.hello_message(
                token,
                self.args.transport,
                os.getpid(),
                self.args.protocol_min,
                self.args.protocol_max,
            )
            if fault == "hello-side":
                hello["side"] = "horizon"
            elif fault == "hello-range":
                hello["protocol_min"] = 3
                hello["protocol_max"] = 2
            self.send_json(hello)
            welcome = self.read_json()
            kind = wire.type_of(welcome)
            if kind == "error":
                return self.handle_error(welcome)
            if kind != "welcome":
                raise MessageError("handshake_failed", f"expected welcome, got {kind}")
            info = wire.validate_welcome(
                welcome,
                rendezvous["session"],
                self.args.transport,
                self.args.protocol_min,
                self.args.protocol_max,
            )
            self.count("welcome")
            self.slot_stride = info["slot_stride"]
            self.width = info["width"]
            self.height = info["height"]
            self.max_planes = info["max_planes"]
            self.stream.reset_context(self.slot_stride, allow_frame=(self.args.transport == "tcp"))

            mapping = None
            if self.args.transport == "shm":
                frame_path = os.path.join(self.args.runtime_dir, info["file"])
                self.frame_fd = runtime.open_frame_file(frame_path, info["size"])
                st = os.fstat(self.frame_fd)
                self.mapping = runtime.map_frame(self.frame_fd, info["size"])
                runtime.check_segment_prefix(
                    self.mapping, rendezvous["session"], self.slot_stride
                )
                self.mailbox = Mailbox(self.mapping, self.frame_fd)
                self.mailbox.check_reserved()
                mapping = {
                    "dev": self.args.mapping_dev_override or str(st.st_dev),
                    "ino": self.args.mapping_ino_override or str(st.st_ino),
                    "size": self.args.mapping_size_override or info["size"],
                }
                log(f"mapped {info['file']} size={info['size']} slot_stride={self.slot_stride}")
            ready = wire.ready_message(rendezvous["session"], self.args.transport, mapping)
            if fault == "ready-session":
                ready["session"] = "0" * 32
            elif fault == "missing-mapping":
                ready.pop("mapping", None)
            elif fault == "mapping-on-tcp":
                ready["mapping"] = {"dev": "0", "ino": "0", "size": 1}
            self.send_json(ready)
            ack = self.read_json()
            kind = wire.type_of(ack)
            if kind == "error":
                return self.handle_error(ack)
            if kind != "ready_ack":
                raise MessageError("handshake_failed", f"expected ready_ack, got {kind}")
            wire.validate_ready_ack(ack, rendezvous["session"])
            self.count("ready_ack")
            if fault == "frame-on-shm":
                assert self.slot_stride is not None and self.width is not None
                assert self.height is not None and self.sock is not None
                stream = self.stream
                assert stream is not None
                image = wire.build_slot(1, self.width, self.height, self.slot_stride)
                wire.send_record(self.sock, wire.KIND_FRAME, image)
                while True:
                    record = stream.read(HANDSHAKE_TIMEOUT)
                    if record is None or record.kind != wire.KIND_JSON:
                        raise PeerError("timeout", "no error after the bad frame record")
                    message = wire.parse_json_message(record.payload)
                    if wire.type_of(message) == "error":
                        return self.handle_error(message)
            log("handshake complete")
            self.run_session()
            self.summary["status"] = "PASS"
            return 0
        except (PeerError, MessageError) as exc:
            self.summary["error"] = str(exc)
            log(f"FAIL {exc}")
            return 1
        finally:
            self.cleanup()
            runtime.dump_summary(self.summary)

    def send_bad_record(self, fault: str) -> None:
        sock = self.sock
        assert sock is not None
        magic = wire.RECORD_MAGIC
        kind, flags, reserved, length = wire.KIND_JSON, 0, 0, 2
        payload = b"{}"
        if fault == "record-magic":
            magic = b"BAD!"
        elif fault == "record-flags":
            flags = 1
        elif fault == "record-reserved":
            reserved = 1
        elif fault == "record-kind":
            kind = 9
        elif fault == "record-oversize":
            length = wire.MAX_JSON_PAYLOAD + 1
            payload = b""
        elif fault == "bad-json":
            length = 5
            payload = b"{nope"
        else:
            raise PeerError("fault", f"unknown pre-hello fault {fault}")
        sock.sendall(magic + struct.pack("<BBHI", kind, flags, reserved, length) + payload)
        log(f"sent malformed record for fault {fault}")

    def handle_error(self, message: dict[str, Any]) -> int:
        info = wire.validate_error(message)
        self.count("error")
        self.summary["rejected"] = info["code"]
        if self.args.expect_error == info["code"]:
            log(f"mod rejected the link with {info['code']} as expected")
            self.summary["status"] = "PASS"
            return 0
        raise PeerError("peer_error", f"mod reported {info['code']}: {message.get('message', '')}")

    def run_session(self) -> None:
        a = self.args
        deadline = time.monotonic() + HANDSHAKE_TIMEOUT
        while self.world_id is None and not self.link_closed:
            if time.monotonic() > deadline:
                raise PeerError("world", "mod never opened a world")
            self.drain(0.1)
        if a.physics == "drop":
            self.run_drop_physics()
        state_seq = 0
        hud_seq = 0
        for _ in range(a.frames):
            self.drain(0.01)
            if self.link_closed:
                break
            state_seq += 1
            hud_seq += 1
            self.send_json(wire.state_message(state_seq, self.world_id or 1, "v1"))
            self.send_json(wire.hud_message(hud_seq, True))
            self.send_frame()
            if a.pace == "on" and self.mailbox is not None:
                if not self.mailbox.wait_new_clear(5.0):
                    raise PeerError("pace", "consumer did not take a frame in time")
        self.drain(0.05)
        self.send_json(wire.bye_message())
        log(f"sent {self.summary['frames_sent']} frames, last frame id {self.frame_id}")

    def drain(self, timeout: float) -> None:
        stream = self.stream
        assert stream is not None
        record = stream.read(timeout)
        while record is not None:
            self.handle_record(record)
            if self.link_closed:
                return
            record = stream.read(0.001)

    def run_drop_physics(self) -> None:
        """Drop a foot onto the received block faces, naive and swept."""
        deadline = time.monotonic() + HANDSHAKE_TIMEOUT
        while not self.sections:
            if time.monotonic() > deadline:
                raise PeerError("physics", "no section arrived to drop onto")
            self.drain(0.1)
        faces = physics.top_faces(self.solid_cells())
        if not faces:
            raise PeerError("physics", "the received world has no top faces")
        top = max(face.y for face in faces)
        results: dict[str, Any] = {}
        for name, start, velocity in (
            ("walk", top + 2.0, 0.0),
            ("slam", top + 5.0, -100.0),
        ):
            naive = physics.drop(start, velocity, faces, 1.0, 1.0, swept=False)
            swept = physics.drop(start, velocity, faces, 1.0, 1.0, swept=True)
            results[name] = {
                "naive_landed": naive.landed,
                "naive_tunneled": naive.tunneled,
                "swept_landed": swept.landed,
                "swept_tunneled": swept.tunneled,
                "swept_rest_y": swept.rest_y,
            }
        walls = physics.x_walls(self.solid_cells())
        naive_slide = physics.slide(28.5, 100.0, walls, 3.0, 1.0, 0.5, swept=False)
        swept_slide = physics.slide(28.5, 100.0, walls, 3.0, 1.0, 0.5, swept=True)
        results["wall"] = {
            "naive_tunneled": naive_slide.tunneled,
            "swept_stopped": swept_slide.stopped,
            "swept_rest_x": swept_slide.rest_x,
        }
        self.summary["physics"] = results
        log(f"physics drop: {json.dumps(results, sort_keys=True)}")

    def solid_cells(self) -> set[tuple[int, int, int]]:
        """Every received non-air cell as a block coordinate."""
        cells: set[tuple[int, int, int]] = set()
        for (sx, sy, sz), info in self.sections.items():
            for index in range(4096):
                block_id = self.cell_block(info, index)
                if block_id == 0:
                    continue
                if self.block_ids.get(block_id, {}).get("shape") == "empty":
                    continue
                cells.add(
                    (
                        sx * 16 + (index & 15),
                        sy * 16 + (index >> 8),
                        sz * 16 + ((index >> 4) & 15),
                    )
                )
        return cells

    @staticmethod
    def cell_block(info: wire.SectionInfo, index: int) -> int:
        """The block id at one cell index of a parsed section."""
        if info.kind == 0:
            return 0
        if info.kind == 1:
            return info.block_id or 0
        return info.palette[info.cells[index]]

    def handle_record(self, record: wire.Record) -> None:
        if record.kind == wire.KIND_FRAME:
            raise MessageError("bad_record", "mod sent a frame record to the plugin")
        if record.kind == wire.KIND_SECTION:
            if self.world_id is None:
                raise MessageError("bad_message", "section arrived before a world")
            info = wire.parse_section(record.payload)
            wire.check_section_context(
                info, self.world_id, self.world_min_y, self.world_max_y, set(self.block_ids)
            )
            self.sections[(info.sx, info.sy, info.sz)] = info
            self.summary["sections_loaded"] += 1
            log(f"<- section kind {info.kind} at {info.sx},{info.sy},{info.sz}")
            return
        if record.kind != wire.KIND_JSON:
            raise MessageError("bad_record", f"unexpected record kind {record.kind}")
        self.handle_message(wire.parse_json_message(record.payload))

    def handle_message(self, message: dict[str, Any]) -> None:
        kind = wire.type_of(message)
        self.count(kind)
        log(f"<- {kind}")
        if kind == "error":
            self.handle_error(message)
            raise SystemExit(0)
        if kind == "bye":
            wire.validate_bye(message)
            self.link_closed = True
            return
        if kind == "world":
            info = wire.validate_world(message)
            self.world_id = info["id"]
            self.world_min_y = info["min_y"]
            self.world_max_y = info["max_y"]
            self.block_ids.clear()
            self.sections.clear()
            self.summary["worlds"] += 1
        elif kind == "world_close":
            info = wire.validate_world_close(message)
            if info["id"] == self.world_id:
                self.world_id = None
                self.sections.clear()
                self.block_ids.clear()
        elif kind == "block_def":
            info = wire.validate_block_def(message)
            self.block_ids[info["id"]] = info
        elif kind == "section_unload":
            info = wire.validate_section_unload(message)
            if info["world_id"] == self.world_id:
                for entry in message["sections"]:
                    if self.sections.pop(tuple(entry), None) is not None:
                        self.summary["sections_unloaded"] += 1
        elif kind == "player":
            wire.validate_player(message)
        elif kind == "pointer":
            wire.validate_pointer(message)
        elif kind == "focus":
            wire.validate_focus(message)
        elif kind == "pause":
            wire.validate_pause(message)
        elif kind == "input":
            wire.validate_input(message)
            self.summary["inputs"] += 1
        elif kind == "input_reset":
            wire.validate_input_reset(message)
            self.summary["input_resets"] += 1
        elif kind == "switch":
            info = wire.validate_switch(message)
            self.mode = "v1" if info["v1"] else "steve"
            self.summary["mode_changes"] += 1
            self.send_json(wire.switch_ack_message(info["seq"], info["v1"]))
            self.summary["switch_acks"] += 1
        elif kind == "ping":
            ident, ts = wire.validate_ping(message)
            self.send_json(wire.pong_message(ident, ts))
        elif kind == "pong":
            wire.validate_pong(message)
            self.summary["pongs"] += 1
        else:
            log(f"logged {kind}: {json.dumps(message, sort_keys=True)[:200]}")

    def send_frame(self) -> None:
        assert self.width is not None and self.height is not None and self.slot_stride is not None
        self.frame_id += self.args.frame_gap
        purposes = self.plane_purposes
        image = wire.build_slot(
            self.frame_id,
            self.width,
            self.height,
            self.slot_stride,
            purposes=purposes,
            origin=self.args.origin,
            premultiplied=self.args.premultiplied,
        )
        stride = self.slot_stride
        if self.args.transport == "shm":
            mapping = self.mapping
            mailbox = self.mailbox
            assert mapping is not None and mailbox is not None

            def write_slot(slot: int) -> None:
                base = wire.slot_offset(slot, stride)
                mapping[base : base + stride] = image

            slot = mailbox.producer_publish(write_slot)
            log(f"published frame {self.frame_id} in slot {slot}")
        else:
            sock = self.sock
            assert sock is not None
            wire.send_record(sock, wire.KIND_FRAME, image)
            log(f"sent frame {self.frame_id} as a kind 3 record")
        self.summary["frames_sent"] += 1
        self.summary["last_frame_id"] = self.frame_id
        self.summary["planes"] = len(purposes)

    def cleanup(self) -> None:
        if self.mapping is not None:
            try:
                runtime.unmap_frame(self.mapping)
            except Exception:  # pragma: no cover - best effort
                pass
            self.mapping = None
        if self.frame_fd is not None:
            os.close(self.frame_fd)
            self.frame_fd = None
        if self.sock is not None:
            try:
                self.sock.close()
            except OSError:
                pass
            self.sock = None


def main(argv: list[str] | None = None) -> int:
    return FakeUltrakill(parse_args(argv)).run()


if __name__ == "__main__":
    raise SystemExit(main())
