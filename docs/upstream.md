<!-- SPDX-License-Identifier: MIT -->
# UKPassthrough upstream notes

## Index

* [What it is](#what-it-is)
* [Requirements and limits](#requirements-and-limits)
* [How the two halves fit](#how-the-two-halves-fit)
* [Wire protocol](#wire-protocol)
* [Picture path](#picture-path)
* [World effects](#world-effects)
* [Gameplay features](#gameplay-features)
* [Underwater and lava](#underwater-and-lava)
* [Linux in upstream](#linux-in-upstream)
* [What to keep](#what-to-keep)
* [What to replace](#what-to-replace)
* [Parity tracking](#parity-tracking)

Reference notes for the behaviour this project ports. Facts are pinned to UKPassthrough tag 0.2.0, commit d38625e1c11359372708631931cd85232abd0ef3 [UKP].

## What it is

UKPassthrough, repository `xandermodsstuff-dot/ultrakill-minecraft`, lets a player open a normal Minecraft world as V1. ULTRAKILL runs hidden next to Minecraft and supplies the movement, weapons, arms and HUD. Minecraft supplies the world, blocks and mobs [UKP-README]. The licence is MIT, covering the project's own code only. The repository bundles Java-WebSocket 1.6.0 (MIT) and includes no game files.

The tree has about 233 entries. The Minecraft half under `mc/` is a Fabric mod in Java 25 for Minecraft 26.3, with about 50 client classes, about 28 client mixins, about 20 shared server classes and about 24 more mixins. The ULTRAKILL half under `uk/` is a BepInEx 5 plugin in C# on .NET Framework 4.7.2 with Harmony, about 49 source files. Tools under `tools/` include build scripts and fake peers named `fake_mc.py`, `fake_uk.py` and `fake_guest.py`.

## Requirements and limits

From the upstream README [UKP-README]:

* Windows only. "It hasn't been made for Mac or Linux."
* Minecraft Java Edition 26.3 with Fabric Loader 0.19.3 or newer and Fabric API for 26.3.
* ULTRAKILL on Steam with BepInEx 5, tested with the October 2026 Steam build 22957324.
* A save that has finished the tutorial and has the Revolver.
* Both games on one PC. They talk only on 127.0.0.1. In multiplayer each player runs their own ULTRAKILL next to their own Minecraft.
* The two halves must match versions. A mismatch in the link protocol warns in chat and log, while the picture layer hard-errors on version mismatch.
* Port 25600 is the default, with `-Dukpassthrough.port` and a plugin config `Port` to change it.
* Essential or e4mc are needed only for hosting or joining multiplayer.

## How the two halves fit

The Minecraft half runs a WebSocket server on 127.0.0.1:25600 and the ULTRAKILL plugin connects as a client, retrying once a second [UKP-HOW]. The Fabric mod installs both server and client mixins, including camera, renderer, mouse, keyboard and entity renderer hooks. The plugin uses Harmony patches and a persistent runner object to drive ULTRAKILL.

Documented stages from the upstream how-it-works page [UKP-HOW]:

1. The two games find each other on loopback and exchange pings and messages.
2. Once a Minecraft world is open, ULTRAKILL loads an emptied Sandbox. Blocks around the player become solid ULTRAKILL ground and V1 drops onto the player's spot.
3. The player plays in Minecraft's window. Keys and mouse drive V1 with ULTRAKILL's movement. Minecraft renders from V1's camera. F7 switches between V1 and plain Steve.
4. V1's arms, weapons, shots, effects, HUD and crosshair are drawn into Minecraft's picture, occluded by Minecraft blocks.
5. Every ULTRAKILL weapon, punch and explosion hurts Minecraft mobs with blood, headshots, style, drops and experience. Mobs fight back and can be parried.
6. Later rounds added block breaking, inventory items in V1's hand, ULTRAKILL enemies in the world, Steve mode with fighting, settings menus and online multiplayer.

## Wire protocol

* Link protocol version 35 in `UkLink.java` and `Link.cs` [UKP-HOW].
* Multiplayer custom payload protocol version 5 in `ModNet.java`, with size caps of 30 KB to the server and 1 MB to the client.
* JSON control messages shaped `{"t": ...}` with about 50 message types, covering camera, lights, hits, parry, explosions, input and state sync.
* Block changes travel as binary 16x16x16 section messages: a type byte, section coordinates, a kind, shapes and 4096 indices, fluids and traits.
* Input forwarding carries SDL scancodes and small control messages for keys, buttons, movement and reset from Minecraft to ULTRAKILL.

## Picture path

The plugin writes rendered frames into Win32 named shared memory `Local\UKPassthroughFrame`, magic `UKPF` version 4, with three slots and RGBA plus stain and oil planes in premultiplied form. The Fabric mod maps that memory with `CreateFileMappingW` and `MapViewOfFile` through Java's foreign function API, tracks a frame number for sync, and draws the picture with a custom fragment shader `ultrakill_picture.fsh` [UKP-HOW]. This is the main Windows-only part of the mod.

## World effects

Upstream does not mirror ULTRAKILL's visual effects as Minecraft particles or entities. ULTRAKILL keeps drawing its own effects, and the link carries the things Minecraft must actually simulate, plus two screen-space planes [UKP]:

* **Blood and gore.** Gore stays ULTRAKILL's own `BloodsplatterManager` output on the mob stand-in. The blood *stains* are redrawn by the plugin into an R8 plane and composited into Minecraft's frame, with a depth mask so blood behind a mob is hidden. Gasoline on the ground uses the same path as an RGBA plane at half picture size, and gasoline on a mob is an `oil` message that tints its Minecraft model.
* **Fire.** Burning gasoline positions go to Minecraft as `fire`, and hot blocks near V1 come back as `hot` to ignite gasoline. Explosions deliberately do not send ignition.
* **Explosions, slams and shatters.** These are world events, not visuals: `boom` carries a position, radius and kind, and Minecraft runs a real server explosion with custom block-breaking and damage rules; `slam` and `shatter` break glass and ice and crack soft blocks. The changed blocks stream back into V1's collision. Minecraft's fireball and bang are already in the player's picture, so no particles or sound are mirrored.
* **Projectiles and enemies.** `shots` and the enemy messages keep gameplay objects in step between the games (Minecraft projectiles in ULTRAKILL and enemy stand-ins in Minecraft), not ULTRAKILL's projectile visuals.

The lesson for us is that upstream splits effects into *display* (planes and ULTRAKILL's own drawing) and *world consequence* (blocks broken, entities hurt). Our direction differs on display: the maintainer wants the weaponry and effects drawn by Minecraft's renderer so shader packs, ray tracing and global illumination apply, which a screen-space plane cannot do.

## Gameplay features

The upstream README lists [UKP-README]:

* V1 movement: dash, slide, slam, wall jumps and rocket riding.
* Every weapon and variation, on-gun displays, coins and ricochets.
* Arms: Feedbacker, Knuckleblaster and Hook.
* Parry system for melee hits and projectiles with a warning star.
* Dual wield, style meter and P, and the Terminal shop block.
* Third-person Clash mode with a spin attack.
* Minecraft items in V1's hand, inventory through Tab, block placing and mining.
* Explosions that break blocks, a slam that cracks dirt and glass, and a Jackhammer that mines.
* ULTRAKILL enemies spawned in creative with the Sandbox arm and fighting Minecraft mobs.
* Steve mode on F7, where ULTRAKILL enemies stay and fight Steve.
* Settings menu with progression, balance, safe building and potato mode.
* Online multiplayer through LAN, Essential, e4mc or a Fabric server, version 0.2.0.

## Underwater and lava

Upstream streams fluid cells from Minecraft to ULTRAKILL instead of sampling V1's surroundings. Each section carries a fluid kind and surface height per cell, written as one byte `kind << 5 | height` from Minecraft's `FluidState.getHeight`. A still pool's top is about 14/16, a cell is 16/16 when the same fluid sits above it, and flowing blocks carry their actual height. Source and flowing are not told apart beyond that height, two cells merge only at equal height, and only full-height cells merge upward. `BlockWorld.Liquids` merges the cells into one ULTRAKILL `Water` for water and one for lava, as trigger boxes on layer 4 [UKP].

Detection is ULTRAKILL's own. The `Water` triggers fill `NewMovement.touchingWaters`, and `UnderwaterController.inWater` drives the camera [UKP]. Upstream patches nothing for jump, dash, slam or oxygen. V1 moves with ULTRAKILL's native water code (slower sinking, floating, splashes, muffled sound, surface skim, slowed projectiles), and bubble columns are applied as vertical push by `PlayerRules`. Lava is the same `Water` with `notWet = true`, so it has no splashes or bubbles, while Minecraft's lava damage still burns V1. V1 does not drown. What exactly ULTRAKILL's water code does to jump, dash, slam and weapons is *(unverified)*: the `Water`, `UnderwaterController` and `NewMovement` sources are not in the upstream repository, so that part is upstream's description, not read code. The file and line references come from a read of the repository's default branch on 2026-12-17, not re-checked against the pinned 0.2.0 tag *(unverified)*.

On the Minecraft side the puppet is pinned to V1 every tick with zero motion and `setOnGround(true)`, its server `travel` is cancelled and `noPhysics` is set, so Minecraft's water and lava physics never move it [UKP]. While driving, `canBreatheUnderwater` is forced true, the air bar is hidden and `DROWN` damage is dropped. `isAffectedByBlocks` stays true, so lava, fire, cactus, magma, portals, pressure plates and tripwires still notice the puppet, and damage that is not dropped, including lava and fire, is redirected to V1. Bare-hand mining still calls `getDestroyProgress`, so the underwater mining penalty applies. The camera is V1's, so Minecraft's bob, hurt tilt, nausea and portal wobble are cancelled. Mobs chase the puppet at V1's position, and bubble columns become block traits applied to V1's velocity.

Our version 1 section record has no fluid plane: it carries block ids only, and its `flags` and `reserved` fields must be 0 (see [protocol.md](protocol.md)). Carrying fluids is a protocol version bump, and the open choices are in [design.md](design.md#open-questions).

## Linux in upstream

The maintainer only has a Windows PC and says a Linux fix "would require rewriting it basically completely" [UKP-15]. Issue 49 gives a Proton recipe that puts both ULTRAKILL and Minecraft in one Wine prefix, and it works when both share the prefix [UKP-49]. Native Linux Minecraft with Proton ULTRAKILL fails to open `kernel32` for the picture overlay [UKP-15]. Issue 44 reports missing picture, unstable mouse and a floating V1 on Arch, and issue 10 reports an overlay placement problem on Bazzite [UKP-44], [UKP-10].

In the 0.2.0 plugin only three C# files call Win32: `SharedFrame.cs` (kernel32 named shared memory), `Window.cs` (user32 window stacking) and `InputFeeder.cs` (user32 foreground check) [UKP]. Everything else, including the `TcpClient` WebSocket link, is portable C#/.NET. The Linux plan is in [docs/linux.md](linux.md).

## What to keep

* Two-process split with the real ULTRAKILL game supplying V1.
* F7-style V1 and Steve switch, plus Steve fallback for players without ULTRAKILL.
* Own-copy asset policy and no game content in the repository.
* The concept of fake peers for testing without running either game.
* Loopback-only transport with a protocol version check.

## What to replace

* Fabric mod and Java mixins: replaced by a native Horizon Rust mod and Horizon hooks.
* Win32 named shared memory and Java FFM mapping: replaced by a cross-platform frame transport.
* Plugin `Window.cs` and `InputFeeder.cs` Win32 calls: not ported. The foreground check is replaced by the mod's `focus` message, and the window stacking is dropped because Horizon draws the picture. The Proton evidence is in [docs/linux.md](linux.md#input-and-focus).
* Warp-on-mismatch link protocol behaviour: ours refuses mismatched halves for the whole link.
* The both-in-one-Wine-prefix workaround from issue 49: not needed, because Horizon runs native on Linux [UKP-49].
* Hard-coded Minecraft 26.3 Fabric build files: replaced by `horizon-mod.toml`, `Cargo.toml` and the Horizon manifest.
* Six forms of upstream tooling tied to Windows paths and Gradle: replaced by Cargo and Python checks where possible.

## Parity tracking

The upstream feature list is the baseline for parity. Items are tracked in [docs/todo.md](todo.md). Nothing on the list is marked built until it works in Horizon.
