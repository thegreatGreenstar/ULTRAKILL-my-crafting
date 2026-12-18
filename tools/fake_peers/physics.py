# SPDX-License-Identifier: MIT
"""A rough model of V1 dropping onto streamed block faces.

The fake peers carry real section messages; this module turns the received
blocks back into the horizontal faces the real mesher would emit and steps a
falling foot against them. Two integrators run side by side: a naive one that
moves first and judges afterwards, and a swept one that stops at the first
face crossed. The naive integrator reproduces the tunneling ULTRAKILL shows
when a slam drives V1 through a thin collision surface, and the swept one is
the behaviour we want the real plugin to have.

It shares no code with the plugin or the mod on purpose, like the rest of the
harness.
"""
from __future__ import annotations

from dataclasses import dataclass

# Unity units, matching the real conversion of two per block.
UNITS_PER_BLOCK: float = 2.0
# A rough ULTRAKILL gravity and its fixed physics step.
GRAVITY: float = -25.0
FIXED_STEP: float = 0.02
# A naive solver can push a shallow overlap back out; deeper is a tunnel.
MAX_DEPENETRATION: float = 0.25


@dataclass(frozen=True)
class Face:
    """One horizontal top face of a solid block, in Unity units."""

    y: float
    x0: float
    x1: float
    z0: float
    z1: float

    def covers(self, x: float, z: float) -> bool:
        return self.x0 <= x <= self.x1 and self.z0 <= z <= self.z1


def top_faces(solid: set[tuple[int, int, int]]) -> list[Face]:
    """The upward faces of a block set, the ones a falling body hits."""
    faces: list[Face] = []
    for x, y, z in sorted(solid):
        if (x, y + 1, z) in solid:
            continue
        faces.append(
            Face(
                y=(y + 1) * UNITS_PER_BLOCK,
                x0=x * UNITS_PER_BLOCK,
                x1=(x + 1) * UNITS_PER_BLOCK,
                z0=z * UNITS_PER_BLOCK,
                z1=(z + 1) * UNITS_PER_BLOCK,
            )
        )
    return faces


def lift_target(faces: list[Face], x: float, z: float, feet_y: float) -> float | None:
    """The nearest exit upward for a body inside a solid region.

    There is no face near a body buried in a solid region, so the search runs
    from far above and sees every top face in the column. The nearest way out
    is the lowest one above the feet, not the highest.
    """
    above = [face.y for face in faces if face.covers(x, z) and face.y > feet_y + 0.05]
    return min(above) if above else None


@dataclass
class DropResult:
    landed: bool
    rest_y: float | None
    tunneled: bool
    deepest: float
    steps: int


def drop(
    start_y: float,
    velocity_y: float,
    faces: list[Face],
    x: float,
    z: float,
    swept: bool,
    steps: int = 500,
) -> DropResult:
    """Drop a point foot at (x, z) from start_y and report what happened.

    A face counts when the foot's column is inside it. The swept integrator
    stops on the highest face crossed in a step. The naive one moves the whole
    step and then judges: a shallow overshoot is depenetrated back to the
    face, a deep one is a tunnel and the body keeps falling.
    """
    y = start_y
    vy = velocity_y
    deepest = 0.0
    tunneled = False
    for step in range(steps):
        vy += GRAVITY * FIXED_STEP
        next_y = y + vy * FIXED_STEP
        crossed = [
            face for face in faces if face.covers(x, z) and next_y <= face.y < y
        ]
        if crossed:
            face = max(crossed, key=lambda candidate: candidate.y)
            overshoot = face.y - next_y
            if swept or overshoot <= MAX_DEPENETRATION:
                return DropResult(
                    True, face.y, tunneled, max(deepest, overshoot), step + 1
                )
            # It passed through this surface; a lower one may still stop it,
            # but the tunnel already happened.
            tunneled = True
            deepest = max(deepest, overshoot)
        y = next_y
    under = any(face.covers(x, z) and face.y > y for face in faces)
    return DropResult(False, None, tunneled or under, deepest, steps)


@dataclass
class FallCase:
    """One scripted fall: a body, a floor that may arrive late, and policies."""

    faces: list[Face]
    start_y: float
    velocity_y: float
    swept: bool
    hold: bool
    stream_delay: int = 0
    steps: int = 500


def simulate(case: FallCase, x: float, z: float) -> DropResult:
    """Like drop, but the faces only exist after stream_delay steps.

    With hold, the body is frozen until the world has arrived, the way the
    plugin holds V1 after a teleport until its ground is built. Without it,
    the body keeps falling into a world that is not there yet.
    """
    y = case.start_y
    vy = case.velocity_y
    deepest = 0.0
    for step in range(case.steps):
        available = case.faces if step >= case.stream_delay else []
        if case.hold and step < case.stream_delay:
            continue
        vy += GRAVITY * FIXED_STEP
        next_y = y + vy * FIXED_STEP
        crossed = [
            face for face in available if face.covers(x, z) and next_y <= face.y < y
        ]
        if crossed:
            face = max(crossed, key=lambda candidate: candidate.y)
            overshoot = face.y - next_y
            if case.swept or overshoot <= MAX_DEPENETRATION:
                return DropResult(True, face.y, False, max(deepest, overshoot), step + 1)
            deepest = max(deepest, overshoot)
        y = next_y
    under = any(face.covers(x, z) and face.y > y for face in case.faces)
    return DropResult(
        False, None, deepest > MAX_DEPENETRATION or under, deepest, case.steps
    )


