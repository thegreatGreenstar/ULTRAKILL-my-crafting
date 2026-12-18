// SPDX-License-Identifier: MIT
//! Streams Minecraft block sections around V1 to the plugin.
//!
//! The shape follows upstream's `BlockStream`: a 4 section horizontal
//! radius, 2 vertical, 32 sections a tick, changed sections marked dirty
//! and resent only when their payload changes, and sections beyond
//! radius + 1 unloaded. Our payload is the version 1 palette section from
//! `docs/protocol.md`, with one `block_def` per distinct block state whose
//! collision boxes the game answers.

use std::collections::{HashMap, HashSet};
use std::sync::Mutex;

use mod_api::*;
use ukmc_protocol::message::{BlockDef, BlockShape, Message, Player, SectionUnload};
use ukmc_protocol::section::{Section, SectionData as WireSectionData};

use crate::link::{Link, LinkStatus, TARGET};

/// Horizontal streaming radius in sections.
const RADIUS: i32 = 4;
/// Vertical streaming radius in sections.
const VRADIUS: i32 = 2;
/// Sections sent per tick.
const BUDGET: usize = 32;
/// Resend an unchanged player snapshot at most this often.
const PLAYER_INTERVAL: std::time::Duration = std::time::Duration::from_millis(250);
/// The world Y range the `world` message declares today (see lib.rs).
const DECLARED_MIN_SECTION: i32 = -64 / 16;
const DECLARED_MAX_SECTION: i32 = 320 / 16;

/// Cached player snapshot: position, rotation, block light and send instant.
type LastPlayer = ([f64; 3], [f32; 2], Option<f32>, std::time::Instant);

#[derive(Default)]
pub struct Streamer {
    inner: Mutex<Inner>,
}

#[derive(Default)]
struct Inner {
    world: u32,
    dimension: String,
    session: u64,
    player: Option<([f64; 3], [f32; 2])>,
    last_player: Option<LastPlayer>,
    /// Normalized block light at the player, sampled in the server tick.
    block_light: Option<f32>,
    /// Payload length and hash per sent section, to skip identical resends.
    sent: HashMap<[i32; 3], (usize, u64)>,
    dirty: HashSet<[i32; 3]>,
    /// Block state text to protocol block id.
    block_ids: HashMap<String, u32>,
    next_block: u32,
    overflow_warned: bool,
}

impl Streamer {
    /// A world opened or was replaced: drop every per-world cache.
    pub fn open_world(&self, id: u32, dimension: &str) {
        let mut inner = self.inner.lock().unwrap();
        inner.world = id;
        inner.dimension = dimension.to_owned();
        inner.player = None;
        inner.last_player = None;
        inner.block_light = None;
        inner.sent.clear();
        inner.dirty.clear();
        inner.block_ids.clear();
        inner.next_block = 1;
        inner.overflow_warned = false;
    }

    pub fn close_world(&self) {
        let mut inner = self.inner.lock().unwrap();
        inner.world = 0;
        inner.dimension.clear();
        inner.player = None;
        inner.last_player = None;
        inner.block_light = None;
        inner.sent.clear();
        inner.dirty.clear();
        inner.block_ids.clear();
        inner.next_block = 0;
    }

    // TODO(#65, protocol v2): When fluid streaming lands as a per-cell section
    // plane, send fluid level/slope data atomically with each section so the
    // plugin can generate sloped slide surfaces for flowing water (e.g. staircase
    // waterfalls) while keeping full-depth and straight-down water non-solid so
    // V1 submerges into it. Never add a separate out-of-band fluid message.
    // Invariant (#63): Always chunk SectionUnload into <= 256 entries per message,
    // omit boxes for Cube/Empty, and clamp custom boxes to 0..=1 (max 16).

    /// Mark a section dirty after an authoritative block change.
    pub fn block_changed(&self, pos: BlockPos) {
        self.inner
            .lock()
            .unwrap()
            .dirty
            .insert([pos.x >> 4, pos.y >> 4, pos.z >> 4]);
    }

