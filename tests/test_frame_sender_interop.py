# SPDX-License-Identifier: MIT
"""Check the C# frame sender against the independent Python contract.

The C# test runner can emit a scripted sender run: a real segment file with
five published frames (one taken) and one coalesced TCP frame record. This
test replays that run through ``tools/fake_peers/wire.py``, which is a separate
implementation of the version 1 contract, so a byte-order or offset mistake in
the C# sender cannot pass by agreeing with itself.
"""
from __future__ import annotations

import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools" / "fake_peers"))

import wire  # noqa: E402


@unittest.skipUnless(shutil.which("dotnet"), "the C# test runner needs the .NET SDK")
class FrameSenderInterop(unittest.TestCase):
    def test_csharp_sender_matches_the_python_contract(self) -> None:
        with tempfile.TemporaryDirectory(prefix="ukmc-frame-interop-") as work:
            result = subprocess.run(
                [
                    "dotnet",
                    "run",
                    "--project",
                    str(ROOT / "plugin" / "UKMC.Plugin.Core.Tests"),
                    "--",
                    "--emit",
                    work,
                ],
                cwd=ROOT,
                capture_output=True,
                text=True,
                timeout=300,
                check=False,
            )
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)

            meta = dict(
                line.split("=", 1)
                for line in (Path(work) / "meta.txt").read_text(encoding="utf-8").splitlines()
            )
            session = meta["session"]
            width = int(meta["width"])
            height = int(meta["height"])
            max_planes = int(meta["max_planes"])
            slot_stride = int(meta["slot_stride"])

            slot_files = sorted((Path(work) / "slots").glob("slot-*.bin"))
            self.assertEqual(5, len(slot_files))
            for slot_file in slot_files:
                frame_id = int(slot_file.stem.split("-")[1])
                info = wire.validate_slot(
                    slot_file.read_bytes(), width, height, max_planes, slot_stride
                )
                self.assertEqual(frame_id, info.frame_id, slot_file.name)

            taken = wire.validate_slot(
                (Path(work) / "taken-3.bin").read_bytes(),
                width,
                height,
                max_planes,
                slot_stride,
            )
            self.assertEqual(3, taken.frame_id)

            segment = (Path(work) / "segment.bin").read_bytes()
            wire.validate_segment_prefix(segment[:128], session, slot_stride)
            front, back, new = wire.decode_mailbox(
                int.from_bytes(segment[64:68], "little")
            )
            self.assertEqual(1, new)
            self.assertEqual(1, front)
            self.assertEqual(0, back)
            offset = wire.slot_offset(back, slot_stride)
            published = wire.validate_slot(
                segment[offset : offset + slot_stride],
                width,
                height,
                max_planes,
                slot_stride,
            )
            self.assertEqual(5, published.frame_id)

            record = (Path(work) / "tcp.bin").read_bytes()
            kind, length = wire.decode_record_header(
                record[: wire.RECORD_HEADER_SIZE],
                slot_stride=slot_stride,
                allow_frame=True,
            )
            self.assertEqual(3, kind)
            self.assertEqual(slot_stride, length)
            self.assertEqual(len(record), wire.RECORD_HEADER_SIZE + length)
            tcp = wire.validate_slot(
                record[wire.RECORD_HEADER_SIZE :],
                width,
                height,
                max_planes,
                slot_stride,
            )
            self.assertEqual(int(meta["last_frame_id"]), tcp.frame_id)
            self.assertEqual(2, int(meta["tcp_coalesced"]))


if __name__ == "__main__":
    unittest.main()
