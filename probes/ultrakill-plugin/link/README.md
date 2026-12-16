<!-- SPDX-License-Identifier: MIT -->
# Link probe

A BepInEx 5 plugin that proves the ULTRAKILL half of the version 1 link on Linux. It loads under Proton, finds the native Horizon mod's rendezvous file in the shared `/dev/shm`, completes the version handshake, sends V1's pose as `state` and applies the mod's `input` through Unity's Input System.

## Index

* [What it proves](#what-it-proves)
* [Build and deploy](#build-and-deploy)
* [Run](#run)
* [How it works](#how-it-works)
* [Expected result](#expected-result)
* [How to verify](#how-to-verify)
* [If it fails](#if-it-fails)
* [Observed result](#observed-result)

## What it proves

* A BepInEx 5 plugin loads and runs inside ULTRAKILL under Proton.
* `/dev/shm` is shared between the native Horizon process and the Proton container: the plugin reads the rendezvous file through `Z:\dev\shm\ukmc-<uid>` and connects to the mod's loopback port.
* The version 1 handshake completes across that boundary with range negotiation.
* `state` messages carry V1's live pose, velocity and ground flag back to the mod.
* `input` messages reach the real game: forward movement moves V1 and the fire action fires the equipped weapon.
* The game destroys the BepInEx plugin object during a scene load. The probe keeps its link thread, virtual input devices and Harmony observers at process scope, so the proof survives that, and `NewMovement.Update` drives the per-frame work.

## Build and deploy

The plugin is disabled by default like the other probes. It targets the .NET SDK pinned in [../global.json](../global.json) (11.0.101).

```sh
export ULTRAKILL_DIR=/path/to/ULTRAKILL
export UKMC_PROFILE_DIR=/path/to/r2modman/profile/Default
export UKMC_PROBES=1
cd probes/ultrakill-plugin/link
dotnet build -c Release
mkdir -p "$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC-Link"
cp bin/Release/UKMC.Link.dll "$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC-Link/"
```

`ULTRAKILL_DIR` supplies `ULTRAKILL_Data/Managed` and `UKMC_PROFILE_DIR` supplies `BepInEx/core`. No machine path is committed.

## Run

Start the native link probe first ([../../native-link/README.md](../../native-link/README.md)), then ULTRAKILL:

```sh
steam -applaunch 1229490 --scene uk_construct
```

The plugin retries discovery every second, so the launch order is not strict. `uk_construct` is the emptied sandbox where weapons are available and V1 can move freely.

## How it works

| File | Role |
| --- | --- |
| `Protocol.cs` | Version 1 record framing: 12-byte header, JSON kind 1, length caps, error codes |
| `LinkClient.cs` | Background thread: rendezvous discovery, connect, handshake, read loop, heartbeats, state sends |
| `InputFeeder.cs` | Virtual Input System keyboard and mouse, action mapping, focus release |
| `GameState.cs` | Reads V1's camera, feet, velocity and ground flag and shapes a `state` message |
| `AttackProbe.cs` | Harmony postfixes on the five weapons' `Shoot` methods and the revolver click paths |
| `LinkPlugin.cs` | BepInEx entry point, process-scope state and the `NewMovement.Update` frame driver |

The plugin reads the rendezvous file, sends `hello` with `protocol_min = protocol_max = 1` and `transport = "tcp"`, checks `welcome` against the file's session and its own range, sends `ready` and waits for `ready_ack`. The frame transport is not exercised: this probe proves the control link, input and state, while the shared frame mapping has its own proof. Pings run every 500 ms and a 5000 ms silence closes the link.

Input maps the protocol's closed action set onto the game's bindings. `forward`/`back`/`left`/`right` and the `move` axes become W/S/A/D, `jump` is space, `fire` is the left mouse button, `alt_fire` the right one, and `weapon_1` to `weapon_5` are the number keys. `look` deltas are queued as mouse delta. Omitted actions are released on every message.

## Expected result

The proof transcript at `Z:\dev\shm\ukmc-plugin-proof.log` (`/dev/shm/ukmc-plugin-proof.log` on the host) contains lines like:

```text
plugin awake
rendezvous port=34279 session=8381b05cd84aae7d28f062a48d7d7302
handshake complete session=8381b05cd84aae7d28f062a48d7d7302
world id=1 dimension=minecraft:overworld
focus focused=True playing=True
frame driver running
feeder ready
state seq=1 pos=[-41.15,50.6000023,170.849991]
input seq=1 move=[0.0,1.0] actions=["forward"]
input seq=3 move=[0.0,0.0] actions=["fire"]
primary fire action is pressed weapon=...
attack fired: Revolver.Shoot
```

and the mod's transcript shows the position changing while forward is held.

## How to verify

1. `/dev/shm/ukmc-plugin-proof.log` has `handshake complete`, at least one `state seq=`, at least one `input seq=` and an `attack fired:` line.
2. The native transcript shows `UKMC_LINK handshake complete` and state positions that differ between the first and the last sample.
3. The BepInEx log at `$UKMC_PROFILE_DIR/BepInEx/LogOutput.log` names the loaded plugin and the patched observers.

## If it fails

Check in this order:

1. Is the plugin loaded? Look for `Loading [UKMC Link Probe` in the BepInEx log. If not, the plugin directory or BepInEx injection is wrong.
2. Is there a rendezvous file? `/dev/shm/ukmc-<uid>/rendezvous.json` must exist while Horizon runs. If the mod is not running, the plugin logs `expected exactly one ukmc-<uid> directory` or `Connection refused` and retries.
3. Is the handshake refused? A session mismatch means the mod restarted; the plugin rereads the file. An `unsupported_version` error means the two ranges do not overlap.
4. Did the frame driver run? `frame driver running` needs gameplay, because the hook is `NewMovement.Update`. Without it, no state is sent and no input is applied.
5. Did the feeder start? `feeder ready` needs the game's Input System, so it waits for `MonoSingleton<NewMovement>`.
6. Is the shot missing? `primary fire action is pressed weapon=none` means no weapon is equipped; send `weapon_1` first. The observers cover all five slots' first variants.

## Observed result

On 2026-12-16, ULTRAKILL 4.1 (Steam build `22957324`) under Proton `CachyOS-11.0-100` with BepInEx `5.4.23.5` ran the plugin in `uk_construct` while the native link probe ran in Horizon `nightly-2026-12-13`. The plugin found the rendezvous file through `Z:\dev\shm`, negotiated protocol 1 in session `e98620b690b2bc164f25c8a8e7006241`, sent `state` at 10 Hz (59 messages reached the mod) and applied `forward`, `weapon_1` and `fire`:

* forward moved V1 from z=170.85 to z=178.31 with velocity 8.25 blocks/s,
* `weapon_1` equipped `Alternative Revolver Pierce(Clone)`,
* fire made PrimaryFire register and logged `attack fired: Revolver.Shoot`.

The game destroys the plugin object during the sandbox scene load, so the frame driver, link thread and virtual devices live at process scope and the driver hangs off `NewMovement.Update`. The virtual mouse is made current, which suppresses physical mouse look while the probe runs. The full transcripts are in [docs/linux.md](../../../docs/linux.md#the-link-proof).
