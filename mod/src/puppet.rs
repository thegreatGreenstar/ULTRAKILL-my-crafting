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

use crate::link::{Link, TARGET};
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
    clip: Mutex<ClipState>,
}

/// How many server ticks (20 per second) must pass between two visible clip
/// lines. Within the window a new clip is counted as suppressed instead.
const CLIP_INFO_INTERVAL: u32 = 20;

/// Consecutive ticks of the puppet body overlapping blocks. One state machine
/// both grants the first tick of grace and decides what gets logged, so the
/// two can never disagree about which tick was the first.
struct ClipState {
    /// Consecutive overlapping ticks; 0 while the body is free.
    streak: u32,
    /// Collision boxes seen on the last overlapping tick.
    boxes: usize,
    /// Ticks since the last visible (info) line.
    since_line: u32,
    /// New clips hidden by the interval since that line.
    suppressed: u32,
}

impl Default for ClipState {
    fn default() -> Self {
        // No line has been written yet, so the first clip is always visible.
        Self {
            streak: 0,
            boxes: 0,
            since_line: CLIP_INFO_INTERVAL + 1,
            suppressed: 0,
        }
    }
}

/// What one tick of [`ClipState::note`] is worth logging.
#[derive(Debug, PartialEq)]
enum ClipEvent {
    Nothing,
    First {
        boxes: usize,
        depth: f64,
        suppressed: u32,
    },
    Again {
        boxes: usize,
        depth: f64,
        streak: u32,
    },
    Cleared {
        streak: u32,
    },
}

impl ClipState {
    /// Record one server tick, `boxes` being 0 when the body overlaps nothing
    /// and `depth` the deepest overlap in blocks. Returns whether this tick
    /// keeps the body's last position (the grace) and the line to log, if any.
    fn note(&mut self, boxes: usize, depth: f64) -> (bool, ClipEvent) {
        self.since_line = self.since_line.saturating_add(1);
        if boxes == 0 {
            let streak = std::mem::take(&mut self.streak);
            self.boxes = 0;
            let event = if streak > 0 {
                ClipEvent::Cleared { streak }
            } else {
                ClipEvent::Nothing
            };
            return (false, event);
        }
        self.streak = self.streak.saturating_add(1);
        self.boxes = boxes;
        if self.streak == 1 {
            // One visible line per clip, at most one per interval: a wall
            // brush is a state change, not a per-tick event.
            if self.since_line > CLIP_INFO_INTERVAL {
                self.since_line = 0;
                let suppressed = std::mem::take(&mut self.suppressed);
                return (
                    true,
                    ClipEvent::First {
                        boxes,
                        depth,
                        suppressed,
                    },
                );
            }
            self.suppressed = self.suppressed.saturating_add(1);
            return (true, ClipEvent::Nothing);
        }
        // A sustained clip logs at each power of two, so a long one is one
        // line per doubling instead of a line per tick.
        if self.streak.is_power_of_two() {
            return (
                false,
                ClipEvent::Again {
                    boxes,
                    depth,
                    streak: self.streak,
                },
            );
        }
        (false, ClipEvent::Nothing)
    }

    fn reset(&mut self) {
        *self = Self::default();
    }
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
        if !settings.v1() {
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
        let Some(pose) = Self::pose(link, settings) else {
            return;
        };
        if pose.fov.is_finite() && (1.0..=179.0).contains(&pose.fov) {
            event.degrees = pose.fov;
        }
    }

