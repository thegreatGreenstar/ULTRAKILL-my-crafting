# SPDX-License-Identifier: MIT
"""Feed the real C# mesher output into the independent collision model.

The fake-peer wire helpers build a small world (a floor, a step and a wall
column), the C# harness replays the same records through the production
``BlockWorld`` and mesher, and ``physics`` runs drops and slides on the
resulting triangles. Each case checks that the naive move reproduces the
clipping ULTRAKILL shows while the swept move is exact, on a mesh the real
mesher produced rather than a hand-made one.
"""
from __future__ import annotations

import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
FAKE_PEERS = ROOT / "tools" / "fake_peers"
sys.path.insert(0, str(FAKE_PEERS))

import physics  # noqa: E402
import wire  # noqa: E402

TESTS = ROOT / "plugin" / "UKMC.Plugin.Core.Tests"


def corners(line: str) -> list[list[float]] | None:
    """The three vertices of one triangle line, None for a section header."""
    if line.startswith("section"):
        return None
    values = [float(value) for value in line.split()]
    if len(values) != 9:
        return None
    return [values[0:3], values[3:6], values[6:9]]


def horizontal_faces(lines: list[str]) -> list[physics.Face]:
    """Every horizontal triangle as a covered face in block units."""
    faces: list[physics.Face] = []
    for line in lines:
        triangle = corners(line)
        if triangle is None:
            continue
        ys = [corner[1] for corner in triangle]
        if max(ys) - min(ys) > 1e-4:
            continue
        xs = [corner[0] for corner in triangle]
        zs = [corner[2] for corner in triangle]
        faces.append(
            physics.Face(y=max(ys), x0=min(xs), x1=max(xs), z0=min(zs), z1=max(zs))
        )
    return faces


def x_walls(lines: list[str]) -> list[physics.Wall]:
    """Every triangle lying in a constant-x plane, as a wall facing -x."""
    walls: list[physics.Wall] = []
    for line in lines:
        triangle = corners(line)
        if triangle is None:
            continue
        xs = [corner[0] for corner in triangle]
        if max(xs) - min(xs) > 1e-4:
            continue
        ys = [corner[1] for corner in triangle]
        zs = [corner[2] for corner in triangle]
        walls.append(
            physics.Wall(x=xs[0], y0=min(ys), y1=max(ys), z0=min(zs), z1=max(zs))
        )
    return walls