@dataclass(frozen=True)
class Wall:
    """One vertical face of a solid block facing -x, in Unity units."""

    x: float
    y0: float
    y1: float
    z0: float
    z1: float

    def spans(self, y: float, z: float) -> bool:
        return self.y0 <= y <= self.y1 and self.z0 <= z <= self.z1


def x_walls(solid: set[tuple[int, int, int]]) -> list[Wall]:
    """The -x faces of a block set, the ones a body moving in +x hits."""
    walls: list[Wall] = []
    for x, y, z in sorted(solid):
        if (x - 1, y, z) in solid:
            continue
        walls.append(
            Wall(
                x=x * UNITS_PER_BLOCK,
                y0=y * UNITS_PER_BLOCK,
                y1=(y + 1) * UNITS_PER_BLOCK,
                z0=z * UNITS_PER_BLOCK,
                z1=(z + 1) * UNITS_PER_BLOCK,
            )
        )
    return walls


@dataclass
class WalkResult:
    position: tuple[float, float, float]
    embedded_steps: int
    min_clearance: float
    moved: float


# The Minecraft player box, in blocks: 0.6 wide, 1.8 tall.
HALF_WIDTH: float = 0.3
BODY_HEIGHT: float = 1.8


def _covers(box: tuple[tuple[float, float, float], tuple[float, float, float]]) -> list[tuple[int, int, int]]:
    """Every block cell the box touches, as a small list."""
    low, high = box
    cells: list[tuple[int, int, int]] = []
    for x in range(int(low[0] // 1), int(high[0] // 1) + 1):
        for y in range(int(low[1] // 1), int(high[1] // 1) + 1):
            for z in range(int(low[2] // 1), int(high[2] // 1) + 1):
                cells.append((x, y, z))
    return cells


def _box(position: tuple[float, float, float]) -> tuple[tuple[float, float, float], tuple[float, float, float]]:
    x, y, z = position
    return (
        (x - HALF_WIDTH, y, z - HALF_WIDTH),
        (x + HALF_WIDTH, y + BODY_HEIGHT, z + HALF_WIDTH),
    )


def _overlaps(
    position: tuple[float, float, float], solid: set[tuple[int, int, int]]
) -> bool:
    for cell in _covers(_box(position)):
        if cell in solid:
            return True
    return False


def _floor_under(x: float, z: float, y: float, solid: set[tuple[int, int, int]]) -> float:
    """The highest block top at or below y under the body's footprint."""
    top = float("-inf")
    for cell in _covers(((x - HALF_WIDTH, y - 1.0, z - HALF_WIDTH), (x + HALF_WIDTH, y, z + HALF_WIDTH))):
        if cell in solid and cell[1] + 1 <= y + 1e-6:
            top = max(top, float(cell[1] + 1))
    return top


def walk(
    solid: set[tuple[int, int, int]],
    start: tuple[float, float, float],
    velocity_x: float,
    steps: int = 200,
    step_up: float = 0.0,
) -> WalkResult:
    """Walk a player box along +x with gravity, resolving against block cells.

    Each step tries the horizontal move (blocked by a solid cell, optionally
    stepping up ``step_up`` blocks), then the vertical move (landing on the
    highest top under the footprint). Reports any step where the box still
    intersects a block, and the lowest clearance above the floor.
    """
    position = start
    vy = 0.0
    embedded = 0
    clearance = float("inf")
    moved = 0.0
    for _ in range(steps):
        x, y, z = position
        target_x = x + velocity_x * FIXED_STEP
        if not _overlaps((target_x, y, z), solid):
            moved += abs(target_x - x)
            position = (target_x, y, z)
        elif step_up > 0.0:
            for lift in range(1, int(step_up / 0.1) + 1):
                lifted = y + lift * 0.1
                if not _overlaps((target_x, lifted, z), solid):
                    position = (target_x, lifted, z)
                    break

        x, y, z = position
        vy += GRAVITY * FIXED_STEP
        target_y = y + vy * FIXED_STEP
        if _overlaps((x, target_y, z), solid):
            top = _floor_under(x, z, y, solid)
            position = (x, max(top, y), z)
            vy = 0.0
        else:
            position = (x, target_y, z)

        if _overlaps(position, solid):
            embedded += 1
        floor = _floor_under(position[0], position[2], position[1] + 0.001, solid)
        if floor != float("-inf"):
            clearance = min(clearance, position[1] - floor)
    return WalkResult(position, embedded, clearance, moved)


@dataclass
class SlideResult:
    stopped: bool
    rest_x: float | None
    tunneled: bool
    deepest: float


def slide(
    start_x: float,
    velocity_x: float,
    walls: list[Wall],
    y: float,
    z: float,
    radius: float,
    swept: bool,
) -> SlideResult:
    """Move a body of ``radius`` along +x for one fixed step into walls.

    The swept move stops with its side at the wall. The naive one moves the
    whole step and then judges: a shallow overlap is pushed back out, a deep
    one is a tunnel.
    """
    end_x = start_x + velocity_x * FIXED_STEP
    crossed = [
        wall
        for wall in walls
        if wall.spans(y, z) and start_x + radius <= wall.x < end_x + radius
    ]
    if not crossed:
        return SlideResult(False, None, False, 0.0)
    wall = min(crossed, key=lambda candidate: candidate.x)
    rest = wall.x - radius
    overshoot = max(0.0, end_x - rest)
    if swept or overshoot <= MAX_DEPENETRATION:
        return SlideResult(True, rest, False, overshoot)
    return SlideResult(False, None, True, overshoot)
