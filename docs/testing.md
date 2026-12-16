<!-- SPDX-License-Identifier: MIT -->
# Testing and quality checks

## Index

* [What runs today](#what-runs-today)
* [Checks planned with code](#checks-planned-with-code)
* [Test levels](#test-levels)
* [Headless runs](#headless-runs)
* [Development machine](#development-machine)
* [No game content in tests](#no-game-content-in-tests)
* [Platform matrix](#platform-matrix)
* [Reporting](#reporting)

## What runs today

The native runtime probe exists in `probes/native-runtime/`, but it does not run in CI. The documentation checks run in CI and locally:

```sh
python3 -m unittest discover -s tests -p 'test_*.py'
python3 tools/ci/check_docs.py --strict
```

The GitHub Actions workflow `.github/workflows/docs.yml` runs both checks on every push to `main` and every pull request. The repository uses the SHA-256 object format, so the checkout step sets `GIT_DEFAULT_HASH: sha256`. Without it, `actions/checkout` initializes a SHA-1 repository and cannot fetch from GitHub. `tests/test_workflows.py` guards that setting.

`tools/ci/check_docs.py` checks:

* required root files exist,
* every `docs/*.md` starts with the MIT SPDX line and has an H1 title and an `## Index` section,
* every docs file appears in the README Contents table,
* relative links and heading anchors resolve,
* every bracketed citation key exists in [docs/refs.md](refs.md) and no key is defined twice,
* every skill under `.opencode/skills/` has `name` and `description` frontmatter and a kebab-case directory name.

`tests/test_check_docs.py` covers the checker with small fixture repositories, including a failing case for each rule. `tests/test_protocol_doc.py` checks `docs/protocol.md` for the required sections, a complete Index, the message and error names and contiguous binary layout tables.

## Checks planned with code

These commands are targets. Add each one here and to `AGENTS.md` when its project exists.

* Horizon mod tool: `cargo horizon-mod new <path> --template native`, `cargo horizon-mod build`, `cargo horizon-mod check target/horizon-mod/<id>.hmod`, and `cargo horizon-mod run -- --resources <dir>` [HORIZON-MOD].
* Rust native mod: `cargo fmt --check`, `cargo clippy --all-targets`, `cargo test`.
* Horizon API reference: `cargo doc -p horizon-mod-api --no-deps` against the pinned Horizon checkout.
* C# plugin: `dotnet build` against the assemblies in the local ULTRAKILL `Managed` folder or against stubs in tests.
* Protocol: shared schema fixtures compared as parsed values and round-trip tests on both halves.
* Documentation: the checks above, plus `tests/test_protocol_doc.py` for the required sections, complete Index, message and error names, and contiguous binary layout tables in `docs/protocol.md`.

## Test levels

1. **Pure logic tests.** Serialization, version negotiation, input mapping, state snapshots, frame sizing and coordinate conversion run with no game.
2. **Fake peer tests.** A fake Horizon client and a fake ULTRAKILL plugin exchange messages over loopback and over the frame transport. Upstream has `tools/fake_mc.py` and `tools/fake_uk.py` as prior art [UKP-HOW].
3. **Native mod load test.** A minimal Horizon native mod builds and runs in Horizon. Its `client_setup` hook started a worker thread, exchanged `ping`/`pong` over loopback TCP and spawned a child process, logged in [docs/horizon.md](horizon.md#processes-and-sockets). It ran through the in-repo host example at dd042ad, as a hand-built shared library loaded by the native loader, and through `horizon-launcher native-build` on the installed nightly-2026-12-13 build.
4. **Horizon overlay probe.** Ran on 2026-12-15 through the in-repo host example with `probes/native-runtime/src/texture.rs`: a generated RGBA image was uploaded in `client_tick_post`, drawn in `gui_render_post`, and drawn again in a `mod_screen_open` screen with `screen_render_post` while `render_frame` was cancelled to `gui_only`. The size and budget limits and the upload cost were measured, and the layout was checked at five drawable sizes from 427x240 to 2560x1440 GUI pixels, across window sizes and GUI scales. Results are in [docs/horizon.md](horizon.md#drawing-overlays) and [docs/horizon.md](horizon.md#dynamic-textures-and-limits). The launcher-built mod was not run because launcher 0.2.109 refuses the Dec 13 SDK; the mod crate was checked against the pinned SDK source instead.

On the same day the input probe (`probes/native-runtime/src/input.rs`) ran in the same setup, driven by the game's control socket, and then on the maintainer's KDE Plasma Wayland desktop with a physical keyboard and mouse: it registered a mod key mapping, logged the input hooks, opened a mod screen, grabbed the pointer, cancelled mouse, grab, turn and movement, and accumulated real pointer motion while the pointer was grabbed. Results are in [docs/horizon.md](horizon.md#input-hooks).
5. **Linux game smoke test.** On Linux, Horizon runs natively and ULTRAKILL runs under Proton with BepInEx. Start a flat world, V1 drops in, movement and one weapon work, F7 returns to Steve.
6. **Feature parity tests.** One manual checklist item per upstream feature, recorded in the change or issue.
7. **ULTRAKILL plugin probes.** `probes/ultrakill-plugin/` holds three standalone BepInEx probes. The menu probe injects a checkerboard into the Main Menu's root Canvas. The frame probe captures gameplay, downscales to 1024x576 RGBA and writes a versioned frame into `/dev/shm` through `Z:\dev\shm`, which a native reader turns into a PNG. The link probe in `link/` finds the native link probe's rendezvous file, completes the version 1 handshake, sends V1's `state` and injects `input` through Unity Input System virtual devices. On 2026-12-15 the menu and frame probes ran under Proton with BepInEx 5.4.23.5, and the frame probe started in `uk_construct` through IntroSkip's `--scene`. On 2026-12-16 the link probe ran against `probes/native-link/`: 59 state messages reached the mod and the scripted input moved V1 and fired the revolver, recorded in [docs/linux.md](linux.md#the-link-proof). They are opt-in with `UKMC_PROBES=1` and are not built in CI because they need the game's assemblies. Each probe's README lists its build, deploy and failure checks.

## Headless runs

A runtime probe needs no physical display. KWin's virtual backend renders to a framebuffer, and on the development machine `kwin_wayland` is installed:

```sh
env -u DISPLAY -u WAYLAND_DISPLAY kwin_wayland --virtual --width 1280 --height 720 \
  --socket wayland-probe --exit-with-session <session script>
```

The session script runs the host example or the launcher-built client. The player directory needs an `options.txt` with `enableVsync:false` and `pauseOnLostFocus:false`, otherwise the client waits on the virtual output's frame clock after the first frame.

On 2026-12-15 the run exited 0 with no display: the virtual output was 1280x678, the drawable was 640x339 at GUI scale 2, both draw routes returned true, the screen route ran with `render_frame` cancelled to `gui_only`, and the probe's lines appeared in `logs/latest.log` under `[ukmc_runtime_probe]`. This is the neutral Wayland route: it uses the compositor's own virtual output and starts no X11 server.

An input run adds `--control-socket PATH` to the client and drives it with `horizon-ctl --socket PATH ...` (`key`, `mouse-move`, `click-at`, `wait` and so on). The socket is Horizon's own interface, so the run needs no compositor-specific injection protocol. Physical window input is the part it cannot supply, and the input probe records that gap on the same pages.

## Development machine

The maintainer's Linux machine, observed on 2026-12-15. Full notes are in [docs/linux.md](linux.md#development-machine).

* ULTRAKILL: `~/games/SteamLibrary/steamapps/common/ULTRAKILL/`, Steam build id `22957324`, run under Proton `proton-cachyos-slr` in prefix `~/games/SteamLibrary/steamapps/compatdata/1229490`.
* BepInEx via Flatpak r2modman: `~/.var/app/com.github.ebkr.r2modman/config/r2modmanPlus-local/ULTRAKILL/profiles/Default`, BepInExPack 5.4.2305. The Steam launch option already sets `WINEDLLOVERRIDES="winhttp,version=n,b"` and starts through r2modman's wrapper.
* Managed assemblies for builds: `~/games/SteamLibrary/steamapps/common/ULTRAKILL/ULTRAKILL_Data/Managed`.
* Horizon: `~/.local/share/horizon` and `~/.local/share/horizon-launcher`, nightly builds from 2026-10-30 and 2026-12-13 installed.
* Horizon source checkout used for the API read: `/tmp/opencode/horizon` at commit dd042ad, temporary and not part of the repository.

Scripts take these paths as options or environment variables. Do not hardcode them in committed files.

## No game content in tests

Tests never commit Minecraft jars, ULTRAKILL files, extracted textures, sounds, models, font atlases or rendered game frames. Fixture frames are generated small images. Real game runs use paths supplied by the developer at run time and stay out of the repository.

## Platform matrix

| Platform | Role | Status |
| --- | --- | --- |
| Linux x86-64 | First priority, native Horizon plus Proton ULTRAKILL | Direction |
| Windows 10 and 11 x64 | Supported after Linux works | Direction |
| macOS | Horizon runs on macOS 12 or later [HORIZON], not a target until asked | Out of scope for now |

## Reporting

State which checks ran and which did not. A check that could not run because a game or Windows host is missing is reported as not run, not as passed. A silent failure is a bug.
