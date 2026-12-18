// SPDX-License-Identifier: MIT
//! A scripted device self-test, enabled with `UKMC_AUTOTEST` in the
//! environment: it turns V1 mode on and walks V1 forward with periodic jumps,
//! so a real ULTRAKILL run proves collision without a person at the controls.
//! The plugin's ground log is the assertable record of the run.

use std::sync::OnceLock;
use std::sync::atomic::{AtomicU64, Ordering};

use ukmc_protocol::message::{Action, Input as InputMessage, Message, SwitchReason, WorldMode};

use crate::link::Link;
use crate::settings::Settings;

static ENABLED: OnceLock<bool> = OnceLock::new();
static TICK: AtomicU64 = AtomicU64::new(0);

/// Above the normal input sequence, so the two never reject each other.
static SEQ: AtomicU64 = AtomicU64::new(1_000_000);

/// Walk V1 forward with a jump every stretch while V1 mode drives. Runs in
/// `client_tick_post` next to the puppet.
pub fn client_tick(link: &Link, settings: &Settings) {
    if !*ENABLED.get_or_init(|| std::env::var("UKMC_AUTOTEST").is_ok()) {
        return;
    }

    let tick = TICK.fetch_add(1, Ordering::Relaxed);
    if tick == 20 {
        settings.set_v1(true);
    }

    // Re-assert the mode periodically: a restarted plugin forgets it, and the
    // link-ready path does not fire again for an unchanged setting.
    if tick > 20 && tick.is_multiple_of(200) {
        link.shared().set_requested_mode(WorldMode::V1);
        link.outbox().request_switch(true, SwitchReason::LinkReady);
    }

    if tick > 20 && tick.is_multiple_of(4) {
        // Cycle the four cardinal movements so a blocked direction cannot
        // hide a working one: the ground log shows which phases move V1.
        let phase = ((tick / 480) % 4) as usize;
        let movement = [[0.0, 1.0], [1.0, 0.0], [0.0, -1.0], [-1.0, 0.0]][phase];
        let mut actions = vec![Action::Forward];
        if tick % 80 < 8 {
            actions.push(Action::Jump);
        }

        let seq = SEQ.fetch_add(1, Ordering::Relaxed);
        link.outbox().send(Message::Input(InputMessage {
            seq,
            movement,
            look: [0.0, 0.0],
            wheel: 0,
            actions,
        }));
    }
}
