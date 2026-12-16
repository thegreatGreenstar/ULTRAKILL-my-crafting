#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Fake Horizon mod peer: control server and frame consumer.

It creates a private session directory with a lock, a rendezvous file and a
frame file, accepts the plugin connection, checks the handshake, exchanges
scripted control messages, consumes frames from the shared mailbox or from
TCP frame records and verifies their pixels.

Usage example:

    python3 tools/fake_peers/fake_horizon.py --runtime-dir /tmp/ukmc-fake
"""
from __future__ import annotations

import argparse
import json
import mmap
import os
import secrets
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


def log(message: str) -> None:
    print(f"[fake-horizon] {message}", file=sys.stderr, flush=True)


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Fake Horizon mod peer")
    parser.add_argument("--runtime-dir", required=True)
    parser.add_argument("--sessions", type=int, default=1)
    parser.add_argument("--expect-rejections", type=int, default=0)
    parser.add_argument("--connections", type=int, default=None)
    parser.add_argument("--frames", type=int, default=5, help="frames the plugin must deliver")
    parser.add_argument("--width", type=int, default=64)
    parser.add_argument("--height", type=int, default=36)
    parser.add_argument("--max-planes", type=int, default=1)
    parser.add_argument("--heartbeat-ms", type=int, default=100)
    parser.add_argument("--timeout-ms", type=int, default=500)
    parser.add_argument("--accept-timeout", type=float, default=15.0)
    parser.add_argument("--read-timeout", type=float, default=10.0)
    return parser.parse_args(argv)


class FakeHorizon:
    def __init__(self, args: argparse.Namespace) -> None:
        self.args: argparse.Namespace = args
        self.summary: dict[str, Any] = {
            "role": "fake-horizon",
            "status": "FAIL",
            "transport": None,
            "sessions": 0,
            "rejected": 0,
            "frames_expected": args.frames,
            "frames_verified": 0,
            "frames_stale": 0,
            "last_frame_id": 0,
            "messages": {},
        }
        self.lock_fd: int | None = None
        self.frame_fd: int | None = None
        self.mapping: mmap.mmap | None = None
        self.mailbox: Mailbox | None = None
        self.listener: socket.socket | None = None
        self.runtime_dir: Path = Path(args.runtime_dir)
        self.rendezvous_path: Path = self.runtime_dir / "rendezvous.json"
        self.session: str = ""
        self.token: str = ""
        self.slot_stride: int = 0
        self.frame_path: Path | None = None

    def count(self, kind: str) -> None:
        self.summary["messages"][kind] = self.summary["messages"].get(kind, 0) + 1

    def setup(self) -> None:
        a = self.args
        self.lock_fd = runtime.prepare_runtime_dir(str(self.runtime_dir))
        self.session = secrets.token_hex(16)
        self.token = secrets.token_hex(16)
        self.slot_stride = wire.expected_slot_stride(a.width, a.height, a.max_planes)
        size = wire.segment_size(self.slot_stride)
        self.frame_path = self.runtime_dir / f"frame-{self.session}.bin"
        self.frame_fd = runtime.create_frame_file(str(self.frame_path), size)
        self.mapping = runtime.map_frame(self.frame_fd, size)
        runtime.write_segment_prefix(self.mapping, self.session, self.slot_stride)
        self.mailbox = Mailbox(self.mapping, self.frame_fd)
        self.mailbox.initialise()

        self.listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.listener.bind(("127.0.0.1", 0))
        self.listener.listen(1)
        port = self.listener.getsockname()[1]
        st = os.fstat(self.frame_fd)
        runtime.write_rendezvous(
            str(self.rendezvous_path),
            {
                "magic": "UKMC",
                "version": 1,
                "protocol_min": wire.PROTOCOL_VERSION,
                "protocol_max": wire.PROTOCOL_VERSION,
                "session": self.session,
                "port": port,
                "token": self.token,
                "pid": os.getpid(),
            },
        )
        log(f"listening on 127.0.0.1:{port} session={self.session} stride={self.slot_stride}")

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
        if self.frame_path is not None:
            try:
                os.unlink(self.frame_path)
            except FileNotFoundError:
                pass
            self.frame_path = None
        try:
            os.unlink(self.rendezvous_path)
        except FileNotFoundError:
            pass
        if self.listener is not None:
            self.listener.close()
            self.listener = None
        if self.lock_fd is not None:
            import fcntl

            fcntl.flock(self.lock_fd, fcntl.LOCK_UN)
            os.close(self.lock_fd)
            self.lock_fd = None

    def send_json(self, conn: socket.socket, obj: dict[str, Any]) -> None:
        wire.send_record(conn, wire.KIND_JSON, wire.encode_json(obj))
        log(f"-> {obj['t']}")

    def send_error(
        self,
        conn: socket.socket,
        code: str,
        detail: str,
        low: int | None = None,
        high: int | None = None,
    ) -> None:
        obj = wire.error_message(code, detail[:256], low, high)
        try:
            self.send_json(conn, obj)
        except OSError:
            pass

    def run(self) -> int:
        a = self.args
        connections = a.connections
        if connections is None:
            connections = a.sessions + a.expect_rejections + 1
        try:
            self.setup()
            listener = self.listener
            assert listener is not None
            for _ in range(connections):
                listener.settimeout(a.accept_timeout)
                conn, address = listener.accept()
                log(f"accepted {address[0]}:{address[1]}")
                try:
                    established = self.handle_connection(conn)
                finally:
                    try:
                        conn.close()
                    except OSError:
                        pass
                if established:
                    self.summary["sessions"] += 1
                    if self.summary["sessions"] >= a.sessions:
                        break
                else:
                    self.summary["rejected"] += 1
            if self.summary["sessions"] != a.sessions:
                raise PeerError(
                    "count", f"{self.summary['sessions']} sessions, expected {a.sessions}"
                )
            if self.summary["rejected"] != a.expect_rejections:
                raise PeerError(
                    "count", f"{self.summary['rejected']} rejections, expected {a.expect_rejections}"
                )
            self.summary["status"] = "PASS"
            return 0
        except (PeerError, MessageError) as exc:
            self.summary["error"] = str(exc)
            log(f"FAIL {exc}")
            return 1
        finally:
            self.cleanup()
            runtime.dump_summary(self.summary)

    def handle_connection(self, conn: socket.socket) -> bool:
        """Serve one connection. True when the link was established."""
        a = self.args
        stream = RecordStream(conn)
        try:
            record = stream.read(a.accept_timeout)
            if record is None:
                raise PeerError("timeout", "no hello record")
            if record.kind != wire.KIND_JSON:
                raise MessageError("bad_record", "first record is not a JSON hello")
            hello = wire.parse_json_object(record.payload)
            info = wire.validate_hello(hello, self.token)
            self.count("hello")
            protocol = self.negotiate(info["protocol_min"], info["protocol_max"])
            transport = info["transport"]
            self.summary["transport"] = transport
            st = os.fstat(self.frame_fd)
            welcome = wire.welcome_message(
                self.session,
                transport,
                self.slot_stride,
                a.width,
                a.height,
                a.max_planes,
                a.heartbeat_ms,
                a.timeout_ms,
                file_name=f"frame-{self.session}.bin",
                segment_size=wire.segment_size(self.slot_stride),
                dev=st.st_dev,
                ino=st.st_ino,
                protocol=protocol,
            )
            self.send_json(conn, welcome)
            stream.reset_context(self.slot_stride, allow_frame=(transport == "tcp"))

            record = stream.read(a.accept_timeout)
            if record is None or record.kind != wire.KIND_JSON:
                raise MessageError("handshake_failed", "no ready record after welcome")
            ready = wire.parse_json_object(record.payload)
            mapping = wire.validate_ready(ready, self.session, transport)
            self.count("ready")
            if transport == "shm":
                if mapping["dev"] != str(st.st_dev):
                    raise MessageError("mapping_mismatch", "ready mapping dev does not match")
                if mapping["ino"] != str(st.st_ino):
                    raise MessageError("mapping_mismatch", "ready mapping ino does not match")
                if mapping["size"] != wire.segment_size(self.slot_stride):
                    raise MessageError("mapping_mismatch", "ready mapping size does not match")
            self.send_json(conn, wire.ready_ack_message(self.session))
            log("handshake complete")
            self.run_session(conn, stream, transport)
            return True
        except MessageError as exc:
            log(f"rejecting connection: {exc}")
            self.send_error(conn, exc.code, exc.detail, 1, 1)
            return False
        except (ConnectionError, OSError) as exc:
            log(f"connection failed: {exc}")
            return False

    def negotiate(self, low: int, high: int) -> int:
        mine_low = mine_high = wire.PROTOCOL_VERSION
        common_low = max(low, mine_low)
        common_high = min(high, mine_high)
        if common_low > common_high:
            raise MessageError(
                "unsupported_version",
                f"plugin range {low}..{high} does not intersect {mine_low}..{mine_high}",
            )
        return common_high

    def run_session(self, conn: socket.socket, stream: RecordStream, transport: str) -> None:
        a = self.args
        self.send_json(conn, wire.focus_message(True, True))
        self.send_json(conn, wire.world_message(1, "minecraft:overworld", -64, 320, [0.5, 64.0, 0.5]))
        switch_seq = 1
        self.send_json(conn, wire.switch_message(switch_seq, True, "link_ready"))
        input_seq = 1
        self.send_json(conn, wire.input_message(input_seq, [0.0, 1.0], [0.0, 0.0], 0, ["forward"]))
        ping_id = 0
        ping_ts = int(time.monotonic() * 1000)
        self.send_json(conn, wire.ping_message(ping_id, ping_ts))

        while True:
            if transport == "shm":
                self.consume_frames()
            record = stream.read(0.05)
            if record is None:
                continue
            if record.kind == wire.KIND_FRAME:
                info = wire.validate_slot(
                    record.payload, a.width, a.height, a.max_planes, self.slot_stride
                )
                self.check_frame(info, record.payload)
                if self.summary["frames_verified"] >= a.frames:
                    log("received all expected frames")
                continue
            if record.kind != wire.KIND_JSON:
                raise MessageError("bad_record", f"plugin sent record kind {record.kind}")
            message = wire.parse_json_object(record.payload)
            kind = wire.type_of(message)
            self.count(kind)
            log(f"<- {kind}")
            if kind == "bye":
                wire.validate_bye(message)
                break
            if kind == "error":
                info = wire.validate_error(message)
                raise PeerError("peer_error", f"plugin reported {info}")
            if kind == "state":
                wire.validate_state(message)
            elif kind == "hud":
                wire.validate_hud(message)
            elif kind == "switch_ack":
                ack = wire.validate_switch_ack(message)
                if ack["seq"] != switch_seq:
                    raise PeerError("stale", "switch_ack does not match the request")
                if not ack["ok"] or not ack["v1"]:
                    raise PeerError("switch", "switch_ack did not apply v1 mode")
            elif kind == "pong":
                ident, ts = wire.validate_pong(message)
                if ident != ping_id or ts != ping_ts:
                    raise PeerError("pong", "pong does not match the ping")
            elif kind == "ping":
                ident, ts = wire.validate_ping(message)
                self.send_json(conn, wire.pong_message(ident, ts))
            elif kind == "input_reset":
                wire.validate_input_reset(message)
            else:
                log(f"logged {kind}: {json.dumps(message, sort_keys=True)[:200]}")
        if transport == "shm":
            self.consume_frames()
        if self.summary["last_frame_id"] != a.frames:
            raise PeerError(
                "frames",
                f"last frame id {self.summary['last_frame_id']}, expected {a.frames}",
            )
        try:
            self.send_json(conn, wire.bye_message())
        except OSError:
            pass

    def consume_frames(self) -> None:
        mailbox = self.mailbox
        mapping = self.mapping
        assert mailbox is not None and mapping is not None
        while True:
            slot = mailbox.consumer_take()
            if slot is None:
                return
            base = wire.slot_offset(slot, self.slot_stride)
            data = mapping[base : base + self.slot_stride]
            info = wire.validate_slot(
                data, self.args.width, self.args.height, self.args.max_planes, self.slot_stride
            )
            self.check_frame(info, data)

    def check_frame(self, info: wire.FrameInfo, payload: bytes | memoryview) -> None:
        a = self.args
        if info.frame_id <= self.summary["last_frame_id"]:
            self.summary["frames_stale"] += 1
            log(f"stale frame {info.frame_id}")
            return
        expected = wire.frame_pattern(a.width, a.height, info.frame_id)
        actual = bytes(payload[info.color_offset : info.color_offset + info.color_length])
        if actual != expected:
            raise PeerError("pixels", f"frame {info.frame_id} pixels do not match the pattern")
        self.summary["frames_verified"] += 1
        self.summary["last_frame_id"] = info.frame_id
        log(f"frame {info.frame_id} verified")


def main(argv: list[str] | None = None) -> int:
    return FakeHorizon(parse_args(argv)).run()


if __name__ == "__main__":
    raise SystemExit(main())
