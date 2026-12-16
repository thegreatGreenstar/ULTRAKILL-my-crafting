// SPDX-License-Identifier: MIT
//! Fixed version 1 constants that belong to the link rather than one record.
//!
//! Values that size a record, a frame or a message live next to that code:
//! [`crate::json::MAX_JSON_DEPTH`], [`crate::frame::MIN_SLOT_STRIDE`],
//! [`crate::frame::MAILBOX_WORD_SIZE`] and
//! [`crate::message::MAX_COLLISION_BOXES`].

/// Shortest interval between input snapshots.
pub const INPUT_SNAPSHOT_INTERVAL_MS: u32 = 100;
/// Maximum state messages per second.
pub const STATE_RATE_HZ: u32 = 60;
/// State keepalive while a world is open.
pub const STATE_KEEPALIVE_MS: u32 = 250;
/// HUD keepalive while a world is open.
pub const HUD_KEEPALIVE_MS: u32 = 250;
/// Player keepalive while a world is open.
pub const PLAYER_KEEPALIVE_MS: u32 = 250;
/// How long a switch request waits for its acknowledgement.
pub const SWITCH_ACK_TIMEOUT_MS: u32 = 1000;
/// Delay before the plugin re-reads a stale rendezvous file.
pub const RENDEZVOUS_RETRY_MS: u32 = 1000;
/// Shortest reconnect backoff after a `busy` rejection.
pub const RECONNECT_BACKOFF_MIN_MS: u32 = 1000;
/// Longest reconnect backoff after a `busy` rejection.
pub const RECONNECT_BACKOFF_MAX_MS: u32 = 5000;

#[cfg(test)]
mod tests {
    use super::*;
    use crate::frame::{MIN_SLOT_STRIDE, align_up};

    #[test]
    fn minimum_slot_stride_follows_the_header_formula() {
        assert_eq!(MIN_SLOT_STRIDE, align_up(128 + 4, 64));
    }

    #[test]
    fn reconnect_backoff_is_ordered() {
        let backoff = [RECONNECT_BACKOFF_MIN_MS, RECONNECT_BACKOFF_MAX_MS];
        assert!(backoff[0] <= backoff[1]);
    }
}
