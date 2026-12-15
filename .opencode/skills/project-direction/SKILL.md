---
name: project-direction
description: "Decide what to build next and keep scope, status and decisions honest. Use it when planning a phase, ranking work, cutting scope, changing the architecture or recording a decision. Use it also when asked whether a feature is done."
---
<!-- SPDX-License-Identifier: MIT -->

# Project direction

Read `docs/direction.md`, `docs/design.md` and `docs/todo.md` before proposing work.

## Status

- Keep the "In the tree" and "Direction" columns of `docs/direction.md` truthful. A feature moves to In the tree only when code in the repository and a passing check or test prove it.
- Never describe a target as a result. Say "nothing is implemented yet" when that is true.
- "What better means" in `docs/direction.md` lists targets. Each becomes a claim only with evidence.

## Scope

- The goal is the real ULTRAKILL game supplying V1 inside Horizon, on Linux and Windows, from open-source code with no game assets.
- Work that does not move that goal, such as a tribute rewrite inside Minecraft or support for Fabric, Forge or macOS, needs an explicit maintainer decision first.
- Prefer the smallest end-to-end slice that proves a risk. The first risk is whether a native Horizon mod can spawn a process and open a loopback socket.

## Decisions

- For a costly or hard-to-reverse choice, write lettered options for the maintainer in `docs/direction.md` or `docs/design.md` before building on one.
- Record the chosen option, the date and the reason in the `Decisions log` table of `docs/design.md`, and in the commit that implements it.
- Each decision names the source facts it rests on, with citation keys.

## Todo hygiene

- Add open work to `docs/todo.md` with what to do and why.
- Remove an item when it is done and say so in the commit. Do not keep completed items as trophies.
- When a todo grows a second area file, index it from `docs/todo.md`.
