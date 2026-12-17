<!-- SPDX-License-Identifier: MIT -->
# ULTRAKILL plugin probes

Small BepInEx plugins that prove the ULTRAKILL side of the picture path under Proton on Linux. Each probe is a folder inside this project, not a separate repository. Each has its own project, build, deploy and verification steps, and they share no code, so a game update that breaks one does not hide the result of the other.

All probes are disabled and excluded by default. They are debug-only extras inside the main project, not part of the mod: neither the Horizon mod nor the ULTRAKILL plugin references them, their output is never copied into a release package, and CI skips them. Keeping them as source adds no runtime size to the shipped mod. Activate one by setting `UKMC_PROBES=1` when you build that probe's directory. The gate lives in [Directory.Build.props](Directory.Build.props).

## Index

* [Probes](#probes)
* [Shared setup](#shared-setup)
* [Building and deploying](#building-and-deploying)
* [Running](#running)
* [What a game update can break](#what-a-game-update-can-break)
* [Observed results](#observed-results)

## Probes

| Probe | Directory | What it proves | Default | Status |
| --- | --- | --- | --- | --- |
| Menu overlay | `menu/` | A plugin can inject a UGUI image into the Main Menu's root Canvas | Disabled | Proven 2026-12-15 |
| Frame mapping | `frame/` | A plugin can capture the gameplay screen and publish it through `/dev/shm` for a native process | Disabled | Proven 2026-12-15 |
| Link | `link/` | A plugin can handshake with the native link probe, send state and inject input | Disabled | Proven 2026-12-16 |
| Focus audit | `focus/` | The upstream Win32 window and foreground calls under Proton, and whether they describe the real focus | Disabled | Proven 2026-12-16 |

Read the probe's own README for its exact commands and expected output.

## Shared setup

These are the same for both probes and are not a substitute for each probe's README.

* ULTRAKILL from Steam, run under Proton, with BepInEx 5 installed in an r2modman profile.
* On the development machine BepInEx lives in the Flatpak r2modman profile, not in the game directory.
* Steam's launch options set `WINEDLLOVERRIDES="winhttp,version=n,b"` and start the game through r2modman's wrapper. The native `winhttp.dll` and `doorstop_config.ini` are in the game directory.
* Doorstop resolves `target_assembly` relative to the game executable's directory. If BepInEx is not there, make it reachable, for example with a symlink:

  ```sh
  ln -s "$UKMC_PROFILE_DIR/BepInEx" "$ULTRAKILL_DIR/BepInEx"
  ```

  The directory `$ULTRAKILL_DIR/BepInEx` is what the game loads in this setup. It can be a symlink to the profile's own BepInEx so plugins, config and logs stay in the profile.
* The Steam Linux Runtime container shares the host `/dev/shm` with the game. A file written to `Z:\dev\shm` inside Wine is the same file as `/dev/shm` on the host. This was checked against a live `ULTRAKILL.exe` process, where both mount tables show tmpfs device 0:28.

## Building and deploying

The probes target the .NET 11 SDK pinned in [global.json](global.json). .NET 11 handles this repository's SHA-256 git objects, which older SDKs reject before compilation. If `dotnet --version` reports an older SDK, install 11 or put it first on `PATH`.

Both probes take the two paths from environment variables, so nothing machine-specific is committed:

```sh
export ULTRAKILL_DIR=/path/to/ULTRAKILL
export UKMC_PROFILE_DIR=/path/to/r2modman/profile/Default
export UKMC_PROBES=1          # activate the probe you are building
dotnet build -c Release
```

Without `UKMC_PROBES=1` the build stops with a message saying the probe is disabled by default.

Copy the built DLL into the profile's plugin directory, for example:

```sh
mkdir -p "$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC.Frame"
cp bin/Release/UKMC.Frame.dll "$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC.Frame/"
```

Remove one probe's folder before testing the other if you want a clean log.

## Running

Launch ULTRAKILL through Steam. To start directly in a scene, pass `--scene` and the scene name. IntroSkip reads the argument and loads that scene instead of the intro. The emptied sandbox is `uk_construct`, the scene upstream uses (`uk/src/Arena.cs` in [UKP]).

```sh
steam -applaunch 1229490 --scene uk_construct
```

## What a game update can break

Each probe's README lists its own dependencies, but the common ones are:

* the doorstop and BepInEx injection, if the game or Proton changes how `winhttp.dll` is loaded,
* `SceneHelper.CurrentScene`, if the game renames or restructures scenes,
* the scene name `uk_construct`, if the sandbox is renamed,
* the root `Canvas` name in the Main Menu,
* `CameraController.LateUpdate`, the Harmony target of the frame probe.

When a probe fails, its README says what to check and what a failure means.

## Observed results

On 2026-12-15, with ULTRAKILL under Proton and BepInEx 5.4.23.5:

* The menu probe injected its checkerboard under the Main Menu Canvas and it was visible on screen.
* The frame probe launched into `uk_construct`, captured 1024x576 RGBA frames, wrote them to `Z:\dev\shm\ukmc-frame.bin`, and a native reader produced a valid PNG from `/dev/shm/ukmc-frame.bin`. Frame 48 was the loaded sandbox.

On 2026-12-16, with the native link probe running in Horizon and ULTRAKILL under Proton:

* The link probe completed the version 1 handshake, received `forward`, `weapon_1` and `fire` input, moved V1 and fired the revolver, and sent 59 `state` messages to the mod. The transcripts are in [docs/linux.md](../../docs/linux.md#the-link-proof).
* The focus probe found the game window as `UnityWndClass`, read `GetForegroundWindow` and restacked the window. Wine reported the game as the foreground window even while the host's active window was the Steam window, so the upstream foreground check cannot decide input ownership on Linux. The transcript is in [docs/linux.md](../../docs/linux.md#input-and-focus).
