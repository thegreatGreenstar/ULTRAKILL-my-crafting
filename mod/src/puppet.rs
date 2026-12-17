// SPDX-License-Identifier: MIT
//! The V1 puppet: while V1 mode drives, the Minecraft player is placed at
//! V1's feet with V1's rotation and no physics of its own. V1 stays
//! authoritative in ULTRAKILL, so its movement tech runs unchanged (see #62).
//!
//! The two worlds have no shared origin yet (#26), so the first pose after
//! switching anchors an origin at the player's current position and V1 is
//! followed relative to it: switching does not teleport the player.
//!
//! The body work is server-side (`ServerHost` owns entity mutation, reached
//! through `backend_mut_of`), while the smooth local rotation and velocity go
//! through the client tick.

use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};

use mod_api::*;

use crate::link::{Link, LinkStatus};
use crate::settings::Settings;

/// Hotfix switch: while false, Minecraft keeps authority over the player's
/// body and V1 moves freely in ULTRAKILL. The puppet returns once the two
/// worlds share a mapping and collision (#26, #63).
const DRIVE: bool = false;

#[derive(Default)]
pub struct Puppet {
    active: AtomicBool,
    origin: Mutex<Option<[f64; 3]>>,
    ticks: AtomicU64,
}

impl Puppet {
    /// The newest V1 pose while the puppet should drive, or None.
    fn pose(link: &Link, settings: &Settings) -> Option<ukmc_protocol::message::State> {
        let snapshot = link.shared().snapshot();
        if !settings.v1() || !matches!(snapshot.status, LinkStatus::Connected { .. }) {
            return None;
        }
        // The plugin stops sending a pose in menus or on pause, so an old
        // pose must not keep driving the player.
        let fresh = snapshot
            .state_at
            .is_some_and(|at| at.elapsed() < std::time::Duration::from_millis(500));
        if !fresh {
            return None;
        }
        snapshot.state
    }

    /// Apply the pose to the local player's client-side prediction.
    /// Runs in `client_tick_post`.
    pub fn client_tick(&self, host: &mut dyn ClientHost, link: &Link, settings: &Settings) {
        if !DRIVE {
            return;
        }
        let Some(pose) = Self::pose(link, settings) else {
            return;
        };
        host.set_local_player_velocity([0.0, 0.0, 0.0]);
        host.set_local_player_on_ground(pose.on_ground);
    }

    /// Move the authoritative player onto V1 and keep its own physics off.
    /// Runs in `server_tick`.
    pub fn server_tick(&self, host: &mut dyn ServerHost, link: &Link, settings: &Settings) {
        let pose = if DRIVE {
            Self::pose(link, settings)
        } else {
            None
        };
        let player = host.players().server_players().first().copied();
        let Some(pose) = pose else {
            self.origin.lock().unwrap().take();
            if self.active.swap(false, Ordering::AcqRel)
                && let Some(player) = player
                && let Some(backend) = backend_mut_of(host)
            {
                backend.entity_set_no_physics(player.entity(), false);
            }
            return;
        };
        let Some(player) = player else {
            return;
        };

        // Anchor on the first pose: follow V1 relative to where the player
        // already is, rather than snapping to V1's absolute sandbox position.
        let mut origin = self.origin.lock().unwrap();
        let offset = match *origin {
            Some(offset) => offset,
            None => {
                let here = backend_of(host)
                    .and_then(|backend| backend.entity_position(player.entity()))
                    .unwrap_or(pose.feet);
                let offset = [
                    here[0] - pose.feet[0],
                    here[1] - pose.feet[1],
                    here[2] - pose.feet[2],
                ];
                *origin = Some(offset);
                offset
            }
        };

        let Some(backend) = backend_mut_of(host) else {
            return;
        };
        if !self.active.swap(true, Ordering::AcqRel) {
            backend.entity_set_no_physics(player.entity(), true);
        }
        let target = [
            pose.feet[0] + offset[0],
            pose.feet[1] + offset[1],
            pose.feet[2] + offset[2],
        ];
        // Position only: the player keeps its own rotation, because V1's view
        // does not turn from our look deltas yet.
        let moved = backend.entity_teleport_to(player.entity(), target, None);
        if moved {
            backend.entity_set_velocity(player.entity(), [0.0, 0.0, 0.0]);
        }
        let tick = self.ticks.fetch_add(1, Ordering::Relaxed);
        if tick.is_multiple_of(100) {
            log::info!(
                target: crate::link::TARGET,
                "puppet tick {tick}: v1 feet [{:.2},{:.2},{:.2}] target [{:.2},{:.2},{:.2}] moved {moved}",
                pose.feet[0], pose.feet[1], pose.feet[2],
                target[0], target[1], target[2]
            );
        }
    }
}