    /// Record one server tick of body overlap: log the clip and say whether
    /// the body keeps its last position. The single place where the grace
    /// tick and its log line are decided.
    fn clip_grace(&self, target: [f64; 3], overlap: Option<(usize, f64)>) -> bool {
        let Ok(mut clip) = self.clip.lock() else {
            return false;
        };
        let (boxes, depth) = overlap.unwrap_or((0, 0.0));
        let (grace, event) = clip.note(boxes, depth);
        let line = match &event {
            ClipEvent::Nothing => return grace,
            ClipEvent::First {
                boxes,
                depth,
                suppressed,
            } => format!(
                "first: {boxes} box(es), depth {depth:.2} at [{:.2},{:.2},{:.2}], grace tick, {suppressed} recent clip(s) not shown",
                target[0], target[1], target[2]
            ),
            ClipEvent::Again {
                boxes,
                depth,
                streak,
            } => format!("still: {boxes} box(es), depth {depth:.2}, {streak} ticks"),
            ClipEvent::Cleared { streak } => format!("cleared after {streak} ticks"),
        };
        // The file log is the only channel Horizon 7ec3f5b shows; the facade
        // line follows the level rules for when it is surfaced.
        crate::link::note_clip(&line);
        match event {
            ClipEvent::First { .. } => log::info!(target: TARGET, "{line}"),
            _ => log::debug!(target: TARGET, "{line}"),
        }
        grace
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
            if let Ok(mut clip) = self.clip.lock() {
                clip.reset();
            }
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

        // Read the body's block overlaps before borrowing the host mutably.
        let grace = self.clip_grace(target, body_overlap(host, target));

        let Some(backend) = backend_mut_of(host) else {
            return;
        };
        if !self.active.swap(true, Ordering::AcqRel) {
            backend.entity_set_no_physics(player.entity(), true);
        }
        // One tick of grace before the body follows V1 into a wall. The
        // overlap is recorded and logged by the same state machine that
        // decides the grace, so the line always describes the deciding tick.
        if grace {
            return;
        }
        // Mirror V1's view: in first person the Minecraft camera is the
        // player's rotation, so copying yaw and pitch makes the camera V1's.
        // The wire's yaw and pitch are already in Minecraft's convention.
        let rotation = Some([pose.rot[0], pose.rot[1]]);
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

/// The puppet body's block overlaps at V1's feet: the collision box count and
/// the deepest overlap in blocks, or None when the level or the read is
/// unavailable. The Minecraft player is 0.6 by 1.8 blocks; the box is shrunk a
/// hair so resting on the floor does not count as a clip.
fn body_overlap(host: &dyn ServerHost, feet: [f64; 3]) -> Option<(usize, f64)> {
    let level = host.level(host.dimension())?;
    let body = [
        feet[0] - 0.29,
        feet[1] + 0.01,
        feet[2] - 0.29,
        feet[0] + 0.29,
        feet[1] + 1.79,
        feet[2] + 0.29,
    ];
    let boxes = level.collision_boxes(host, body)?;
    let depth = boxes
        .iter()
        .map(|b| {
            (body[3] - b[0])
                .min(b[3] - body[0])
                .min(body[4] - b[1])
                .min(b[4] - body[1])
                .min(body[5] - b[2])
                .min(b[5] - body[2])
                .max(0.0)
        })
        .fold(0.0f64, f64::max);
    Some((boxes.len(), depth))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_the_first_clip_tick_is_graced() {
        let mut clip = ClipState::default();
        assert_eq!(clip.note(0, 0.0), (false, ClipEvent::Nothing));
        assert_eq!(
            clip.note(2, 0.25),
            (
                true,
                ClipEvent::First {
                    boxes: 2,
                    depth: 0.25,
                    suppressed: 0
                }
            )
        );
        // The second tick is already a doubling, and never a second grace.
        assert_eq!(
            clip.note(2, 0.25),
            (
                false,
                ClipEvent::Again {
                    boxes: 2,
                    depth: 0.25,
                    streak: 2
                }
            )
        );
        assert_eq!(clip.note(2, 0.25), (false, ClipEvent::Nothing));
        assert_eq!(
            clip.note(2, 0.25),
            (
                false,
                ClipEvent::Again {
                    boxes: 2,
                    depth: 0.25,
                    streak: 4
                }
            )
        );
        assert_eq!(clip.note(0, 0.0), (false, ClipEvent::Cleared { streak: 4 }));
        assert_eq!(clip.note(0, 0.0), (false, ClipEvent::Nothing));
    }

    #[test]
    fn a_quick_second_clip_is_suppressed_but_still_graced() {
        let mut clip = ClipState::default();
        let _ = clip.note(1, 0.1);
        let _ = clip.note(0, 0.0);
        // Inside the interval: the grace still applies, the line is counted.
        assert_eq!(clip.note(1, 0.1), (true, ClipEvent::Nothing));
        let _ = clip.note(0, 0.0);
        for _ in 0..CLIP_INFO_INTERVAL {
            let _ = clip.note(0, 0.0);
        }
        assert_eq!(
            clip.note(1, 0.1),
            (
                true,
                ClipEvent::First {
                    boxes: 1,
                    depth: 0.1,
                    suppressed: 1
                }
            )
        );
    }

    #[test]
    fn reset_starts_a_fresh_window() {
        let mut clip = ClipState::default();
        let _ = clip.note(1, 0.1);
        let _ = clip.note(0, 0.0);
        clip.reset();
        assert_eq!(
            clip.note(1, 0.1),
            (
                true,
                ClipEvent::First {
                    boxes: 1,
                    depth: 0.1,
                    suppressed: 0
                }
            )
        );
    }
}
