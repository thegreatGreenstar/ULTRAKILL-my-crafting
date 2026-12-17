<!-- SPDX-License-Identifier: MIT -->
# Linux

## Index

* [Upstream Linux state](#upstream-linux-state)
* [Our Linux approach](#our-linux-approach)
* [The ULTRAKILL plugin](#the-ultrakill-plugin)
* [The link proof](#the-link-proof)
* [The integrated smoke test](#the-integrated-smoke-test)
* [The Horizon side](#the-horizon-side)
* [Input and focus](#input-and-focus)
* [Packages](#packages)
* [Development machine](#development-machine)

How Linux works for this project, what upstream users found and what still needs testing.

## Upstream Linux state

UKPassthrough is Windows-only as shipped. Its README states "Windows. It hasn't been made for Mac or Linux." [UKP-README].

The maintainer answered a Linux overlay bug in issue 15: "I only have a windows pc, and i have no way of testing wether it works on any other device", and later "it would require rewriting it basically completely" [UKP-15]. No pull requests or extra branches exist.

Users still got parts of it working:

* **Issue 49** gives a Proton recipe. Install BepInEx and the plugin into ULTRAKILL under the same Wine prefix, set `WINEDLLOVERRIDES="winhttp=n,b" %command%` because Proton ignores BepInEx without it, then run Prism, a Windows JDK and Minecraft inside that same Wine prefix. The reporter says it "works superbly" on Nobara when both games share one prefix [UKP-49].
* **Issue 44** reports Arch with Hyprland, native Prism Minecraft and Proton ULTRAKILL. The picture does not show, mouse input is unstable and V1 floats. The reporter suggests moving the whole link to WebSocket traffic on port 25600 and giving full control to the Minecraft side [UKP-44].
* **Issue 15** shows the error from native Minecraft: `Cannot open library: kernel32` from the picture overlay [UKP-15].
* **Issue 10** reports that on Bazzite everything works except overlay placement on the monitor [UKP-10].

The lesson is that the break is the boundary between native Linux processes and the Wine prefix. The Win32 picture transport works only when both programs run in the same prefix.

## Our Linux approach

On Linux:

* Horizon runs natively on Linux x86-64 [HORIZON].
* ULTRAKILL runs its Windows build under Proton, with BepInEx 5 in the prefix, the same way BepInEx mods already run for this game.
* The Horizon mod is a native Rust `.hmod` and talks to the plugin over a cross-platform local transport.
* Minecraft never runs inside a Wine prefix. The issue 49 recipe is not needed.
* The Steam Linux Runtime container shares the host `/dev/shm` with the game. On 2026-12-15 the host `/dev/shm` was tmpfs device 0:28, and the live `ULTRAKILL.exe` process inside the Proton container showed the same mount (id 44 40, device 0:28, `shared:3`), so a memory-mapped file there is visible to both the native mod and the Proton plugin. `/run/user/1000` is not a writable shared path, and `/tmp` is not relied on. The r2modman Flatpak is not in the launch chain: the Steam launch option runs `web_start_wrapper.sh`, which `exec`s `%command%` with no `flatpak run`, `flatpak-spawn` or `bwrap`.

That removes the `kernel32` failure at the source. The picture path, input path and focus handling move into our own protocol and plugin code instead of Win32 shared memory [UKP-49], [UKP-15].

The display target is Wayland's base protocol, not one compositor. KDE Plasma and COSMIC are supported desktops. GNOME is not a target: nothing is done to break it, but nothing is done to support it either. The mod draws through Horizon's GUI API in GUI pixels and does not speak a compositor protocol itself, so a compositor-neutral target is the default rather than extra work. Automated runs use a headless Wayland compositor where one is installed, recorded in [docs/testing.md](testing.md).

## The ULTRAKILL plugin

A scan of the 0.2.0 plugin sources under `uk/` found only three C# files with Win32 P/Invoke [UKP]:

| File | Windows-bound code | Plan |
| --- | --- | --- |
| `uk/src/SharedFrame.cs` | `kernel32.dll` `CreateFileMappingW`, `MapViewOfFile`, `UnmapViewOfFile`, `CloseHandle` for the named mapping `Local\UKPassthroughFrame` (lines 36, 64, 70, 242-256) | Replace the whole class with the project's cross-platform frame transport. It is already isolated and owned by `Layering.cs`. |
| `uk/src/Window.cs` | `user32.dll` `EnumWindows`, `GetWindowThreadProcessId`, `IsWindowVisible`, `GetClassNameW`, `SetWindowPos` to find `UnityWndClass` and stack the game window at the bottom (lines 67-113) | Not ported. The probe showed the calls succeed but only order Wine's own windows, which cannot place the game behind a native Wayland Horizon window. Horizon draws the picture, so the game window is never stacked or shown. |
| `uk/src/InputFeeder.cs` | `user32.dll` `GetForegroundWindow`, `GetWindowThreadProcessId` for `InForeground()` (lines 122-132) | The foreground check is replaced by the mod's `focus` message, with `Input.FocusSource=always` as the config switch. The Unity Input System virtual keyboard and mouse are kept and proven. |

Everything else is neutral C#/.NET, Unity and BepInEx code. Log paths use `Paths.BepInExRootPath`. The link uses `TcpClient` WebSocket in `uk/src/WebSocketClient.cs` and `Link.cs`. The project file has Windows build paths only.

BepInEx injects through the game directory's `winhttp.dll` and `doorstop_config.ini`, with `WINEDLLOVERRIDES="winhttp,version=n,b"`. Doorstop resolves its target assembly against the game directory, so the profile's BepInEx must be reachable there. A symlink from the game directory to the profile's `BepInEx` worked. The standalone probes in `probes/ultrakill-plugin/` prove the chain.

The production plugin is `plugin/UKMC.Plugin`, a BepInEx 5 host on .NET Framework 4.7.2. Both game paths come from environment variables, so nothing machine-specific is committed:

```sh
export ULTRAKILL_DIR=/path/to/ULTRAKILL
export UKMC_PROFILE_DIR=/path/to/r2modman/profile/Default
dotnet build plugin/UKMC.Plugin -c Release
mkdir -p "$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC.Plugin"
cp plugin/UKMC.Plugin/bin/Release/UKMC.Plugin.dll \
   plugin/UKMC.Plugin/bin/Release/UKMC.Plugin.Core.dll \
   plugin/UKMC.Plugin/bin/Release/UKMC.Protocol.dll \
   "$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC.Plugin/"
```

The core tests need neither the game nor BepInEx:

```sh
dotnet run --project plugin/UKMC.Plugin.Core.Tests
```

Observed on 2026-12-16 with BepInEx 5.4.2305 under Proton: BepInEx loaded `UKMC ULTRAKILL plugin 0.1.0` and wrote this line to the profile's `BepInEx/LogOutput.log`:

```text
UKMC ULTRAKILL plugin 0.1.0 loaded; protocol 1..1; transport auto; control Horizon rendezvous; handshake timeout 5000 ms
```

The Harmony postfix on `NewMovement.Update` applied and fired within 15 seconds of launch, shown by the log line `Harmony patch fired: NewMovement.Update`.

The plugin follows the ULTRAKILL modding guide's BepInEx conventions [UMOD] and BepInEx's logging guidance [BEPINEX-DOCS]: a unique plugin GUID, setup in `Awake`, and every message through the plugin's `ManualLogSource` with a level. Harmony patch methods are static and keep their state in static fields [HARMONY-DOCS], because BepInEx's plugin object is destroyed on a scene load while the process keeps running. Unity calls `Awake`, `Start`, `Update` and `LateUpdate` in its documented order [UNITY-MANUAL]. The guide recommends netstandard2.1 for ULTRAKILL plugins [UMOD], while this project targets .NET Framework 4.7.2 as issue #15 specifies, matching UKPassthrough [UKP]. Both targets are proven to load under the local BepInEx 5.4.2305: the probes on netstandard2.1 and this plugin on net472.

The cross-process link already runs over loopback TCP, so the protocol direction does not depend on Windows.

## The link proof

On 2026-12-16 the version 1 link ran end to end on Linux with the real native Horizon mod on one side and the real BepInEx plugin under Proton on the other. The two probes are [probes/native-link](../probes/native-link/README.md) and [probes/ultrakill-plugin/link](../probes/ultrakill-plugin/link/README.md).

Versions observed on the development machine that day: ULTRAKILL Steam build `22957324`, Unity `2022.3.29f1`, Proton `CachyOS-11.0-100`, BepInEx `5.4.23.5`, .NET SDK `11.0.101` for the plugin build, Horizon `nightly-2026-12-13` (`7ec3f5b`), rustc `1.99.1`, host Wine `11.23` for prefix maintenance.

Build:

```sh
# plugin
export ULTRAKILL_DIR=/path/to/ULTRAKILL
export UKMC_PROFILE_DIR=/path/to/r2modman/profile/Default
export UKMC_PROBES=1
cd probes/ultrakill-plugin/link && dotnet build -c Release

# native probe, which fetches the pinned SDK on the first run
cd probes/native-link && cargo horizon-mod build && cargo build --release
```

The plugin DLL goes to `$UKMC_PROFILE_DIR/BepInEx/plugins/UKMC-Link/`. The native library is installed into the Horizon version the instance plays, as [probes/native-link](../probes/native-link/README.md) describes. Horizon starts with `horizon-launcher play --world "New World"` and ULTRAKILL with `steam -applaunch 1229490 --scene uk_construct`.

The native transcript is `/dev/shm/ukmc-<uid>/native-proof.log`:

```text
UKMC_LINK mod listening port=36345 session=e98620b690b2bc164f25c8a8e7006241 pid=12385
UKMC_LINK hello plugin=ukmc_link 0.1.0 game=ULTRAKILL 4.1 pid=340 protocol=1..1 transport=tcp
UKMC_LINK handshake complete protocol=1 session=e98620b690b2bc164f25c8a8e7006241
UKMC_LINK state seq=1 world=1 mode="v1" pos=[-41.15,-3.55,170.849991] vel=[0,0,0] ground=true
UKMC_LINK sent input seq=1 action="forward"
UKMC_LINK state seq=10 world=1 mode="v1" pos=[-41.15,-3.55,172.985825] vel=[0.0001436657,0,8.249738] ground=true
UKMC_LINK sent input seq=2 action="weapon_1"
UKMC_LINK sent input seq=3 action="fire"
UKMC_LINK sent input seq=4 action=""
UKMC_LINK done states=59 first_pos=[-41.15,-3.55,170.849991] last_pos=[-41.15,-3.52982879,178.3053]
```

The plugin transcript is `/dev/shm/ukmc-plugin-proof.log`:

```text
rendezvous port=36345 session=e98620b690b2bc164f25c8a8e7006241
handshake complete session=e98620b690b2bc164f25c8a8e7006241
world id=1 dimension=minecraft:overworld
focus focused=True playing=True
tick alive world=1 player=True camera=True cam=True rb=True collider=True
state seq=1 pos=[-41.15,-3.55,170.849991]
input seq=1 move=[0.0,1.0] actions=["forward"]
input seq=2 move=[0.0,0.0] actions=["weapon_1"]
input seq=3 move=[0.0,0.0] actions=["fire"]
primary fire action is pressed weapon=Alternative Revolver Pierce(Clone) activated=True
attack fired: Revolver.Shoot
input seq=4 move=[0.0,0.0] actions=[]
attack fired: Revolver.Click
```

The plugin found the rendezvous file through `Z:\dev\shm`, both sides negotiated protocol 1, the mod sent `forward`, `weapon_1` and `fire`, and the plugin's virtual Input System devices moved V1 from z=170.85 to z=178.31 at 8.25 blocks/s and produced an actual revolver shot. The mod received 59 `state` messages. This also matches upstream's direction of travel: the Minecraft side owns mode and input, and the ULTRAKILL side reports the camera, as [upstream.md](upstream.md) describes.

The run was repeated with Horizon held as the active window, because the first run left ULTRAKILL active. A KWin script activated Horizon at 17:14:33 and reasserted it on any focus change. It logged no reassertion, and KWin reported `ACTIVE horizon | Horizon` at 17:14:42, while the input script ran from 17:14:36.9 to 17:14:38.9. The plugin reported `focus focused=True playing=True`, the native half sent `forward`, `weapon_1` and `fire`, V1 moved from z=170.849991 to z=174.6119, and the revolver fired. ULTRAKILL did not take the foreground from Horizon during the run.

Limits of the proof:

* It uses the TCP transport. The shared frame mapping and the picture path are not exercised, and issue #21 owns the frame proof.
* The input is the probe's scripted action set, not a physical key press, but the injection path is the real one.
* The pose conversion uses two Unity units per block and a provisional rotation convention. The proof shows the messages flow, not that the coordinate mapping is final.
* The plugin makes its virtual devices current, which suppresses the physical mouse's look while it runs. Upstream only does that while ULTRAKILL is unfocused, and the shipped plugin should follow that rule.
* Steam launches were flaky during the session. ULTRAKILL once stalled in Bootstrap with a saved 1x1 resolution, which was corrected to 1920x1080 in the prefix registry. The transcript above comes from a launch after that correction.

## The integrated smoke test

On 2026-12-17 the whole stack ran on the development machine: the native Horizon mod from `main` in the launcher-selected Horizon 7ec3f5b instance, and the BepInEx plugin under Proton with ULTRAKILL in `uk_construct`. The link completed the version 1 handshake. The shared mapping was refused with `mapping_mismatch` (issue #54), so the session used the TCP frame fallback.

Checks and what they showed:

* **V1 mode (F7).** The Minecraft world stayed visible, with V1's HUD and the held weapon and arms captured from ULTRAKILL's `AlwaysOnTop` layer drawn over it.
* **Movement.** Holding W moved the Minecraft player from z=-6.65 to z=-2.34 in one second.
* **Look.** A 200 pixel mouse move turned the camera by 30 degrees.
* **Weapon switch.** Keys 2 and 3 changed the ULTRAKILL weapon, and the HUD name changed from Alternative Revolver to the shotgun and then the nailgun.
* **Back to Steve.** F7 logged `switch seq=2 requested=steve applied=steve ok=True`, and the V1 HUD disappeared.

Known gaps, each filed:

* The picture carries no ULTRAKILL world effects such as nails, dash or slam trails, and it lags the game ([#55](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/55)).
* The Minecraft world does not follow V1's ULTRAKILL movement, and ULTRAKILL weapons do not affect the Minecraft world yet ([#26](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/26), [#27](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/27), [#29](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/29), [#31](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/31)).
* The shared mapping identity cannot match across the Proton boundary ([#54](https://github.com/thegreatGreenstar/ULTRAKILL-my-crafting/issues/54)).

The run also found two defects that this change fixes: the mod reported `playing=false` while the V1 picture screen was open, which made the plugin drop V1 input, and the weapon name was not clipped to its HUD panel.

## The Horizon side

The Horizon mod replaces the Fabric half. The render and input constraints are in [docs/horizon.md](horizon.md) and [docs/design.md](design.md). The key ones for Linux are none of the platform kind. The frame is drawn with Horizon's own dynamic textures and GUI draw calls, so the same code runs on Linux and Windows.

## Input and focus

Upstream switches ULTRAKILL's physical keyboard and mouse off while V1 owns the input, feeds virtual devices through Unity's Input System, and checks whether its own window is in the foreground [UKP-HOW], [UKP]. Under Proton those Win32 window calls still run through Wine. The virtual keyboard and mouse were proven under Proton on 2026-12-16: the game read the injected keys and buttons through Unity's Input System and V1 moved and fired (see [The link proof](#the-link-proof)). The foreground check was audited separately, below.

### The focus audit

On 2026-12-16 `probes/ultrakill-plugin/focus` ran under the same Proton prefix. It repeats the two upstream patterns: the `EnumWindows` search for `UnityWndClass`, `GetForegroundWindow` with `GetWindowThreadProcessId`, and `SetWindowPos(HWND_BOTTOM)`. While it sampled, the desktop's active window was read with `xprop -root _NET_ACTIVE_WINDOW`, and the game window was minimized through a KWin script and restored nine seconds later:

```text
_NET_ACTIVE_WINDOW(WINDOW): window id # 0x280003f   (Steam, before the minimize)
2s game=0x200a2 visible=True class=UnityWndClass rect=(0,0)-(3840,2160) foreground=0x200a2 fg_pid=340 fg_class=UnityWndClass InForeground=True
10s heartbeat game=0x200a2 visible=True class=UnityWndClass rect=(0,0)-(3840,2160) foreground=0x200a2 fg_pid=340 fg_class=UnityWndClass InForeground=True
stack SetWindowPos(HWND_BOTTOM)=True
stack after bottom game=0x200a2 visible=True class=UnityWndClass rect=(0,0)-(3840,2160) foreground=0x200a2 fg_pid=340 fg_class=UnityWndClass InForeground=True
stack SetWindowPos(HWND_TOP,NOACTIVATE)=True
stack after top game=0x200a2 visible=True class=UnityWndClass rect=(0,0)-(3840,2160) foreground=0x200a2 fg_pid=340 fg_class=UnityWndClass InForeground=True
_NET_ACTIVE_WINDOW(WINDOW): window id # 0x5600001   (the game, after the restore)
```

Even with ULTRAKILL minimized and the Steam window active, Wine returned the game window from `GetForegroundWindow`. `InputFeeder.InForeground()` therefore answers true whenever the game has a Wine window, whichever native window owns the desktop focus. It cannot decide who owns input on Linux. `SetWindowPos` returns true and does not change the answer: Win32 orders Wine's own windows, and the native Wayland Horizon window is outside that order.

The shipped plugin makes no Win32 window call. Focus comes from the mod's `focus` message, which the protocol defines and the link proof exercised, and `Input.FocusSource` (`mod` by default, `always` to force input on) is the fallback where the signal is unavailable. The virtual keyboard and mouse stay, with `InputSettings.BackgroundBehavior.IgnoreFocus` so they keep working while Horizon has focus.

The production loop is `UKMC.Plugin.Core.LinkClient`. It discovers the rendezvous file, completes the handshake, watches the heartbeat, reconnects after a drop and consumes the focus policy on the link thread. The BepInEx host supplies the Unity input feeder, the V1 pose and HUD snapshot and the switch hook. `tests/test_plugin_link_interop.py` drives the whole loop against the fake Horizon peer over both transports.

The shared mapping identity is the one part not proven under Proton. The plugin reports the dev/ino it observes through Wine, and nothing yet shows those equal the mod's Linux `st_dev`/`st_ino`; the native link run used TCP. With `Link.Transport=auto` a rejected shared mapping retries over the TCP fallback, so the link still works under Proton. Issue #19 owns settling it.

## Packages

The minimum to build and run here. The Linux names are the ones Horizon's CI installs on Ubuntu [HORIZON].

**Linux**

| Need | Packages |
| --- | --- |
| Rust and build tools | `build-essential`, `pkg-config`, `cmake`, Rust 1.95 or newer |
| Horizon build headers | `libasound2-dev`, `libudev-dev`; the launcher also needs `libxkbcommon-x11-dev`, `libwayland-dev`, `libx11-xcb-dev`, `libfontconfig-dev`, `libvulkan-dev` |
| Horizon run | `mesa-vulkan-drivers`, `libvulkan1`, `libxkbcommon0`, `libxkbcommon-x11-0`, `libx11-6`, `libxcursor1`, `libxrandr2`, `libxi6`, `libxinerama1`, `libgl1`, `libegl1`, `libasound2t64`, `libudev1` |
| Display | a Wayland compositor; `kwin_wayland --virtual` for a headless run (see [docs/testing.md](testing.md#headless-runs)) |
| Plugin build | the .NET SDK |
| Documentation checks | `python3` |

On Arch the same libraries come from `base-devel`, `pkgconf`, `cmake`, `alsa-lib`, `systemd-libs` (libudev), `vulkan-icd-loader`, `mesa`, `libxkbcommon`, `libx11`, `libxcursor`, `libxrandr`, `libxi`, `libxinerama`, `libglvnd`, `fontconfig`, `wayland`, `libxcb`, `python` and `dotnet-sdk`.

**Windows**

| Need | Packages |
| --- | --- |
| Rust | Rust stable with the MSVC target |
| Build tools | Visual Studio C++ build tools and the Windows SDK; LLVM/Clang on `PATH`, which `ring` needs, at least for ARM64 |
| Horizon run | a GPU driver with Vulkan |
| Display | the ordinary Win32 window, with no headless compositor |
| Control socket | TCP on localhost with a token, not a Unix socket |
| Plugin build | the .NET SDK |
| Documentation checks | `python3` |

Horizon's CI installs no Windows package manager (vcpkg or choco) for the client, so the MSVC tools plus the GPU driver are the set. The launcher's Windows GUI needs are not confirmed. The ARM64 requirements are in Horizon's `docs/windows-arm64.md` [HORIZON].

## Development machine

Observed on the maintainer's machine on 2026-12-15:

* Horizon installs under `~/.local/share/horizon` and `~/.local/share/horizon-launcher`, with nightly builds `nightly-2026-10-30-1da354b` and `nightly-2026-12-13-7ec3f5b`.
* ULTRAKILL is at `~/games/SteamLibrary/steamapps/common/ULTRAKILL/` with Steam build id `22957324` and Unity `2022.3.29f1`. That build id matches the October 2026 build that upstream tested against [UKP-README].
* The game is a 64-bit Windows executable run under Proton `proton-cachyos-slr`. The prefix is at `~/games/SteamLibrary/steamapps/compatdata/1229490`.
* BepInEx is not in the game folder. It is managed by the Flatpak r2modman profile at `~/.var/app/com.github.ebkr.r2modman/config/r2modmanPlus-local/ULTRAKILL/profiles/Default`, with BepInExPack 5.4.2305 and several gameplay plugins enabled.
* Steam launch options for app 1229490 already set `WINEDLLOVERRIDES="winhttp,version=n,b"` and start the game through r2modman's wrapper script.
* Managed assemblies for plugin builds are at `~/games/SteamLibrary/steamapps/common/ULTRAKILL/ULTRAKILL_Data/Managed`, including `Assembly-CSharp.dll` (2.8 MB, AnyCPU IL).

These paths stay out of the repository. Scripts take them as options or environment variables.