    /// Send the player snapshot. Runs in `client_tick_post`.
    pub fn client_tick(&self, host: &mut dyn ClientHost, link: &Link) {
        if !matches!(link.shared().status(), LinkStatus::Connected { .. }) {
            // Nothing is queued while the link is down, and the first
            // snapshot after a reconnect is sent fresh rather than cached.
            self.inner.lock().unwrap().last_player = None;
            return;
        }
        let Some(player) = host.local_player() else {
            return;
        };
        let entity = player.entity();
        let (Some(pos), Some(rot)) = (entity.position(host), entity.rotation(host)) else {
            return;
        };
        // Minecraft's yaw is unbounded and the wire wants -180..=180.
        let rot = [wrap_degrees(rot[0]), rot[1].clamp(-90.0, 90.0)];
        // Vanilla's 0..11 sky darken, normalized to the wire's 0..1.
        let sky_light = host
            .level(host.dimension())
            .and_then(|level| level.get_sky_darken(host))
            .map_or(1.0, |darken| (11 - darken.clamp(0, 11)) as f32 / 11.0);

        let mut inner = self.inner.lock().unwrap();
        if inner.world == 0 {
            return;
        }
        let now = std::time::Instant::now();
        let block_light = inner.block_light;
        if inner.last_player.as_ref().is_some_and(|(p, r, light, at)| {
            *p == pos && *r == rot && *light == block_light && at.elapsed() < PLAYER_INTERVAL
        }) {
            return;
        }
        link.outbox().send(Message::Player(Player {
            world_id: inner.world,
            pos,
            rot,
            sky_light,
            block_light,
            render_fps: crate::measured_render_fps(),
        }));
        inner.player = Some((pos, rot));
        inner.last_player = Some((pos, rot, block_light, now));
    }

    /// Stream sections around the player. Runs in `server_tick`, where the
    /// world-reading host calls live.
    pub fn server_tick(&self, host: &mut dyn ServerHost, link: &Link) {
        let connected = matches!(link.shared().status(), LinkStatus::Connected { .. });
        let session = link.shared().session();
        let (world, dimension, player) = {
            let mut inner = self.inner.lock().unwrap();
            if inner.session != session {
                inner.session = session;
                // A new plugin session may have no block palette, so the
                // sent sections and the block ids they refer to are both
                // forgotten and sent again.
                reset_session(&mut inner);
            }
            (inner.world, inner.dimension.clone(), inner.player)
        };
        let Some((pos, _)) = player else {
            return;
        };
        if world == 0 || !connected {
            return;
        }
        let focus = [
            (pos[0].floor() as i32) >> 4,
            (pos[1].floor() as i32) >> 4,
            (pos[2].floor() as i32) >> 4,
        ];
        let Some(level) = host.level(&dimension) else {
            return;
        };

        // Minecraft's stored block light at V1's eye, 0..15 normalized. Sky
        // light comes from the client tick's daylight value; together they
        // are the light levels the plugin's viewmodel light follows.
        let light_pos = [
            pos[0].floor() as i32,
            pos[1].floor() as i32 + 1,
            pos[2].floor() as i32,
        ];
        let block_light = level
            .brightness(&*host, LightLayer::Block, light_pos)
            .map(|value| value.clamp(0, 15) as f32 / 15.0);
        self.inner.lock().unwrap().block_light = block_light;

        // Unload what left the view, one section past the radius.
        let mut unloaded = Vec::new();
        {
            let mut inner = self.inner.lock().unwrap();
            inner.sent.retain(|key, _| {
                let keep = in_radius(*key, focus, 1);
                if !keep {
                    unloaded.push(*key);
                }
                keep
            });
        }
        if !unloaded.is_empty() {
            // Protocol v1 caps section_unload.sections at 256 entries per
            // message, while a full 9x9x5 streaming box holds 405 sections.
            for chunk in unloaded.chunks(256) {
                link.outbox().send(Message::SectionUnload(SectionUnload {
                    world_id: world,
                    sections: chunk.to_vec(),
                }));
            }
        }

        // This tick's work: dirty sections first, then new ones, nearest first.
        let wanted = {
            let mut inner = self.inner.lock().unwrap();
            let mut dirty: Vec<[i32; 3]> = inner
                .dirty
                .drain()
                .filter(|key| in_radius(*key, focus, 0))
                .collect();
            let mut fresh = Vec::new();
            for sy in (focus[1] - VRADIUS).max(DECLARED_MIN_SECTION)
                ..=(focus[1] + VRADIUS).min(DECLARED_MAX_SECTION)
            {
                for sz in focus[2] - RADIUS..=focus[2] + RADIUS {
                    for sx in focus[0] - RADIUS..=focus[0] + RADIUS {
                        let key = [sx, sy, sz];
                        if !inner.sent.contains_key(&key) {
                            fresh.push(key);
                        }
                    }
                }
            }
            nearest_first(&mut dirty, focus);
            nearest_first(&mut fresh, focus);
            let mut wanted: Vec<[i32; 3]> = dirty;
            for key in fresh {
                if wanted.len() >= BUDGET {
                    break;
                }
                if !wanted.contains(&key) {
                    wanted.push(key);
                }
            }
            wanted.truncate(BUDGET);
            wanted
        };

        // One read per chunk per tick, then each wanted section in order.
        let mut chunks: HashMap<[i32; 2], Option<Vec<SectionData>>> = HashMap::new();
        for key in wanted {
            let chunk_pos = [key[0], key[2]];
            if let std::collections::hash_map::Entry::Vacant(entry) = chunks.entry(chunk_pos) {
                let read = match host.chunk(level, chunk_pos) {
                    Some(chunk) => chunk.sections(host),
                    None => None,
                };
                entry.insert(read);
            }
            let Some(Some(sections)) = chunks.get(&chunk_pos) else {
                continue;
            };
            let Some(data) = sections.iter().find(|section| section.y == key[1]) else {
                continue;
            };
            if let Some(payload) = self.encode(host, level, world, key, data, link) {
                link.outbox().send_section(payload);
            }
        }
    }

