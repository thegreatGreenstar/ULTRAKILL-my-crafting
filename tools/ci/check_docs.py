#!/usr/bin/env python3
"""Check documentation shape, links, citation keys and skill frontmatter.

Usage:
    python3 tools/ci/check_docs.py [--root PATH] [--strict]

Exit status is 1 when any error exists, or when --strict turns warnings into
errors.
"""
from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

SPDX_LINE = "<!-- SPDX-License-Identifier: MIT -->"
REF_KEY_RE = re.compile(r"^\* \*\*\[([A-Z][A-Z0-9-]*)\]\*\*")
CITATION_RE = re.compile(r"\[([A-Z][A-Z0-9-]*)\]")
LINK_RE = re.compile(r"\[[^\]]*\]\(([^)\s]+)(?:\s+\"[^\"]*\")?\)")
HEADING_RE = re.compile(r"^(#{1,6})\s+(.*?)\s*#*\s*$")
SKILL_DIR_RE = re.compile(r"^[a-z0-9]+(-[a-z0-9]+)*$")
SKIP_SCHEMES = ("http://", "https://", "mailto:", "data:", "tel:")

ROOT_REQUIRED = (
    "README.md",
    "AGENTS.md",
    "LICENSE",
    "THIRD_PARTY_NOTICES.md",
    "docs/refs.md",
)


def visible_lines(text: str):
    """Yield lines outside fenced code blocks, with inline code blanked."""
    in_fence = False
    for raw in text.splitlines():
        stripped = raw.strip()
        if stripped.startswith("```") or stripped.startswith("~~~"):
            in_fence = not in_fence
            continue
        if in_fence:
            continue
        yield re.sub(r"`[^`]*`", "", raw)


def slugify(heading: str) -> str:
    text = heading.strip().lower()
    text = re.sub(r"[^\w\- ]", "", text)
    return text.replace(" ", "-")


def parse_anchors(text: str) -> set[str]:
    anchors: set[str] = set()
    counts: dict[str, int] = {}
    for line in visible_lines(text):
        match = HEADING_RE.match(line)
        if not match:
            continue
        base = slugify(match.group(2))
        index = counts.get(base, 0)
        anchors.add(base if index == 0 else f"{base}-{index}")
        counts[base] = index + 1
    return anchors


def strip_links_and_urls(line: str) -> str:
    line = re.sub(r"\[[^\]]*\]\([^)]*\)", " ", line)
    line = re.sub(r"https?://\S+", " ", line)
    return line


