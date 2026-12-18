// SPDX-License-Identifier: MIT
//! The binary `effects` record: a fixed 64-byte entry per mirrored object.
//!
//! JSON repeats a field name for every object and is capped at 16 KiB, so a
//! few hundred effects already do not fit. This record carries the same data
//! as a header plus fixed entries:
//!
//! ```text
//! offset  size  field
//! 0       8     seq, u64
//! 8       4     world_id, u32
//! 12      4     count, u32, 1..=4096
//! 16      64*n  entries
//! ```
//!
//! Each entry is little-endian:
//!
//! ```text
//! 0   4  id u32          16  f64 y       48  f32 vx
//! 4   1  kind u8         24  f64 z       52  f32 vy
//! 5   1  flags u8       32  f32 rx      56  f32 vz
//! 6   2  ttl_10ms u16   36  f32 ry      60  f32 scale
//! 8   8  x f64          40  f32 rz
//!                       44  f32 rw
//! ```
//!
//! `ttl_10ms` is the remaining lifetime in tens of milliseconds, so the
//! 300000 ms wire maximum fits a u16 and loses at most 9 ms. Flags bit 0 is
//! `stuck`.

use crate::error::{ProtocolError, Result};
use crate::message::{Effect, EffectKind, Effects, MAX_EFFECTS};

/// Bytes before the first entry: seq, world id and count.
pub const EFFECTS_HEADER_SIZE: usize = 16;
/// Bytes per entry.
pub const EFFECT_ENTRY_SIZE: usize = 64;
/// Largest legal binary effects payload.
pub const MAX_EFFECTS_PAYLOAD: usize = EFFECTS_HEADER_SIZE + MAX_EFFECTS * EFFECT_ENTRY_SIZE;

const STUCK: u8 = 1;

impl EffectKind {
    /// The stable binary code of this kind. JSON keeps using its name.
    pub const fn code(self) -> u8 {
        match self {
            Self::Nail => 1,
            Self::Rocket => 2,
            Self::Grenade => 3,
            Self::Coin => 4,
            Self::Harpoon => 5,
            Self::BlackHole => 6,
            Self::Gasoline => 7,
            Self::Blood => 8,
            Self::Explosion => 9,
            Self::MuzzleFlash => 10,
            Self::Beam => 11,
            Self::PoisonCloud => 12,
        }
    }

    /// The kind for a binary code, or `None` for an unknown one.
    pub const fn from_code(code: u8) -> Option<Self> {
        match code {
            1 => Some(Self::Nail),
            2 => Some(Self::Rocket),
            3 => Some(Self::Grenade),
            4 => Some(Self::Coin),
            5 => Some(Self::Harpoon),
            6 => Some(Self::BlackHole),
            7 => Some(Self::Gasoline),
            8 => Some(Self::Blood),
            9 => Some(Self::Explosion),
            10 => Some(Self::MuzzleFlash),
            11 => Some(Self::Beam),
            12 => Some(Self::PoisonCloud),
            _ => None,
        }
    }
}

/// Encode one effect list into the binary record payload.
pub fn encode_effects(effects: &Effects) -> Result<Vec<u8>> {
    effects.validate()?;
    let mut bytes =
        Vec::with_capacity(EFFECTS_HEADER_SIZE + effects.items.len() * EFFECT_ENTRY_SIZE);
    bytes.extend_from_slice(&effects.seq.to_le_bytes());
    bytes.extend_from_slice(&effects.world_id.to_le_bytes());
    bytes.extend_from_slice(&(effects.items.len() as u32).to_le_bytes());
    for effect in &effects.items {
        bytes.extend_from_slice(&effect.id.to_le_bytes());
        bytes.push(effect.kind.code());
        bytes.push(if effect.stuck { STUCK } else { 0 });
        bytes.extend_from_slice(
            &((effect.ttl_ms / 10).min(u32::from(u16::MAX)) as u16).to_le_bytes(),
        );
        for value in [effect.x, effect.y, effect.z] {
            bytes.extend_from_slice(&value.to_le_bytes());
        }
        for value in [effect.rx, effect.ry, effect.rz, effect.rw] {
            bytes.extend_from_slice(&value.to_le_bytes());
        }
        for value in [effect.vx, effect.vy, effect.vz, effect.scale] {
            bytes.extend_from_slice(&value.to_le_bytes());
        }
    }
    Ok(bytes)
}