    /// Map one SDK section to the wire payload, defining unknown blocks and
    /// sending the definitions first. Returns None when the payload is
    /// unchanged since the last send.
    fn encode(
        &self,
        host: &dyn Host,
        level: LevelRef,
        world: u32,
        key: [i32; 3],
        data: &SectionData,
        link: &Link,
    ) -> Option<Vec<u8>> {
        // New palette entries become block ids, and their definitions are
        // queued before the section that uses them.
        let mut defined = Vec::new();
        let ids = {
            let mut inner = self.inner.lock().unwrap();
            let mut ids = Vec::with_capacity(data.block_palette.len());
            for (index, text) in data.block_palette.iter().enumerate() {
                match inner.block_ids.get(text) {
                    Some(id) => ids.push(*id),
                    None => {
                        let id = inner.next_block.max(1);
                        inner.next_block = id + 1;
                        inner.block_ids.insert(text.clone(), id);
                        defined.push((id, text.clone(), index));
                        ids.push(id);
                    }
                }
            }
            ids
        };
        for (id, text, index) in defined {
            let def = define_block(host, level, key, data, index, &text, id);
            link.outbox().send(Message::BlockDef(def));
        }

        let (wire, overflow) = section_payload(&ids, &data.blocks);
        if overflow {
            let mut inner = self.inner.lock().unwrap();
            if !inner.overflow_warned {
                inner.overflow_warned = true;
                log::warn!(
                    target: TARGET,
                    "section palette over 256 ids, extra blocks sent as air"
                );
            }
        }
        let payload = Section {
            world_id: world,
            sx: key[0],
            sy: key[1],
            sz: key[2],
            data: wire,
        }
        .encode()
        .ok()?;
        let hash = payload_hash(&payload);
        let mut inner = self.inner.lock().unwrap();
        if let Some((len, old)) = inner.sent.get(&key)
            && *len == payload.len()
            && *old == hash
        {
            return None;
        }
        inner.sent.insert(key, (payload.len(), hash));
        Some(payload)
    }
}

/// Wrap degrees into -180..=180.
fn wrap_degrees(degrees: f32) -> f32 {
    (degrees + 180.0).rem_euclid(360.0) - 180.0
}

/// Whether a section is inside the streaming radius, plus `slack`.
fn in_radius(key: [i32; 3], focus: [i32; 3], slack: i32) -> bool {
    (key[0] - focus[0]).abs() <= RADIUS + slack
        && (key[1] - focus[1]).abs() <= VRADIUS + slack
        && (key[2] - focus[2]).abs() <= RADIUS + slack
}

/// Sort section keys by distance from the focus section, nearest first.
fn nearest_first(keys: &mut [[i32; 3]], focus: [i32; 3]) {
    keys.sort_by_key(|key| {
        let dx = key[0] - focus[0];
        let dy = key[1] - focus[1];
        let dz = key[2] - focus[2];
        dx * dx + dy * dy + dz * dz
    });
}

/// A new link session may reach a plugin that restarted and lost its block
/// palette, so the sent sections and the id table they refer to are both
/// forgotten and sent again.
fn reset_session(inner: &mut Inner) {
    inner.sent.clear();
    inner.block_ids.clear();
    inner.next_block = 1;
    inner.overflow_warned = false;
}

