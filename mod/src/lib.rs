// SPDX-License-Identifier: MIT
//! The Horizon half of ULTRAKILL-my-crafting.
//!
//! Horizon runs Minecraft natively on Linux; ULTRAKILL runs hidden beside it and
//! supplies V1's movement, weapons and HUD over the version 1 link in
//! `docs/protocol.md`. This crate owns the link, the V1 picture and HUD, input
//! capture and the V1/Steve switch. The ULTRAKILL side lives under `plugin/`.

use mod_api::Hooks;

#[derive(Default)]
struct Mod;

#[mod_api::horizon_mod]
impl Hooks for Mod {}
