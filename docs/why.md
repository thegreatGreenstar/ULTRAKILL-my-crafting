<!-- SPDX-License-Identifier: MIT -->
# Why ULTRAKILL-my-crafting

## Index

* [The problem](#the-problem)
* [What this project does instead](#what-this-project-does-instead)
* [What it gives today](#what-it-gives-today)
* [What it does not do](#what-it-does-not-do)
* [Where to read next](#where-to-read-next)

## The problem

Several projects let you play as V1, the robot protagonist of ULTRAKILL, inside Minecraft. They fall into two groups. Tribute mods rebuild ULTRAKILL's weapons and movement inside Minecraft. Passthrough mods run your own copy of ULTRAKILL beside Minecraft and draw its picture and mechanics into the game.

UKPassthrough is the fullest passthrough mod [UKP-README]. It needs Minecraft Java 26.3 with Fabric and runs only on Windows. The Minecraft half is a Fabric mod, and the ULTRAKILL half sends its picture back through Win32 named shared memory.

Horizon is Minecraft 26.3 rewritten from scratch in Rust [HORIZON]. Fabric mods do not run in Horizon. The Java route carries over only data and assets, and code-defined behaviour must be written again [HORIZON-JAVA].

So UKPassthrough cannot simply be installed on Horizon, and its Windows-only picture path also blocks Linux, where Horizon runs.

## What this project does instead

This project is a native Horizon mod, written in Rust, that plays the same role as UKPassthrough's Minecraft half. A local ULTRAKILL process with a BepInEx plugin supplies V1's movement, weapons, arms and HUD, and the native mod carries input, state and picture between the two programs over a transport that works on Linux and Windows.

Native mods are Rust crates that implement Horizon's `Hooks` trait and run unsandboxed with the player's rights [HORIZON-MOD], [HORIZON-TRUST]. That makes a local connection to a companion process possible, although Horizon documents no process or raw socket API, so this use of standard Rust networking and process calls is a direction to verify, not a proven feature.

## What it gives today

The game mod is not implemented. The repository contains:

* research notes on Horizon and UKPassthrough ([docs/horizon.md](horizon.md), [docs/upstream.md](upstream.md)),
* a direction and design that separate what is agreed from what is still open ([docs/direction.md](direction.md), [docs/design.md](design.md)),
* documentation and quality checks that run in CI,
* agent skills for documentation, citations, direction, quality and lessons,
* a native runtime probe in `probes/native-runtime/` that proves a worker thread, loopback sockets and a child process work inside a native Horizon mod on Linux ([docs/horizon.md](horizon.md#processes-and-sockets)).

The rest of the mod is still to come.

## What it does not do

* It does not rebuild ULTRAKILL inside Minecraft. The real game runs alongside Minecraft.
* It does not ship Minecraft or ULTRAKILL files. Both games come from the user's own copies.
* It does not support Fabric, Forge or NeoForge.
* It does not promise feature parity with UKPassthrough on day one. The parity list is tracked in [docs/todo.md](todo.md).

## Where to read next

Read [docs/direction.md](direction.md) for where the project is going, [docs/design.md](design.md) for the architecture, and [docs/upstream.md](upstream.md) for the behaviour being ported.