def check(root: Path, strict: bool = False) -> list[tuple[str, str, str]]:
    """Return a list of (severity, relative path, message)."""
    issues: list[tuple[str, str, str]] = []

    def error(path: str, message: str) -> None:
        issues.append(("ERROR", path, message))

    def warn(path: str, message: str) -> None:
        issues.append(("WARN", path, message))

    for rel in ROOT_REQUIRED:
        if not (root / rel).is_file():
            error(rel, "required file is missing")

    docs_dir = root / "docs"
    docs = sorted(docs_dir.glob("*.md")) if docs_dir.is_dir() else []
    if not docs:
        error("docs", "no documentation files found")

    for path in [root / "README.md", root / "AGENTS.md", root / "THIRD_PARTY_NOTICES.md", *docs]:
        if not path.is_file():
            continue
        rel = path.relative_to(root).as_posix()
        lines = path.read_text(encoding="utf-8").splitlines()
        if not lines or lines[0].strip() != SPDX_LINE:
            error(rel, f"first line must be {SPDX_LINE}")
        visible = list(visible_lines(path.read_text(encoding="utf-8")))
        h1 = [line for line in visible if HEADING_RE.match(line) and HEADING_RE.match(line).group(1) == "#"]
        if len(h1) != 1:
            error(rel, f"expected one H1 heading, found {len(h1)}")
        if path.parent == docs_dir:
            if not any(HEADING_RE.match(line) and HEADING_RE.match(line).group(1) == "##"
                       and HEADING_RE.match(line).group(2).strip() == "Index" for line in visible):
                error(rel, "missing '## Index' section")

    # README lists every docs file.
    readme = root / "README.md"
    if readme.is_file():
        readme_text = readme.read_text(encoding="utf-8")
        targets = set()
        for line in visible_lines(readme_text):
            for match in LINK_RE.finditer(line):
                href = match.group(1).split("#", 1)[0]
                if href and not href.startswith(SKIP_SCHEMES):
                    targets.add((root / href).resolve())
        for path in docs:
            if path.resolve() not in targets:
                error("README.md", f"Contents table is missing a link to docs/{path.name}")

    # Relative links and anchors.
    markdown_files = [p for p in [root / "README.md", root / "AGENTS.md", root / "THIRD_PARTY_NOTICES.md", *docs] if p.is_file()]
    skills_dir = root / ".opencode" / "skills"
    if skills_dir.is_dir():
        markdown_files.extend(sorted(skills_dir.glob("*/SKILL.md")))

    anchor_cache: dict[Path, set[str]] = {}

    def anchors_for(path: Path) -> set[str]:
        if path not in anchor_cache:
            anchor_cache[path] = parse_anchors(path.read_text(encoding="utf-8"))
        return anchor_cache[path]

    for path in markdown_files:
        rel = path.relative_to(root).as_posix()
        for line in visible_lines(path.read_text(encoding="utf-8")):
            for match in LINK_RE.finditer(line):
                href = match.group(1)
                if href.startswith(SKIP_SCHEMES):
                    continue
                target_part, _, fragment = href.partition("#")
                if target_part:
                    target = (path.parent / target_part).resolve()
                    if not target.exists():
                        error(rel, f"broken link '{href}'")
                        continue
                else:
                    target = path.resolve()
                if fragment and target.is_file() and target.suffix == ".md":
                    if fragment not in anchors_for(target):
                        error(rel, f"broken anchor '{href}'")

    # Citation keys.
    refs_path = root / "docs" / "refs.md"
    defined: list[str] = []
    if refs_path.is_file():
        for line in refs_path.read_text(encoding="utf-8").splitlines():
            match = REF_KEY_RE.match(line)
            if match:
                defined.append(match.group(1))
        seen: set[str] = set()
        for key in defined:
            if key in seen:
                error("docs/refs.md", f"duplicate reference key [{key}]")
            seen.add(key)
        defined_set = set(defined)
        used: set[str] = set()
        cite_files = [p for p in markdown_files if p.resolve() != refs_path.resolve()]
        for path in cite_files:
            rel = path.relative_to(root).as_posix()
            for line in visible_lines(path.read_text(encoding="utf-8")):
                cleaned = strip_links_and_urls(line)
                for key in CITATION_RE.findall(cleaned):
                    used.add(key)
                    if key not in defined_set:
                        error(rel, f"undefined citation key [{key}]")
        for key in defined:
            if key not in used:
                warn("docs/refs.md", f"reference key [{key}] is never cited outside refs.md")

    # Skills.
    if skills_dir.is_dir():
        for skill_dir in sorted(p for p in skills_dir.iterdir() if p.is_dir()):
            rel = skill_dir.relative_to(root).as_posix()
            skill_file = skill_dir / "SKILL.md"
            if not SKILL_DIR_RE.match(skill_dir.name):
                error(rel, "skill directory name must be lowercase kebab-case")
            if not skill_file.is_file():
                error(rel, "SKILL.md is missing")
                continue
            text = skill_file.read_text(encoding="utf-8")
            if not text.startswith("---\n"):
                error(f"{rel}/SKILL.md", "missing YAML frontmatter")
                continue
            end = text.find("\n---", 4)
            if end == -1:
                error(f"{rel}/SKILL.md", "unterminated frontmatter")
                continue
            front = text[4:end]
            fields: dict[str, str] = {}
            for line in front.splitlines():
                if ":" in line and not line.startswith((" ", "\t")):
                    key, value = line.split(":", 1)
                    fields[key.strip()] = value.strip().strip('"').strip("'")
            if not fields.get("name"):
                error(f"{rel}/SKILL.md", "frontmatter needs name")
            description = fields.get("description", "")
            if not description:
                error(f"{rel}/SKILL.md", "frontmatter needs description")
            elif "Use it" not in description:
                warn(f"{rel}/SKILL.md", "description should say when to use the skill")
            if SPDX_LINE not in text.split("---", 2)[-1][:200]:
                error(f"{rel}/SKILL.md", f"body must start with {SPDX_LINE}")
    else:
        warn(".opencode/skills", "no project skills directory found")

    if strict:
        issues = [("ERROR", rel, msg) if sev == "WARN" else (sev, rel, msg) for sev, rel, msg in issues]
    return issues


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[2])
    parser.add_argument("--strict", action="store_true", help="treat warnings as errors")
    args = parser.parse_args(argv)
    root = args.root.resolve()
    issues = check(root, strict=args.strict)
    for severity, rel, message in issues:
        print(f"{severity}: {rel}: {message}", file=sys.stderr)
    errors = sum(1 for sev, _, _ in issues if sev == "ERROR")
    warnings = sum(1 for sev, _, _ in issues if sev == "WARN")
    if errors:
        print(f"docs check failed: {errors} error(s), {warnings} warning(s)", file=sys.stderr)
        return 1
    print(f"docs check passed: {warnings} warning(s)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
