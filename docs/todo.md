<!-- SPDX-License-Identifier: MIT -->
# Todo and issue tracker

## Index

* [How this works](#how-this-works)
* [What an issue must contain](#what-an-issue-must-contain)
* [Issue size](#issue-size)
* [Milestone: Playable on Linux](#milestone-playable-on-linux)
* [Area 1: Research](#area-1-research)
* [Area 2: Horizon mod](#area-2-horizon-mod)
* [Area 3: ULTRAKILL plugin and Linux](#area-3-ultrakill-plugin-and-linux)
* [Area 4: Protocol and transport](#area-4-protocol-and-transport)
* [Area 5: Gameplay parity](#area-5-gameplay-parity)

## How this works

The GitHub issue tracker is the source of truth for work items. The tree is tracked in the `Playable on Linux` milestone with native sub-issues. Each issue states its own goal and acceptance checks. Design rationale and decisions stay in [docs/direction.md](direction.md) and [docs/design.md](design.md), and the Linux findings stay in [docs/linux.md](linux.md).

When an issue closes, update this page. When a new area or task is needed, open an issue under the right parent instead of growing this page.

## What an issue must contain

An issue is a self-contained brief. The session that implements it should not have to redo the research or guess at the environment, so the issue carries everything needed to implement and prove the work. It does not carry the implementation itself.

Before an issue is opened, gather and check:

* **References.** The exact upstream files, API docs, versions or commits the work depends on, as links, with a key in [docs/refs.md](refs.md) for each outside fact. Say which part of each source matters, so the implementer can read the reference outright instead of searching for it.
* **Research.** What earlier probes, issues or sessions already found, with the commands and output that support it. An open question is labelled as one, with the sources to read to answer it.
* **On-device data, only when the work needs it.** The useful paths, versions, build ids, launch options and commands observed on the machine, redacted so no personal identifying information remains (no account or user names, hostnames, tokens or absolute home paths), passed as options or environment variables and never hardcoded.
* **The plan.** The order of steps, and for each step what to build and where it lives in the tree.
* **How to prove it.** Acceptance checks with the command or observation that shows each one passes, plus the checks in [testing.md](testing.md) that apply.

Double-check the plan against Horizon mod best practice in [horizon.md](horizon.md) and the Horizon SDK, against the upstream behaviour in [upstream.md](upstream.md), and against any other source the work touches. Record what each check changed in the plan.

## Issue size

An issue meant for an agent is sized to one session: one agent can do the work, with its checks, in a single run. Size is fixed by changing the issue tree, not by stretching a session.

* **Combine fragments.** When several small issues cover the same overall thing, fold them into one issue until it is about one session's size. A short list of one-line fixes under one feature is one issue, not five.
* **Split what is too big.** When an issue is larger than one session, replace it with a parent issue that states the overall goal, and add sub-issues until every leaf is one session's size. Split a sub-issue again if it is still too big. The parent tracks the tree and is not itself an implementation session.
* **Stop when a session outgrows its issue.** If a session finds the work is bigger than one run, it splits the remainder into sub-issues and says so, instead of pushing on.

Every leaf stays a complete brief under [What an issue must contain](#what-an-issue-must-contain). The parent carries the shared references and plan, and each child adds what only it needs.

## Milestone: Playable on Linux

Master parity tracker: [Parity with xandermodsstuff-dot/ultrakill-minecraft (#33)](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/33). It holds the full in-order work list across all phases.

First playable release gate: [Playable on Linux: first playable release gate (#1)](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/1), proven by the Linux smoke test [#19](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/19).

Definition of playable: the native Horizon mod builds and loads on Linux, the ULTRAKILL plugin under Proton connects and agrees on the protocol version, V1's picture and HUD show in Horizon, movement, look, fire, one alternate fire and parry work, and F7 returns to Steve.

## Area 1: Research

Parent: [Research: prove Horizon native-mod capabilities and pin the API (#2)](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/2)

| Issue | What it proves |
| --- | --- |
| [#4](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/4) | Dynamic texture upload, limits and overlay drawing routes |
| [#5](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/5) | Input capture, pointer grab, mod key mappings and generated API fields |
| [#40](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/40) | ULTRAKILL plugin under Proton: load, link handshake and input |

## Area 2: Horizon mod

Parent: [Horizon mod: native shell, link lifecycle and display (#6)](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/6)

| Issue | What it adds |
| --- | --- |
| [#7](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/7) | Native Horizon mod crate and manifest |
| [#8](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/8) | Link lifecycle, worker thread and snapshot handoff |
| [#9](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/9) | Full-window V1 picture route within dynamic texture limits |
| [#10](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/10) | V1 HUD overlay |
| [#11](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/11) | V1 controls, pointer grab, Escape and inventory |
| [#12](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/12) | Settings screen and F7 V1/Steve switch |
| [#13](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/13) | Build, check and load the `.hmod` in the local launcher |
| [#55](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/55) | Picture effects (nails, dash and slam trails), frame rate and latency |

## Area 3: ULTRAKILL plugin and Linux

Parent: [ULTRAKILL plugin: port the BepInEx half to Linux and Proton (#14)](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/14)

| Issue | What it adds |
| --- | --- |
| [#15](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/15) | Plugin code reuse decision and BepInEx 5 skeleton |
| [#16](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/16) | Cross-platform frame sender replacing `SharedFrame.cs` |
| [#17](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/17) | Audit `Window.cs` and `InputFeeder.cs` under Proton |
| [#18](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/18) | Plugin link client and state/input loop |
| [#19](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/19) | Linux smoke test: Horizon native plus ULTRAKILL under Proton (passed 2026-12-17, record in [linux.md](linux.md#the-integrated-smoke-test)) |

## Area 4: Protocol and transport

Parent: [Protocol and transport: versioned local link between mod and plugin (#20)](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/20)

| Issue | What it adds |
| --- | --- |
| [#23](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/23) | Protocol types and round-trip tests on both sides |
| [#24](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/24) | Fake Horizon and fake ULTRAKILL peers |
| [#54](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/54) | Shared mapping identity across the native/Proton boundary |

## Area 5: Gameplay parity

Parent: [Gameplay parity: V1 systems in Horizon (#25)](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/25)

| Issue | What it adds |
| --- | --- |
| [#26](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/26) | V1 movement: dash, slide, slam, wall jumps and rocket riding |
| [#27](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/27) | Weapon systems, variations, alternate fires, coins and ricochets |
| [#28](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/28) | Arms and parry: Feedbacker, Knuckleblaster and Hook |
| [#29](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/29) | World interaction, items in V1's hand, inventory, mining and explosions |
| [#30](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/30) | Style meter, P progression and the Terminal shop |
| [#31](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/31) | Enemies, mob fights and Steve mode |
| [#32](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/32) | Third-person V1 body and Clash mode |

Parity baseline: the upstream feature list in [docs/upstream.md](upstream.md#gameplay-features).