/// Decode one binary effects payload and validate every field.
pub fn decode_effects(bytes: &[u8]) -> Result<Effects> {
    if bytes.len() < EFFECTS_HEADER_SIZE {
        return Err(ProtocolError::bad_record(format!(
            "effects payload is {} bytes, minimum {EFFECTS_HEADER_SIZE}",
            bytes.len()
        )));
    }
    let seq = u64::from_le_bytes(bytes[0..8].try_into().expect("8 bytes"));
    let world_id = u32::from_le_bytes(bytes[8..12].try_into().expect("4 bytes"));
    let count = u32::from_le_bytes(bytes[12..16].try_into().expect("4 bytes")) as usize;
    if count > MAX_EFFECTS {
        return Err(ProtocolError::message_too_large(format!(
            "effects count {count}, maximum {MAX_EFFECTS}"
        )));
    }
    let expected = EFFECTS_HEADER_SIZE + count * EFFECT_ENTRY_SIZE;
    if bytes.len() != expected {
        return Err(ProtocolError::bad_record(format!(
            "effects payload is {} bytes, expected {expected} for {count} entries",
            bytes.len()
        )));
    }

    let mut items = Vec::with_capacity(count);
    for index in 0..count {
        let at = EFFECTS_HEADER_SIZE + index * EFFECT_ENTRY_SIZE;
        let entry = &bytes[at..at + EFFECT_ENTRY_SIZE];
        let kind = EffectKind::from_code(entry[4]).ok_or_else(|| {
            ProtocolError::bad_message(format!("effects entry {index}: unknown kind {}", entry[4]))
        })?;
        let read_f32 = |offset: usize| {
            f32::from_le_bytes(entry[offset..offset + 4].try_into().expect("4 bytes"))
        };
        let read_f64 = |offset: usize| {
            f64::from_le_bytes(entry[offset..offset + 8].try_into().expect("8 bytes"))
        };
        items.push(Effect {
            id: u32::from_le_bytes(entry[0..4].try_into().expect("4 bytes")),
            kind,
            x: read_f64(8),
            y: read_f64(16),
            z: read_f64(24),
            rx: read_f32(32),
            ry: read_f32(36),
            rz: read_f32(40),
            rw: read_f32(44),
            vx: read_f32(48),
            vy: read_f32(52),
            vz: read_f32(56),
            scale: read_f32(60),
            ttl_ms: u32::from(u16::from_le_bytes([entry[6], entry[7]])) * 10,
            stuck: entry[5] & STUCK != 0,
        });
    }

    let effects = Effects {
        seq,
        world_id,
        items,
    };
    effects.validate()?;
    Ok(effects)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn effect(id: u32) -> Effect {
        Effect {
            id,
            kind: EffectKind::Nail,
            x: 1.5,
            y: -64.25,
            z: 200.0,
            rx: 0.0,
            ry: 0.0,
            rz: 0.0,
            rw: 1.0,
            vx: 0.0,
            vy: 1.5,
            vz: -2.0,
            scale: 1.0,
            ttl_ms: 8000,
            stuck: true,
        }
    }

    #[test]
    fn round_trips_a_full_list() {
        let effects = Effects {
            seq: 7,
            world_id: 3,
            items: vec![
                effect(1),
                Effect {
                    id: 2,
                    kind: EffectKind::Rocket,
                    stuck: false,
                    ..effect(2)
                },
            ],
        };
        let bytes = encode_effects(&effects).unwrap();
        assert_eq!(bytes.len(), EFFECTS_HEADER_SIZE + 2 * EFFECT_ENTRY_SIZE);
        let back = decode_effects(&bytes).unwrap();
        assert_eq!(back.seq, 7);
        assert_eq!(back.world_id, 3);
        assert_eq!(back.items[0], effects.items[0]);
        assert_eq!(back.items[1].kind, EffectKind::Rocket);
        assert!(!back.items[1].stuck);
    }

    #[test]
    fn every_kind_has_a_stable_code() {
        for kind in [
            EffectKind::Nail,
            EffectKind::Rocket,
            EffectKind::Grenade,
            EffectKind::Coin,
            EffectKind::Harpoon,
            EffectKind::BlackHole,
            EffectKind::Gasoline,
            EffectKind::Blood,
            EffectKind::Explosion,
            EffectKind::MuzzleFlash,
            EffectKind::Beam,
            EffectKind::PoisonCloud,
        ] {
            assert_eq!(EffectKind::from_code(kind.code()), Some(kind));
        }
        assert_eq!(EffectKind::from_code(0), None);
        assert_eq!(EffectKind::from_code(13), None);
    }

    #[test]
    fn rejects_a_bad_length_or_count() {
        let effects = Effects {
            seq: 1,
            world_id: 1,
            items: vec![effect(1)],
        };
        let bytes = encode_effects(&effects).unwrap();
        assert!(decode_effects(&bytes[..bytes.len() - 1]).is_err());
        let mut extra = bytes.clone();
        extra.push(0);
        assert!(decode_effects(&extra).is_err());
        assert!(decode_effects(&[]).is_err());
    }

    #[test]
    fn rejects_an_unknown_kind() {
        let effects = Effects {
            seq: 1,
            world_id: 1,
            items: vec![effect(1)],
        };
        let mut bytes = encode_effects(&effects).unwrap();
        bytes[EFFECTS_HEADER_SIZE + 4] = 99;
        assert!(decode_effects(&bytes).is_err());
    }

    #[test]
    fn the_ttl_is_carried_in_tens_of_milliseconds() {
        let effects = Effects {
            seq: 1,
            world_id: 1,
            items: vec![Effect {
                ttl_ms: 12345,
                ..effect(1)
            }],
        };
        let back = decode_effects(&encode_effects(&effects).unwrap()).unwrap();
        assert_eq!(back.items[0].ttl_ms, 12340);
    }
}
