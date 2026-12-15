"""Tests for tools/ci/check_docs.py."""
from __future__ import annotations

import importlib.util
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("check_docs", ROOT / "tools" / "ci" / "check_docs.py")
check_docs = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(check_docs)

SPDX = "<!-- SPDX-License-Identifier: MIT -->"


def write(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")


class Fixture:
    def __init__(self, tmp: str):
        self.root = Path(tmp)
        write(self.root / "LICENSE", "MIT\n")
        write(self.root / "AGENTS.md", f"{SPDX}\n# Agents\n")
        write(self.root / "THIRD_PARTY_NOTICES.md", f"{SPDX}\n# Notices\n")
        write(
            self.root / "README.md",
            f"{SPDX}\n# Project\n\n## Contents\n\n| Doc | Covers |\n| --- | --- |\n"
            "| [docs/why.md](docs/why.md) | Why |\n"
            "| [docs/refs.md](docs/refs.md) | Sources |\n",
        )
        write(
            self.root / "docs" / "refs.md",
            f"{SPDX}\n# References\n\n## Index\n\n* [Sources](#sources)\n\n## Sources\n\n"
            "* **[UKP]** example source, accessed 2026-12-15. Licence: MIT. https://example.com\n",
        )
        write(
            self.root / "docs" / "why.md",
            f"{SPDX}\n# Why\n\n## Index\n\n* [Reason](#reason)\n\n## Reason\n\nFact [UKP].\n",
        )
        write(
            self.root / ".opencode" / "skills" / "demo-skill" / "SKILL.md",
            "---\nname: demo-skill\ndescription: \"Do a demo. Use it when testing.\"\n---\n"
            f"{SPDX}\n\n# Demo\n",
        )

    def run(self, strict: bool = True):
        return check_docs.check(self.root, strict=strict)

    def errors(self, strict: bool = True):
        return [issue for issue in self.run(strict) if issue[0] == "ERROR"]


class CheckDocsTests(unittest.TestCase):
    def test_valid_fixture_passes(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = Fixture(tmp)
            self.assertEqual(fixture.errors(strict=True), [])

    def test_missing_spdx_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = Fixture(tmp)
            write(fixture.root / "docs" / "why.md", "# Why\n\n## Index\n\n## Reason\n\nFact [UKP].\n")
            messages = [m for _, _, m in fixture.errors()]
            self.assertTrue(any("first line must be" in m for m in messages), messages)

    def test_missing_index_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = Fixture(tmp)
            write(fixture.root / "docs" / "why.md", f"{SPDX}\n# Why\n\n## Reason\n\nFact [UKP].\n")
            messages = [m for _, _, m in fixture.errors()]
            self.assertTrue(any("Index" in m for m in messages), messages)

    def test_readme_missing_doc_row_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = Fixture(tmp)
            write(fixture.root / "README.md", f"{SPDX}\n# Project\n\n## Contents\n")
            messages = [m for _, _, m in fixture.errors()]
            self.assertTrue(any("Contents table" in m for m in messages), messages)

    def test_broken_relative_link_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = Fixture(tmp)
            with (fixture.root / "docs" / "why.md").open("a", encoding="utf-8") as handle:
                handle.write("\nSee [missing](nope.md).\n")
            messages = [m for _, _, m in fixture.errors()]
            self.assertTrue(any("broken link" in m for m in messages), messages)

    def test_broken_anchor_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = Fixture(tmp)
            with (fixture.root / "docs" / "why.md").open("a", encoding="utf-8") as handle:
                handle.write("\nSee [bad](#not-a-heading).\n")
            messages = [m for _, _, m in fixture.errors()]
            self.assertTrue(any("broken anchor" in m for m in messages), messages)

    def test_undefined_citation_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = Fixture(tmp)
            with (fixture.root / "docs" / "why.md").open("a", encoding="utf-8") as handle:
                handle.write("\nMore [NOPE].\n")
            messages = [m for _, _, m in fixture.errors()]
            self.assertTrue(any("undefined citation" in m for m in messages), messages)

    def test_duplicate_reference_key_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = Fixture(tmp)
            with (fixture.root / "docs" / "refs.md").open("a", encoding="utf-8") as handle:
                handle.write("* **[UKP]** duplicate entry\n")
            messages = [m for _, _, m in fixture.errors()]
            self.assertTrue(any("duplicate reference key" in m for m in messages), messages)

    def test_unused_key_warns_without_strict(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = Fixture(tmp)
            with (fixture.root / "docs" / "refs.md").open("a", encoding="utf-8") as handle:
                handle.write("* **[UNUSED]** never cited\n")
            issues = fixture.run(strict=False)
            self.assertTrue(any(sev == "WARN" and "never cited" in msg for sev, _, msg in issues), issues)
            self.assertEqual(fixture.errors(strict=True)[0][0], "ERROR")

    def test_skill_missing_description_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = Fixture(tmp)
            write(
                fixture.root / ".opencode" / "skills" / "demo-skill" / "SKILL.md",
                f"---\nname: demo-skill\n---\n{SPDX}\n\n# Demo\n",
            )
            messages = [m for _, _, m in fixture.errors()]
            self.assertTrue(any("needs description" in m for m in messages), messages)

    def test_skill_bad_directory_name_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = Fixture(tmp)
            bad = fixture.root / ".opencode" / "skills" / "Bad_Name"
            write(bad / "SKILL.md", f"---\nname: bad\ndescription: \"Use it.\"\n---\n{SPDX}\n")
            messages = [m for _, _, m in fixture.errors()]
            self.assertTrue(any("kebab-case" in m for m in messages), messages)

    def test_broken_skill_link_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = Fixture(tmp)
            skill = fixture.root / ".opencode" / "skills" / "demo-skill" / "SKILL.md"
            with skill.open("a", encoding="utf-8") as handle:
                handle.write("\nSee [gone](references/gone.md).\n")
            messages = [m for _, _, m in fixture.errors()]
            self.assertTrue(any("broken link" in m for m in messages), messages)


if __name__ == "__main__":
    unittest.main()
