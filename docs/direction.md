<!-- SPDX-License-Identifier: MIT -->
# Direction

## Index

* [The goal](#the-goal)
* [What is in the tree](#what-is-in-the-tree)
* [Principles](#principles)
* [What "better" means](#what-better-means)
* [Open decisions for the maintainer](#open-decisions-for-the-maintainer)
* [For contributors](#for-contributors)

This page states where the project is going. The maintainer sets the goal. An item marked Direction is not done.

## The goal

Play Minecraft 26.3 on Horizon as V1 from ULTRAKILL with the real game's movement, weapons, arms, parry, style meter, HUD and V1/Steve switch, from an open-source native Horizon mod.

**Linux is the first supported platform.** Windows support follows after Linux works. The Linux target is Horizon running natively on Linux x86-64 and ULTRAKILL running its Windows build under Proton with BepInEx, with no Minecraft inside a Wine prefix.

## What is in the tree

| Thing | In the tree | Direction |
| --- | --- | --- |
| Research and citations | Yes, [docs/horizon.md](horizon.md), [docs/upstream.md](upstream.md), [docs/linux.md](linux.md), [docs/refs.md](refs.md) | Kept current with every change |
| Project direction and design | Yes, [docs/direction.md](direction.md), [docs/design.md](design.md) | Decisions recorded as they are made |
| Documentation and skill checks | Yes, `tools/ci/check_docs.py`, `tests/` | More checks as code lands |
| Agent skills | Yes, `.opencode/skills/` | New skills for build, protocol and review |
| Debug probes | Yes, `probes/native-runtime/`, `probes/native-link/` and `probes/ultrakill-plugin/` | Opt-in extras inside the main project, never shipped. Each probe builds alone so one broken feature does not hide the rest. |
| Native Horizon mod crate | Yes, `mod/`: the link, V1 picture, HUD, input, settings and switch, loaded in the local Horizon 7ec3f5b | Full V1 gameplay parity and the ULTRAKILL plugin under Proton |
| ULTRAKILL BepInEx plugin | Yes, `plugin/UKMC.Plugin` on net472 with its testable core in `plugin/UKMC.Plugin.Core` | Full gameplay parity and the remaining Unity integration |
| Protocol | Contract in [docs/protocol.md](protocol.md), Rust and C# types with shared fixtures in `protocol/`, fake peers in `tools/fake_peers/`, and the subset exercised by the link probes | Production link implementation and frame transport in the mod and plugin |
| Linux support | No | First priority: native Horizon plus Proton ULTRAKILL |
| Windows support | No | Kept working after Linux works |
| Parity with UKPassthrough | No | Feature list tracked in [docs/todo.md](todo.md) |

Probes are debug-only extras inside the main project, shaped like submodules without the ceremony. Each lives in its own folder with its own project, dependencies and README, shares no code with the others, and is disabled by default. `UKMC_PROBES=1` activates one build. They are excluded from the shipped mod and from CI, so they add no runtime size and a game update can break one without hiding the result of another. If a probe outgrows the tree, it can move to its own repository and be pulled back in as a git submodule.

## Principles

* **Linux first.** Every design choice is judged on Linux first. A Win32-only path is rejected or recorded as a gap.
* **Run the real game, do not imitate it.** V1's movement, guns and arms come from the user's ULTRAKILL copy.
* **Own copies only.** No game files in the repository or in release archives.
* **No Wine prefix for the Minecraft side.** Horizon is native Rust on Linux, so Minecraft runs on the host while only ULTRAKILL uses Proton. Upstream's issue 49 recipe puts both games in one prefix because native Minecraft cannot open Win32 shared memory [UKP-49], [UKP-15].
* **Documented over implied.** Wire messages, versions and hook mappings are written in docs before or with the code.
* **Honest status.** A missing feature fails loudly or is named in chat. It is never faked.
* **Test with fake peers.** Protocol and state logic are tested without launching either game.
* **Small dependencies.** Prefer the Rust standard library and the Horizon mod API. Record every extra crate and why.

## What "better" means

Compared with UKPassthrough [UKP-README], which targets Windows only:

* Linux works first, with Horizon native and ULTRAKILL under Proton.
* Horizon native mod instead of a Fabric mod.
* Cross-platform transport instead of Win32 named shared memory.
* No requirement to run Minecraft inside a Wine prefix.
* An explicit protocol version handshake that refuses mismatched halves instead of only warning.
* A documented protocol with fake-peer tests in the repository.
* The picture path fits Horizon's dynamic texture limits and is designed for them from the start.
* Input and focus handling does not depend on Win32 foreground checks where avoidable.

These are targets, not claims. Each moves from Direction to In the tree when a test or a merged change proves it.

## Open decisions for the maintainer

For the maintainer: the picture transport between the ULTRAKILL plugin and the Horizon mod.

* (a) Local TCP with framed RGBA frames. Simple, portable, every OS, copies each frame through the kernel.
* (b) Platform shared memory with `memmap2` (POSIX shared memory on Linux, named mapping on Windows) and a small TCP control channel. Fast, but more platform code.
* (c) Start with (a), keep the frame header neutral, and switch to (b) when profiling shows it matters.

Chosen on 2026-12-15: **(b)**, with one refinement. On Linux the frame mapping is an ordinary file on a tmpfs directory both halves can open, because a file path is what crosses the native-Horizon to Proton-ULTRAKILL boundary, and upstream's named mapping needed both sides in one prefix [UKP-49]. On Windows, where both halves are native, it will be a named pagefile-backed section instead [MS-FILEMAP]. The mapping is RAM-backed, excluded from core dumps and locked when the memory limit allows, so normal frame traffic does not reach the disk [TMPFS], [MLOCK], [MADVISE]. The control channel stays loopback TCP with a token, and a TCP frame transport stays supported behind the same frame header as a fallback. The reason and the rest of the design are in [docs/design.md](design.md#transport-and-protocol) and its decisions log.

Separately, the picture upload route into Horizon:

* (a) Render ULTRAKILL at a 1024-pixel longest side, for example 1024x576, and upscale with one dynamic texture.
* (b) Capture higher and downscale before upload.
* (c) Tile the picture within the 4 MiB per-mod budget.

Chosen on 2026-12-16: **(a)**, 1024x576 in one RGBA texture upscaled by `sprite`. It fits the 4 MiB budget and the 1024-pixel side limit, and the texture probe measured a 1024x576 update at 50 to 60 microseconds. The reasoning is in [docs/design.md](design.md#picture-path-on-horizon).

For the maintainer: the licence of the companion ULTRAKILL plugin. UKPassthrough is MIT, so our plugin and mod can both be MIT unless a dependency forces otherwise. Horizon's `horizon-mod-api` is LGPL-3.0-or-later and is linked, not copied.

## For contributors

* Pick work from [docs/todo.md](todo.md). Remove an item when it is done and say so in the commit.
* Cite every outside fact through [docs/refs.md](refs.md).
* Ask costly design questions with lettered options before building on the answer.
* Update [docs/design.md](design.md) with each decision and [docs/testing.md](testing.md) with each new check.
