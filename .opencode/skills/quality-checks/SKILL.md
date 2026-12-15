---
name: quality-checks
description: "Run and extend the project's quality checks before finishing a change. Use it when preparing a change for review or commit, adding a script or test, or when a check fails. Use it also after changing docs, skills or tooling."
---
<!-- SPDX-License-Identifier: MIT -->

# Quality checks

Report what ran and what did not. A check that could not run because Windows, Minecraft or ULTRAKILL is missing is "not run", not "passed".

## Always

```sh
python3 -m unittest discover -s tests -p 'test_*.py'
python3 tools/ci/check_docs.py --strict
```

The docs checker validates SPDX headers, headings, the README Contents table, relative links and anchors, citation keys against `docs/refs.md`, and skill frontmatter. Its tests live in `tests/`.

## When code exists

- Rust mod: `cargo fmt --check`, `cargo clippy --all-targets -- -D warnings`, `cargo test`, then `cargo horizon-mod build` and `cargo horizon-mod check target/horizon-mod/<id>.hmod`.
- C# plugin: `dotnet build` where ULTRAKILL managed assemblies or stubs are available, plus unit tests for protocol-free logic.
- Protocol: shared fixtures that both halves serialize and parse in tests.
- Fake peers: protocol and frame tests that launch neither game.

Add each new command to `docs/testing.md` and to the `Checks` section of `AGENTS.md` in the same change.

## Rules

- Every fix gets a test that fails without it when practical.
- Tests never include Minecraft or ULTRAKILL files, extracted assets or real game frames. Use generated fixtures.
- Do not suppress a failing check. Fix the cause or report it.
- Keep CI light. The docs workflow runs the Python checks only.
- Before committing, check `git status` for stray game files, build output, dumps and secrets.
