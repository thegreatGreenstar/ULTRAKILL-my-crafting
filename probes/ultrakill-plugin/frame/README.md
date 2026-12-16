<!-- SPDX-License-Identifier: MIT -->
# Frame mapping probe

Captures ULTRAKILL's screen during gameplay, downscales it to 1024x576 RGBA, and writes it with a versioned header into `Z:\dev\shm\ukmc-frame.bin`. A native Linux reader turns the same file into a PNG. It proves the picture path from the game to a native process without Horizon running.

This probe is standalone. It needs only the shared setup in [../README.md](../README.md).

## Index

* [What it proves](#what-it-proves)
* [Build and deploy](#build-and-deploy)
* [Run](#run)
* [Mapping layout](#mapping-layout)
* [Read the frame](#read-the-frame)
* [Expected result](#expected-result)
* [How to verify](#how-to-verify)
* [If it fails after a game update](#if-it-fails-after-a-game-update)
* [Notes](#notes)
* [Observed result](#observed-result)

## What it proves

* A BepInEx plugin can capture the rendered gameplay screen.
* The frame can be handed to a native Linux process through a file on `/dev/shm`, which is shared into the Proton container.
- The frame format and the row order are understood by both sides.

## Build and deploy

```sh
export ULTRAKILL_DIR=/path/to/ULTRAKILL
export UKMC_PROFILE_DIR=/path/to/r2modman/profile/Default
export UKMC_PROBES=1          # this probe is disabled by default
cd probes/ultrakill-plugin/frame
dotnet build -c Release
mkdir -p "$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC.Frame"
cp bin/Release/UKMC.Frame.dll "$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC.Frame/"
```

## Run

The emptied sandbox is `uk_construct`, the scene upstream uses (`uk/src/Arena.cs` in [UKP]). IntroSkip reads `--scene`, so the game can start there directly:

```sh
steam -applaunch 1229490 --scene uk_construct
```

Without IntroSkip, navigate to the sandbox by hand. Any gameplay scene works for the capture.

## Mapping layout

Little-endian.

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 8 | magic `UKMCFRM1` |
| 8 | 4 | version, currently 1 |
| 12 | 4 | width, currently 1024 |
| 16 | 4 | height, currently 576 |
| 20 | 4 | format, 1 means RGBA8 |
| 24 | 4 | row order, 0 means bottom-up |
| 28 | 8 | frame id, incremented per write |
| 36 | 8 | UTC timestamp in .NET ticks |
| 44 | 64 | scene name, UTF-8, NUL padded |
| 108 | width * height * 4 | pixels |
| end - 8 | 8 | footer `UKMCEND!` |

For 1024x576 the file is 108 + 2359296 + 8 = 2359412 bytes.

## Read the frame

```sh
python3 read_frame.py                 # /dev/shm/ukmc-frame.bin -> ukmc-frame.png
python3 read_frame.py MAPPING OUTPUT   # explicit paths
```

The reader rejects a file without both magics or with a size that does not match the header, so a torn read fails loudly instead of producing a corrupted picture.

## Expected result

The BepInEx log contains lines like:

```text
[Info   :UKMC Frame] frame 1 written 1024x576 scene=uk_construct bytes=2359296
```

and the reader prints:

```text
frame=48 scene=uk_construct size=1024x576 rows=bottom-up -> ukmc-frame.png
```

## How to verify

1. `ls -l /dev/shm/ukmc-frame.bin` shows 2359412 bytes for 1024x576.
2. `python3 read_frame.py` succeeds and prints the scene name.
3. Open the PNG. It should be the game picture, right side up, with the HUD.

## If it fails after a game update

Check in this order:

1. Is the plugin loaded? Look for `Loading [UKMC Frame Probe` in the log. If it is missing, the BepInEx injection or the plugin directory is wrong.
2. Does Harmony find its target? A renamed `CameraController.LateUpdate` shows as a Harmony error at startup. Pick another per-frame method and update `[HarmonyPatch]`.
3. Is the scene name still `uk_construct`? If the sandbox was renamed, `--scene` lands somewhere else or nowhere.
4. Is the mapping file missing? Check the write path `Z:\dev\shm\ukmc-frame.bin` and whether `/dev/shm` is still shared with the container.
5. Does the reader reject the file? The header may have changed, or a write was torn. Compare the first bytes with the table above.
6. Is the image black? The capture ran before the frame was drawn, or `ScreenCapture` changed. Try capturing from a later point in the frame.
7. Is the image upside down? The row order field or `ReadPixels` behaviour changed. Flip in the reader, not in the writer.

## Notes

* The capture runs from a Harmony postfix on `CameraController.LateUpdate`. A MonoBehaviour added at runtime does not receive `Start`, `Update` or coroutines in this game, so the usual component approach does not work here.
* The probe runs every 2 seconds and keeps the newest frame, so it is cheap enough to leave running while inspecting the sandbox.
* `Graphics.Blit` does the downscale, and `Texture2D.ReadPixels` produces bottom-up rows. The reader flips them for the PNG.
* The game writes through Wine's `Z:` drive. No Wine-specific API is used in the plugin beyond the path.

## Observed result

On 2026-12-15, the game launched into `uk_construct`, the first frame was readable after 5 seconds, and frame 48 was the loaded sandbox. The PNG was 1024x576 and right side up.