/// One section's cells as the wire palette, from per-cell protocol ids.
///
/// The palette is in first-use order and unique, so air (id 0) appears at
/// most once. Past 256 distinct ids the extra ones become air, because the
/// wire palette is capped.
fn section_payload(ids: &[u32], cells: &[u16]) -> (WireSectionData, bool) {
    let mut palette: Vec<u32> = Vec::new();
    let mut indices: Vec<u16> = Vec::with_capacity(cells.len());
    let mut positions: HashMap<u32, u16> = HashMap::new();
    let mut overflow = false;
    for cell in cells {
        let id = ids.get(*cell as usize).copied().unwrap_or(0);
        let index = match positions.get(&id) {
            Some(index) => *index,
            None if palette.len() < 256 => {
                let index = palette.len() as u16;
                palette.push(id);
                positions.insert(id, index);
                index
            }
            None => {
                overflow = true;
                0
            }
        };
        indices.push(index);
    }
    let data = if palette.iter().all(|id| *id == 0) {
        WireSectionData::Empty
    } else if palette.len() == 1 {
        WireSectionData::Uniform {
            block_id: palette[0],
        }
    } else {
        WireSectionData::Palette {
            palette,
            cells: indices,
        }
    };
    (data, overflow)
}

/// Describe one block state for the wire, asking the game for its collision
/// boxes at the first cell that uses it.
fn define_block(
    host: &dyn Host,
    level: LevelRef,
    key: [i32; 3],
    data: &SectionData,
    palette_index: usize,
    text: &str,
    id: u32,
) -> BlockDef {
    let name = text.split('[').next().unwrap_or(text).to_owned();
    let bare = name.strip_prefix("minecraft:").unwrap_or(&name);
    if matches!(bare, "air" | "cave_air" | "void_air") {
        return BlockDef {
            id,
            name,
            solid: false,
            shape: BlockShape::Empty,
            boxes: None,
        };
    }

    let mut boxes = None;
    if let Some(cell) = data
        .blocks
        .iter()
        .position(|cell| *cell as usize == palette_index)
    {
        let origin = [
            key[0] * 16 + (cell & 15) as i32,
            key[1] * 16 + ((cell >> 8) & 15) as i32,
            key[2] * 16 + ((cell >> 4) & 15) as i32,
        ];
        boxes = level
            .collision_boxes(
                host,
                [
                    origin[0] as f64,
                    origin[1] as f64,
                    origin[2] as f64,
                    origin[0] as f64 + 1.0,
                    origin[1] as f64 + 1.0,
                    origin[2] as f64 + 1.0,
                ],
            )
            .map(|found| clamp_boxes(&found, origin));
    }

    // A failed collision read keeps the block solid: colliding too much beats
    // falling through the world. Full cubes and empty blocks omit `boxes` so
    // the wire stays compact and the mesher treats them as full-cell cubes.
    let (solid, shape, boxes) = match boxes {
        None => (true, BlockShape::Cube, None),
        Some(found) if found.is_empty() => (false, BlockShape::Empty, None),
        Some(found) if found.len() == 1 && is_full(found[0]) => (true, BlockShape::Cube, None),
        Some(found) => (true, BlockShape::Custom, Some(found)),
    };
    BlockDef {
        id,
        name,
        solid,
        shape,
        boxes,
    }
}

fn is_full(b: [f32; 6]) -> bool {
    b[0] <= 0.0 && b[1] <= 0.0 && b[2] <= 0.0 && b[3] >= 1.0 && b[4] >= 1.0 && b[5] >= 1.0
}

/// Convert world-space collision boxes returned for a block cell into valid
/// protocol block-local boxes in `0..=1`, dropping empty neighbor touches and
/// capping at the protocol maximum of 16 boxes.
fn clamp_boxes(found: &[[f64; 6]], origin: [i32; 3]) -> Vec<[f32; 6]> {
    found
        .iter()
        .filter_map(|b| {
            let x0 = ((b[0] - origin[0] as f64) as f32).clamp(0.0, 1.0);
            let y0 = ((b[1] - origin[1] as f64) as f32).clamp(0.0, 1.0);
            let z0 = ((b[2] - origin[2] as f64) as f32).clamp(0.0, 1.0);
            let x1 = ((b[3] - origin[0] as f64) as f32).clamp(0.0, 1.0);
            let y1 = ((b[4] - origin[1] as f64) as f32).clamp(0.0, 1.0);
            let z1 = ((b[5] - origin[2] as f64) as f32).clamp(0.0, 1.0);
            if x1 > x0 && y1 > y0 && z1 > z0 {
                Some([x0, y0, z0, x1, y1, z1])
            } else {
                None
            }
        })
        .take(16)
        .collect()
}

