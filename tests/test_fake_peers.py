# SPDX-License-Identifier: MIT
"""Run the fake Horizon and fake ULTRAKILL peer scenarios as unit tests."""
from __future__ import annotations

import os
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
FAKE_PEERS = ROOT / "tools" / "fake_peers"
sys.path.insert(0, str(FAKE_PEERS))


@unittest.skipUnless(os.name == "posix", "the fake peers use mmap, flock and Unix file modes")
class FakePeerScenarios(unittest.TestCase):
    def test_scenarios(self) -> None:
        import link_tests

        with tempfile.TemporaryDirectory(prefix="ukmc-fake-test-") as work_dir:
            for name in link_tests.SCENARIOS:
                with self.subTest(scenario=name):
                    result = link_tests.run_scenario(name, work_dir)
                    self.assertEqual(result.status, "PASS", result.detail)

    def test_mailbox_transitions(self) -> None:
        import mmap
        import os

        import runtime
        import wire

        with tempfile.TemporaryDirectory() as work:
            path = os.path.join(work, "frame.bin")
            fd = os.open(path, os.O_RDWR | os.O_CREAT, 0o600)
            try:
                size = wire.segment_size(704)
                os.ftruncate(fd, size)
                mapping = mmap.mmap(fd, size)
                try:
                    runtime.write_segment_prefix(mapping, "00" * 16, 704)
                    mailbox = runtime.Mailbox(mapping, fd)
                    mailbox.initialise()
                    self.assertIsNone(mailbox.consumer_take())
                    written: list[int] = []

                    def write(slot: int) -> None:
                        written.append(slot)

                    self.assertEqual(mailbox.producer_publish(write), 1)
                    self.assertEqual(mailbox.producer_publish(write), 2)
                    self.assertEqual(mailbox.consumer_take(), 2)
                    self.assertEqual(mailbox.producer_publish(write), 0)
                    self.assertEqual(mailbox.consumer_take(), 0)
                    self.assertIsNone(mailbox.consumer_take())
                    self.assertEqual(written, [1, 2, 0])
                finally:
                    mapping.close()
            finally:
                os.close(fd)

    def test_mailbox_word_rejects(self) -> None:
        import wire

        for word in (1 << 5, 3, 3 << 2):
            with self.assertRaises(wire.MessageError) as caught:
                wire.decode_mailbox(word)
            self.assertEqual(caught.exception.code, "frame_invalid")

    def test_annotations(self) -> None:
        import ast

        missing = []
        for path in sorted(FAKE_PEERS.glob("*.py")):
            for node in ast.walk(ast.parse(path.read_text())):
                if not isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)):
                    continue
                for arg in [*node.args.posonlyargs, *node.args.args, *node.args.kwonlyargs]:
                    if arg.arg not in ("self", "cls") and arg.annotation is None:
                        missing.append(f"{path.name}:{node.lineno} {node.name}({arg.arg})")
                if node.returns is None:
                    missing.append(f"{path.name}:{node.lineno} {node.name} return")
        self.assertEqual(missing, [], "unannotated functions: " + ", ".join(missing))


if __name__ == "__main__":
    unittest.main()
