// SPDX-License-Identifier: MIT
//! Native entry points for the Horizon mod loader.
//!
//! `horizon-launcher native-build` generates a wrapper like this around a mod
//! crate. The probe is also built with plain cargo against the fetched SDK, so
//! the wrapper lives here. Keep it in step with the launcher's generated
//! `__horizon_entry.rs`: the build identity and the `NativeMod` table are what
//! the loader checks.

use mod_api::__private::native::{BuiltMod, NativeMod, SlotListener};
use mod_api::{ModEntry, Side};

#[inline(never)]
fn entries() -> Vec<ModEntry> {
    vec![ModEntry::new("ukmc_native_link", crate::hooks())]
}

#[inline(never)]
fn slots() -> Vec<SlotListener> {
    Vec::new()
}

fn installs() -> Vec<(&'static str, &'static [&'static str], bool)> {
    Vec::new()
}

static BUILT: &[BuiltMod] = &[BuiltMod {
    id: "ukmc_native_link",
    version: "0.1.0",
    side: Side::Client,
}];

#[unsafe(no_mangle)]
pub extern "C" fn horizon_native_build() -> *const std::os::raw::c_char {
    b"7ec3f5b46c2cd06bff377e8080bffef3e7edff19 ukmc_native_link 0.1.0 1.99.1\0"
        .as_ptr()
        .cast()
}

#[unsafe(no_mangle)]
pub fn horizon_native_mod_v1() -> &'static NativeMod {
    static MOD: std::sync::OnceLock<NativeMod> = std::sync::OnceLock::new();
    MOD.get_or_init(|| NativeMod::new(entries, slots, BUILT, installs))
}
