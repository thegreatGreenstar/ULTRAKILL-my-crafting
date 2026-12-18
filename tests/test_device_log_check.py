# SPDX-License-Identifier: MIT
"""Tests for tools/ci/check_device_log.py."""
from __future__ import annotations

import importlib.util
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("check_device_log", ROOT / "tools" / "ci" / "check_device_log.py")
check_device_log = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(check_device_log)


def ground(feet: float, at: tuple[float, float], top: float, v: str = "(0.0, 0.0, 0.0)") -> str:
    return (
        "ground check: feet {feet}, head {head}, at {x} {z}, rb v {v}, "
        "section top {top}, pair v1 98.3 mc 63.0".format(
            feet=feet, head=feet + 3.5, x=at[0], z=at[1], top=top, v=v
        )
    )


def probe(out: str) -> str:
    return "move probe 120 in v (0.0, 0.0, 0.0), out v " + out + ", inputDir (0.00, 0.00, 1.00)"


class ParseTest(unittest.TestCase):
    def test_moving_on_top_passes(self) -> None:
        lines = [
            ground(86.28, (-82.75, 342.70), 86.28),
            ground(86.28, (-80.00, 342.70), 86.28),
            probe("(0.0, 0.0, 4.1)"),
        ]
        result = check_device_log.parse(lines)
        self.assertEqual(result["samples"], 2)
        self.assertAlmostEqual(result["travelled"], 2.75)
        self.assertAlmostEqual(result["worst"], 0.0)
        self.assertEqual(result["velocities"], 1)

    def test_standing_still_is_no_proof(self) -> None:
        result = check_device_log.parse([ground(86.28, (-82.75, 342.70), 86.28)])
        self.assertEqual(result["travelled"], 0.0)

    def test_penetration_is_recorded(self) -> None:
        result = check_device_log.parse(
            [
                ground(86.28, (0.0, 0.0), 86.28),
                ground(85.90, (1.0, 0.0), 86.28),
            ]
        )
        self.assertAlmostEqual(result["worst"], -0.38)

    def test_falling_below_a_surface_is_not_penetration(self) -> None:
        result = check_device_log.parse(
            [
                ground(86.28, (0.0, 0.0), 86.28),
                ground(60.00, (0.0, 0.0), 86.28, v="(0.0, -12.0, 0.0)"),
            ]
        )
        self.assertAlmostEqual(result["worst"], 0.0)

    def test_zero_velocity_probe_is_not_counted(self) -> None:
        result = check_device_log.parse([probe("(0.0, 0.0, 0.0)")])
        self.assertEqual(result["velocities"], 0)

    def test_unparsed_lines_are_ignored(self) -> None:
        result = check_device_log.parse(["nothing here", "ground check: short"])
        self.assertEqual(result["samples"], 0)
        self.assertIsNone(result["worst"])

    def test_drop_cycle_records_the_fall(self) -> None:
        lines = [
            "dev drop test: removed ukmc-section -4,3,6, feet 88.28",
            "dev drop test: restored ukmc-section -4,3,6, feet 87.55, v (0.0, -4.0, 0.0)",
        ]
        result = check_device_log.parse(lines)
        self.assertEqual(len(result["drops"]), 1)
        self.assertAlmostEqual(result["drops"][0], 0.73)

    def test_unmatched_restore_is_ignored(self) -> None:
        result = check_device_log.parse(
            ["dev drop test: restored ukmc-section -4,3,6, feet 87.55, v (0.0, -4.0, 0.0)"]
        )
        self.assertEqual(result["drops"], [])

    def test_slam_landing_is_recorded(self) -> None:
        result = check_device_log.parse(
            ["slam ended after 12 steps: v (0.0, 0.0, 0.0), onGround True"]
        )
        self.assertEqual(result["slams"], [True])
        self.assertEqual(result["ongoing"], 0)

    def test_slam_without_ground_is_recorded(self) -> None:
        result = check_device_log.parse(
            ["slam ended after 8 steps: v (0.0, 0.0, 0.0), onGround False"]
        )
        self.assertEqual(result["slams"], [False])

    def test_stuck_slam_is_recorded(self) -> None:
        result = check_device_log.parse(
            ["slam ongoing 120: v (0.0, -100.0, 0.0), onGround False, touching False"]
        )
        self.assertEqual(result["ongoing"], 120)
        self.assertEqual(result["slams"], [])

    def test_air_times_are_split_by_mode(self) -> None:
        result = check_device_log.parse(
            [
                "air time 40 steps, peak 2.10, v1 mode True",
                "air time 41 steps, peak 2.10, v1 mode True",
                "air time 39 steps, peak 2.10, v1 mode False",
            ]
        )
        self.assertEqual(result["air"]["True"], [40, 41])
        self.assertEqual(result["air"]["False"], [39])
        self.assertAlmostEqual(check_device_log.median([40, 41]), 40.5)
        self.assertAlmostEqual(check_device_log.median([39]), 39.0)


if __name__ == "__main__":
    unittest.main()
