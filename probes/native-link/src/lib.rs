// SPDX-License-Identifier: MIT
//! Native half of the ULTRAKILL link proof. On client setup it starts the
//! version 1 link server described in docs/protocol.md: a private runtime
//! directory, a rendezvous file, one loopback control connection, the version
//! handshake, then input messages out and state messages back in.
//!
//! The proof deliberately uses the TCP transport. Frame delivery is the
//! shared-mapping proof of issue #21 and is not what this probe tests.

mod entry;
mod link;

use link::LinkProbe;
use mod_api::{ClientHost, ClientSetupEvent, Hooks};

#[derive(Default)]
struct Mod {
    link: LinkProbe,
}

#[mod_api::horizon_mod]
impl Hooks for Mod {
    fn client_setup(&self, _host: &mut dyn ClientHost, _: &mut ClientSetupEvent) {
        self.link.start();
    }
}
