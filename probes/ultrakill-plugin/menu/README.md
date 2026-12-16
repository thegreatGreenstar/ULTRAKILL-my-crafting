<!-- SPDX-License-Identifier: MIT -->
# Menu overlay probe

Injects a magenta and cyan checkerboard over the right half of ULTRAKILL's Main Menu. It proves that a BepInEx plugin can reach the game's UGUI layer and add a visible element.

This probe is standalone. It needs only the shared setup in [../README.md](../README.md).

## Index

* [What it proves](#what-it-proves)
* [Build and deploy](#build-and-deploy)
* [Expected result](#expected-result)
* [How to verify](#how-to-verify)
* [If it fails after a game update](#if-it-fails-after-a-game-update)
* [Observed result](#observed-result)

## What it proves

* `SceneManager.sceneLoaded` fires for the Main Menu.
* The Main Menu's root object is named `Canvas`.
* Adding a `RawImage` under that Canvas draws it over the menu.
* A BepInEx plugin runs inside ULTRAKILL under Proton.

## Build and deploy

```sh
export ULTRAKILL_DIR=/path/to/ULTRAKILL
export UKMC_PROFILE_DIR=/path/to/r2modman/profile/Default
export UKMC_PROBES=1          # this probe is disabled by default
cd probes/ultrakill-plugin/menu
dotnet build -c Release
mkdir -p "$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC.Menu"
cp bin/Release/UKMC.Menu.dll "$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC.Menu/"
```

Launch the game normally. No `--scene` argument is needed.

## Expected result

The BepInEx log contains:

```text
[Info   :UKMC Menu] pattern injected under main menu Canvas, canvas children=46
```

and the right half of the Main Menu is a magenta and cyan checkerboard. The child count changes when the game changes its menu, so only the injected line matters.

## How to verify

1. Open the Main Menu.
2. Look at the right half. It should be the checkerboard, not black.
3. Check the log line in the profile's `BepInEx/LogOutput.log`.

## If it fails after a game update

Check in this order:

1. Is the plugin loaded? Look for `Loading [UKMC Menu Probe` in the log. If it is missing, the BepInEx injection or the plugin directory is wrong. See [../README.md](../README.md).
2. Is the scene name still `Main Menu`? The probe logs `menu probe awake, scene=`. The scene can be renamed.
3. Is the root Canvas still named `Canvas`? Find the root objects in the scene and compare.
4. Does `RawImage` still draw under that Canvas? A game update could add a higher Canvas that covers it. In that case inject into the higher Canvas or set an explicit `sortingOrder`.
5. Does the injection still happen from the `sceneLoaded` callback? Do not expect the periodic `alive` line: ULTRAKILL does not deliver `Update` to dynamically added behaviours, which is why the frame probe uses a Harmony patch. The `pattern injected` line is the one that matters.

## Observed result

On 2026-12-15, the probe injected under the Main Menu Canvas with 46 children, and the checkerboard was visible in a screenshot of the menu.
