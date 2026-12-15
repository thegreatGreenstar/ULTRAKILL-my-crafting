<!-- SPDX-License-Identifier: MIT -->
# Native runtime probe

A minimal native Horizon mod that proves the host process capabilities the project
depends on, on Linux:

* a worker thread starts and joins,
* a loopback TCP listener and client exchange bytes on `127.0.0.1`,
* a child process spawns and its output is read,
* dynamic RGBA textures upload and draw on the documented routes, within measured
  size and budget limits.

It uses only the Rust standard library and the Horizon mod API. It declares no
native permission (`http`, `world_control` or `level_reset`), because it uses no
host-provided capability: native code is unsandboxed and these are ordinary
operating-system calls.

## Files

| File | Purpose |
| --- | --- |
| `horizon-mod.toml` | Mod identity and the Horizon and mixins pins |
| `Cargo.toml` | Depends on the pinned SDK's `horizon-mod-api` |
| `src/lib.rs` | The hooks: the OS probe once at setup, the texture probe on tick and draw |
| `src/probe.rs` | The OS probe itself, with no Horizon dependency |
| `src/texture.rs` | The dynamic texture, limit, draw route and frame cost probe |

`src/probe.rs` is shared with the in-repo host example used for the runtime proof.
`src/texture.rs` is shared the same way, so the log comes from the same code the mod
ships.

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
| `TEXTURE_PROBE_CAMERA=1` | Host example only: lower the drawn camera, to try to trigger a block screen effect |
| `TEXTURE_PROBE_SINK=1` | Host example only: push the player down, to try to enter water |

The limit cases run once, on the third tick in the world. The measured numbers are in
[docs/horizon.md](../../docs/horizon.md#dynamic-textures-and-limits).
