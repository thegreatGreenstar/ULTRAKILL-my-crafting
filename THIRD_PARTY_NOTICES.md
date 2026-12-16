<!-- SPDX-License-Identifier: MIT -->
# Third-party notices

Our own code and documentation are MIT. These outside projects and products are referenced or used by this project.

## UKPassthrough

- Project: xandermodsstuff-dot/ultrakill-minecraft, tag 0.2.0, commit d38625e1c11359372708631931cd85232abd0ef3
- URL: https://github.com/xandermodsstuff-dot/ultrakill-minecraft
- Licence: MIT, Copyright (c) 2026 xandermodsstuff-dot
- Use here: reference for the two-process design and protocol. Any reused code or text keeps the copyright notice and is noted in the file.

## Horizon

- Project: horizon-rust/horizon, commit dd042ad894a32d0554d751fb52c9e02dbba43863
- URL: https://github.com/horizon-rust/horizon
- Licence: LGPL-3.0-or-later for original work. The README notes that code from before the move was MIT.
- Use here: the target game and its mod API. The native mod links `horizon-mod-api` at build time. It is not vendored in this repository. If any Horizon code or documentation text is copied, keep the licence header and record it here.

## Rust crates

- Project: serde 1.0.230 and serde_json 1.0.157
- URL: https://crates.io/crates/serde and https://crates.io/crates/serde_json
- Licence: MIT or Apache-2.0
- Use here: JSON serialization in the shared protocol crate under `protocol/rust`. Resolved by Cargo from crates.io, not vendored. The C# half under `protocol/csharp` uses only the .NET base class library.

## BepInEx and Harmony

- Project: BepInEx 5.4.2305, with the 0Harmony assembly it bundles
- URL: https://github.com/BepInEx/BepInEx and https://github.com/pardeike/Harmony
- Licence: BepInEx is LGPL-2.1. Harmony is MIT.
- Use here: the plugin host under `plugin/UKMC.Plugin` references `BepInEx.dll` and `0Harmony.dll` from the user's local BepInEx install. Neither is vendored or shipped.

## .NET Framework reference assemblies

- Project: Microsoft.NETFramework.ReferenceAssemblies 1.0.3
- URL: https://www.nuget.org/packages/Microsoft.NETFramework.ReferenceAssemblies
- Licence: MIT
- Use here: build-only reference assemblies for the net472 plugin. Resolved by NuGet, not vendored or shipped.

## xspe

- Project: scarletnx/xspe, commit 33aba8803a94fee46c784e17b51bd220debf9d2b
- URL: https://github.com/scarletnx/xspe
- Licence: GPL-3.0-or-later
- Use here: reference for documentation and agent-skill structure only. No code or text is copied.

## horizonmc.info

- URL: https://horizonmc.info/en/articles/java-mods-in-horizon/
- Licence: not stated
- Use here: cited as an unofficial fan article for the Java mod route. Facts are cited in [docs/refs.md](docs/refs.md).

## Games

ULTRAKILL is by Arsi "Hakita" Patala and New Blood Interactive. Minecraft is by Mojang Studios and Microsoft. Neither game nor its assets are included. Both must come from your own copies.
