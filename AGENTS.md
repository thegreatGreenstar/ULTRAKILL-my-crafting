<!-- SPDX-License-Identifier: MIT -->
# ULTRAKILL-my-crafting

This repository is a native Horizon mod that plays Minecraft 26.3 as V1 from ULTRAKILL. A hidden local ULTRAKILL process supplies V1's movement, weapons and HUD. Read [README.md](README.md) for the document index and [docs/design.md](docs/design.md) for the architecture.

The project is in its early phase. The shared protocol types exist under `protocol/`; the game mod and plugin do not yet.

## Rules

- **Cite each fact.** Add every outside source to [docs/refs.md](docs/refs.md) with a key, an exact commit or version, and its licence. Cite the key in text, for example [UKP]. Mark facts from memory or inference *(unverified)*. Never reuse or renumber a key. See the `cite-sources` skill.
- **No game content in git.** Minecraft jars, ULTRAKILL files, extracted assets, textures, sounds, frame dumps and saves stay out of the repository. The mod reads them from the user's own installs at runtime. Tests use fake peers and small generated fixtures.
- **Mark status honestly.** State what is built and what is only a direction. `docs/direction.md` lists "In tree" and "Direction" separately. Never describe planned behaviour as working.
- **Linux first.** Linux x86-64 is the first priority. Horizon runs natively on Linux and ULTRAKILL runs under Proton with BepInEx. Windows support follows after Linux works. Do not add a Win32-only path without recording the platform gap in [docs/design.md](docs/design.md).
- **Mind the licences.** Our code is MIT. Start each new file with its SPDX line. UKPassthrough is MIT, so its code may be reused with attribution and a notice. Horizon is LGPL-3.0-or-later: cite its docs, keep headers if any code is reused, and record every dependency in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). Do not copy text or code from xspe, which is GPL-3.0-or-later, without recording the licence and source.
- **Documentation shape.** Every `docs/*.md` starts with the SPDX line, an H1 title, and an `## Index` list. [README.md](README.md) lists every document in its Contents table. Use plain prose.
- **Issues are complete briefs.** Before opening an issue, gather its references and research, the on-device data the work needs (redacted of personal identifying information), the ordered plan and how to prove it, and check the plan against Horizon mod best practice and the other relevant sources. The implementing session follows the brief instead of redoing the research. See [docs/todo.md](docs/todo.md#what-an-issue-must-contain).
- **Size each issue to one session.** Combine fragments that cover the same overall thing, and split anything bigger into a parent issue with sub-issues until every leaf fits one agent session. A session that outgrows its issue splits the rest instead of pushing on. See [docs/todo.md](docs/todo.md#issue-size).
- **Ask about design with lettered options.** For a decision that is costly to reverse, write "For the maintainer: (a) ... (b) ..." and record the answer in the document or commit.
- **Every fix needs a test that fails without it.** When code exists, add or extend a test first where practical.
- **Type Python strictly.** Every Python function in the repository carries annotations for its parameters and return value. `tests/test_fake_peers.py` audits the harness under `tools/fake_peers/`.
- **Name what does not work.** A silent failure or a faked result is a bug. Report what you could not run or verify.
- **Build it right the first time.** When a choice is expensive to reverse (an API shape, a protocol field, a logging or threading model), take the correct design now even if it is more work, and check it with a probe or a test before more code depends on it. A shortcut that must be rebuilt later costs more than the first correct version.
- **Log through levels, not prints.** Mod code uses the `log` crate macros with the mod's own target, never `println!` or `eprintln!`. `error!` and `warn!` are for failures and degraded fallbacks, `info!` for lifecycle changes, `debug!` for per-event detail and `trace!` for per-frame internals. Nothing above `trace!` in a per-frame or per-tick path, and a repeating line is logged once or rate-limited. Horizon caps the level at `info!` today, so write `debug!` and `trace!` as if they will run.

## Where things are

| Area | Files |
| --- | --- |
| Project overview and document index | `README.md` |
| Direction, scope and principles | `docs/direction.md` |
| Architecture and decisions log | `docs/design.md` |
| Wire protocol contract | `docs/protocol.md` |
| Shared protocol types and fixtures | `protocol/` (`README.md`, `fixtures/`, `rust/`, `csharp/`) |
| Native Horizon mod | `mod/` (`ukmc_horizon`: link, V1 picture, HUD, input and switch) |
| ULTRAKILL BepInEx plugin | `plugin/` (`UKMC.Plugin` host, `UKMC.Plugin.Core` settings and link logic) |
| Fake peer link and frame tests | `tools/fake_peers/` (`README.md`, `wire.py`, `runtime.py`, `fake_horizon.py`, `fake_ultrakill.py`, `link_tests.py`, `run_link_tests.py`, `fixture_check.py`) |
| Horizon platform notes | `docs/horizon.md` |
| UKPassthrough reference notes | `docs/upstream.md` |
| Linux plan and local Proton setup | `docs/linux.md` |
| Citation registry | `docs/refs.md` |
| Quality checks and test plan | `docs/testing.md` |
| Open work | GitHub issues under the `Playable on Linux` milestone, indexed in `docs/todo.md` |
| Agent skills | `.opencode/skills/` |
| Documentation checks | `tools/ci/check_docs.py`, `tests/` |

## Environment

On the maintainer's Linux machine, observed 2026-12-15:

* ULTRAKILL: `~/games/SteamLibrary/steamapps/common/ULTRAKILL/`, Steam build id `22957324`, Proton `proton-cachyos-slr`, prefix `~/games/SteamLibrary/steamapps/compatdata/1229490`.
* BepInEx via Flatpak r2modman: `~/.var/app/com.github.ebkr.r2modman/config/r2modmanPlus-local/ULTRAKILL/profiles/Default`, BepInExPack 5.4.2305. The Steam launch option sets `WINEDLLOVERRIDES="winhttp,version=n,b"`.
* Managed assemblies: `~/games/SteamLibrary/steamapps/common/ULTRAKILL/ULTRAKILL_Data/Managed`.
* Horizon: `~/.local/share/horizon` and `~/.local/share/horizon-launcher`. Building native mods needs `horizon-launcher` 0.2.110 or later: 0.2.109 refuses the current SDK with `calls.json: unknown asset kind "calls"`.

Pass these paths to scripts as options or environment variables, never hardcode them in committed files.

## Checks

Run these before you finish a documentation change:

```sh
python3 -m unittest discover -s tests -p 'test_*.py'
python3 tools/ci/check_docs.py --strict
```

When code lands, add its build, test and lint commands here. Protocol changes run both halves:

```sh
cd protocol/rust && cargo fmt --check && cargo clippy --all-targets -- -D warnings && cargo test
dotnet run --project protocol/csharp/UKMC.Protocol.Tests
```

The fake-peer link and frame scenarios need neither game nor toolchain:

```sh
python3 tools/fake_peers/run_link_tests.py
```

Plugin changes run the core tests and build the BepInEx host against the local install:

```sh
dotnet run --project plugin/UKMC.Plugin.Core.Tests
ULTRAKILL_DIR=/path/to/ULTRAKILL UKMC_PROFILE_DIR=/path/to/profile/Default dotnet build plugin/UKMC.Plugin -c Release
```

Mod changes run the crate checks and package the `.hmod`:

```sh
cd mod && cargo fmt --check && cargo clippy --all-targets -- -D warnings && cargo test
cd mod && cargo horizon-mod build && cargo horizon-mod check target/horizon-mod/ukmc_horizon.hmod
```

The native runtime probe builds against the pinned Horizon SDK; its check and run are recorded in [docs/testing.md](docs/testing.md#test-levels) and [docs/horizon.md](docs/horizon.md#processes-and-sockets).

## Skills

| Skill | Use it when |
| --- | --- |
| `docs-maintenance` | Writing or editing any document, README or skill file |
| `cite-sources` | Adding a fact from a repository, article, video or tool output |
| `project-direction` | Deciding what to build next, ranking scope or recording a decision |
| `quality-checks` | Preparing to finish a change, or adding a check |
| `record-lesson` | A bug took more than one attempt or a correction changed how we work |
