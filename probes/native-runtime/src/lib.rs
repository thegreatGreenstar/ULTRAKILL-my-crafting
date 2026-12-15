// SPDX-License-Identifier: MIT
//! The smallest native Horizon mod that proves the host process capabilities the
//! project depends on: a worker thread, a loopback TCP connection and a child process.
//!
//! The probe logic lives in `probe.rs` with no Horizon dependency, so the same file
//! runs in the in-repo host example used for the runtime proof.

mod probe;

use mod_api::{ClientHost, ClientSetupEvent, Hooks};

#[derive(Default)]
struct Mod;

#[mod_api::horizon_mod]
impl Hooks for Mod {
    fn client_setup(&self, _host: &mut dyn ClientHost, _: &mut ClientSetupEvent) {
        probe::run();
    }
}
