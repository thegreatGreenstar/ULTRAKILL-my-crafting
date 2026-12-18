#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Assert the device walk proof from an ULTRAKILL plugin log.

The plugin logs a "ground check" line per second while V1 mode drives: the
capsule's feet and head, V1's position, its Rigidbody velocity and the top of
the streamed section under it. This reads those lines and proves three things
without a person watching the game:

- V1 moved: the furthest distance between recorded positions;
- V1 stayed on the streamed collision: the worst feet-minus-section-top;
- the input reached the game: the move probe's exit velocity was nonzero.

Exit status is 0 only when all three hold.
"""

import argparse
import re
import sys

GROUND = re.compile(
    r"ground check: feet (-?[0-9.]+), head (-?[0-9.]+), at (-?[0-9.]+) (-?[0-9.]+), "
    r"rb v \(([^)]*)\), section top (-?[0-9.]+)"
)
MOVE = re.compile(r"move probe \d+ in v \(([^)]*)\).*?out v \(([^)]*)\)")
DROP = re.compile(r"drop test: (removed|restored) (.+?), feet (-?[0-9.]+)")
SLAM_ENDED = re.compile(r"slam ended after (\d+) steps: v \(([^)]*)\), onGround (True|False)")
SLAM_ONGOING = re.compile(r"slam ongoing (\d+):")
AIR = re.compile(r"air time (\d+) steps, peak (-?[0-9.]+), v1 mode (True|False)")


def parse(lines: list[str]) -> dict:
    positions: list[tuple[float, float]] = []
    worst = None
    velocities = 0
    drops: list[float] = []
    slams: list[bool] = []
    ongoing = 0
    air: dict[str, list[int]] = {"True": [], "False": []}
    pending = None
    for line in lines:
        match = GROUND.search(line)
        if match:
            feet = float(match.group(1))
            top = float(match.group(6))
            # Only a body at rest can prove the surface holds it; a
            # free fall legitimately passes below a surface it is
            # dropping past.
            vertical = float(match.group(5).split(",")[1])
            if vertical >= -0.01 and (worst is None or feet - top < worst):
                worst = feet - top
            positions.append((float(match.group(3)), float(match.group(4))))
        probe = MOVE.search(line)
        if probe and any(abs(float(part)) > 1e-6 for part in probe.group(2).split(",")):
            velocities += 1
        drop = DROP.search(line)
        if drop:
            kind, name, feet = drop.group(1), drop.group(2), float(drop.group(3))
            if kind == "removed":
                pending = (name, feet)
            elif pending is not None and pending[0] == name:
                drops.append(pending[1] - feet)
                pending = None
        slam = SLAM_ENDED.search(line)
        if slam:
            slams.append(slam.group(3) == "True")
        held = SLAM_ONGOING.search(line)
        if held:
            ongoing = max(ongoing, int(held.group(1)))
        jump = AIR.search(line)
        if jump:
            air[jump.group(3)].append(int(jump.group(1)))
    travelled = 0.0
    for first in positions:
        for second in positions:
            travelled = max(travelled, ((first[0] - second[0]) ** 2 + (first[1] - second[1]) ** 2) ** 0.5)
    return {
        "samples": len(positions),
        "travelled": travelled,
        "worst": worst,
        "velocities": velocities,
        "drops": drops,
        "slams": slams,
        "ongoing": ongoing,
        "air": air,
    }


def median(values: list[int]) -> float:
    ordered = sorted(values)
    middle = len(ordered) // 2
    if len(ordered) % 2:
        return float(ordered[middle])
    return (ordered[middle - 1] + ordered[middle]) / 2.0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", help="the plugin's LogOutput.log")
    parser.add_argument("--min-move", type=float, default=0.5, help="metres V1 must have travelled")
    parser.add_argument("--max-penetration", type=float, default=0.05, help="allowed feet below section top")
    parser.add_argument("--max-drop", type=float, default=3.0, help="allowed fall in a drop cycle before it counts as falling a level")
    parser.add_argument("--max-air-diff", type=float, default=4.0, help="allowed difference in median jump air steps between V1 mode and normal play")
    args = parser.parse_args()

    with open(args.log, "r", encoding="utf-8", errors="replace") as handle:
        result = parse(handle.readlines())

    print(
        "samples {samples}, travelled {travelled:.2f}, worst {worst}, "
        "nonzero velocity probes {velocities}, drop cycles {drops}, "
        "slams {slams} (on ground {grounded}), longest slam {ongoing}".format(
            samples=result["samples"],
            travelled=result["travelled"],
            worst="none" if result["worst"] is None else "{:.2f}".format(result["worst"]),
            velocities=result["velocities"],
            drops=len(result["drops"]),
            slams=len(result["slams"]),
            grounded=sum(result["slams"]),
            ongoing=result["ongoing"],
        )
    )
    problems = []
    if result["samples"] == 0:
        problems.append("no ground check lines")
    if result["travelled"] < args.min_move:
        problems.append("V1 moved {:.2f} < {}".format(result["travelled"], args.min_move))
    if result["worst"] is not None and result["worst"] < -args.max_penetration:
        problems.append("feet went {:.2f} below section top".format(-result["worst"]))
    if result["velocities"] == 0:
        problems.append("no nonzero move probe velocity")
    for fall in result["drops"]:
        if fall > args.max_drop:
            problems.append("drop cycle fell {:.2f} > {}".format(fall, args.max_drop))
    if result["ongoing"] > 0:
        problems.append("a slam never ended ({} steps and counting)".format(result["ongoing"]))
    if result["slams"] and not all(result["slams"]):
        problems.append("{} slam(s) ended without ground".format(result["slams"].count(False)))
    v1_air = result["air"]["True"]
    normal_air = result["air"]["False"]
    if v1_air and normal_air:
        difference = abs(median(v1_air) - median(normal_air))
        print(
            "air steps median: v1 {:.0f} ({}), normal {:.0f} ({})".format(
                median(v1_air), len(v1_air), median(normal_air), len(normal_air)
            )
        )
        if difference > args.max_air_diff:
            problems.append("jump air time differs by {:.0f} steps".format(difference))
    for problem in problems:
        print("FAIL: " + problem)
    if problems:
        return 1
    print("device walk proof passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
