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

    def test_clipping_model(self) -> None:
        import physics

        solid = {(x, 0, z) for x in range(4) for z in range(4)}
        faces = physics.top_faces(solid)
        self.assertEqual(len(faces), 16)
        top = max(face.y for face in faces)

        walk = physics.drop(top + 2.0, 0.0, faces, 1.0, 1.0, swept=False)
        self.assertTrue(walk.landed)
        self.assertFalse(walk.tunneled)

        slam_naive = physics.drop(top + 5.0, -100.0, faces, 1.0, 1.0, swept=False)
        self.assertTrue(slam_naive.tunneled)
        self.assertFalse(slam_naive.landed)

        slam_swept = physics.drop(top + 5.0, -100.0, faces, 1.0, 1.0, swept=True)
        self.assertTrue(slam_swept.landed)
        self.assertFalse(slam_swept.tunneled)
        self.assertEqual(slam_swept.rest_y, top)

        for speed in (-10.0, -25.0, -50.0, -100.0, -200.0):
            swept = physics.drop(top + 5.0, speed, faces, 1.0, 1.0, swept=True)
            self.assertTrue(swept.landed, f"swept drop at {speed} did not land")
            self.assertFalse(swept.tunneled, f"swept drop at {speed} tunneled")

        walls = physics.x_walls(solid)
        wall_naive = physics.slide(-1.0, 100.0, walls, 1.0, 0.5, 0.5, swept=False)
        self.assertTrue(wall_naive.tunneled)
        wall_swept = physics.slide(-1.0, 100.0, walls, 1.0, 0.5, 0.5, swept=True)
        self.assertTrue(wall_swept.stopped)
        self.assertFalse(wall_swept.tunneled)

        # Buried in a two-layer solid region, the nearest exit is the lowest
        # top face above the feet, not the highest.
        layered = {(0, y, 0) for y in (0, 2)}
        faces = physics.top_faces(layered)
        self.assertEqual(physics.lift_target(faces, 0.5, 0.5, 0.5), 2.0)

        # Streaming race: the floor arrives three steps late. A swept move
        # alone still tunnels, because the face did not exist during the
        # crossing; holding the body until the world arrives fixes it.
        floor = physics.top_faces({(x, 0, z) for x in range(4) for z in range(4)})
        late = physics.FallCase(
            floor, start_y=6.0, velocity_y=-100.0, swept=True, hold=False, stream_delay=3
        )
        self.assertTrue(physics.simulate(late, 1.0, 1.0).tunneled)

        held = physics.FallCase(
            floor, start_y=6.0, velocity_y=-100.0, swept=True, hold=True, stream_delay=3
        )
        landed = physics.simulate(held, 1.0, 1.0)
        self.assertTrue(landed.landed)
        self.assertFalse(landed.tunneled)

        # A staircase: the column holds two heights, the higher one wins.
        stair = {(x, 0, z) for x in range(2) for z in range(2)}
        stair |= {(0, 1, 0)}
        stepped = physics.top_faces(stair)
        landing = physics.drop(8.0, 0.0, stepped, 0.5, 0.5, swept=True)
        self.assertTrue(landing.landed)
        self.assertEqual(landing.rest_y, 4.0)

        # Wall sweep across the whole speed range: swept always stops, the
        # naive move tunnels above walking speed.
        wall_faces = physics.x_walls({(0, y, 0) for y in range(3)})
        for speed in (10.0, 25.0, 50.0, 100.0, 200.0):
            swept_wall = physics.slide(-0.6, speed, wall_faces, 1.0, 0.5, 0.5, swept=True)
            self.assertTrue(swept_wall.stopped, f"swept slide at {speed} did not stop")
            self.assertFalse(swept_wall.tunneled, f"swept slide at {speed} tunneled")

    def test_walk_model(self) -> None:
        import physics

        floor = {(x, 0, z) for x in range(32) for z in range(-2, 3)}

        walked = physics.walk(floor, (1.5, 1.0, 0.5), velocity_x=4.0)
        self.assertGreater(walked.moved, 10.0, "the walk did not advance")
        self.assertEqual(walked.embedded_steps, 0, "the walk clipped into the floor")
        self.assertGreaterEqual(walked.min_clearance, -1e-3, "the walk sank below the surface")

        wall = floor | {(6, 1, z) for z in range(-2, 3)}
        blocked = physics.walk(wall, (1.5, 1.0, 0.5), velocity_x=4.0)
        self.assertLess(blocked.position[0], 6.0, "the walk passed the wall")
        self.assertEqual(blocked.embedded_steps, 0, "the walk clipped into the wall")

        ledge = {(x, 0, z) for x in range(6) for z in range(-2, 3)}
        dropped = physics.walk(ledge, (1.5, 1.0, 0.5), velocity_x=4.0)
        self.assertLess(dropped.position[1], 0.0, "the walk did not fall off the ledge")
        self.assertEqual(dropped.embedded_steps, 0)

        step = floor | {(x, 1, z) for x in range(6, 9) for z in range(-2, 3)}
        plain = physics.walk(step, (1.5, 1.0, 0.5), velocity_x=4.0)
        self.assertLess(plain.position[0], 6.0, "a full block step was climbed without one")
        climbing = physics.walk(step, (1.5, 1.0, 0.5), velocity_x=4.0, step_up=1.0)
        self.assertGreater(climbing.position[0], 6.0, "the step was not climbed")
        self.assertEqual(climbing.embedded_steps, 0)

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
