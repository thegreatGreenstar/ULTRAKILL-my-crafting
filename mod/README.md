<!-- SPDX-License-Identifier: MIT -->
# The Horizon mod

The native Rust mod that runs inside Horizon. It owns the link to ULTRAKILL,
the V1 picture and HUD overlay, input capture and the V1/Steve switch.

## Files

| File | Purpose |
| --- | --- |
| `horizon-mod.toml` | Mod id, name, version, API and the pinned Horizon game, Horizon and Mixins builds |
| `Cargo.toml` | The `horizon-mod-api` and `ukmc-protocol` dependencies |
| `src/lib.rs` | The `Hooks` implementation that wires the modules to Horizon |
| `src/link.rs` | The version 1 link server: rendezvous, handshake, worker thread and snapshots |
| `src/frame.rs` | The shared-memory mailbox and TCP frame reader |
| `src/picture.rs` | The V1 picture screen and its dynamic texture |
| `src/hud.rs` | The V1 HUD overlay drawn with `DrawContext` |
| `src/input.rs` | V1 input capture, look and movement |
| `src/settings.rs` | The settings screen and the F7 V1/Steve switch |

## Build

The mod resolves its SDK from the Horizon build pinned in `horizon-mod.toml`.
`cargo horizon-mod` fetches it into `.horizon/sdk/` on first use.

```sh
cargo horizon-mod build
cargo horizon-mod check target/horizon-mod/ukmc_horizon.hmod
```

`build` writes `target/horizon-mod/ukmc_horizon.hmod`. Format, lint and test:

```sh
cargo fmt --check
cargo clippy --all-targets -- -D warnings
cargo test
```

The unit tests need neither the game nor the ULTRAKILL plugin. The link
integration tests start `tools/fake_peers/fake_ultrakill.py` and need Python 3.

Install into a local Horizon profile with the launcher's native trust flow:

```sh
horizon-launcher native-build . --trust-native-code
```

The launcher must be 0.2.110 or later for the pinned SDK. In a profile, drop the
`.hmod` under the profile's native mods or use the launcher's mod install.
