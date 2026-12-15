<!-- SPDX-License-Identifier: MIT -->
# Native runtime probe

A minimal native Horizon mod that proves the host process capabilities the project
depends on, on Linux:

* a worker thread starts and joins,
* a loopback TCP listener and client exchange bytes on `127.0.0.1`,
* a child process spawns and its output is read.

It uses only the Rust standard library and the Horizon mod API. It declares no
native permission (`http`, `world_control` or `level_reset`), because it uses no
host-provided capability: native code is unsandboxed and these are ordinary
operating-system calls.

## Files

| File | Purpose |
| --- | --- |
| `horizon-mod.toml` | Mod identity and the Horizon and mixins pins |
| `Cargo.toml` | Depends on the pinned SDK's `horizon-mod-api` |
| `src/lib.rs` | `client_setup` hook that runs the probe once |
| `src/probe.rs` | The probe itself, with no Horizon dependency |

`src/probe.rs` is shared with the in-repo host example used for the runtime proof, so
the log comes from the same code the mod ships.

## Run

The mod is built against the Horizon build its manifest pins. Native builds need
`horizon-launcher` 0.2.110 or later: 0.2.109 refuses the current SDK with
`calls.json: unknown asset kind "calls"`. The runtime proof and its log are
recorded in [docs/horizon.md](../../docs/horizon.md#processes-and-sockets).

To build it on another installed build, copy the folder and set `[native] horizon`
in `horizon-mod.toml` to that build's commit. The probe only uses the
`client_setup` hook.

The proof ran the in-repo host example, which includes `src/probe.rs`, from a
Horizon checkout at the pinned commit with prepared 26.3 resources:

```sh
cargo run -p horizon-mod-host --example native_os_probe -- \
  --resources <prepared> --world OsProbe --creative --frames 5 \
  --game-dir <scratch> --home <scratch>
```
