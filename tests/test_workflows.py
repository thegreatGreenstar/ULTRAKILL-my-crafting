# SPDX-License-Identifier: MIT
"""Tests for the GitHub Actions workflows."""
from __future__ import annotations

import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
DOCS_WORKFLOW = ROOT / ".github" / "workflows" / "docs.yml"


def step_block(lines: list[str], marker: str) -> list[str]:
    """Return the step that contains marker, from its dash line to the next step."""
    start = next(i for i, line in enumerate(lines) if marker in line)
    indent = len(lines[start]) - len(lines[start].lstrip())
    block = [lines[start]]
    for line in lines[start + 1 :]:
        stripped = line.lstrip()
        if stripped.startswith("- ") and len(line) - len(stripped) <= indent:
            break
        block.append(line)
    return block


class DocsWorkflowTests(unittest.TestCase):
    def test_checkout_initializes_sha256_repository(self):
        # The repository uses the SHA-256 object format. actions/checkout runs a
        # plain `git init`, which defaults to SHA-1 unless GIT_DEFAULT_HASH says
        # otherwise, and a SHA-1 client cannot fetch from a SHA-256 server.
        lines = DOCS_WORKFLOW.read_text(encoding="utf-8").splitlines()
        checkout = "\n".join(step_block(lines, "actions/checkout"))
        self.assertIn("GIT_DEFAULT_HASH: sha256", checkout)


if __name__ == "__main__":
    unittest.main()
