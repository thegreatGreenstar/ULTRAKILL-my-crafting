<!-- SPDX-License-Identifier: MIT -->
# Horizon platform notes

## Index

* [What Horizon is](#what-horizon-is)
* [Two mod routes](#two-mod-routes)
* [Native mod anatomy](#native-mod-anatomy)
* [Drawing overlays](#drawing-overlays)
* [Dynamic textures and limits](#dynamic-textures-and-limits)
* [Screens and world render](#screens-and-world-render)
* [Input hooks](#input-hooks)
* [Player control and camera](#player-control-and-camera)
* [Threading](#threading)
* [Processes and sockets](#processes-and-sockets)
* [Build, probe and API reference](#build-probe-and-api-reference)
* [Distribution](#distribution)
* [Unknowns to verify](#unknowns-to-verify)

Notes for building the native mod. Pinned to Horizon commit dd042ad894a32d0554d751fb52c9e02dbba43863 [HORIZON], checked 2026-12-15.

## What Horizon is

Horizon is "Minecraft 26.3, rewritten from scratch in Rust" [HORIZON]. It needs the user's own Minecraft: Java Edition 26.3 and ships no Minecraft files. The README lists Windows on x64 or ARM64, macOS 12 or later, and Linux on x86-64. The workspace sets `rust-version = "1.95"`. The licence is LGPL-3.0-or-later for original work, with a README note that code from before the move was MIT [HORIZON].

## Two mod routes

**Java route.** Fabric, Forge and NeoForge jars do not run directly in Horizon. Only data and assets carry over: blocks and items on vanilla shapes, recipes, loot tables, tags, models, textures, language files and structures. Code-defined behaviour does not carry over yet and must be reimplemented by hand [HORIZON-JAVA]. Manifest support exists for layering passive assets from an original jar [HORIZON-MOD].

**Native route.** A native mod is a Rust crate that implements `mod_api::Hooks`. Native code runs unsandboxed with the player's rights [HORIZON-MOD], [HORIZON-TRUST]. A WebAssembly route exists in a sandbox but is not suitable for process or socket work [HORIZON-MOD].

## Native mod anatomy

From the modding guide [HORIZON-MOD]:

* Scaffold with `cargo horizon-mod new <path> --template native`. The template lives in `crates/cargo-horizon-mod/template/native/`. Build with `cargo horizon-mod build`, which writes `target/horizon-mod/<id>.hmod`. Check with `cargo horizon-mod check`. Run with `cargo horizon-mod run -- --resources <dir>`.
* The mod tool installs with `cargo install --locked --git https://github.com/horizon-rust/horizon cargo-horizon-mod`.
* Files: `horizon-mod.toml` (the only source of id and version), `Cargo.toml` (depends on `horizon-mod-api`, library name `mod_api`, never on the game), `src/lib.rs`, `assets/`, `data/`, optional `icon.png`. `.horizon/sdk/` is fetched and not packed.
* `Cargo.toml` uses `horizon-mod-api = { path = ".horizon/sdk/api/crates/horizon-mod-api" }`. Any `cargo horizon-mod` command fetches the SDK.
* Manifest fields include `id`, `name`, `version`, `api = "0.2"`, `capabilities`, `[dependencies]`, `[properties]` and `[native]` with the game version and Horizon and mixin commit hashes. Permission flags under `[native]` include `http`, `world_control` and `level_reset`.
* Code shape: `#[derive(Default)] struct Mod;` and `#[mod_api::horizon_mod] impl Hooks for Mod { ... }`. Only implemented methods are subscribed. Hooks are `&self` and must be `Send + Sync`.
* `register(&self, registrar: &mut dyn Registrar, _: &RegistrationContext)` handles registration, including mod key mappings. `RegistrationContext` exposes `dist()`, `game_version()`, `horizon_version()` and `game_tests_enabled()`.

## Drawing overlays

Method names were checked in the API crate. Several hook comments still say `native_fill` and `native_text`, which are engine-side names. The public methods on `DrawContext` are listed below [HORIZON-API].

| Hook | What it gives |
| --- | --- |
| `gui_render_post` | Runs after the full GUI batch, including menus and the hidden HUD. Gives a `DrawContext` batch. Best place for HUD overlays. |
| `render_gui_post` | In-HUD box hook after the minimap, with `corners`. |
| `screen_render_post` | Draws a mod screen opened with `mod_screen_open`. |
| `gui_layer_draw` and `register_gui_layers` | Named HUD layers with placement `BelowAll`, `Below`, `Above` or `AboveAll`. |
| `block_screen_effect_draw` | Camera-space quad and sprite with the 2D atlas. Dynamic texture visibility there is unverified. |

`DrawContext` in `crates/horizon-mod-vocab/src/host/draw.rs` has:

* `fill(rect: [f32; 4], argb: u32)`
* `quad(points: [[f32; 2]; 4], argb: u32)`
* `sprite(name: &str, src: [f32; 4], dst: [f32; 4], tint: Option<u32>) -> bool`, which stretches the sprite into `dst`
* `text(text: &str, at: [f32; 2], argb: u32, shadow: bool)`
* `gui_paint(draws: &[GuiDraw])`
* `size() -> [f32; 2]`

`quad` has no texture coordinates. A textured picture is drawn with `sprite` and a dynamic texture.

`GuiRenderPostEvent` has three fields: `batch: &mut dyn DrawContext`, `gui_hidden: bool` and `focused: bool`. The last two are the only focus read in a draw hook, since there is no focus hook. The hook also runs over open screens: a probe overlay was still drawn while the creative inventory was open, so an overlay that must not cover menus has to check the open screen (`current_screen()` or `playing()`) before drawing.

The texture probe measured the two GUI routes on Linux. `DrawContext::sprite` drew a 64x64 dynamic image in `gui_render_post` (returned true) and in `screen_render_post` of a screen opened with `mod_screen_open` (also true). With `render_frame` returning `Flow::Cancel` for `gui_only`, the screen still drew and the world did not. The camera-space route was not exercised: `block_screen_effect_draw` is the only hook that carries a `CameraDrawContext`, and it did not fire in the probe runs, which had no fire, water or block effect.

The same probe at several window sizes and GUI scales shows that the layout follows `DrawContext::size()` and nothing else. The window was 2x-scaled, so the framebuffer is twice the asked size, capped by the output's work area.

| Asked window | Framebuffer | GUI scale | Drawable | Image rect | Marker rect |
| --- | --- | --- | --- | --- | --- |
| 1280x720 | 2560x1440 | 6 (auto) | 427x240 | [3, 3, 60, 60] | [394, 207, 30, 30] |
| 1920x1080 | 3840x2104 | 8 (auto) | 480x263 | [3.3, 3.3, 65.8, 65.8] | [443.8, 226.8, 32.9, 32.9] |
| 1280x720 | 2560x1440 | 1 | 2560x1440 | [18, 18, 360, 360] | [2362, 1242, 180, 180] |
| 1280x720 | 2560x1440 | 2 | 1280x720 | [9, 9, 180, 180] | [1181, 621, 90, 90] |
| 1280x720 | 2560x1440 | 4 | 640x360 | [4.5, 4.5, 90, 90] | [590.5, 310.5, 45, 45] |

Every rect keeps the same share of the drawable: the image side is a quarter of the short side, the marker side an eighth, and the border a 160th. The GUI size is the framebuffer divided by the GUI scale, rounded up. In physical pixels the image stays a quarter of the short side at every GUI scale, so a picture drawn this way keeps its place on the window instead of being tied to one resolution.

WGSL render pipelines (`register_render_pipelines`, `assets/<ns>/shaders/pipeline/<path>.wgsl`) draw only as world quads through `pipeline_quads` in `render_level_stage` or `submit_custom_geometry`. Their only texture is a block or item atlas sprite, not a dynamic texture. They are not a route for a full-screen frame [HORIZON-API].

## Dynamic textures and limits

`ClientHost` in `crates/horizon-mod-vocab/src/host/client_render.rs` exposes `create_dynamic_texture`, `update_dynamic_texture`, `free_dynamic_texture` and `dynamic_texture_budget` [HORIZON-API]. The guide is `docs/modding/src/how-to/client/dynamic-textures.md` [HORIZON-MOD].

* Creating, updating and freeing need `&mut dyn ClientHost`, so call them from `client_tick_post` or another `&mut` host hook, not from a draw hook.
* A draw hook receives `&dyn ClientHost`, so it can only draw textures created earlier.
* Limits, from the API and measured in the probe: longest side 1024 pixels (`TooLarge` at 1025), 4 MiB of RGBA pixel data per mod (4194304 bytes, a 1024x1024 image exactly fills it and the next 1x1 is `OverBudget`), and 1024 images (the 1025th 1x1 is `OverBudget`). A 64x64 image leaves `images=1023 bytes=4177920`.
* The page is 2112x1056 texels, two halves of 1056x1056, one per mod. The page can refuse an image before the byte budget does: 528 images of 1x1024 fill a half and the 529th is `NoSlot`, with `bytes=2031616` of the byte budget still free.
* Cost: a 1024x576 update, a 16:9 frame, took 50 to 60 microseconds after warm-up in a debug build on the development machine, and a GUI sprite draw 2 to 3 microseconds. This is CPU-side copy and upload time, not a GPU frame time.
* A 1920x1080 RGBA frame is 8.3 MB and cannot be held at once. 1024x576 RGBA is 2.36 MB and fits in one texture. Downscaling ULTRAKILL's output or tiling are the options.
* Every update copies and uploads the pixels.
* `ClientHost::mod_image(width, height, rgba)` is one shared 1024 pixel slot for all mods, drawn with `native_sprite`.

## Screens and world render

* `mod_screen_open(&mut self, mod_id: &str) -> bool` opens a screen of the mod over the world. The mouse is freed, Escape closes it, and a single-player game is not paused. It is refused on the title screen, in a book, sign or dialog, while loading, and off the window's own client. Draw it in `screen_render_post` after checking `ClientHost::mod_screen()`. Input uses the `screen_*` hooks. Related calls: `mod_screen_close`, `mod_screen_open_over_menu`, `mod_screen_grab_pointer(mod_id, grab)`, `mod_screen_mouse_motion(mod_id) -> Option<[f64; 2]>` in raw device units [HORIZON-API].
* `render_frame` with contract `cancel` and output `gui_only`: returning `Flow::Cancel` presents only the normal HUD and screens over black, and world, camera extraction and hand render hooks do not run. This can put a black backdrop behind a mod screen. The texture probe confirmed it: with the mod screen open, the cancel took effect, the world was not drawn, and `screen_render_post` still drew the dynamic texture. The `gui_only` path in `game.rs` appends the map and text patches to the HUD batch but not `dynamic_textures.patches`, so a dynamic texture created or updated while the cancel is active is not uploaded. An in-game run on 2026-12-16 confirmed it: the drawn picture stayed on one frame while updates returned `Ok`. A picture that updates therefore does not cancel `render_frame`.
* `render_level_stage` stages AfterSky, AfterOpaqueBlocks, AfterTranslucentBlocks, AfterWeather and AfterLevel accept only lines, quads and pipeline quads, 4096 quads per view. There is no arbitrary-pixel world pass and no post-processing hook.
* `render_frame_pre`, `render_frame_post` and `world_views` exist around and beside the normal frame [HORIZON-API].

## Input hooks

All in `crates/horizon-mod-vocab/src/hooks/`, and the generated event structs in `mod_api_generated.rs` [HORIZON-API]:

| Hook | Generated signature and event fields | Behaviour |
| --- | --- | --- |
| `input_key` | `fn input_key(&self, host: &mut dyn ClientHost, event: &mut InputKeyEvent<'_>)`; `InputKeyEvent { key: &str, layout_key: Option<&str>, raw_code: u32, action: KeyAction, modifiers: u32 }` | Listen only, not cancellable. `KeyAction` is `Release`, `Press` or `Repeat`. Fires after window handling, including shortcuts and repeats. |
| `key_mapping_pre` | `fn key_mapping_pre(&self, host: &mut dyn ClientHost, event: &mut KeyMappingPreEvent<'_>) -> Flow`; `KeyMappingPreEvent { mapping: &str, pressed: bool, cancelled: bool }` | Cancels a physical key or button for a gameplay mapping. Only with no screen open, not for controllers. |
| `mouse_button_pre` | `fn mouse_button_pre(&self, host: &mut dyn ClientHost, event: &mut MouseButtonPreEvent) -> Flow`; `MouseButtonPreEvent { button: i32, pressed: bool, modifiers: u32, cancelled: bool }` | Cancellable, on any screen. A cancel skips dispatch and post. |
| `mouse_button_post` | `fn mouse_button_post(&self, host: &mut dyn ClientHost, event: &mut MouseButtonPostEvent)`; `MouseButtonPostEvent { button: i32, pressed: bool, modifiers: u32 }` | After dispatch, including a screen handler's early return. |
| `mouse_scrolling` | `fn mouse_scrolling(&self, host: &mut dyn ClientHost, event: &mut MouseScrollingEvent) -> Flow`; `MouseScrollingEvent { scroll: [f64; 2], accumulated: [i32; 2], buttons: [bool; 3], cursor: [f32; 2], modifiers: u32, cancelled: bool }` | Cancellable gameplay scrolling. |
| `mouse_grab_pre` | `fn mouse_grab_pre(&self, host: &dyn ClientHost, event: &mut MouseGrabPreEvent) -> Flow`; `MouseGrabPreEvent { cancelled: bool }` | Fires once per free-to-grabbed change, not for a release. Cancel to keep the pointer free. |
| `player_turn` | `fn player_turn(&self, host: &dyn ClientHost, event: &mut PlayerTurnEvent) -> Flow`; `PlayerTurnEvent { xo: f64, yo: f64, cancelled: bool }` | The look delta in raw mouse units, 0.15 degrees each after the game's scaling. Can be redirected or cancelled. Fires every frame, mostly with zero delta. |
| `movement_input` | `fn movement_input(&self, host: &dyn ClientHost, event: &mut MovementInputEvent)`; `MovementInputEvent { forward: f32, strafe: f32, jump: bool, sneak: bool, forward_key: bool, backward_key: bool, left_key: bool, right_key: bool, sprint: bool }` | Mutable movement axes and flags, before they are applied. |
| `screen_*_pre` | `screen: &ScreenView<'_>` plus the event's fields; the `ScreenView` is `{ id, menu, title, rect, slots, mouse, partial_tick }` | Key, char, mouse button, drag and scroll events for an open screen, the game's or a mod's. `screen.id` is `"mod"` for a mod screen. |
| `controller_look`, `controller_move` | Replace contracts `turn` and `movement` | Controller replace hooks, native only. |

Dispatch order, from the hook docs and the client source [HORIZON-API]:

* `key_mapping_pre` runs before the game acts on a physical key or mouse button, after the window's own shortcuts, and only while playing with no screen open. A cancelled press is dropped for every mapping bound to the input, and a release cannot be cancelled.
* `mouse_button_pre` runs before normal dispatch on any screen; an accepted event gets `mouse_button_post` after dispatch. Synthetic pad and focus clicks skip both.
* The screen `_pre` hooks run after the window's shortcuts while a screen is open. A key cancel stops the screen's own handling of that key: a mod screen that cancels Escape keeps itself open. The separate typed-character event is not cancelled with it.
* `input_key` runs after the key finished handling, so it sees keys a screen consumed. It is not cancellable.
* `player_turn` runs from the look path, before the turn is applied. `mouse_grab_pre` runs only for a free-to-grabbed change.

Runtime probe, 2026-12-15, with `probes/native-runtime/src/input.rs` first in a headless KWin virtual session driven by the game's control socket, then on the maintainer's KDE Plasma Wayland desktop with a physical keyboard and mouse:

* `input_key` fires for control-socket keys too (e, w, p, space, q, Escape), including keys a screen consumed, with `layout_key` set to the same name and `modifiers=0`. It also fires for every physical key, press, repeat and release.
* `key_mapping_pre` never fired for control-socket keys, including `key.inventory`, `key.forward` and `key.jump`: agent input does not reach it. Physical keys do. On the desktop run it fired 312 times, for `key.forward` (114 presses on W and its repeats), `key.jump`, `key.attack`, `key.socialInteractions`, `key.sneak`, `key.sprint`, `key.use` and `key.playerlist`, with their releases too (a release cannot be cancelled).
* Cancelling suppresses. With `key.forward`, `key.inventory`, `key.jump`, `mouse`, `scroll` and `turn` cancelled, every press of those was reported with `cancel=true` (31 W, 7 E, 3 Space). `mapping("key.forward")` stayed `Some(false)` while `mapping_physical_down("key.forward")` followed the held W key, `movement_input` never showed forward or jump, the uncancelled S, A and D keys still moved the player, tapping E did not open the inventory, and the wheel fired `mouse_scrolling` with `cancel=true` while the hotbar stayed on slot 1.
* `mouse_button_pre` and `mouse_button_post` fire for agent `click-at` and `drag-at`, and for physical clicks of all three buttons (36 left, 3 right and 2 middle presses on the desktop run). The matching `screen_mouse_button_*` hooks follow an agent click on a screen.
* `player_turn` fired 150 times in one run, nearly all `xo=0 yo=0`, so it is not "only when the view turns". A socket `mouse-move 200 0` arrived as `xo=200` and turned the view 30 degrees. Physical mouse motion arrived as small nonzero deltas (`xo=3`, `yo=-1` and so on). `turn 30 0` changed yaw by 30 without a `player_turn` event. With `player_turn` cancelled, the same `mouse-move 200 0` produced `xo=200` with `cancel=true` and the yaw stayed 0.
* `player_turn` did not fire once in 438 ticks while a mod screen was open on the headless run, nor while one was open on the desktop run. This answers the earlier unknown: no.
* With a mod screen open, `mod_screen_grab_pointer(mod_id, true)` returned true with the window focused. The control socket refuses `mouse-move` while a mod screen is open, so the headless run only saw `mod_screen_mouse_motion` stay at `Some([0, 0])`. On the desktop run with the pointer grabbed, real mouse motion accumulated: `[1, 0]`, `[9, -1]`, `[57, -12]` and on to `[-18, -237]`, summed since the screen opened.
* `screen_key_pressed_pre`, `screen_mouse_button_pressed_pre`, `screen_mouse_button_released_pre`, `screen_mouse_dragged_pre` and `screen_mouse_scrolled_pre` all fire for agent input over a mod screen, with `screen.id == "mod"`.
* A registered mapping appears in the Controls data: `all_keybinds()` returned owner `ukmc_runtime_probe`, id `probe`, key and default `key.keyboard.p`, context `Universal`, category `probe` and label `probe key`. On the desktop, pressing P set its `is_down` true fourteen times, `consume_click` returned true seventeen times (repeats add clicks) and `is_down` went false on release. P is also the vanilla `key.socialInteractions` binding, and both saw the press. A mapping registered with a modifier (Shift+O, bit 1) went down only while Shift was held. `set_keybind` rebound the probe's mapping from P to L at runtime (it returned true and `mod_key` then reported L), after which L drove it and P did not.
* A GUI-context mapping (`KeyConflictContext::Gui`) did not report down while the creative inventory was open: the key reached `screen_key_pressed_pre` for screen `creative` instead. The source explains it: mod mapping state is only updated while the gameplay keyboard is active (playing, no title and no screen over), and `ClientHost::is_down` is called with `screen_open = false` there, so a GUI-context mapping cannot be read as down while a screen is open. The context still drives the Controls conflict display, and screen input belongs in the `screen_*` hooks [HORIZON-API].
* The pointer grab toggled on each screen open and close. A desktop run that lost focus (`window_focused()` went false when another window was clicked, then true on return) showed the existing grab staying grabbed through the change, so nothing had to be regrabbed. The API's refused-grab-then-retry path applies only to a grab requested while unfocused, and that request could not be placed exactly in the unfocused window. *(that path unverified)*
* Cancelling `mouse_button_pre` for an agent `click-at` produced the pre event with `cancelled` set and no `mouse_button_post` and no `screen_mouse_button_pressed_pre`: a cancel skips dispatch and post, as documented.
* With `mouse_grab_pre` cancelling, `mod_screen_grab_pointer(mod_id, true)` returned false with the window focused and the cursor stayed at `[0, 0]`, and `set_mouse_grabbed(true)` also returned false with the pointer free. Without the cancel the mod screen grab returned true and the cursor moved to the window centre.
* Cancelling `screen_key_pressed_pre` for Escape kept the mod screen open, while an uncancelled Escape closed it. A mod screen that cancels Escape traps the player in it, so the picture overlay must leave Escape alone or close itself.

`ClientHost` input calls: `cursor()`, `mouse_grabbed()`, `set_mouse_grabbed(grabbed)` (asks `mouse_grab_pre`, no screen open), `is_down(mod_id, id)`, `consume_click(mod_id, id)`, `mod_key(mod_id, name)`, `mapping(name)`, `mapping_physical_down(name)`, `is_key_down(key)`, `modifiers()`, `playing()`, `millis()`, `clipboard_text()` and `set_clipboard_text()` (native only), and `window_focused()` [HORIZON-API].

Input details and gaps:

* There is no focus hook. Read `window_focused()` or the `focused` field of `gui_render_post`.
* Keys not bound to a mapping have no in-world cancel hook.
* No raw in-world mouse motion hook without a screen was found. Use `player_turn` when the view turns, or open a mod screen and use `mod_screen_mouse_motion`.
* A mod key mapping is registered in `register` with `Registrar::register_key_mapping(KeyRegistration::new(id, key).label(...).modifiers(...).category(...).context(...))`. `KeyRegistration` has `id`, `label`, `key`, `modifiers`, `category` and `context`, and the id is unique per mod (ASCII letters, digits, `_`, `.` and `-`). Read it with `is_down(mod_id, id)`, `consume_click(mod_id, id)` and `mod_key(mod_id, id)`, and rebind it with `set_keybind(owner, id, key, modifiers)` [HORIZON-API].

## Player control and camera

All in `crates/horizon-mod-vocab/src/host/` [HORIZON-API]:

* `set_local_rotation(yaw, pitch)` sends no packet directly, the client tick sends the look.
* `set_local_player_velocity(velocity)` applies on the client without a packet and is normally called from `player_tick_pre`.
* `set_local_player_on_ground(on_ground)` and `start_local_player_gliding()`.
* `set_mapping_down(key, down)` and `click_mapping(key)` drive vanilla mappings such as `key.forward` and `key.jump`.
* No client-side position setter, teleport, fly or spectator setter was found. `player_may_fly` and `player_is_spectator` are read-only.
* `camera_pose` sets the drawn camera position and yaw and pitch. "Only the picture, the sound's listener and the billboards facing the camera follow it." Read it with `ClientHost::camera()`. Related calls: `set_camera_type`, `set_camera_entity`.
* Gap to refile upstream, kept here as an off-topic note for the maintainer to review and file in their own words: there is no way to turn off a player's block collision while another authority drives it. `entity_set_no_physics` is refused for players because `Player.tick` rewrites the flag from the spectator state every tick, and the client backend has no equivalent (`entities.rs`, pinned SDK). UKPassthrough reaches the same state with a Java `PlayerMixin` [UKP], which a native mod cannot ship. Until Horizon exposes a player collision or noPhysics hook, the puppet is held out of walls instead of being made non-physical (see [design.md](design.md#decisions-log)).

## Threading

Hooks take `&self` and must be `Send + Sync`. Mutable state goes in a `Mutex` or atomics. Render hooks run on the render thread. Tick listeners run on the game thread. A worker thread writing into shared state that a tick or draw hook reads is the intended pattern. A probe at commit dd042ad proved a named worker thread starting, exchanging data with the main thread and joining on Linux (see [Processes and sockets](#processes-and-sockets)) [HORIZON-MOD], [HORIZON-API].

## Processes and sockets

Horizon documents no host API to spawn a process or open a raw socket. Native code is unsandboxed with the player's rights [HORIZON-TRUST], so the probe used standard Rust `std::thread`, `std::net::TcpListener` and `TcpStream`, and `std::process::Command`.

Proven on Linux x86-64 on 2026-12-15, in the `client_setup` hook of the `ukmc_runtime_probe` native mod. The game's native loader opened `libukmc_runtime_probe.so`, listed in `native-mods.json` with its SHA-256 and build identity, and read the source package from `horizon-native-mods/ukmc_runtime_probe/`. This log came from `horizon-launcher native-build` (launcher 0.2.110) on a copy pinned to the installed nightly-2026-12-13 build (7ec3f5b):

```text
OS_PROBE start pid=280268
OS_PROBE child: /bin/echo exit=Some(0) stdout="horizon-os-probe-child"
OS_PROBE socket: listening on 127.0.0.1:41589
OS_PROBE thread: worker started name=Some("os-probe-worker")
OS_PROBE socket: client sent=true received=true reply="pong"
OS_PROBE thread: worker reported accepted 127.0.0.1:51766 read "ping"
OS_PROBE result thread=ok socket=ok child=ok
```

The same probe code ran at the pinned commit dd042ad through the in-repo host example and as a hand-assembled package with the same `thread=ok socket=ok child=ok` result. The probe source is `probes/native-runtime/`. Threads, loopback sockets and child processes work inside a native mod on Linux. Horizon still documents no host API for them, so a mod uses the operating system directly and the permissions are the process's own.

Separately, the game has a local control socket for AI agents described in `docs/agent-control.md` [HORIZON]. It is not a mod API and is not part of this design.

## Build, probe and API reference

* API reference: `cargo doc -p horizon-mod-api --no-deps`. Event structs and `ClientHost` are generated at build time by `crates/horizon-mod-api/build.rs`.
* Examples in the repository: `crates/horizon-mod-host/examples/native_gui_overlay_probe.rs` uses `camera_pose`, `render_gui_post`, `screen_render_post`, `gui_render_post` and `fill`. `native_waypoints.rs` uses `client_tick_post` with a `Mutex` and `render_level_stage`. `wind_burst_hook_probe.rs` was not read in the first pass.
* In-repo probe without the launcher: `cargo run -p horizon-mod-host --example native_gui_overlay_probe -- --resources PATH --world OverlayProbe --creative --world-frames 120`. Build the checkout first [HORIZON-MOD].
* Texture probe: `cargo run -p horizon-mod-host --example native_texture_probe -- --resources PATH --world TextureProbe --creative --test-terrain --frames 240 --game-dir SCRATCH --home SCRATCH`. Set `TEXTURE_PROBE_SCENARIO=slots` for the page slot cap alone, or `draw` to skip the limit cases. The probe source is `probes/native-runtime/src/texture.rs`.

## Distribution

* Registry site: https://playhorizon.dev/mods. Index data lives in the `horizon-rust/horizon-mods` repository [HORIZON-MOD].
* Publish: `cargo horizon-mod check target/horizon-mod/<id>.hmod`, attach the `.hmod` to a GitHub release, and open a pull request to the registry repository. Versions are immutable.
* Install from GitHub: `horizon-launcher mods add-github <url> --trust-native-code`. A local build uses `horizon-launcher native-build <path> --trust-native-code`.

## Unknowns to verify

* Whether `CameraDrawContext::sprite` can ever resolve a dynamic texture at runtime. Its doc comment says it takes the game's 2D atlas, and the probe could not trigger `block_screen_effect_draw` without a fire, water or block effect. *(unverified)*
* Whether the probe behaves the same when loaded as a launcher-built native mod. The launcher installed here is 0.2.109, which refuses the Dec 13 SDK (`calls.json: unknown asset kind "calls"`). A launcher built from the pinned checkout (0.2.0) gets through the prebuilt-game check and compiles the mod, but against the installed 7ec3f5b build, whose API is older than the pinned dd042ad checkout: it has no `MouseGrabPreEvent`, `mouse_grab_pre`, `mouse_grabbed` or `mapping_physical_down`, so the probe cannot build there. No installed Horizon matches the SDK the mod pins. The probe ran through the in-repo host example, and the mod crate was checked against the pinned SDK source instead.
* How to render a full-window picture within the 1024 pixel and 4 MiB dynamic texture limits. See [docs/design.md](design.md).
