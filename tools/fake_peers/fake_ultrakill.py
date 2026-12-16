#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Fake ULTRAKILL plugin peer: control client and frame producer.

It discovers the session through the rendezvous file, connects to the fake
Horizon mod, performs the handshake, sends test state and HUD snapshots and
publishes generated frames into the shared mailbox or as TCP frame records.

Usage example:

    python3 tools/fake_peers/fake_ultrakill.py --runtime-dir /tmp/ukmc-fake
"""
from __future__ import annotations

import argparse
import json
import mmap
import os
import socket
import sys
import time
from typing import Any
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import runtime
import wire
from runtime import Mailbox, PeerError
from wire import MessageError, RecordStream

HANDSHAKE_TIMEOUT = 5.0


def log(message: str) -> None:
    print(f"[fake-ultrakill] {message}", file=sys.stderr, flush=True)


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Fake ULTRAKILL plugin peer")
    parser.add_argument("--runtime-dir", required=True)
    parser.add_argument("--transport", choices=("shm", "tcp"), default="shm")
    parser.add_argument("--frames", type=int, default=5)
    parser.add_argument("--token-override", default=None)
    parser.add_argument("--protocol-min", type=int, default=wire.PROTOCOL_VERSION)
    parser.add_argument("--protocol-max", type=int, default=wire.PROTOCOL_VERSION)
    parser.add_argument("--mapping-dev-override", default=None)
    parser.add_argument("--mapping-ino-override", default=None)
    parser.add_argument("--mapping-size-override", type=int, default=None)
    parser.add_argument("--expect-error", default=None)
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
            "messages": {},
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
        self.frame_id: int = 0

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
        wire.send_record(self.sock, wire.KIND_JSON, wire.encode_json(obj))
        log(f"-> {obj['t']}")

    def read_json(self, timeout: float = HANDSHAKE_TIMEOUT) -> dict[str, Any]:
        stream = self.stream
        assert stream is not None
        record = stream.read(timeout)
        if record is None:
            raise PeerError("timeout", "no record from the mod")
        if record.kind != wire.KIND_JSON:
            raise MessageError("bad_record", f"expected a JSON record, got kind {record.kind}")
        return wire.parse_json_object(record.payload)

    def run(self) -> int:
        try:
            rendezvous = self.discover()
            self.rendezvous = rendezvous
            log(f"rendezvous session={rendezvous['session']} port={rendezvous['port']}")
            self.sock = socket.create_connection(
                ("127.0.0.1", rendezvous["port"]), timeout=HANDSHAKE_TIMEOUT
            )
            self.stream = RecordStream(self.sock)
            token = self.args.token_override or rendezvous["token"]
            hello = wire.hello_message(
                token,
                self.args.transport,
                os.getpid(),
                self.args.protocol_min,
                self.args.protocol_max,
            )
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
                runtime.check_segment_prefix(self.mapping, rendezvous["session"], self.slot_stride)
                self.mailbox = Mailbox(self.mapping, self.frame_fd)
                self.mailbox.check_reserved()
                mapping = {
                    "dev": self.args.mapping_dev_override or str(st.st_dev),
                    "ino": self.args.mapping_ino_override or str(st.st_ino),
                    "size": self.args.mapping_size_override or info["size"],
                }
                log(f"mapped {info['file']} size={info['size']} slot_stride={self.slot_stride}")
            self.send_json(wire.ready_message(rendezvous["session"], self.args.transport, mapping))
            ack = self.read_json()
            kind = wire.type_of(ack)
            if kind == "error":
                return self.handle_error(ack)
            if kind != "ready_ack":
                raise MessageError("handshake_failed", f"expected ready_ack, got {kind}")
            wire.validate_ready_ack(ack, rendezvous["session"])
            self.count("ready_ack")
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
        assert self.width is not None and self.height is not None and self.slot_stride is not None
        deadline = time.monotonic() + HANDSHAKE_TIMEOUT
        while self.world_id is None:
            if time.monotonic() > deadline:
                raise PeerError("world", "mod never opened a world")
            self.drain(0.1)
        state_seq = 0
        hud_seq = 0
        for index in range(a.frames):
            self.drain(0.01)
            state_seq += 1
            hud_seq += 1
            self.send_json(wire.state_message(state_seq, self.world_id, "v1"))
            self.send_json(wire.hud_message(hud_seq, True))
            self.send_frame()
            if a.pace == "on" and self.mailbox is not None:
                if not self.mailbox.wait_new_clear(5.0):
                    raise PeerError("pace", "consumer did not take a frame in time")
        self.send_json(wire.bye_message())
        log(f"sent {a.frames} frames, last frame id {self.frame_id}")

    def drain(self, timeout: float) -> None:
        record = self.stream.read(timeout)
        if record is None:
            return
        if record.kind == wire.KIND_FRAME:
            raise MessageError("bad_record", "mod sent a frame record to the plugin")
        if record.kind != wire.KIND_JSON:
            raise MessageError("bad_record", f"unexpected record kind {record.kind}")
        message = wire.parse_json_object(record.payload)
        kind = wire.type_of(message)
        self.count(kind)
        log(f"<- {kind}")
        if kind == "error":
            self.handle_error(message)
            raise SystemExit(0)
        if kind == "bye":
            wire.validate_bye(message)
            return
        if kind == "world":
            info = wire.validate_world(message)
            self.world_id = info["id"]
        elif kind == "switch":
            info = wire.validate_switch(message)
            self.send_json(wire.switch_ack_message(info["seq"], info["v1"]))
            self.summary["switch_acks"] += 1
        elif kind == "ping":
            ident, ts = wire.validate_ping(message)
            self.send_json(wire.pong_message(ident, ts))
        elif kind == "pong":
            ident, ts = wire.validate_pong(message)
            self.summary["pongs"] += 1
        elif kind == "input":
            wire.validate_input(message)
        elif kind == "input_reset":
            wire.validate_input_reset(message)
        elif kind == "focus":
            wire.validate_focus(message)
        elif kind == "player":
            pass
        elif kind == "world_close":
            self.world_id = None
        else:
            log(f"logged {kind}: {json.dumps(message, sort_keys=True)[:200]}")

    def send_frame(self) -> None:
        assert self.width is not None and self.height is not None and self.slot_stride is not None
        self.frame_id += 1
        image = wire.build_color_slot(self.frame_id, self.width, self.height, self.slot_stride)
        if self.args.transport == "shm":
            mapping = self.mapping
            mailbox = self.mailbox
            assert mapping is not None and mailbox is not None

            def write_slot(slot: int) -> None:
                base = wire.slot_offset(slot, self.slot_stride or 0)
                mapping[base : base + (self.slot_stride or 0)] = image

            slot = mailbox.producer_publish(write_slot)
            log(f"published frame {self.frame_id} in slot {slot}")
        else:
            sock = self.sock
            assert sock is not None
            wire.send_record(sock, wire.KIND_FRAME, image)
            log(f"sent frame {self.frame_id} as a kind 3 record")
        self.summary["frames_sent"] = self.frame_id
        self.summary["last_frame_id"] = self.frame_id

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
