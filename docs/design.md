<!-- SPDX-License-Identifier: MIT -->
# Design

## Index

* [Shape of the system](#shape-of-the-system)
* [Why a native Horizon mod](#why-a-native-horizon-mod)
* [The Horizon half](#the-horizon-half)
* [Picture path on Horizon](#picture-path-on-horizon)
* [Input and state](#input-and-state)
* [The ULTRAKILL half](#the-ultrakill-half)
* [Transport and protocol](#transport-and-protocol)
* [Settings and switching](#settings-and-switching)
* [Security and trust](#security-and-trust)
* [Logging and debugability](#logging-and-debugability)
* [Threading](#threading)
* [Decisions log](#decisions-log)
* [Implementation invariants and pending-issue guides](#implementation-invariants-and-pending-issue-guides)
* [Open questions](#open-questions)

The project is in its first implementation phase. The native mod lives under `mod/`, the shared protocol under `protocol/`, and the ULTRAKILL plugin under `plugin/`. Everything marked proposed is not built. Horizon API details live in [docs/horizon.md](horizon.md), Linux details in [docs/linux.md](linux.md), and the upstream reference in [docs/upstream.md](upstream.md).

Changes follow one rule: do it right the first time. Where a choice is expensive to reverse, such as a protocol field, a host API shape or the logging model, take the correct design up front and check it with a probe or a test before more code depends on it. A shortcut that has to be rebuilt later costs more than the first correct version.

## Shape of the system

Two programs run on the same computer:

```
Horizon (Minecraft 26.3, native Rust mod)  <-->  ULTRAKILL (BepInEx C# plugin, Proton on Linux)
```

The player uses Horizon's window. The Horizon mod owns the overlay and window input, local state and the link. The ULTRAKILL plugin owns the real game: it reads V1 state, accepts input, sends rendered frames and applies mod-side changes to the game. This split follows UKPassthrough [UKP-README].

## Why a native Horizon mod

Horizon does not run Fabric mods. Its Java route carries only data and assets, and behaviour must be reimplemented [HORIZON-JAVA]. A native mod is a Rust crate that implements `mod_api::Hooks` and ships as an `.hmod` package [HORIZON-MOD]. Native code is not sandboxed [HORIZON-TRUST].

## The Horizon half

Proposed crate layout from the Horizon template [HORIZON-MOD]:

```
horizon-mod.toml    manifest: id, name, version, api = "0.2", [native] game = "26.3"
Cargo.toml          depends on horizon-mod-api, library name mod_api
src/lib.rs          Hooks implementation
assets/             mod-owned assets only
data/               mod-owned data only
```

Planned hook and host use, checked against the pinned API crate [HORIZON-API]:

| Need | Hook or host call | Status |
| --- | --- | --- |
| Start and stop the link | `client_setup`, `client_stopping` | Proposed |
| Poll snapshots and upload textures | `client_tick_post` with `&mut dyn ClientHost` | Proposed |
| Draw HUD, meters, crosshair | `gui_render_post` with `DrawContext::fill`, `text`, `sprite`, `quad` | Proposed |
| Full-window picture | `mod_screen_open` with `screen_render_post`, no `render_frame` cancel | Chosen by the texture probe; the cancel was dropped after the in-game dynamic-texture check |
| Read keys and mouse buttons | `input_key`, `key_mapping_pre`, `mouse_button_pre`, `mouse_scrolling` | Probed: all four hooks and their cancels, with physical keys covered on a desktop run |
| Look and movement | `player_turn`, `movement_input`, `set_mapping_down`, `click_mapping` | Probed: `player_turn` (fires every frame, not on a mod screen) and `movement_input`; the two mapping calls are from the API docs |
| Raw pointer motion and screen input | `mod_screen_open`, `mod_screen_grab_pointer`, `mod_screen_mouse_motion`, `screen_*` hooks | Probed: screen open, grab, screen key and mouse hooks, and raw motion on the desktop run |
| Drive local player | `set_local_player_velocity`, `set_local_rotation`, `set_local_player_on_ground` | Proposed |
| Camera follow | `camera_pose`, `ClientHost::camera`, `set_camera_type`, `set_camera_entity` | Proposed |
| Settings or shop screen | `mod_screen_open` | Proposed |
| Entities for fights | server spawn hooks or `viewer_entity_spawn`, `viewer_entity_move`, `viewer_entity_remove` | Proposed |
| Multiplayer shared state | typed custom payload channels | Proposed |

Client position control is limited. The API read found no client-side position setter, teleport, fly or spectator setter. Movement is by velocity, look and vanilla input mappings. Full V1 movement comes from the picture and input link, not from teleporting the hidden Minecraft player around [HORIZON-API].

## Picture path on Horizon

Horizon draws a mod picture with dynamic RGBA textures and `DrawContext::sprite` [HORIZON-API].

Hard limits from the modding guide [HORIZON-MOD]:

* Longest side 1024 pixels.
* 4 MiB of texture pixels per mod.
* 1024 images.
* Creation and updates need `&mut dyn ClientHost`, so they happen in `client_tick_post`, not in a draw hook.

A 1920x1080 RGBA frame is 8.3 MB, twice the per-mod budget, and its longest side is above 1024. It cannot be uploaded whole. A 1024x576 RGBA frame is 2.36 MB and fits in one texture. The options:

* (a) Render ULTRAKILL at 16:9 with a 1024-pixel longest side, for example 1024x576, send one RGBA frame and upscale with `sprite`. Simple and fast, lower pixel density than the window.
* (b) Capture at a higher size and downscale on the plugin or mod side to fit before upload. Same single texture, extra CPU work.
* (c) Tile the frame. The total 4 MiB budget still stops a full 1080p frame from being resident at once, so tiling needs a lower composite resolution or partial updates.
* (d) Raw GPU access through the native, unstable `mod_render::render` module. Not recommended for the first version.

For the maintainer: choose (a), (b) or (c). Recommendation is (a) first, then (b) if softness is visible, with the frame format kept independent of the transport and upload route.

Chosen on 2026-12-16: **(a)**. ULTRAKILL renders at 1024x576, the mod uploads one RGBA texture and `sprite` upscales it to the window. The frame is 2.36 MB, inside the 4 MiB per-mod budget and under the 1024-pixel side limit, and the texture probe measured a 1024x576 update at 50 to 60 microseconds after warm-up. Route (b) would add a downscale on every frame for no measured gain, and route (c) cannot hold a full 1080p frame inside the budget anyway. The frame header keeps the format independent of the route, so a later move to (b) changes only the producer.

Two candidate ways to show V1's view:

* **Full-screen overlay in `gui_render_post`.** The mod draws an opaque frame sprite over the world with the pointer grabbed and cancels gameplay mappings and mouse buttons. The world stays rendered underneath, which costs frames, but the screen is covered.
* **Mod screen.** Open with `mod_screen_open`, return `Flow::Cancel` from `render_frame` so only HUD and screens draw over black, and draw the picture in `screen_render_post`. This frees the normal mouse for `mod_screen_mouse_motion` and `mod_screen_grab_pointer`, but Escape closes the screen unless intercepted.

The probe on 2026-12-15 measured both GUI routes: `gui_render_post` drew a dynamic texture directly, and a screen opened with `mod_screen_open` drew it in `screen_render_post` while `render_frame` returned `Flow::Cancel` for `gui_only` and the world was not drawn. So the full-window picture uses the mod screen, which also gives raw pointer motion, and `gui_render_post` stays for HUD elements over the world. Details are in [docs/horizon.md](horizon.md#drawing-overlays).

The in-game run on 2026-12-16 found that the `render_frame` cancel cannot be combined with a live picture. Horizon's `gui_only` path appends the map and text patches to the HUD batch but not `dynamic_textures.patches`, so a dynamic texture updated while the cancel is active keeps drawing its last uploaded pixels ([HORIZON-API]). The mod therefore leaves `render_frame` alone: the world renders behind the opaque picture screen. The picture still covers the window and the pointer still comes from the screen, at the cost of drawing the world underneath.

Normal Minecraft play with V1 HUD, arms and weapons drawn over the visible world uses `gui_render_post` primitives and small sprites. That hook also runs over open screens (the probe overlay drew over the creative inventory), so the overlay checks `playing()` or the open screen first and leaves menus to the game. The existing Horizon modding docs do not cover a custom post-processing pass over the world. WGSL pipelines only draw world quads with block or item atlas sprites [HORIZON-API].

## Input and state

Upstream forwards SDL scancodes and control messages from Minecraft to ULTRAKILL and sends camera, movement and world state back [UKP-HOW].

The mod takes input only from Horizon's host API. It does not open its own seat, evdev node, libinput context or SDL window: Horizon already owns the window and the Wayland connection, and a second input stack would fight it for focus and the pointer grab. Key names are the host's GLFW-style names (`key.keyboard.*`, `key.mouse.*`), not raw scancodes, so the same code works on Wayland, X11 and the control socket, and on Windows, where Horizon also runs: the mod never touches a display server directly. Only the test harness, KWin on Linux, is platform-specific, not the mod. Pointer capture uses the host's grab calls, not `zwp_pointer_constraints_v1` or compositor-specific protocols. That is the neutral route, and the control socket is the neutral way to drive a test run.

Horizon input facts, checked in the generated API and a headless probe on 2026-12-15 [HORIZON-API], with details in [docs/horizon.md](horizon.md#input-hooks):

* `input_key` is listen-only and fires for every key the window or the control socket delivers, including unbound keys and keys a screen consumed.
* `key_mapping_pre` is the only in-world cancel hook for a key bound to a gameplay mapping. It is asked only for physical window keys and mouse buttons, with no screen open, never for controller input or `set_mapping_down`/`click_mapping`.
* `mouse_button_pre` is cancellable on any screen, and a cancel skips dispatch and `mouse_button_post`.
* `player_turn` carries the raw look delta every frame, mostly zero, and does not fire while a mod screen is open. Cancel it to stop a turn.
* `movement_input` exposes mutable movement axes and flags, so movement can be zeroed even when the key press cannot be cancelled.
* A mod screen gives raw pointer motion through `mod_screen_mouse_motion` and the `screen_*` hooks, and `mod_screen_grab_pointer` grabs the pointer while the window is focused.
* A focus state is readable from `window_focused()` or the draw hook. There is no focus hook.
* Mod key mappings are registered in `register` with `KeyRegistration` and read with `is_down` and `consume_click`.

So full capture of every key while playing in-world is not available through cancellable hooks alone. Keys bound to gameplay mappings, mouse buttons, look and movement are controllable. An open mod screen gives full pointer and key control but uses the screen path. The plugin's foreground check and virtual input devices also matter here.

The mod pins the installed Horizon build 7ec3f5b so the `.hmod` loads in the local launcher. That build has no `mouse_grab_pre`, `mouse_grabbed` or `mapping_physical_down`, which the research build dd042ad added. Pointer grab therefore uses `mod_screen_grab_pointer` and `set_mouse_grabbed`, mouse buttons are cancelled in `mouse_button_pre`, and held keys are tracked from `input_key` plus the current bindings from `all_keybinds`. The hooks from dd042ad are used once the installed build has them.

Escape and inventory stay reachable:

* Escape is not a mapping, so no in-world hook cancels it and the pause menu always opens. On a mod screen the screen key hook can cancel it, but the mod must not: the design leaves Escape to Horizon, and a screen that wants another close key handles it without swallowing Escape.
* `key.inventory` is a mapping, so `key_mapping_pre` could cancel it in-world. The mod must not cancel it unless its overlay offers the inventory itself (`open_inventory` or a screen button). The HUD overlay keeps the vanilla inventory screen reachable for now.

For the hidden ULTRAKILL process, forwarding stays logical: the mod sends actions and axes over the link, not raw device events, and the plugin injects them with its virtual devices. That keeps the Proton side independent of the compositor and of Horizon's input backend.

## The ULTRAKILL half

A BepInEx 5 plugin for ULTRAKILL in C# on .NET Framework 4.7.2, same as UKPassthrough's `uk/src` [UKP]. UKPassthrough's plugin has about 49 C# source files covering the link, input forwarding, shared frames, sandbox spawning, enemies, mob fights, Steve mode, terminals and settings.

For Linux, only three plugin files use Win32 calls [UKP]:

* `uk/src/SharedFrame.cs` uses `kernel32.dll` named file mapping `Local\UKPassthroughFrame`. It is replaced by our cross-platform frame transport.
* `uk/src/Window.cs` uses `user32.dll` window enumeration and stacking. It is not ported: the Proton probe showed the calls succeed but only order Wine's windows, and Horizon draws the picture, so the game window is never stacked or shown.
* `uk/src/InputFeeder.cs` uses `user32.dll` for a foreground window check. The check is replaced by the mod's `focus` message, with `Input.FocusSource=always` as the config switch. Its Unity Input System virtual devices are kept.

The rest is neutral C#/.NET plus a `TcpClient` WebSocket link. Details and the local Proton setup are in [docs/linux.md](linux.md).

The plugin lives under `plugin/`. `plugin/UKMC.Plugin` is the BepInEx 5 host on .NET Framework 4.7.2. It owns the config file, Harmony and the Unity lifecycle. `plugin/UKMC.Plugin.Core` is netstandard2.0 and owns the validated settings, the startup report and the focus policy. It has no BepInEx or Unity types, so its tests run without the game. Both reference the shared protocol library under `protocol/csharp`. UKPassthrough's sources are reference only: the link is rewritten against [docs/protocol.md](protocol.md) rather than ported, because upstream's WebSocket JSON link and Win32-bound pieces do not match our version 1 contract.

## Transport and protocol

Upstream uses a WebSocket server on `127.0.0.1:25600` for JSON control messages and binary 16x16x16 block sections, plus a Win32 named shared memory frame for the picture [UKP-HOW].

Our direction:

* Loopback only. The control listener uses an ephemeral port advertised in a rendezvous file by default, with an override setting that still advertises the actual bound port.
* A control channel for JSON messages and a frame channel. The segment header names magic, protocol version, endianness and the layout, and each slot header describes that slot's frame.
* The frame transport is decided (issue #21): a file-backed shared mapping with a three-slot exchange mailbox, newest frame wins, and loopback TCP for the control channel. On Linux the mapping is an ordinary file on a tmpfs directory both halves can open, in a private 0700 directory with a 0600 file opened `O_NOFOLLOW` and checked with `fstat`. A file path is what crosses the native/Proton boundary, and upstream's named mapping needed both halves in one prefix [UKP-49]. On Windows the mapping will be a named pagefile-backed section, because both halves are native there [MS-FILEMAP]. The producer writes a whole slot and then publishes `back` and `NEW` in one address-free atomic word with a compare-and-swap and release ordering. The consumer claims the front slot with a compare-and-swap and reads the newest complete slot. Per-slot headers carry width, height, stride, format, plane offsets, origin, colour space and a frame id, and the layout is fixed little-endian with offsets shared by both halves. The frame header and plane layout for protocol version 1 are fixed in [docs/protocol.md](protocol.md). `memmap2` 0.9 is already in the Horizon workspace through `horizon-threads`, so no new crate family is needed [HORIZON].
* The mapping is RAM-backed and excluded from core dumps with `MADV_DONTDUMP`, and is locked with `mlock` when the memory limit allows. tmpfs can still be swapped under memory pressure unless the mount is `noswap` or the pages are locked [TMPFS], [MLOCK], [MADVISE]. Frame writes cause no SSD writeback in normal use, and the design does no raw device access, direct I/O or device ioctl. The segment is one fixed-size allocation per session, sized from the negotiated frame size, and is released on exit or cleaned up under a lock after a crash.
* Both halves `fstat` the mapped file and exchange `st_dev`, `st_ino` and size over the control channel before the first frame, so a path that resolves to different files in different mount namespaces is refused instead of showing a frozen picture. The control channel binds `127.0.0.1` and requires a random token, a version handshake, length caps and timeouts. On Linux it advertises an ephemeral port in a 0600 rendezvous file in the same directory. A TCP frame transport remains supported behind the same frame header as a fallback.
* A link protocol version handshake that refuses incompatible halves. Upstream warns and stays connected for the link protocol and hard-errors only the picture layer [UKP-HOW]. Our handshake intersects supported version ranges and refuses the whole link if there is no common version.
* Upstream link protocol 35 and multiplayer ModNet protocol 5 are the reference baseline. Our wire contract is protocol version 1 in [docs/protocol.md](protocol.md), with its own message shapes and frame layout.
* Binary block sections travel as framed binary records using the version 1 section layout in [docs/protocol.md](protocol.md), not upstream's exact section encoding.
* The frame channel must fit a frame of at most 1024 pixels on the longest side and 4 MiB total if it feeds Horizon dynamic textures directly.

## Settings and switching

* F7 toggles V1 and vanilla Steve, as upstream does [UKP-README]. Horizon keeps the key inside its own key handling.
* A settings screen uses `mod_screen_open` and lists transport options, key bindings and gameplay toggles.
* In multiplayer, clients without ULTRAKILL need a defined fallback, as upstream uses plain Steve [UKP-README].

## Security and trust

Native Horizon mods and the companion plugin run with the user's rights [HORIZON-TRUST]. The link binds only loopback, checks its protocol version, caps message sizes and treats incoming data as untrusted. The mod never bundles or downloads game files.

## Logging and debugability

The mod logs through the Rust `log` facade, as Horizon mods do, and never through `println!` or `eprintln!`. Horizon writes mod records to `logs/latest.log` with the target in front of the message, so every line names its source. Our targets stay under one namespace, `ukmc_runtime_probe` in the probe and `ultrakill` in the game mod, so a reader can tell our lines from Horizon's.

Levels are chosen so a normal run is quiet and a bug hunt is cheap:

| Level | Use |
| --- | --- |
| `error!` | The link or a core system cannot continue. A player-visible failure. |
| `warn!` | Something was refused or degraded and a fallback is in use. |
| `info!` | Lifecycle and state changes: link connected, frame route chosen, profile loaded. |
| `debug!` | One line per event worth reconstructing: packet summaries, upload results, spawn decisions. |
| `trace!` | Per-frame or per-packet internals, only while chasing a specific bug. |

Rules for hot paths:

* Nothing above `trace!` in a per-frame draw or per-tick path, and no `info!` there at all. A line that must stay is gated by a cached check.
* Log once per state change, not once per frame. Rate-limit anything that can repeat, and count what was dropped.
* Log the numbers that decide a question (size, budget, duration, error) instead of a narrative.
* Never log credentials, tokens, clipboard or chat text, and prefer a relative path to one with the user name.

Horizon caps the level at `info!` today and has no per-mod filter. `debug!` and `trace!` calls are written to be correct when the cap lifts, and the macros skip their argument formatting while the level is off, so they cost nothing now. The cap is a platform fact, not a reason to skip the levels. A probe that must show detail runs at the level it can and says so in its log.

## Threading

Horizon hooks take `&self` and must be `Send + Sync`. State goes behind a `Mutex` or atomics. Render hooks run on the render thread, tick hooks on the game thread. Link I/O runs on worker threads and publishes snapshots that `client_tick_post` and `gui_render_post` read. A probe at commit dd042ad proved a worker thread, a loopback TCP connection and a child process inside a native mod on Linux, so the worker-thread pattern has a runtime proof [HORIZON-API]. The details are in [docs/horizon.md](horizon.md#processes-and-sockets).

On the plugin side, BepInEx's plugin object is destroyed on a scene load while the process keeps running, so Harmony patch methods are static and keep their state in static fields rather than on the plugin instance [HARMONY-DOCS]. The link thread and any process-wide state follow the same rule.

## Decisions log

| Date | Decision | Reason |
| --- | --- | --- |
| 2026-12-15 | Target a Horizon native mod, not the Java route | Horizon does not run Fabric mods and the Java route keeps only assets and data [HORIZON-JAVA] |
| 2026-12-15 | Licence is MIT | Same as UKPassthrough [UKP], compatible with reuse, and keeps the Horizon API as an LGPL dependency |
| 2026-12-15 | Keep the two-process design | Keeps the real game and its content out of the mod and the repository |
| 2026-12-15 | On Linux, Horizon runs native and ULTRAKILL runs under Proton | Removes the Wine-prefix boundary that broke upstream's picture path [UKP-15], [UKP-49] |
| 2026-12-15 | Native code may use threads, loopback sockets and child processes | A probe at Horizon commit dd042ad proved all three on Linux; Horizon documents no host API for them and native code is unsandboxed (docs/horizon.md) |
| 2026-12-15 | Full-window picture uses `mod_screen_open` with `screen_render_post`; HUD overlays use `gui_render_post` | Both routes drew a dynamic texture in the probe, and the screen route gives raw pointer motion (docs/horizon.md) |
| 2026-12-16 | The picture screen does not cancel `render_frame` | Horizon 7ec3f5b's `gui_only` path skips `dynamic_textures.patches`, so an updated picture texture was never uploaded while the cancel was active; with the world drawn behind the opaque screen the texture updates every frame (verified in game: the drawn frame matched the last published frame) |
| 2026-12-16 | Rewrite the plugin link half against [docs/protocol.md](protocol.md) instead of porting UKPassthrough's C# sources | Upstream's link is a WebSocket JSON protocol at version 35 with Win32-bound frame, window and input pieces, while our version 1 contract is framed TCP records and a shared frame mailbox. A clean rewrite avoids carrying an incompatible protocol and keeps the MIT attribution simple |
| 2026-12-16 | Split the plugin into a net472 BepInEx host and a netstandard2.0 core | The host needs BepInEx, Harmony and Unity. Settings, the startup report and the future link logic stay testable without the game |
| 2026-12-15 | Frame transport is a file-backed shared mapping with a three-slot exchange mailbox plus a loopback TCP control channel (direction option b), with TCP frames as a fallback | Newest-frame-wins without a torn read or a blocked socket, and a file path is what crosses native Linux and Proton [UKP-49]. On Linux the file is on tmpfs and on Windows it will be a named pagefile-backed section [MS-FILEMAP]. Pages are excluded from core dumps and locked when possible, so the design does not claim the mapping can never be swapped [TMPFS], [MLOCK], [MADVISE]. Shared memory is chosen for latency and backpressure, not bandwidth, and option (a) stays implementable behind the same header |
| 2026-12-15 | Input comes from Horizon's host hooks with GLFW-style key names; no SDL3 or private evdev/libinput stack | Horizon owns the window and seat, a second stack would fight its focus and grab, and the host API already spans Wayland and the control socket (docs/horizon.md) |
| 2026-12-15 | Protocol version 1 is the wire contract in [docs/protocol.md](protocol.md): length-capped loopback TCP records, range version negotiation, JSON and binary control messages, and one frame header shared by the shared mapping and TCP fallback | Fixes every field and byte offset before both halves depend on ad hoc shapes. Wire positions use canonical world blocks and degrees, and plugin-local unit conversion stays out of the wire format |
| 2026-12-15 | Protocol version 1 gaps are closed before types are implemented: air is block id 0, a version mismatch is structured, one switch is in flight, frame ids may have gaps, planes are exactly the negotiated size, world positions are f64 and the segment header is validated | Issues #23 and #24 would otherwise decide these by accident inside type and fake-peer work, and changing them later needs a new protocol version |
| 2026-12-16 | The protocol is implemented twice under `protocol/`: a Rust crate and a C# library driven by one shared fixture set, generated by an independent Python script. The C# half hand-writes strict JSON so it needs no NuGet package | Two implementations must agree on every field, and fixtures written by a third description catch a mistake that both halves would otherwise share. A zero-dependency C# half keeps the BepInEx plugin free of a JSON package and lets the suite run without the game |
| 2026-12-16 | Fake peers are Python 3 standard-library scripts under `tools/fake_peers/`, independent of the Rust and C# protocol libraries | Upstream's fake peers are Python [UKP-HOW] and this repository already uses Python for the fixture generator and documentation checks, so the scenarios run in CI without cargo or dotnet. An independent harness cannot hide a bug shared by both halves. Python has no atomic compare-and-swap, so the mailbox word is serialized with an advisory lock: the scenarios prove the state machine and layouts, not the lock-free atomics |
| 2026-12-16 | The frame sender lives in `UKMC.Plugin.Core`: `FrameSlotWriter` builds and validates a slot, `FrameSegment` maps the mod's file and publishes with an `Interlocked.CompareExchange` on the mailbox word, and `TcpFrameQueue` holds one coalesced kind 3 record | The producer path must be testable without the game or BepInEx, and the protocol library already owns the header types and validation. The plugin opens the existing segment and never creates or resizes it, because the mod owns its lifetime. The compare-and-swap needs a pointer into the mapped view, so unsafe code is confined to `FrameSegment`. On Unix the segment opens with `O_NOFOLLOW` and maps with `MADV_DONTDUMP` and a best-effort `mlock`; owner, mode and `dev`/`ino` identity stay with the link layer and the mod, which exchange the mapping identity, because the BepInEx host sees the file through Wine |
| 2026-12-16 | Where a behaviour matches upstream, match it at least and aim to beat it. Parity is judged against the whole ultrakill-minecraft project, both its ULTRAKILL plugin and its Minecraft mod, not the plugin alone | Upstream is the main thing this project derives from. Behaviour that deliberately differs stays free to differ, so this is not a rule for 1:1 parity |
| 2026-12-16 | The picture size route is (a): render at 1024x576, upload one RGBA dynamic texture and upscale with `sprite` | 2.36 MB fits the 4 MiB budget and the 1024 side, a 1024x576 update measured 50 to 60 microseconds in the texture probe, and downscaling or tiling adds work or loses resolution without a measured benefit (docs/horizon.md) |
| 2026-12-16 | The plugin makes no Win32 window call: focus comes from the mod's `focus` message, `Input.FocusSource=always` is the fallback, and `Window.cs` stacking is not ported | Under Proton `GetForegroundWindow` kept returning the game window while another desktop window was active, so upstream's foreground check cannot own input on Linux. Win32 stacking only orders Wine's windows and cannot place the game behind a native Wayland Horizon window, which draws the picture anyway. The probe evidence is in [linux.md](linux.md#input-and-focus) |
| 2026-12-16 | The mod pins Horizon 7ec3f5b, the installed build, not the newer research commit dd042ad | Issue 13 requires the `.hmod` to load in the local launcher, and the installed client is 7ec3f5b. The build is older and has no `mouse_grab_pre`, `mouse_grabbed` or `mapping_physical_down`, so input uses `input_key`, `all_keybinds`, `mouse_button_pre` and `mod_screen_grab_pointer` until the installed build moves |
| 2026-12-16 | The plugin link loop lives in `UKMC.Plugin.Core`: `LinkClient` owns discovery, handshake, heartbeat, reconnect and the state/HUD sender, the BepInEx host supplies Unity input, snapshots and the switch hook, and `FrameSegment` checks the Unix mapping's owner, mode and identity | The loop must be provable against the fake Horizon peer without the game, and `ready.mapping` must describe the file that was actually mapped. Under Proton the Win32 file identity is not proven to equal the mod's Linux `st_dev`/`st_ino`, so `Link.Transport=auto` retries over TCP when the shared mapping is rejected |
| 2026-12-17 | V1 mode keeps the Minecraft world visible; the full-window picture screen is not opened automatically | Upstream plays in Minecraft's picture and composites V1's view into it, and the opaque picture screen hid the world. The picture now draws as an alpha overlay in `gui_render_post` |
| 2026-12-17 | The V1 picture overlay is the held weapon and arms captured from ULTRAKILL's `AlwaysOnTop` layer by a private camera, not the game's world | The HUD camera renders exactly that layer with a depth clear, so the overlay carries the weapon without ULTRAKILL's world covering Minecraft. Effects drawn by the main camera are not in it yet (#55) |
| 2026-12-17 | Minecraft movement and look stay vanilla in V1 mode until the camera follows V1 | V1's ULTRAKILL movement was not mapped into the Minecraft world yet, and cancelling vanilla input made the player unable to move or turn. The actions still go to ULTRAKILL (#26) |
| 2026-12-17 | The plugin captures the viewmodel camera at 30 fps with a synchronous readback | The mod consumes frames on the 20 Hz client tick, so a higher rate is dropped, and each readback stalls the GPU. Async readback and per-frame upload are tracked in #55 |
| 2026-12-17 | Option (a): ULTRAKILL's V1 is the single authority for the player while driving, the Minecraft player becomes a non-physical puppet, and Minecraft block collision is streamed into V1's physics. Freezing V1 is rejected | ULTRAKILL's own movement must stay unmodified, including slides into walls, wall jumps and slam-jump stacking, which a freeze or position lock would clamp. One authority also removes the body desync that would misdirect enemies and the HP tie (#31). Upstream already keeps V1 authoritative, layers Minecraft block behaviour around its update, teleports the Minecraft player onto V1 and disables server movement checks [UKP] (read from upstream source, not yet verified on device). Collision streaming, the puppet player and rule layering are split into their own issues under #26 |
| 2026-12-17 | In V1 mode V1 never drowns, and lava mirrors ULTRAKILL's own lava handling instead of Minecraft's burn damage: continuous damage while touching it, with no bounce. Fluid streaming itself is deferred | The maintainer's call after the upstream read in [upstream.md](upstream.md#underwater-and-lava): upstream already suppresses drowning and the air bar while driving [UKP], and current ULTRAKILL lava no longer bounces the player, it only deals damage over time while submerged. The exact damage code path and rate are still to be confirmed |
| 2026-12-17 | Fluids stay out of the protocol for now (option c), and when they land it is upstream's per-cell plane (option a) in a protocol version 2, not a sparse message | The maintainer's call: not ready until underwater is studied in depth, and correctness that works every time outweighs saving compute. The fixed plane updates atomically with its section, so block and fluid can never disagree and `section_unload` clears both, and it matches upstream [UKP]. The sparse alternative saves bytes in dry terrain but adds a second stream and a desync window |
| 2026-12-17 | Fire never ignites V1, so V1 mode carries no fire debuff. Touching fire deals fire damage outright on collision instead of starting Minecraft's burning timer | The maintainer's refinement: being set on fire is a status V1 should not carry, and one touch in vanilla sets a multi-second burn, roughly 8 s from a fire block. Contact damage matches how lava is handled, and our i-frames rule rate-limits it |
| 2026-12-17 | Lava in V1 mode deals 40 damage per hit while touching it and nothing else: no burning or fire damage from it. Fire elsewhere is scaled down from it by Minecraft's fire-to-lava ratio | The maintainer's call: the x5 translation matches the 20 versus 100 HP scales, and 0-5's own HurtZone value of 50 with a 1 s cooldown was judged a tad much. Lava's only effect is the submerged damage, matching current ULTRAKILL where the lava cubes carry a plain HurtZone, and per-level HurtZone variation does not transfer to Minecraft's world |
| 2026-12-17 | Damage scales with the difficulty of the game it came from: ULTRAKILL-sourced damage (ULTRAKILL enemies and its own hazards) follows ULTRAKILL's difficulty, while damage from Minecraft, including the Minecraft hazards applied to V1, follows Minecraft's and is never rescaled by ULTRAKILL's. Minecraft's difficulty therefore scales most damage overall. Both settings are active at once | The maintainer's rule: ULTRAKILL's difficulty must not inflate damage it did not create, and since most damage in the shared world is Minecraft's, its difficulty governs the majority. ULTRAKILL's difficulty also governs hard damage, which caps maximum HP and how much taken damage becomes hard damage, so the settings interact beyond raw numbers. Lava keeps whatever scaling vanilla Minecraft gives it, even if that is none. Whether vanilla multiplies lava by difficulty is still unchecked *(unverified)* |
| 2026-12-17 | As a general rule, any source that deals damage in Minecraft deals damage in V1 mode too, mapped through the V1 rules, except fall damage, which V1 never takes | The maintainer's rule of thumb: V1 mode must not turn hazards harmless. It settles which Minecraft damage applies while driving (all of it, in the corresponding form) and feeds the rule layering in #65. Fall damage is the exception because V1's own movement handles falls |
| 2026-12-17 | Invincibility frames follow the active mode: ULTRAKILL's i-frames and hurt cooldowns while V1 drives, Minecraft's normal ones in Steve mode | The maintainer's rule: V1 mode should behave exactly like ULTRAKILL, so its own invincibility windows decide the effective damage rate with no special casing, while Steve mode stays vanilla |
| 2026-12-17 | In V1 mode ULTRAKILL's own level collision must not compete with Minecraft's: V1 moves with ULTRAKILL's movement inside Minecraft's collision world, so a wall in the ULTRAKILL level never breaks V1 mode. Upstream reaches this with an emptied Sandbox | The maintainer's call: V1 mode is about playing in Minecraft, so the ULTRAKILL arena must be out of the way. Loading an empty arena rather than disabling the game's colliders keeps ULTRAKILL's own systems intact [UKP-HOW] |
| 2026-12-17 | Death and respawn are shared between the games: a death in either game kills both, and choosing to respawn in either game respawns both | The maintainer's call on #64. One death state keeps ULTRAKILL's deathcam from fighting Minecraft's death screen. Today only the position jump is reconciled as a teleport, so a death in one game leaves the other alive |
| 2026-12-17 | The fake peers carry a rough collision model (`tools/fake_peers/physics.py`) that rebuilds block faces from the streamed sections and steps a falling foot and a sliding body naive versus swept | Slam tunneling is a physics fact: V1 slams at -100 units/s, about a block per step, and a thin mesh surface has nothing to push against. The independent Python model reproduces the clipping and proves the swept move never tunnels, so the plugin's ground nets can be judged before another device run |
| 2026-12-17 | Automated device runs boot ULTRAKILL straight into a scene (`--scene`) and the mod's `UKMC_AUTOTEST` script re-asserts V1 mode and walks it, while `tools/ci/check_all.sh` proves the offline matrix | `--scene` boot works and the arena sweeps, but V1 does not move under injected input yet. The pause menu is ruled out (inactive, timeScale 1, cursor locked), so the next suspect is a `GameState` input lock, which the public `GameStateManager.PopState` can clear |
| 2026-12-17 | While V1 drives, the plugin disables ULTRAKILL's static level colliders and restores them on exit or mode switch. Triggers, V1's own colliders, streamed Minecraft sections and game-driven actors are kept | First slice of the empty-arena requirement above: it works in whatever level is loaded instead of forcing the Sandbox scene, and it never touches hazard or kill triggers. A forced empty Sandbox can replace it if ULTRAKILL's systems need the whole arena gone |
| 2026-12-17 | ULTRAKILL owns the view (upstream's model): mouse deltas turn V1, Minecraft's own turn is cancelled, and the Minecraft camera and FOV are mirrored from V1's pose each frame through `camera_pose` and `compute_fov` | The maintainer's call after the upstream camera study [UKP]: coin aiming and other ULTRAKILL techniques must feel native, which needs the game's own camera to be the one aiming. Minecraft-first would keep the view smooth but V1 would aim with a camera trailing the visible one. Yaw and pitch are extracted from V1's forward vector because Euler angles swap axes with roll or near-vertical pitch |
| 2026-12-17 | The zero V1 velocity was not an input or game-state bug: a Harmony probe on `NewMovement.Move` shows it assigns velocity every fixed step (`out v 4.1`), and a contact probe shows V1 wedged in a 1x1x3.5 pocket with a wall exactly in the walked direction, so the solver consumes the velocity | Every earlier suspect was ruled out by logged values (pause menu, game state lock, device, action map, ground flags, Rigidbody). In `Move` the Rigidbody is free, `friction` is 1, `walkSpeed` 750, `inputDir` nonzero and `timeScale` 1, so the only remaining explanation was the contacts, and they were logged with their normals |
| 2026-12-17 | The `UKMC_AUTOTEST` script cycles the four cardinal movements, and a `DevDropTest` plugin hook removes the streamed section under V1 for 3 frames (once per run much longer) so V1 falls and lands again | One walked direction can be blocked by a wall, which hid working movement, so cycling shows which directions are clear. The drop test proves the ground authority from the other side: with the section gone V1 falls (feet drops, downward velocity) and with it back V1 lands on the same surface. `tools/ci/check_device_log.py` asserts a run's travel, feet never below the section top while at rest, a nonzero assigned velocity and each short drop cycle staying near its surface |
| 2026-12-17 | The ground decision counts a section at V1's feet or solid block data under it, and the block-data part is held for at most 5 s after pairing | Data and mesh arrive together, but the mesh is applied on the main thread inside a frame budget, so V1 fell through the surface in that window and got buried inside the ground. The hold is bounded because block data alone must not claim ground forever: unbounded, it kept V1 floating during slams with no collider anywhere near it |
| 2026-12-17 | The pairing waits until the puppet's block data is known, and right after it V1's Rigidbody is frozen (saved constraints and velocity) for a 2 s bridge instead of waiting on the feet overlap | Upstream freezes V1 while it waits for Steve's world [UKP]. Writing the game's ground flags was removed: it distorted jump, dash and slide. The bridge does not depend on the feet overlap detection, which kept reporting nothing under a held V1 even with hundreds of sections placed; with a hard deadline a detection miss cannot turn into a fall into the void |
| 2026-12-17 | The puppet mirror stays the exact server teleport every tick, with no client-side anticipation | Upstream sets the client position directly from per-frame poses [UKP], but the Horizon API here has no client position setter, only a velocity push clamped to 4 blocks a tick. A delta push was tried on device: without a position getter it cannot self-correct, the error grew, and the server correction rubber-banded the body, which the maintainer felt as heavy delay. The exact teleport is uncapped, so V1's extreme movement tech is never limited by Minecraft |
| 2026-12-17 | Pause is carried by a `pause` message both ways, but cross-pausing is off for now: while Minecraft is paused the plugin only freezes V1's momentum (saved Rigidbody state) and restores it on resume, and it never pauses the game itself | The maintainer's call: a game should only be paused in gameplay, and ULTRAKILL was being paused on its main menu, so cross-pausing stays disabled until both games are fully initialized (V1 landed, movement live). Freezing momentum stops V1 drifting or falling while Minecraft is away. The reverse direction stays a platform gap: the Horizon API reports and can cancel a pause but cannot force one, and a mod screen is not a pause screen |
| 2026-12-17 | The mod's `ready` check accepts `mapping.dev == "0"` when `ino` and `size` match Linux `fstat` | Under Proton, Wine's `GetFileInformationByHandle` reports `VolumeSerialNumber` 0 for `/dev/shm` files while `FileIndex` and `FileSize` match Linux's `st_ino` and `st_size`, and the plugin also verifies the random 128-bit session id in the segment header. Accepting `dev == "0"` keeps frames on shared memory instead of falling back to 2.36 MB TCP frames on the control socket |
| 2026-12-17 | Vanilla Minecraft movement keys and `movement_input` are cancelled while V1 drives | Leaving movement vanilla made the client player walk and jump alongside V1 while the puppet mirror zeroed velocity and teleported the body every server tick. Cancelling movement while `Puppet::driving` is true keeps V1 as the sole authority while leaving Steve mode and the Minecraft-camera test mode walkable |
| 2026-12-17 | When fluid streaming lands in protocol v2, water sliding must respect water slopes (including staircase waterfalls) while entering full-depth or straight-down water instead of skimming it | The maintainer's rule from live movement testing: V1 should be able to slide up and down sloped water surfaces like a staircase waterfall, while still submerging into full-depth or vertical falling water |
| 2026-12-18 | While V1 drives, the plugin disables VSync (`vSyncCount = 0`), culls ULTRAKILL's hidden `Main Camera` while Horizon is focused, and paces `Application.targetFrameRate` from Horizon's optional `player.render_fps` | Unity 2022 with VSync snaps `Time.deltaTime` to `1/refreshRate` even when Wayland/DXVK throttles background present, running ULTRAKILL at ~50% slow motion. Culling the hidden main camera doubles ULTRAKILL FPS without affecting the separate viewmodel camera. Pacing ULTRAKILL to 60 minimum, 75% of Horizon rounded to 45 (with 75 fps at 120 and 90 fps at 144), and matching Horizon below 60 keeps both games smooth under load |
| 2026-12-18 | The Minecraft-camera test mode and its setting are removed: ULTRAKILL's camera is the only view in V1 mode | The maintainer's call: ULTRAKILL aims natively (coins, dashes), and the test mode only existed until V1's view was mapped. The mod's Camera row, the plugin's `Input.CameraFromMinecraft` config and the camera snap are gone with it, and the clipped wall diagnostics now carry Minecraft positions |
| 2026-12-18 | The mod no longer mirrors ULTRAKILL's style meter; ULTRAKILL's own element is used outright | The maintainer's rule: drawing a second style meter in Minecraft's top-right duplicates the game's own UI. The `style` fields stay on the wire for other readers |
| 2026-12-18 | The captured viewmodel is lit from Minecraft's sky light while ULTRAKILL's lights, ambient, reflections, fog and post-processing are off for the capture | A texture captured from another game cannot receive Horizon's shader pack, ray tracing or global illumination. The closest match is to stop ULTRAKILL shading the weapon and follow the light the player stands in. Block light is not on the wire yet, so caves keep a dim fill |
| 2026-12-18 | ULTRAKILL's world objects (projectiles, blasts, beams, poison clouds, oil and blood stains) are mirrored into Minecraft as world-space quads over a version 2 `effects` message, while ULTRAKILL stays authoritative for their motion and collision | The streamed Minecraft block colliders already live in ULTRAKILL's physics world, so nails impale walls and rockets collide there. Minecraft only displays the reported result, and stuck objects hold their exact position. The 1..2 range keeps older peers linking at version 1 |
| 2026-12-18 | Poison never becomes a status on V1: a poison source spawns a poison cloud instead, and lingering poison deals damage outright inside its radius like lava | The maintainer's rule. V1 carries no Minecraft status its own game does not have, and the cloud is the visible form of poison in the world. The Minotaur's clouds are the `toxicCloud` and `toxicCloudLong` GameObjects, read through reflection; they are prep work, not verified in game yet |
| 2026-12-18 | ULTRAKILL's HUD canvases are composited into the V1 picture, and the Minecraft-side HUD is reduced to our link status line | The maintainer's rule is to use ULTRAKILL's own UI instead of a mirror. Overlay canvases are switched to camera mode for the capture and restored after it, and the discovered canvas set is logged. Unverified on device until a run confirms the HUD appears in the picture |
| 2026-12-18 | ULTRAKILL's real weapon stays; drawing proxy weapon items in Minecraft's hand renderer is rejected | The maintainer's call after the render fork: losing V1's actual weapons, arms and animations is not acceptable. The alternative is to bring Minecraft's lighting into ULTRAKILL, so the next step is a complete survey of Horizon's light model before choosing what to send. Ray tracing and shader packs cannot literally cross the process boundary, and that limit must be stated rather than implied |
| 2026-12-18 | The V1 picture is ULTRAKILL's full Main Camera view over a transparent sky, with the streamed Minecraft sections drawn as depth-only occluders and the static arena's renderers hidden while V1 drives | Upstream's model: Minecraft's world shows through where its blocks are in front, so the picture binds to the world instead of floating over it. Colourless occluders reuse the collision meshes already in the game, which is why this builds on the collision code. Untested on device |
| 2026-12-18 | Effects travel as a binary record (kind 4) of fixed 64-byte entries, capped at 4096 per message, instead of the JSON `effects` message | The JSON record cap is 16 KiB, so a few hundred effects already fail to send. A fixed entry keeps decoding bounded and lets thousands of projectiles and enemy objects exist. The JSON message stays for readers and fixtures. Player objects get a hard budget and enemies share the rest, nearest-first, because ULTRAKILL itself has no global projectile cap |

## Implementation invariants and pending-issue guides

This section records hard-won invariants from device testing and concrete implementation guides for open issues so future sessions do not regress movement, collision or frame pacing.

### Core invariants (do not break)

* **Mesh winding and full-cube culling (`BlockMesher.cs`, `UnityBlockWorld.cs`, `mod/src/world.rs`):** `BlockMesher` emits clockwise triangles in right-handed Minecraft coordinates. Mirroring X in `UnityBlockWorld.Apply` converts those exact triangle indices into outward-facing clockwise triangles in Unity's left-handed space. Never swap triangle indices a second time after mirroring X, or every `MeshCollider` becomes inside-out and V1 falls through floors. `BlockMaterial.Full` must recognize both `Shape == Cube` and an explicit `[0,0,0,1,1,1]` box, and `mod/src/world.rs` must omit `boxes` for `Cube`/`Empty` and clamp custom boxes into `0..=1` (max 16 boxes).
* **Section lifecycle and `HoldForStreaming` (`BlockWorld.cs`, `UnityBlockWorld.cs`):** `OnSceneLoaded()` must call `world.MarkAllPending()`, and re-anchoring must call `RepositionAll()` and `world.MarkMissingPending(objects.Keys)`. Neighbor re-queueing belongs only on updates to already-cached sections and unloads, never on initial section arrival (which causes an O(N) remesh storm). `TryAnchor()` must wait for `v1.activated` so Minecraft's floor never catches V1 mid-elevator-drop. `Drain(v1Mode)` must hide section GameObjects in Steve mode and cap normal streaming to 2 ms / 2 sections per frame without calling `Physics.SyncTransforms()` outside `held`. `ReleaseHold()` must always restore `Vector3.zero` velocity so a pre-freeze fall velocity never launches V1 through the floor.
* **No unanchored `State` (`UnityGameSnapshot.cs`, `LinkClient.cs`, `mod/src/link.rs`):** `ReadState()` must return `null` until `blockWorld.Anchored` is true, and `SendState()` must only send while `v1Mode` is true. Sending an unanchored fallback pose teleports the Minecraft player to arbitrary coordinates on F7.
* **Zero-GC frame path and Proton SHM (`FrameSender.cs`, `FrameSegment.cs`, `mod/src/link.rs`, `mod/src/frame.rs`):** Reuse `shmScratch` via `BuildSlotInto` + `PublishValidated` (per-frame 2.36 MB allocations cause 141 MB/s Mono Boehm GC pauses). Keep `mapping.dev == "0"` acceptance in `mod/src/link.rs` for Proton `/dev/shm` and call `self.frame.reset_session()` on every new session so frame ids start clean after reconnect.
* **Timing, pacing and hidden camera (`Plugin.cs`, `BlockWorld.cs`, `UnityFrameSource.cs`):** Keep `vSyncCount = 0` while `V1Mode` is true (restoring on Steve) so Unity 2022 never locks `Time.deltaTime` to `1/refreshRate`. Pace `Application.targetFrameRate` through `BlockWorld.TargetUltrakillFps(horizonFps)` rather than hardcoding 240. Keep diagnostic physics queries (`ReportGroundUnderV1`, `LogMapping`, `uk perf`) gated behind `UkmcPlugin.DevDiagnosticsOn` so normal gameplay stays allocation-free.
* **World effect positions are already Minecraft blocks (`effects.rs`, `WorldEffects.cs`, `message.rs`):** The plugin converts ULTRAKILL's Unity position through `BlockAnchor.Unmap` before sending, so the mod must never map them again. A stuck effect is drawn exactly at its reported position and never extrapolated; only moving effects advance by velocity, and only for the 250 ms freshness window. Keep the per-message cap at 4096 and unique ids.
* **Chunked unloads and input isolation (`mod/src/world.rs`, `mod/src/input.rs`, `UnityInputFeeder.cs`):** Chunk `SectionUnload` into at most 256 entries per message. Cancel vanilla Minecraft movement keys and `movement_input` only while `Puppet::driving` is true. Keep `UnityInputFeeder.SetActive(false)` quiet when not driving so ULTRAKILL's own window stays responsive.

### Guides for open issues

* **#54 (SHM identity under Proton):** Fixed by accepting `mapping.dev == "0"` when `ino` and `size` match Linux `fstat` and verifying the 128-bit session id. Keep the unit test in `mod/src/link/tests.rs`.
* **#55 (V1 picture effects and lag):** Per-frame upload (`render_frame_pre`) and 60 fps async readback are now in tree. The viewmodel capture is lit from Minecraft's sky light through `ViewmodelLighting`, with ULTRAKILL's lights, ambient, reflections, fog and post-processing off for the capture; keep it that way instead of re-enabling ULTRAKILL shading. ULTRAKILL's world objects are mirrored into Minecraft by the version 2 `effects` message and drawn in `render_level_stage` (`mod/src/effects.rs`), so do not undo `SyncHiddenMainCamera` by re-rendering the whole ULTRAKILL world. Stay inside Horizon's 1024 px / 4 MiB dynamic texture limit. The Minotaur's poison cloud is mirrored from its `toxicCloud` and `toxicCloudLong` GameObjects (private fields read through Harmony's `AccessTools`), and is still unverified in game.
* **#57 (Keybindings from ULTRAKILL):** `UnityInputFeeder.ApplyAction` currently falls back to hardcoded defaults when `GameBindings` misses a binding. Read the active Unity InputSystem bindings from `InputManager` after scene load and re-read on menu close, keeping `OnBeforeUpdate` allocation-free (`KeyboardState.Set`).
* **#61 and #31 (Combat, enemies and lighting):** Map ULTRAKILL hitscan/projectile hits from Unity space back to Minecraft space via `UnityBlockWorld.MapToMinecraft`, send compact combat events over the control socket, and apply damage on `ServerHost` so Minecraft's difficulty and entity health stay authoritative. Never mutate entities from `ClientHost`. Aggressively occlude and cull anything on the ULTRAKILL side that does not need to draw in the hidden window (static arena geometry, offscreen proxies, and unused world shadow/lighting passes), and drive viewmodel and effect lighting from Minecraft's sky/block light instead of paying to light ULTRAKILL's hidden level.
* **#64 (Teleports, death and respawn):** Position jumps already trigger `anchorReset` in `BlockWorld.MovePlayer`. Add explicit death/respawn messages so a death in either game kills both and respawn in either game clears both without leaving ULTRAKILL's deathcam fighting Minecraft's death screen.
* **#65 (Minecraft block and fluid rules):** Layer block friction, bounce, honey/cobweb slowness and contact hazards (fire, lava, magma) around `NewMovement` without overwriting `gc.onGround` or freezing V1's velocity. When fluid streaming lands in protocol v2 as a per-cell section plane, generate sloped collision surfaces for flowing water (so V1 can slide up and down staircase waterfalls) while leaving full-depth source blocks and vertical falling water non-solid so V1 submerges into them.
* **#69 (Camera ownership setting in protocol):** Obsolete as of 2026-12-18: the Minecraft-camera test mode and its setting were removed, so there is no camera ownership to negotiate. Close it with that change.
* **#70 (Link reconnect stalls):** Audit `LinkClient` socket read/write timeouts and `Session::active()` EOF handling so a half-open TCP socket drops within `timeout_ms` and `frame.reset_session()` plus `world::reset_session()` always run on reconnect.
* **#27, #28, #29, #30, #32 (Weapons, arms, world interaction, style/Terminal, third-person V1):** Keep V1 authoritative in ULTRAKILL for weapons, arms, parries and style, and stream only the semantic events needed by Minecraft (block break/place, item use, mob hits, HUD/style state, third-person animation pose). Avoid adding per-frame polling or large allocations on Unity's main thread.

## Open questions

* How does the mod give ULTRAKILL full mouse and keyboard control in-world without losing Escape and inventory access? Register mod key mappings and test the cancel hooks.
* Why does V1 sit in a 1x1x3.5 pocket at the puppet's mapped position in the Flat Smoke world? Either the puppet really is in a shaft or the anchor mapping is off by a block, and dumping the block column around the mapped position is the next check *(unverified)*.
* What default units-per-block value should the plugin ship, and is it exposed as a setting? The wire carries canonical world blocks and the plugin converts with its own configured value, as fixed in [docs/protocol.md](protocol.md). Upstream has a `UnitsPerBlock` setting [UKP-HOW].
* How is the mod packaged and published to the Horizon registry [HORIZON-MOD]?
* Fluids are deferred to a protocol version 2, where the per-cell plane is the chosen shape (see the decisions log). Two small fields stay open for that version: whether `player.sky_light` is attenuated under water or lava, and whether `player` gains an eye-in-fluid flag.

