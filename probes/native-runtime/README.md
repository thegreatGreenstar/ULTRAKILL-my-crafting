<!-- SPDX-License-Identifier: MIT -->
# Native runtime probe

A minimal native Horizon mod that proves the host process capabilities the project
depends on, on Linux:

* a worker thread starts and joins,
* a loopback TCP listener and client exchange bytes on `127.0.0.1`,
* a child process spawns and its output is read,
* dynamic RGBA textures upload and draw on the documented routes, within measured
  size and budget limits,
* input hooks log their events, a mod key mapping registers, and a mod screen
  grabs the pointer.

It uses only the Rust standard library and the Horizon mod API. It declares no
native permission (`http`, `world_control` or `level_reset`), because it uses no
host-provided capability: native code is unsandboxed and these are ordinary
operating-system calls.

## Files

| File | Purpose |
| --- | --- |
| `horizon-mod.toml` | Mod identity and the Horizon and mixins pins |
| `Cargo.toml` | Depends on the pinned SDK's `horizon-mod-api` |
| `src/lib.rs` | The hooks: the OS probe once at setup, the texture and input probes on tick, draw and input |
| `src/input.rs` | The input hook, mod key mapping, pointer grab and mod screen probe |
| `src/probe.rs` | The OS probe itself, with no Horizon dependency |
| `src/texture.rs` | The dynamic texture, limit, draw route and frame cost probe |

`src/probe.rs` is shared with the in-repo host example used for the runtime proof.
`src/texture.rs` and `src/input.rs` are shared the same way, so the log comes from the
same code the mod ships.

## Needs

Only what the run actually uses:

* Rust and `cargo`, at the pinned SDK's `rust-version` or newer.
* A Horizon checkout at the pinned commit, built once, plus prepared 26.3 resources
  from a game install (`horizon-prepare`).
* A Wayland compositor. `kwin_wayland --virtual` gives a display-free one; a normal
  desktop session works too.
* Optional: `horizon-ctl` from the same checkout for the control socket, and
  ImageMagick plus `libjxl` only to inspect the screenshot evidence.
* Python 3 for the documentation checks.

## Run

The mod is built against the Horizon build its manifest pins. Native builds need
`horizon-launcher` 0.2.110 or later: 0.2.109 refuses the current SDK with
`calls.json: unknown asset kind "calls"`. The runtime proofs and their logs are
recorded in [docs/horizon.md](../../docs/horizon.md#processes-and-sockets) and
[docs/horizon.md](../../docs/horizon.md#dynamic-textures-and-limits).

To build it on another installed build, copy the folder and set `[native] horizon`
in `horizon-mod.toml` to that build's commit.

The OS proof ran the in-repo host example, which includes `src/probe.rs`, from a
Horizon checkout at the pinned commit with prepared 26.3 resources:

```sh
cargo run -p horizon-mod-host --example native_os_probe -- \
  --resources <prepared> --world OsProbe --creative --frames 5 \
  --game-dir <scratch> --home <scratch>
```

The texture probe ran the same way, from an example that includes `src/texture.rs`:

```sh
cargo run -p horizon-mod-host --example native_texture_probe -- \
  --resources <prepared> --world TextureProbe --creative --test-terrain \
  --frames 240 --game-dir <scratch> --home <scratch>
```

Environment switches for the texture probe:

| Variable | Effect |
| --- | --- |
| `TEXTURE_PROBE_SCENARIO=slots` | Measure the atlas slot cap alone, on a fresh page |
| `TEXTURE_PROBE_SCENARIO=draw` | Skip the limit cases and keep only the draw routes |
| `TEXTURE_PROBE_SCREEN_AT=N` | Tick stage at which the mod screen opens (default 100) |
| `TEXTURE_PROBE_SHOT=screen` | Skip the GUI screenshot and capture the screen route instead |
| `TEXTURE_PROBE_CAMERA=1` | Host example only: lower the drawn camera, to try to trigger a block screen effect |
| `TEXTURE_PROBE_SINK=1` | Host example only: push the player down, to try to enter water |

The draw layout comes from `DrawContext::size()` only: the image is a quarter of the
short side, the marker an eighth and the border a 160th, so nothing assumes a window
size or a GUI scale. The sizes measured across window sizes and GUI scales are in
[docs/horizon.md](../../docs/horizon.md#drawing-overlays).

The same example includes `src/input.rs`. Its switches:

| Variable | Effect |
| --- | --- |
| `INPUT_PROBE_SCENARIO=screen` | Open a mod screen at `INPUT_PROBE_OPEN_TICK` (default 100), grab the pointer at `INPUT_PROBE_GRAB_TICK` (140) and close it at `INPUT_PROBE_CLOSE_TICK` (900) |
| `INPUT_PROBE_CANCEL=a,b` | Cancel the named hooks: a mapping name (`key.inventory`), `mouse`, `scroll`, a screen key (`key.keyboard.escape`), `grab`, `turn` or `move` |
| `INPUT_PROBE_REBIND=1` | Rebind the probe mapping from P to L when its click is consumed |

Set `TEXTURE_PROBE_SCREEN_AT=4294967295` in an input run so the texture probe does not
open its own screen first. Drive the run from outside with the game's control socket
(`--control-socket PATH`): `horizon-ctl --socket PATH key w down`, `mouse-move 200 0`,
`click-at X Y`, `key esc tap` and so on. The socket is the neutral route: it needs no
compositor-specific protocol, so any contributor can repeat a run.

The socket cannot supply physical window keys or raw pointer motion. The same probe
was run on a desktop session with a physical keyboard and mouse to cover them:
`key_mapping_pre`, all three mouse buttons, and `mod_screen_mouse_motion` accumulation
while the pointer was grabbed. A contributor with a physical seat can repeat that run
with the same switches. The results are in
[docs/horizon.md](../../docs/horizon.md#input-hooks).

Screenshots go through `ClientHost::request_screenshot`, the game's own F2 path, so
the probe does not depend on a compositor capture protocol. The files land in the
player's `screenshots/` folder, which the probe runs keep under `/tmp`.

For a run with no display, start it under KWin's virtual backend:

```sh
env -u DISPLAY -u WAYLAND_DISPLAY kwin_wayland --virtual --width 1280 --height 720 \
  --socket wayland-probe --exit-with-session <session script>
```

The session script runs the probe, and its `options.txt` sets `enableVsync:false`
and `pauseOnLostFocus:false`. The full setup and the measured result are in
[docs/testing.md](../../docs/testing.md#headless-runs).

The limit cases run once, on the third tick in the world. The measured numbers are in
[docs/horizon.md](../../docs/horizon.md#dynamic-textures-and-limits).
