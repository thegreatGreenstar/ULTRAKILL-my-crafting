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
use std::time::{Duration, Instant};

use mod_api::*;

use crate::link::Link;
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
    perf: Mutex<PerfWindow>,
}

struct PerfWindow {
    start: Instant,
    last_state: Option<Instant>,
    max_gap_ms: u32,
    cam_frames: u32,
    state_updates: u32,
    last_seq: u64,
    far_skips: u32,
}

impl Default for PerfWindow {
    fn default() -> Self {
        Self {
            start: Instant::now(),
            last_state: None,
            max_gap_ms: 0,
            cam_frames: 0,
            state_updates: 0,
            last_seq: 0,
            far_skips: 0,
        }
    }
}

impl Puppet {
    /// Whether V1 currently drives the player: V1 mode, a live link and a
    /// fresh pose. The view is only mirrored while this holds.
    pub fn driving(link: &Link, settings: &Settings) -> bool {
        Self::pose(link, settings).is_some()
    }

    /// The newest V1 pose and its arrival instant while the puppet should drive, or None.
    fn pose_with_time(
        link: &Link,
        settings: &Settings,
    ) -> Option<(ukmc_protocol::message::State, Instant)> {
        if !settings.v1() || settings.camera_from_minecraft() {
            return None;
        }
        // The plugin stops sending a pose in menus or on pause, so an old
        // pose must not keep driving the player.
        link.shared()
            .state_if_fresh(std::time::Duration::from_millis(500))
    }

    /// The newest V1 pose while the puppet should drive, or None.
    fn pose(link: &Link, settings: &Settings) -> Option<ukmc_protocol::message::State> {
        Self::pose_with_time(link, settings).map(|(state, _)| state)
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
        let Some((pose, arrived_at)) = Self::pose_with_time(link, settings) else {
            return;
        };
        // The wire already speaks Minecraft's convention (yaw and pitch in
        // degrees, x mirrored), so the pose copies straight in. Pitch stops
        // just shy of vertical, where Minecraft's camera flips.
        event.yaw = pose.rot[0];
        event.pitch = pose.rot[1].clamp(-89.9, 89.9);
        // Keep extrapolation to at most one render frame (8 ms) so jumps,
        // landings and dashes never overshoot and snap backward when a new
        // pose arrives.
        let dt = arrived_at.elapsed().as_secs_f64().min(0.008);
        let vx = if pose.velocity[0].is_finite() {
            pose.velocity[0]
        } else {
            0.0
        };
        let vy = if pose.velocity[1].is_finite() {
            pose.velocity[1]
        } else {
            0.0
        };
        let vz = if pose.velocity[2].is_finite() {
            pose.velocity[2]
        } else {
            0.0
        };
        let px = pose.pos[0] + vx * dt;
        let py = pose.pos[1] + vy * dt;
        let pz = pose.pos[2] + vz * dt;
        let far = (px - event.position[0]).abs() > 256.0
            || (py - event.position[1]).abs() > 256.0
            || (pz - event.position[2]).abs() > 256.0;
        if !far {
            event.position[0] = px;
            event.position[1] = py;
            event.position[2] = pz;
        }
        if let Ok(mut perf) = self.perf.try_lock() {
            perf.cam_frames += 1;
            if pose.seq != perf.last_seq {
                let now = Instant::now();
                if let Some(prev) = perf.last_state {
                    let gap = prev.elapsed().as_millis().min(u128::from(u32::MAX)) as u32;
                    perf.max_gap_ms = perf.max_gap_ms.max(gap);
                }
                perf.last_state = Some(now);
                perf.last_seq = pose.seq;
                perf.state_updates += 1;
            }
            if far {
                perf.far_skips += 1;
            }
            let elapsed = perf.start.elapsed();
            if elapsed >= Duration::from_secs(2) {
                let secs = elapsed.as_secs_f64();
                log::debug!(
                    target: crate::MOD_ID,
                    "v1 camera perf: render {:.1} fps, state {:.1} Hz, max_gap {} ms, far_skips {}, pos [{:.2},{:.2},{:.2}]",
                    f64::from(perf.cam_frames) / secs,
                    f64::from(perf.state_updates) / secs,
                    perf.max_gap_ms,
                    perf.far_skips,
                    pose.pos[0],
                    pose.pos[1],
                    pose.pos[2],
                );
                perf.start = Instant::now();
                perf.max_gap_ms = 0;
                perf.cam_frames = 0;
                perf.state_updates = 0;
                perf.far_skips = 0;
            }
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
