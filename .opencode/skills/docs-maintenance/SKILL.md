---
name: docs-maintenance
description: "Keep the project documentation consistent, linked and indexed. Use it when you add or edit a Markdown file in docs/, README.md, AGENTS.md or a skill. Use it also when a code change alters documented behaviour."
---
<!-- SPDX-License-Identifier: MIT -->

# Maintain documentation

The repository is written before it is built. A later session reads the docs, not this chat. Treat a stale document as a bug.

## Shape

- Every file in `docs/` starts with `<!-- SPDX-License-Identifier: MIT -->`, then one H1 title, then `## Index` with a link to each H2 in the file.
- A new file in `docs/` gets a row in the README `## Contents` table with a relative link from the repository root.
- Link to other docs with relative paths from the current file, for example `../../docs/design.md` from a skill directory, or `design.md` from another doc. Prefer plain text paths for files outside `docs/`.
- Keep the README, AGENTS.md and skills in plain prose. Do not splice clauses with an em dash. Do not join sentences with a semicolon. Do not use a spaced hyphen as a dash.
- State status. Mark unbuilt behaviour as proposed or as Direction and name where it is tracked.

## Workflow

1. Find the document that owns the topic. If none fits, add it to `docs/` and to the README Contents table.
2. Record the change where a later session will look: design decisions in `docs/design.md`, scope in `docs/direction.md`, open work in `docs/todo.md`, checks in `docs/testing.md`.
3. Cite every outside fact through the `cite-sources` skill.
4. When a feature lands or a check is added, update the matching doc in the same change. Remove finished items from `docs/todo.md` and say so in the commit.
5. Run `python3 tools/ci/check_docs.py --strict` and `python3 -m unittest discover -s tests -p 'test_*.py'`.
6. For a new skill, place `SKILL.md` at `.opencode/skills/<kebab-case-id>/SKILL.md` with `name` and a `description` that includes "Use it when ...". Supporting files stay beside it.