/// FNV-1a over the payload, enough to skip identical section resends.
fn payload_hash(bytes: &[u8]) -> u64 {
    let mut hash: u64 = 0xcbf2_9ce4_8422_2325;
    for byte in bytes {
        hash ^= u64::from(*byte);
        hash = hash.wrapping_mul(0x0000_0100_0000_01b3);
    }
    hash
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn yaw_wraps_into_range() {
        assert!((wrap_degrees(-196.79825) - 163.20175).abs() < 1e-3);
        assert!(wrap_degrees(540.0) <= 180.0 && wrap_degrees(540.0) >= -180.0);
        assert!(wrap_degrees(-540.0) <= 180.0 && wrap_degrees(-540.0) >= -180.0);
        assert_eq!(wrap_degrees(90.0), 90.0);
    }

    #[test]
    fn a_new_session_resends_block_defs() {
        // The plugin can restart while the mod keeps running, losing its
        // palette; a reconnect must forget the id table with the sections.
        let mut inner = Inner::default();
        inner.sent.insert([0, 0, 0], (1, 2));
        inner.block_ids.insert("minecraft:stone".to_owned(), 1);
        inner.next_block = 2;
        inner.overflow_warned = true;

        reset_session(&mut inner);

        assert!(inner.sent.is_empty());
        assert!(inner.block_ids.is_empty());
        assert_eq!(1, inner.next_block);
        assert!(!inner.overflow_warned);
    }

    #[test]
    fn radius_is_a_box_around_the_focus() {
        let focus = [0, 0, 0];
        assert!(in_radius([4, 2, -4], focus, 0));
        assert!(!in_radius([5, 0, 0], focus, 0));
        assert!(!in_radius([0, 3, 0], focus, 0));
        assert!(
            in_radius([5, 3, 0], focus, 1),
            "one section of slack for unloads"
        );
    }

    #[test]
    fn nearest_sections_come_first() {
        let mut keys = [[2, 0, 0], [0, 0, 0], [1, 0, 1]];
        nearest_first(&mut keys, [0, 0, 0]);
        assert_eq!(keys, [[0, 0, 0], [1, 0, 1], [2, 0, 0]]);
    }

    #[test]
    fn payload_skips_empty_and_uniform() {
        assert_eq!(section_payload(&[0], &[0; 4]).0, WireSectionData::Empty);
        assert_eq!(
            section_payload(&[5], &[0; 4]).0,
            WireSectionData::Uniform { block_id: 5 }
        );
        let cells = [0u16, 1, 1, 1];
        match section_payload(&[7, 9], &cells).0 {
            WireSectionData::Palette { palette, cells } => {
                assert_eq!(palette, [7, 9], "first-use order");
                assert_eq!(cells, [0, 1, 1, 1]);
            }
            other => panic!("expected palette, got {other:?}"),
        }
    }

    #[test]
    fn payload_palette_is_unique() {
        let ids = [3u32, 1, 3, 1, 0];
        let cells = [0u16, 1, 2, 3, 4];
        match section_payload(&ids, &cells).0 {
            WireSectionData::Palette { palette, cells } => {
                assert_eq!(palette.len(), 3);
                assert_eq!(palette.iter().filter(|id| **id == 3).count(), 1);
                assert_eq!(cells, [0, 1, 0, 1, 2]);
            }
            other => panic!("expected palette, got {other:?}"),
        }
    }

    #[test]
    fn payload_caps_the_palette_at_256() {
        let mut ids = Vec::new();
        let mut cells = Vec::new();
        for id in 0..300u32 {
            ids.push(id);
            cells.push(id as u16);
        }
        match section_payload(&ids, &cells).0 {
            WireSectionData::Palette { palette, cells } => {
                assert_eq!(palette.len(), 256);
                assert_eq!(cells[256], 0, "overflow becomes air");
            }
            other => panic!("expected palette, got {other:?}"),
        }
    }

    #[test]
    fn hash_is_stable_and_distinct() {
        assert_eq!(payload_hash(b"abc"), payload_hash(b"abc"));
        assert_ne!(payload_hash(b"abc"), payload_hash(b"abd"));
    }

    #[test]
    fn clamp_boxes_keeps_valid_unit_ranges_and_drops_neighbour_touches() {
        let origin = [10, 64, -5];
        let boxes = clamp_boxes(
            &[
                // Fence taller than 1 block (y1 = 1.5 -> clamped to 1.0).
                [10.375, 64.0, -4.625, 10.625, 65.5, -4.375],
                // Neighbouring block below touching the bottom face (y in -1..0 -> dropped).
                [10.0, 63.0, -5.0, 11.0, 64.0, -4.0],
            ],
            origin,
        );
        assert_eq!(boxes.len(), 1);
        assert_eq!(boxes[0], [0.375, 0.0, 0.375, 0.625, 1.0, 0.625]);
    }
}
