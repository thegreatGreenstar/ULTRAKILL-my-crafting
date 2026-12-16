<!-- SPDX-License-Identifier: MIT -->
# Native link probe

The Horizon half of the version 1 link. On client setup it creates the private runtime directory and its lock, publishes a rendezvous file, accepts one loopback connection from the ULTRAKILL plugin, completes the version handshake, sends `input` and records the `state` messages that come back.

## Index

* [What it proves](#what-it-proves)
* [Build](#build)
* [Install](#install)
* [Run](#run)
* [How it works](#how-it-works)
* [Expected result](#expected-result)
* [How to verify](#how-to-verify)
* [If it fails](#if-it-fails)
* [Observed result](#observed-result)

## What it proves

* A native Horizon mod can create and lock `/dev/shm/ukmc-<uid>`, bind a loopback TCP port and advertise it in `rendezvous.json`.
* The version 1 handshake works against a BepInEx plugin running under Proton on the same host.
* `input` messages leave the native mod and reach the real game.
* `state` messages come back from the plugin with V1's pose.

This probe uses the TCP transport on purpose. The shared frame mapping is a separate proof, so `welcome.frame` carries no file identity here.

## Build

The manifest pins Horizon `7ec3f5b` and mixins `e59da909`, the build installed on the development machine. The first `cargo horizon-mod` command fetches the matching SDK into `.horizon/sdk`.

```sh
cd probes/native-link
cargo horizon-mod build    # fetches the SDK and writes target/horizon-mod/ukmc_native_link.hmod
cargo build --release      # builds target/release/libukmc_native_link.so against .horizon/sdk
```

`cargo build` uses the `horizon-mod-api` path dependency in `Cargo.toml`, so it only works after the SDK fetch. `entry.rs` carries the native entry points that the launcher normally generates.

## Install

On `horizon-launcher` 0.2.110 or later the whole build and install is one command:

```sh
horizon-launcher native-build probes/native-link --trust-native-code
```

The launcher installed here is 0.2.109, which refuses this SDK (`calls.json: unknown asset kind "calls"`), so the library was installed by hand into the native build the instance plays:

1. Copy `libukmc_native_link.so` beside the version's `horizon-client`.
2. Add an entry to that directory's `native-mods.json`: a `libraries` row with the file name, its SHA-256, `"kind": "mod"`, the mod id and the identity string `<horizon commit> ukmc_native_link 0.1.0 <rustc version>`.
3. Keep the mod's source under `horizon-native-mods/ukmc_native_link/`.
4. Select that version with `horizon-launcher settings selected-version <tag>`.

No machine path is committed.

## Run

```sh
horizon-launcher play --world "New World"
```

The world name is the development machine's. Any world works, because the probe only needs a running client. Start the ULTRAKILL plugin afterwards. The probe waits for the first `state` message before it sends any input, so the game is in the world and the injected keys can act.

## How it works

| File | Role |
| --- | --- |
| `src/lib.rs` | Horizon mod entry: starts the probe on `client_setup` |
| `src/link.rs` | Runtime directory and lock, rendezvous, record framing, JSON subset, handshake, input script, state log |
| `src/entry.rs` | Native loader entry points (`horizon_native_build`, `horizon_native_mod_v1`) |
| `horizon-mod.toml` | Mod manifest with the pinned Horizon and mixins commits |

The proof script sends `forward` half a second after the first state, presses `weapon_1` at 1.8 s, fires at 2 s and releases at 2.5 s, then finishes at 6 s. Every proof line is appended to `/dev/shm/ukmc-<uid>/native-proof.log` because Horizon does not surface native mod log lines in the game log.

## Expected result

```text
UKMC_LINK mod listening port=... session=... pid=...
UKMC_LINK accepted peer=127.0.0.1:...
UKMC_LINK hello plugin=ukmc_link 0.1.0 game=ULTRAKILL 4.1 pid=... protocol=1..1 transport=tcp
UKMC_LINK handshake complete protocol=1 session=...
UKMC_LINK first state, starting input script
UKMC_LINK sent input seq=1 action="forward"
UKMC_LINK state seq=... pos=[...] vel=[...] ground=...
UKMC_LINK sent input seq=2 action="weapon_1"
UKMC_LINK sent input seq=3 action="fire"
UKMC_LINK done states=... first_pos=... last_pos=...
```

## How to verify

1. `/dev/shm/ukmc-<uid>/native-proof.log` has `handshake complete` and `done`.
2. The first and last `pos` in the state samples differ, which is the movement the plugin injected.
3. The plugin transcript shows `attack fired:` after the fire input.

## If it fails

1. No rendezvous file: the mod did not load. Check `native-mods.json`, the library hash and the identity string against the loader's rules.
2. `auth_failed`: the plugin read a stale rendezvous. Remove it and restart the mod.
3. `no state from the plugin within 90 seconds`: the plugin never reached gameplay. Check its frame driver and feeder lines.
4. No movement: the plugin applied input but the game did not. Check that the player is alive and grounded, and that the feeder is ready.

## Observed result

On 2026-12-16 the probe ran in Horizon `nightly-2026-12-13` against the development world while ULTRAKILL ran under Proton. It listened on port `36345` in session `e98620b690b2bc164f25c8a8e7006241`, negotiated protocol 1 with the plugin, received 59 `state` messages and sent `forward`, `weapon_1`, `fire` and a release. V1's reported position moved from `[-41.15,-3.55,170.849991]` to `[-41.15,-3.52982879,178.3053]` at 8.25 blocks/s while forward was held. The full transcripts are in [docs/linux.md](../../docs/linux.md#the-link-proof).

The proof used the manual install route above, because the installed `horizon-launcher` is 0.2.109.
