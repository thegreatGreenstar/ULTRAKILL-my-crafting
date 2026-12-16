# SPDX-License-Identifier: MIT
"""Contract checks for docs/protocol.md.

These tests prove the document shape and the binary layout tables before the
Rust and C# implementations exist. They do not run the protocol.
"""
from __future__ import annotations

import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PROTOCOL = ROOT / "docs" / "protocol.md"
HEADING_RE = re.compile(r"^(#{1,6})\s+(.*?)\s*#*\s*$")
LINK_RE = re.compile(r"\[[^\]]*\]\(([^)\s]+)(?:\s+\"[^\"]*\")?\)")
CODE_RE = re.compile(r"`([^`]+)`")

REQUIRED_SECTIONS = (
    "Scope and status",
    "Version negotiation",
    "Control channel and discovery",
    "Message framing",
    "Handshake messages",
    "Input messages",
    "State and HUD messages",
    "World messages",
    "Switch messages",
    "Frame transport",
    "Frame header and pixel layout",
    "Horizon texture limits",
    "Error and disconnect handling",
    "Constants",
    "Verification",
)

REQUIRED_MESSAGES = (
    "hello",
    "welcome",
    "ready",
    "ready_ack",
    "ping",
    "pong",
    "error",
    "bye",
    "input",
    "input_reset",
    "pointer",
    "focus",
    "state",
    "hud",
    "world",
    "world_close",
    "player",
    "section_unload",
    "block_def",
    "section",
    "switch",
    "switch_ack",
)

REQUIRED_ERROR_CODES = (
    "auth_failed",
    "unsupported_version",
    "transport_unavailable",
    "mapping_mismatch",
    "handshake_failed",
    "busy",
    "unknown_message",
    "bad_message",
    "message_too_large",
    "bad_record",
    "frame_invalid",
    "display_failed",
    "timeout",
    "protocol_error",
    "internal_error",
    "shutting_down",
)


def slugify(heading: str) -> str:
    text = heading.strip().lower()
    text = re.sub(r"[^\w\- ]", "", text)
    return text.replace(" ", "-")


def visible_lines(text: str):
    in_fence = False
    for raw in text.splitlines():
        stripped = raw.strip()
        if stripped.startswith("```") or stripped.startswith("~~~"):
            in_fence = not in_fence
            continue
        if not in_fence:
            yield raw


def table_after(lines: list[str], marker: str) -> list[list[str]]:
    start = next(i for i, line in enumerate(lines) if marker in line)
    i = start + 1
    while i < len(lines) and not lines[i].lstrip().startswith("|"):
        i += 1
    if i == len(lines):
        raise AssertionError(f"no table after marker: {marker}")
    rows = []
    while i < len(lines) and lines[i].lstrip().startswith("|"):
        cells = [cell.strip() for cell in lines[i].strip().strip("|").split("|")]
        rows.append(cells)
        i += 1
    return rows


def layout_totals(rows: list[list[str]], size_col: int = 1) -> tuple[int, list[str]]:
    """Check offset/size rows are contiguous from 0 and return the end."""
    expected = 0
    problems = []
    for result_index, row in enumerate(rows[2:], start=1):
        if len(row) <= size_col:
            problems.append(f"row {result_index} has too few columns: {row}")
            continue
        try:
            offset = int(row[0])
        except ValueError:
            problems.append(f"row {result_index} has non-integer offset: {row[0]}")
            continue
        if offset != expected:
            problems.append(f"offset {offset} does not follow {expected}")
        try:
            size = int(row[size_col])
        except ValueError:
            # A variable-length row such as the record payload must start at the
            # end of the fixed fields and does not contribute to their total.
            continue
        expected = offset + size
    return expected, problems


