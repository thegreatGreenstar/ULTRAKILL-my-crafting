<!-- SPDX-License-Identifier: MIT -->
# Focus probe

A BepInEx 5 plugin that records what the two upstream Win32 patterns return inside ULTRAKILL under Proton: the `EnumWindows`/`GetWindowThreadProcessId`/`IsWindowVisible`/`GetClassNameW`/`SetWindowPos` sequence from `Window.cs`, and the `GetForegroundWindow`/`GetWindowThreadProcessId` check from `InputFeeder.cs`. It runs no link and needs no Horizon mod.

## Index

* [What it proves](#what-it-proves)
* [Build and deploy](#build-and-deploy)
* [Run](#run)
* [What it logs](#what-it-logs)
* [How to verify](#how-to-verify)
* [If it fails](#if-it-fails)
* [Observed result](#observed-result)

## What it proves

* The game window can be found under Proton the way `Window.cs` finds it, and what its class, visibility and rectangle are.
* What `GetForegroundWindow` reports while the game window is, or is not, the focused window, and therefore whether `InForeground()` is a trustworthy answer on Linux.
* Whether `SetWindowPos(HWND_BOTTOM)` and the restore call succeed under Proton, and whether they change the reported window state.

The probe never injects input, never resizes the game and never leaves the window at the bottom: it restores the stacking after five seconds.

## Build and deploy

The plugin is disabled by default like the other probes. It uses the .NET SDK pinned in [../global.json](../global.json).

```sh
export ULTRAKILL_DIR=/path/to/ULTRAKILL
export UKMC_PROFILE_DIR=/path/to/r2modman/profile/Default
export UKMC_PROBES=1
cd probes/ultrakill-plugin/focus
dotnet build -c Release
mkdir -p "$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC.Focus"
cp bin/Release/UKMC.Focus.dll "$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC.Focus/"
```

Remove the other UKMC probe folders from the profile first if you want a clean log.

## Run

```sh
steam -applaunch 1229490 --scene uk_construct
```

The transcript is written to `Z:\dev\shm\ukmc-focus-proof.log` inside the game, which is `/dev/shm/ukmc-focus-proof.log` on the host. Delete the old file before a run.

To see the foreground check answer while another window is focused, switch to any other desktop window during the first seconds of the run, or start the game while another window already has focus. The probe samples for 30 seconds and logs every change.

## What it logs

```text
plugin awake pid=... runInBackground=True isFocused=... screen=... mode=...
1s game=0x... visible=True class=UnityWndClass rect=(...)-(...) foreground=0x... fg_pid=... fg_class=... InForeground=True
stack SetWindowPos(HWND_BOTTOM)=True
stack after bottom game=...
stack SetWindowPos(HWND_TOP,NOACTIVATE)=True
stack after top game=...
done
```

`InForeground` is the exact answer `InputFeeder.InForeground()` computes: the foreground window's process id equals the game's own process id.

## How to verify

1. `/dev/shm/ukmc-focus-proof.log` has a `game=` line with `class=UnityWndClass` and `visible=True`.
2. At least one line has `InForeground=False` while another desktop window has focus, if you switched windows.
3. The two `stack SetWindowPos` lines are present with their result, and the run ends with `done`.

## If it fails

1. No transcript: is the DLL in `$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC.Focus/` and BepInEx injected? Check `BepInEx/LogOutput.log` for `UKMC Focus Probe`.
2. `game=0x0` on every line: the game window was not up yet, or its class is no longer `UnityWndClass`.
3. An exception line: the P/Invoke could not be resolved under this Proton build, which is itself a result and belongs in the report.

## Observed result

On 2026-12-16, ULTRAKILL 4.1 (Steam build `22957324`) under Proton `CachyOS-11.0-100` with BepInEx `5.4.23.5` ran the probe in `uk_construct`. It found `UnityWndClass` at 3840x2160, `GetForegroundWindow` returned that game window with `InForeground=True` for the whole run, and both `SetWindowPos` calls returned true. During the run the KWin active window was the Steam window and the game window was minimized, so the foreground answer does not follow the real desktop focus. The transcript is in [docs/linux.md](../../../docs/linux.md#input-and-focus).