@unittest.skipUnless(sys.platform.startswith("linux"), "the C# harness builds on Linux here")
@unittest.skipUnless(shutil.which("dotnet"), "the C# harness needs the .NET SDK")
class CollisionInterop(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        # One palette section carrying every case:
        # - a stone floor at y=0,
        # - a step at y=1 for x<4,
        # - water (non-solid) at x=5, y=1..3,
        # - one slab (partial box, top at half a block) at x=10, y=1, z=1,
        # - a wall column at x=15.
        cells = []
        for index in range(4096):
            x = index & 15
            y = index >> 8
            z = (index >> 4) & 15
            cell = 0
            if y == 0 or x == 15:
                cell = 1
            elif y == 1 and x < 4:
                cell = 1
            elif x == 5 and 1 <= y <= 3:
                cell = 2
            elif (x, y, z) == (10, 1, 1):
                cell = 3
            cells.append(cell)
        records = b"".join(
            [
                wire.encode_record(
                    wire.KIND_JSON,
                    wire.encode_json(
                        wire.world_message(1, "minecraft:overworld", -64, 320, [0.5, 64.0, 0.5])
                    ),
                ),
                wire.encode_record(
                    wire.KIND_JSON, wire.encode_json(wire.block_def_message(1, "minecraft:stone"))
                ),
                wire.encode_record(
                    wire.KIND_JSON,
                    wire.encode_json(
                        wire.block_def_message(2, "minecraft:water", solid=False, shape="empty")
                    ),
                ),
                wire.encode_record(
                    wire.KIND_JSON,
                    wire.encode_json(
                        wire.block_def_message(
                            3,
                            "minecraft:stone_slab",
                            shape="custom",
                            boxes=[[0.0, 0.0, 0.0, 1.0, 0.5, 1.0]],
                        )
                    ),
                ),
                wire.encode_record(
                    wire.KIND_SECTION,
                    wire.build_section(1, 0, 0, 0, 2, palette=(0, 1, 2, 3), cells=tuple(cells)),
                ),
            ]
        )

        with tempfile.TemporaryDirectory(prefix="ukmc-collision-") as work:
            source = Path(work) / "records.bin"
            output = Path(work) / "triangles.txt"
            source.write_bytes(records)
            completed = subprocess.run(
                [
                    "dotnet",
                    "run",
                    "--project",
                    str(TESTS),
                    "--",
                    "--sections",
                    str(source),
                    str(output),
                ],
                capture_output=True,
                text=True,
                timeout=300,
                cwd=str(ROOT),
            )
            if completed.returncode != 0:
                raise AssertionError(completed.stderr)
            cls.lines: list[str] = output.read_text().splitlines()

    def test_floor_top(self) -> None:
        under = [face for face in horizontal_faces(self.lines) if face.covers(8.0, 1.0)]
        self.assertTrue(under, "no face under the floor column")
        self.assertEqual(max(face.y for face in under), 1.0)

    def test_water_is_not_solid(self) -> None:
        faces = horizontal_faces(self.lines)
        above = [face for face in faces if face.covers(5.5, 1.5) and face.y > 1.0]
        self.assertEqual(above, [], "the water surface became a collision face")
        landed = physics.drop(8.0, 0.0, faces, 5.5, 1.5, swept=True)
        self.assertTrue(landed.landed)
        self.assertEqual(landed.rest_y, 1.0, "the drop did not reach the floor under the water")

    def test_slab_is_a_partial_shape(self) -> None:
        under = [face for face in horizontal_faces(self.lines) if face.covers(10.5, 1.5)]
        self.assertTrue(under, "no face under the slab")
        self.assertEqual(max(face.y for face in under), 1.5, "the slab top is half a block up")

    def test_step_top(self) -> None:
        under = [face for face in horizontal_faces(self.lines) if face.covers(3.0, 1.0)]
        self.assertTrue(under, "no face under the step column")
        self.assertEqual(max(face.y for face in under), 2.0)

    def test_slam_tunnels_naively_and_lands_swept(self) -> None:
        faces = horizontal_faces(self.lines)
        naive = physics.drop(3.0, -100.0, faces, 3.0, 1.0, swept=False)
        self.assertTrue(naive.tunneled)
        swept = physics.drop(3.0, -100.0, faces, 3.0, 1.0, swept=True)
        self.assertTrue(swept.landed)
        self.assertFalse(swept.tunneled)

    def test_high_falls_land_when_swept(self) -> None:
        faces = horizontal_faces(self.lines)
        for start in range(6, 46):
            swept = physics.drop(float(start), 0.0, faces, 8.0, 1.0, swept=True)
            self.assertTrue(swept.landed, f"the swept fall from {start} did not land")
            self.assertFalse(swept.tunneled, f"the swept fall from {start} tunneled")
        self.assertTrue(
            any(
                physics.drop(float(start), 0.0, faces, 8.0, 1.0, swept=False).tunneled
                for start in range(6, 46)
            ),
            "no naive fall tunneled, the harness is not sensitive",
        )

    def test_spawn_in_air_and_two_section_fall(self) -> None:
        faces = horizontal_faces(self.lines)
        # Spawned far above the world, crossing two section borders (16 and
        # 32 block units), the swept body still lands on the floor.
        spawned = physics.drop(100.0, 0.0, faces, 8.0, 1.0, swept=True)
        self.assertTrue(spawned.landed)
        self.assertEqual(spawned.rest_y, 1.0)
        self.assertFalse(spawned.tunneled)

    def test_walk_lands_even_naively(self) -> None:
        faces = horizontal_faces(self.lines)
        walk = physics.drop(1.3, 0.0, faces, 5.0, 1.0, swept=False)
        self.assertTrue(walk.landed)

    def test_wall_slide_tunnels_naively_and_stops_swept(self) -> None:
        walls = x_walls(self.lines)
        self.assertTrue(walls, "the real mesher produced no vertical faces")
        naive = physics.slide(13.5, 100.0, walls, 1.5, 1.5, 0.5, swept=False)
        self.assertTrue(naive.tunneled)
        swept = physics.slide(13.5, 100.0, walls, 1.5, 1.5, 0.5, swept=True)
        self.assertTrue(swept.stopped)
        self.assertFalse(swept.tunneled)

    def test_unity_mirrored_normals_face_outward(self) -> None:
        # UnityBlockWorld.Apply mirrors X into Unity's left-handed space and
        # keeps BlockMesher's triangle indices unchanged. In Unity's
        # left-handed space, clockwise front faces have outward normal
        # (v1 - v0) x (v2 - v0) (the standard algebraic cross product).
        floor_tops = 0
        slab_neg_z = 0
        slab_pos_z = 0
        for line in self.lines:
            tri = corners(line)
            if tri is None:
                continue
            v0, v1, v2 = [[-c[0], c[1], c[2]] for c in tri]
            e1 = [v1[i] - v0[i] for i in range(3)]
            e2 = [v2[i] - v0[i] for i in range(3)]
            ny = e1[2] * e2[0] - e1[0] * e2[2]
            nz = e1[0] * e2[1] - e1[1] * e2[0]
            ys = [c[1] for c in tri]
            xs = [c[0] for c in tri]
            zs = [c[2] for c in tri]
            if max(ys) - min(ys) < 1e-4 and abs(ys[0] - 1.0) < 1e-4 and min(xs) >= 6.0 and max(xs) <= 9.0:
                self.assertGreater(ny, 0.0, f"floor top face inverted: {tri}")
                floor_tops += 1
            if min(xs) >= 9.9 and max(xs) <= 11.1 and min(ys) >= 0.99 and max(ys) <= 1.51:
                if max(zs) - min(zs) < 1e-4 and abs(zs[0] - 1.0) < 1e-4:
                    self.assertLess(nz, 0.0, f"slab -z face inverted: {tri}")
                    slab_neg_z += 1
                if max(zs) - min(zs) < 1e-4 and abs(zs[0] - 2.0) < 1e-4:
                    self.assertGreater(nz, 0.0, f"slab +z face inverted: {tri}")
                    slab_pos_z += 1
        self.assertGreater(floor_tops, 0, "no floor top triangles checked")
        self.assertGreater(slab_neg_z, 0, "no slab -z triangles checked")
        self.assertGreater(slab_pos_z, 0, "no slab +z triangles checked")


if __name__ == "__main__":
    unittest.main()
