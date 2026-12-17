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

The launcher must be 0.2.110 or later for the pinned SDK. It refuses a path dependency outside the mod folder, and `ukmc-protocol` lives at `../protocol/rust`, so stage the two together for the launcher build:

```sh
stage=$(mktemp -d)
cp -a Cargo.toml Cargo.lock horizon-mod.toml src "$stage"/
cp -a ../protocol/rust "$stage"/src/ukmc_protocol
rm -rf "$stage"/src/ukmc_protocol/tests
sed -i 's|path = "../protocol/rust"|path = "src/ukmc_protocol"|' "$stage/Cargo.toml"
horizon-launcher native-build "$stage" --trust-native-code
```

`cargo horizon-mod build` does not need the staging step because it builds the crate in place.

## Run

The installed client loads the mod from the Horizon version the launcher selected. A headless run in a virtual KWin session, with the prepared 26.3 resources and a world:

```sh
horizon-client --resources <prepared> --world <world> \
  --control --control-socket <socket> --game-dir <dir> --home <dir>
```

Drive it with `horizon-ctl` (`key key.keyboard.f7 tap`, `screenshot`, `quit`). The mod writes its lifecycle lines to `/dev/shm/ukmc-<uid>/lifecycle.log` because Horizon 7ec3f5b does not surface native mod log lines in `latest.log`. `tools/fake_peers/fake_ultrakill.py --runtime-dir /dev/shm/ukmc-<uid> --transport shm` is the plugin stand-in.
