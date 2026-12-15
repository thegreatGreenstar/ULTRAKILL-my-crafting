---
name: record-lesson
description: "Record what the work taught so the next session finds it. Use it after a bug took more than one attempt, when the same mistake happened twice, when a method worked, or when the user corrects how we work."
---
<!-- SPDX-License-Identifier: MIT -->

# Record a lesson

A lesson that stays in chat is lost. Put it where a later session reads.

| Lesson | Where | Form |
| --- | --- | --- |
| How Horizon, ULTRAKILL or a tool behaves, with its source | `docs/horizon.md` or `docs/upstream.md`, with a key from `docs/refs.md` | A short paragraph or table row with the citation |
| A fact from a new source | `docs/refs.md` | A new key with exact commit, date and licence. See `cite-sources` |
| A rule sessions keep breaking, or a correction from the maintainer | `AGENTS.md`, `## Rules` | One imperative bullet with the reason or the change that proved it |
| A step a session missed in a procedure | The matching skill in `.opencode/skills/` | One imperative line with the reason |
| A design decision or method | `docs/design.md`, with the reason | A paragraph or a `Decisions log` row |
| A new check or test level | `docs/testing.md` and `tools/ci/` or `tests/` | The command and what it catches |
| A gap in Horizon or upstream behaviour | `docs/todo.md` | An item with what to do and why |
| A script that worked | `tools/` with a usage line, plus a mention in `docs/testing.md` | The script stays, the scratchpad does not |

Prove it before you enshrine it. From one case, write what that case needed. Write a general rule only after a second case confirms it. If a lesson turns out wrong, correct it in place. Do not leave two rules that contradict each other.

Commit the lesson with the work that found it, or alone as a `docs:` change.
