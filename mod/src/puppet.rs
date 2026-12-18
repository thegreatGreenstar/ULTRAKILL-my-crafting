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

use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};

use mod_api::*;

use crate::link::{Link, LinkStatus};
use crate::settings::Settings;

/// Drive switch: while true, V1's pose moves the Minecraft player, so
/// ULTRAKILL's movement tech (slides, wall jumps, slams) carries over. The
/// block world streams Minecraft's collision into ULTRAKILL (#63), and the
/// puppet anchor keeps the two positions paired (#26).
const DRIVE: bool = true;

#[derive(Default)]
pub struct Puppet {
    active: AtomicBool,
    ticks: AtomicU64,
}

impl Puppet {
    /// Whether V1 currently drives the player: V1 mode, a live link and a
    /// fresh pose. The view is only mirrored while this holds.
    pub fn driving(link: &Link, settings: &Settings) -> bool {
        Self::pose(link, settings).is_some()
    }

    /// The newest V1 pose while the puppet should drive, or None.
    fn pose(link: &Link, settings: &Settings) -> Option<ukmc_protocol::message::State> {
        let snapshot = link.shared().snapshot();
        if !settings.v1() || !matches!(snapshot.status, LinkStatus::Connected { .. }) {
            return None;
        }
        // The Minecraft-camera test mode leaves the body to Minecraft, so
        // the puppet must not pin or freeze it; the plugin snaps V1 to the
        // player's rotation instead.
        if settings.camera_from_minecraft() {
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

    /// Mirror V1's view onto the Minecraft camera every frame. Runs in the
    /// `camera_pose` hook, after vanilla placed the camera.
    pub fn camera_pose(&self, event: &mut CameraPoseEvent<'_>, link: &Link, settings: &Settings) {
        if settings.camera_from_minecraft() {
            // Test mode: the Minecraft camera is the master and is left alone.
            return;
        }
        let Some(pose) = Self::pose(link, settings) else {
            return;
        };
        // The wire already speaks Minecraft's convention (yaw and pitch in
        // degrees, x mirrored), so the pose copies straight in. Pitch stops
        // just shy of vertical, where Minecraft's camera flips.
        event.yaw = pose.rot[0];
        event.pitch = pose.rot[1].clamp(-89.9, 89.9);
        // The camera is placed on V1 every frame, not on the puppet body:
        // the body follows at ULTRAKILL's own server tick, and a view tied
        // to it would show that round trip as lag. The pitch and yaw above
        // already carry the same pose.
        let far = (pose.pos[0] - event.position[0]).abs() > 256.0
            || (pose.pos[1] - event.position[1]).abs() > 256.0
            || (pose.pos[2] - event.position[2]).abs() > 256.0;
        if !far {
            event.position[0] = pose.pos[0];
            event.position[1] = pose.pos[1];
            event.position[2] = pose.pos[2];
        }
    }

    /// Draw with V1's field of view while V1 drives. Runs in `compute_fov`.
    pub fn compute_fov(&self, event: &mut ComputeFovEvent, link: &Link, settings: &Settings) {
        if settings.camera_from_minecraft() {
            return;
        }
        let Some(pose) = Self::pose(link, settings) else {
            return;
        };
        if pose.fov.is_finite() && (1.0..=179.0).contains(&pose.fov) {
            event.degrees = pose.fov;
        }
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

        // V1 is the same character as the player: the plugin already maps
        // its pose into Minecraft coordinates through the pairing, so the
        // body goes exactly there, as upstream's PlayerFollow does. A local
        // origin once drifted thousands of blocks after out-of-world
        // teleports, and the streamed world missed V1.
        let here = backend_of(host).and_then(|backend| backend.entity_position(player.entity()));
        let target = pose.feet;
        if let Some(here) = here {
            let far = (here[0] - target[0]).abs() > 256.0
                || (here[1] - target[1]).abs() > 256.0
                || (here[2] - target[2]).abs() > 256.0;
            if far {
                // A pose in the fallback convention (no pairing yet) must
                // not throw the body across the world.
                return;
            }
        }

        let Some(backend) = backend_mut_of(host) else {
            return;
        };
        if !self.active.swap(true, Ordering::AcqRel) {
            backend.entity_set_no_physics(player.entity(), true);
        }
        // Mirror V1's view: in first person the Minecraft camera is the
        // player's rotation, so copying yaw and pitch makes the camera V1's.
        // The wire's yaw and pitch are already in Minecraft's convention.
        // In the Minecraft-camera test mode the player's rotation is the
        // master, so the body keeps it.
        let rotation = if settings.camera_from_minecraft() {
            None
        } else {
            Some([pose.rot[0], pose.rot[1]])
        };
        // The exact teleport is the mirror: it is uncapped, so V1's extreme
        // movement tech is never limited by what Minecraft can follow.
        let moved = backend.entity_teleport_to(player.entity(), target, rotation);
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
