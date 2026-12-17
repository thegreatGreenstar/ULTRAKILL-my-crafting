<!-- SPDX-License-Identifier: MIT -->
# ULTRAKILL-my-crafting

A native mod for [Horizon](https://github.com/horizon-rust/horizon), the Minecraft 26.3 rewrite in Rust, that lets you play Minecraft as V1 from ULTRAKILL. A hidden local ULTRAKILL process supplies V1's movement, weapons, arms and HUD. Minecraft supplies the world, blocks and mobs.

The project reimplements the behaviour of [UKPassthrough](https://github.com/xandermodsstuff-dot/ultrakill-minecraft), a Fabric mod that is Windows-only, as a native Horizon mod. Horizon cannot run Fabric mods. Its Java route carries over only data and assets, so the behaviour is written again in Rust.

**Linux is the first supported platform.** Horizon runs natively while ULTRAKILL runs its Windows build under Proton with BepInEx.

**Status: early.** The native Horizon mod under `mod/` owns the link, V1 picture, HUD, input, settings and switch, and loads in the local Horizon 7ec3f5b. The ULTRAKILL plugin under `plugin/` has its core and host skeleton, and the shared protocol is implemented under `protocol/`. Full gameplay parity is still direction.

Work is tracked in the GitHub issue tree under the [Playable on Linux milestone](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/milestone/1), rooted at the master parity tracker [#33](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/33). [docs/todo.md](docs/todo.md) indexes the issues and their order.

## Contents

| Document | What it covers |
| --- | --- |
| [docs/why.md](docs/why.md) | The problem, what this project does instead, and what it gives today |
| [docs/direction.md](docs/direction.md) | Where the project is going, scope, principles and open decisions |
| [docs/design.md](docs/design.md) | Architecture, the two halves, the plan and the decisions log |
| [docs/protocol.md](docs/protocol.md) | Wire contract: framing, handshake, message types and frame format |
| [docs/security.md](docs/security.md) | Threat model, trust boundaries and the security audit of the frame transport |
| [docs/horizon.md](docs/horizon.md) | What Horizon is and what its native mod API gives a mod |
| [docs/upstream.md](docs/upstream.md) | How UKPassthrough works and what to keep or replace |
| [docs/linux.md](docs/linux.md) | Linux state upstream, our Linux approach and the local Proton setup |
| [docs/testing.md](docs/testing.md) | Quality checks, test levels and limits |
| [docs/todo.md](docs/todo.md) | Open work, what to do and why |
| [docs/refs.md](docs/refs.md) | Citation registry for every outside fact |

Agent instructions live in [AGENTS.md](AGENTS.md). Project skills live under `.opencode/skills/`. The shared protocol types and fixtures live under `protocol/`, documented in [protocol/README.md](protocol/README.md). The documentation and skill structure takes its cues from xspe [XSPE].

## License

Our code and documentation are MIT (`LICENSE`). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for outside work, including the LGPL-3.0-or-later Horizon mod API crate that the mod links at build time.

This is an unofficial fan project. It is not affiliated with New Blood Interactive, Arsi "Hakita" Patala, Mojang or Microsoft. It includes no Minecraft or ULTRAKILL files. Both games must come from your own copies.