class ProtocolDocTests(unittest.TestCase):
    def setUp(self):
        self.text = PROTOCOL.read_text(encoding="utf-8")
        self.lines = list(visible_lines(self.text))
        self.headings = [
            (len(match.group(1)), match.group(2))
            for line in self.lines
            if (match := HEADING_RE.match(line))
        ]

    def constants(self) -> dict[str, str]:
        rows = table_after(self.lines, "These constants are fixed in protocol version 1.")
        return {row[0]: row[1] for row in rows[2:]}

    def integer_constant(self, name: str) -> int:
        value = self.constants()[name]
        match = re.match(r"^(\d+)", value)
        self.assertIsNotNone(match, f"constant {name} is not numeric: {value}")
        return int(match.group(1))

    def test_required_sections_present(self):
        h2 = [title for level, title in self.headings if level == 2 and title != "Index"]
        self.assertEqual(h2, list(REQUIRED_SECTIONS))

    def test_index_links_every_h2(self):
        index_start = self.lines.index("## Index")
        index_links = []
        for line in self.lines[index_start + 1 :]:
            if line.startswith("## "):
                break
            if not line.startswith("* "):
                continue
            for match in LINK_RE.finditer(line):
                index_links.append(match.group(1))
        expected = [
            "#" + slugify(title)
            for level, title in self.headings
            if level == 2 and title != "Index"
        ]
        self.assertEqual(index_links, expected)

    def test_message_types_have_headings(self):
        h3_names = set()
        for level, title in self.headings:
            if level == 3:
                h3_names.update(CODE_RE.findall(title))
        self.assertEqual(set(REQUIRED_MESSAGES) - h3_names, set())

    def test_error_codes_match_error_table(self):
        rows = table_after(self.lines, "Error codes:")
        documented = {row[0].strip("`") for row in rows[2:]}
        self.assertEqual(documented, set(REQUIRED_ERROR_CODES))

    def test_record_header_is_twelve_contiguous_bytes(self):
        rows = table_after(self.lines, "Record header:")
        total, problems = layout_totals(rows)
        self.assertEqual(problems, [])
        self.assertEqual(total, 12)
        self.assertEqual(total, self.integer_constant("TCP record header size"))

    def test_section_base_is_twenty_contiguous_bytes(self):
        rows = table_after(self.lines, "Mod to plugin, binary record with kind 2.")
        total, problems = layout_totals(rows)
        self.assertEqual(problems, [])
        self.assertEqual(total, 20)
        self.assertEqual(self.integer_constant("Maximum section record payload"),
                         24 + 4 * 256 + 8192)

    def test_segment_header_is_sixty_four_contiguous_bytes(self):
        rows = table_after(self.lines, "The segment header is 64 bytes at offset 0:")
        total, problems = layout_totals(rows)
        self.assertEqual(problems, [])
        self.assertEqual(total, 64)
        self.assertEqual(total, self.integer_constant("Segment header size"))

    def test_frame_header_and_plane_descriptors_match_sizes(self):
        base_rows = table_after(self.lines, "Frame header base:")
        base_total, base_problems = layout_totals(base_rows)
        self.assertEqual(base_problems, [])
        self.assertEqual(base_total, 128)
        self.assertEqual(base_total, self.integer_constant("Slot header size"))

        plane_rows = table_after(self.lines, "Plane descriptor, repeated three times")
        plane_total, plane_problems = layout_totals(plane_rows)
        self.assertEqual(plane_problems, [])
        self.assertEqual(plane_total, 32)
        self.assertEqual(32 + 3 * plane_total, 128)

    def test_size_formulas_match_constants(self):
        max_plane = self.integer_constant("Maximum plane bytes")
        max_total = self.integer_constant("Maximum total plane bytes per frame")
        max_stride = self.integer_constant("Maximum slot stride")
        max_segment = self.integer_constant("Maximum segment size")
        self.assertEqual(max_plane, 4194304)
        self.assertEqual(max_total, max_plane)
        self.assertEqual(max_stride, ((128 + max_total + 63) // 64) * 64)
        self.assertEqual(max_segment, 128 + 3 * max_stride)

    def test_r8_row_padding_is_in_slot_sizing_and_validation(self):
        self.assertIn("align4(width_max) * height_max", self.text)
        self.assertIn("`stride` is `align4(width * bytes_per_pixel)`", self.text)
        self.assertIn("0 to 9007199254740991", self.text)
        width_max, height_max = 1023, 576
        color = width_max * height_max * 4
        stain = ((width_max + 3) & ~3) * height_max
        self.assertLess(color + stain, 4194304)
        self.assertNotEqual(stain, width_max * height_max)


if __name__ == "__main__":
    unittest.main()
