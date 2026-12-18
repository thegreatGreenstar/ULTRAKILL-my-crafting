// SPDX-License-Identifier: MIT
//! The JSON control messages of protocol version 1.
//!
//! Each struct mirrors one table in `docs/protocol.md`. Decoding runs the
//! strict JSON checks first, then serde for shape and types, then
//! [`Message::validate`] for the ranges, lengths and closed sets that the
//! document states. Encoding validates before it writes, so an invalid value
//! never reaches the wire.

use std::collections::HashSet;

use serde::{Deserialize, Serialize};

use crate::error::{ErrorCode, ProtocolError, Result};
use crate::json;
use crate::version::VersionRange;

/// Largest integer that IEEE 754 doubles represent exactly.
pub const MAX_SAFE_INTEGER: u64 = 9_007_199_254_740_991;
/// Largest number of collision boxes in one block definition.
pub const MAX_COLLISION_BOXES: usize = 16;

/// Every JSON message type name in versions 1 and 2.
pub const MESSAGE_TYPES: [&str; 23] = [
    "hello",
    "welcome",
    "ready",
    "ready_ack",
    "ping",
    "pong",
    "error",
    "bye",
    "input",
    "input_reset",
    "pointer",
    "focus",
    "pause",
    "state",
    "hud",
    "effects",
    "world",
    "world_close",
    "player",
    "section_unload",
    "block_def",
    "switch",
    "switch_ack",
];

/// Which half sent a message. Some records are valid from either side.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Side {
    Mod,
    Plugin,
}

/// Frame transport requested in `hello` and chosen in `welcome`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Transport {
    Shm,
    Tcp,
}

/// Active V1/Steve mode.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum WorldMode {
    V1,
    Steve,
}

/// Collision shape class of a block id.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum BlockShape {
    Empty,
    Cube,
    Slab,
    Stairs,
    Fence,
    Custom,
}

/// Why the mod asked for a mode.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum SwitchReason {
    LinkReady,
    Toggle,
    Fallback,
}

/// Why the mod released all virtual input.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ResetReason {
    FocusLost,
    ScreenOpen,
    SwitchToSteve,
    WorldUnload,
    LinkReady,
    Shutdown,
}

/// Held logical action names. This is the closed version 1 set.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Action {
    // Movement.
    Forward,
    Back,
    Left,
    Right,
    Jump,
    Dash,
    Slide,
    Slam,
    // Weapons.
    Fire,
    AltFire,
    WeaponNext,
    WeaponPrev,
    #[serde(rename = "weapon_1")]
    Weapon1,
    #[serde(rename = "weapon_2")]
    Weapon2,
    #[serde(rename = "weapon_3")]
    Weapon3,
    #[serde(rename = "weapon_4")]
    Weapon4,
    #[serde(rename = "weapon_5")]
    Weapon5,
    #[serde(rename = "weapon_6")]
    Weapon6,
    // Arms and interaction.
    Punch,
    PunchFeedbacker,
    PunchKnuckleblaster,
    ArmNext,
    Hook,
    Parry,
    Interact,
}

/// Plugin to mod, first record.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Hello {
    pub token: String,
    pub side: String,
    pub protocol_min: u16,
    pub protocol_max: u16,
    pub transport: Transport,
    pub plugin: String,
    pub game: String,
    pub pid: u32,
}

/// Frame mapping or TCP frame parameters in `welcome`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct FrameDescriptor {
    pub slot_count: u8,
    pub slot_header_size: u16,
    pub slot_stride: u32,
    pub width_max: u16,
    pub height_max: u16,
    pub max_planes: u8,
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "deserialize_some"
    )]
    pub file: Option<String>,
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "deserialize_some"
    )]
    pub size: Option<u64>,
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "deserialize_some"
    )]
    pub dev: Option<String>,
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "deserialize_some"
    )]
    pub ino: Option<String>,
}

/// Mod to plugin, reply to `hello`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Welcome {
    pub side: String,
    pub protocol: u16,
    pub session: String,
    pub transport: Transport,
    pub frame: FrameDescriptor,
    pub heartbeat_ms: u16,
    pub timeout_ms: u16,
    #[serde(rename = "mod")]
    pub mod_version: String,
}

/// Observed identity of the mapped frame file.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Mapping {
    pub dev: String,
    pub ino: String,
    pub size: u64,
}

/// Plugin to mod, after mapping the frame file.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Ready {
    pub session: String,
    pub transport: Transport,
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "deserialize_some"
    )]
    pub mapping: Option<Mapping>,
}

/// Mod to plugin, last handshake record.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ReadyAck {
    pub session: String,
}

/// Heartbeat request.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Ping {
    pub id: u32,
    pub ts: u64,
}

/// Heartbeat reply, echoing the ping.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Pong {
    pub id: u32,
    pub ts: u64,
}

/// Fatal or handshake-local error.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Error {
    pub code: ErrorCode,
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "deserialize_some"
    )]
    pub min: Option<u16>,
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "deserialize_some"
    )]
    pub max: Option<u16>,
    pub message: String,
}

/// Orderly close.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Bye {
    pub reason: String,
}

/// Mod to plugin input snapshot.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Input {
    pub seq: u64,
    #[serde(rename = "move")]
    pub movement: [f32; 2],
    pub look: [f32; 2],
    pub wheel: i32,
    pub actions: Vec<Action>,
}

/// Mod to plugin, release all virtual input.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct InputReset {
    pub seq: u64,
    pub reason: ResetReason,
}

/// Mod to plugin cursor state.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Pointer {
    pub seq: u64,
    pub x: f32,
    pub y: f32,
    pub visible: bool,
    pub left: bool,
    pub middle: bool,
    pub right: bool,
}

/// Mod to plugin window and play focus.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Focus {
    pub focused: bool,
    pub playing: bool,
}

/// Either side: that side's pause state, so pausing one game pauses the
/// other and unpausing either resumes both.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Pause {
    pub paused: bool,
}

/// Plugin to mod V1 camera and pose.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct State {
    pub seq: u64,
    pub world_id: u32,
    pub mode: WorldMode,
    pub pos: [f64; 3],
    pub rot: [f32; 3],
    pub fov: f32,
    pub feet: [f64; 3],
    pub velocity: [f64; 3],
    pub on_ground: bool,
}

/// Style meter part of a HUD snapshot.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct HudStyle {
    pub rank: String,
    pub meter: f32,
    pub score: u32,
}

/// Active weapon part of a HUD snapshot.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct HudWeapon {
    pub slot: u8,
    pub name: String,
    pub variation: u8,
    pub alt: bool,
    pub ammo: i32,
    pub max_ammo: i32,
}

/// Parry warning part of a HUD snapshot.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct HudParry {
    pub warning: bool,
    pub window_ms: u32,
}

/// Short notice part of a HUD snapshot.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct HudNotice {
    pub text: String,
    pub ttl_ms: u32,
}

/// Plugin to mod V1 HUD snapshot.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Hud {
    pub seq: u64,
    pub visible: bool,
    pub health: f32,
    pub max_health: f32,
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "deserialize_some"
    )]
    pub stamina: Option<f32>,
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "deserialize_some"
    )]
    pub hard_damage: Option<f32>,
    pub style: HudStyle,
    pub weapon: HudWeapon,
    pub arm: String,
    pub parry: HudParry,
    pub notice: HudNotice,
}

/// Kinds of ULTRAKILL world object mirrored into Minecraft.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum EffectKind {
    Nail,
    Rocket,
    Grenade,
    Coin,
    Harpoon,
    BlackHole,
    Gasoline,
    Blood,
    Explosion,
    MuzzleFlash,
    Beam,
    /// Minotaur poison cloud. Prep work, not verified in game.
    ///
    /// A future rule gives V1 no poison status: a poison source (a poison
    /// arrow, a splash potion of poison) spawns a cloud instead. Lingering
    /// poison is the exception and deals its damage outright inside the
    /// radius, the same way lava does.
    PoisonCloud,
}

/// Most effects carried in one binary `effects` record.
pub const MAX_EFFECTS: usize = 4096;

/// Longest remaining lifetime carried for one effect, in milliseconds:
/// Minecraft's default item despawn of 6000 ticks at 20 ticks per second.
/// This bounds the wire value; the sender's real lifetime can be shorter.
pub const MAX_EFFECT_TTL_MS: u32 = 300_000;

/// One mirrored ULTRAKILL object, in Minecraft world blocks.
///
/// The vectors are scalars rather than arrays so an item stays inside the
/// protocol's four-level JSON nesting limit (`items` array, item object,
/// value).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Effect {
    /// Stable for the object's lifetime, so the mod can follow it.
    pub id: u32,
    pub kind: EffectKind,
    pub x: f64,
    pub y: f64,
    pub z: f64,
    /// Rotation quaternion `[x, y, z, w]`.
    pub rx: f32,
    pub ry: f32,
    pub rz: f32,
    pub rw: f32,
    pub vx: f32,
    pub vy: f32,
    pub vz: f32,
    pub scale: f32,
    /// Remaining lifetime in milliseconds, 0 when the object persists until
    /// destroyed (a stuck nail, an oil stain).
    pub ttl_ms: u32,
    /// The object has come to rest in the world, such as a nail in a wall.
    pub stuck: bool,
}

/// Plugin to mod, the ULTRAKILL world objects to mirror this instant.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Effects {
    pub seq: u64,
    pub world_id: u32,
    pub items: Vec<Effect>,
}

/// Mod to plugin, open or replace the world.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct World {
    pub id: u32,
    pub dimension: String,
    pub min_y: i32,
    pub max_y: i32,
    pub at: [f64; 3],
}

/// Mod to plugin, close the world.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct WorldClose {
    pub id: u32,
}

/// Mod to plugin, player position, look and sky exposure.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Player {
    pub world_id: u32,
    pub pos: [f64; 3],
    pub rot: [f32; 2],
    pub sky_light: f32,
    /// Normalized block light at the player, absent when the sender cannot read it.
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "deserialize_some"
    )]
    pub block_light: Option<f32>,
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "deserialize_some"
    )]
    pub render_fps: Option<u16>,
}

/// Mod to plugin, drop cached sections.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SectionUnload {
    pub world_id: u32,
    pub sections: Vec<[i32; 3]>,
}

/// Mod to plugin, describe a block id.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct BlockDef {
    pub id: u32,
    pub name: String,
    pub solid: bool,
    pub shape: BlockShape,
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "deserialize_some"
    )]
    pub boxes: Option<Vec<[f32; 6]>>,
}

/// Mod to plugin, request a V1/Steve mode.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Switch {
    pub seq: u64,
    pub v1: bool,
    pub reason: SwitchReason,
}

/// Plugin to mod, acknowledge a mode request.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SwitchAck {
    pub seq: u64,
    pub v1: bool,
    pub ok: bool,
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "deserialize_some"
    )]
    pub error: Option<String>,
}

/// One JSON control message.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "t")]
pub enum Message {
    #[serde(rename = "hello")]
    Hello(Hello),
    #[serde(rename = "welcome")]
    Welcome(Welcome),
    #[serde(rename = "ready")]
    Ready(Ready),
    #[serde(rename = "ready_ack")]
    ReadyAck(ReadyAck),
    #[serde(rename = "ping")]
    Ping(Ping),
    #[serde(rename = "pong")]
    Pong(Pong),
    #[serde(rename = "error")]
    Error(Error),
    #[serde(rename = "bye")]
    Bye(Bye),
    #[serde(rename = "input")]
    Input(Input),
    #[serde(rename = "input_reset")]
    InputReset(InputReset),
    #[serde(rename = "pointer")]
    Pointer(Pointer),
    #[serde(rename = "focus")]
    Focus(Focus),
    #[serde(rename = "pause")]
    Pause(Pause),
    #[serde(rename = "state")]
    State(State),
    #[serde(rename = "hud")]
    Hud(Hud),
    #[serde(rename = "effects")]
    Effects(Effects),
    #[serde(rename = "world")]
    World(World),
    #[serde(rename = "world_close")]
    WorldClose(WorldClose),
    #[serde(rename = "player")]
    Player(Player),
    #[serde(rename = "section_unload")]
    SectionUnload(SectionUnload),
    #[serde(rename = "block_def")]
    BlockDef(BlockDef),
    #[serde(rename = "switch")]
    Switch(Switch),
    #[serde(rename = "switch_ack")]
    SwitchAck(SwitchAck),
}

impl Message {
    /// The `t` value of this message.
    pub fn type_name(&self) -> &'static str {
        match self {
            Self::Hello(_) => "hello",
            Self::Welcome(_) => "welcome",
            Self::Ready(_) => "ready",
            Self::ReadyAck(_) => "ready_ack",
            Self::Ping(_) => "ping",
            Self::Pong(_) => "pong",
            Self::Error(_) => "error",
            Self::Bye(_) => "bye",
            Self::Input(_) => "input",
            Self::InputReset(_) => "input_reset",
            Self::Pointer(_) => "pointer",
            Self::Focus(_) => "focus",
            Self::Pause(_) => "pause",
            Self::State(_) => "state",
            Self::Hud(_) => "hud",
            Self::Effects(_) => "effects",
            Self::World(_) => "world",
            Self::WorldClose(_) => "world_close",
            Self::Player(_) => "player",
            Self::SectionUnload(_) => "section_unload",
            Self::BlockDef(_) => "block_def",
            Self::Switch(_) => "switch",
            Self::SwitchAck(_) => "switch_ack",
        }
    }

    /// Which handshake phase this message belongs to, if it has a fixed sender.
    pub fn sender(&self) -> Option<Side> {
        match self {
            Self::Hello(_)
            | Self::Ready(_)
            | Self::State(_)
            | Self::Hud(_)
            | Self::Effects(_)
            | Self::SwitchAck(_) => Some(Side::Plugin),
            Self::Welcome(_)
            | Self::ReadyAck(_)
            | Self::Input(_)
            | Self::InputReset(_)
            | Self::Pointer(_)
            | Self::Focus(_)
            | Self::World(_)
            | Self::WorldClose(_)
            | Self::Player(_)
            | Self::SectionUnload(_)
            | Self::BlockDef(_)
            | Self::Switch(_) => Some(Side::Mod),
            Self::Ping(_) | Self::Pong(_) | Self::Pause(_) | Self::Error(_) | Self::Bye(_) => None,
        }
    }

    /// Check that this message is allowed to arrive from `side`.
    pub fn check_from(&self, side: Side) -> Result<()> {
        match self.sender() {
            Some(expected) if expected != side => Err(ProtocolError::new(
                ErrorCode::HandshakeFailed,
                format!("{} is not valid from {:?}", self.type_name(), side),
            )),
            _ => Ok(()),
        }
    }

    /// Check every range, length and closed set in this message.
    pub fn validate(&self) -> Result<()> {
        match self {
            Self::Hello(message) => message.validate(),
            Self::Welcome(message) => message.validate(),
            Self::Ready(message) => message.validate(),
            Self::ReadyAck(message) => message.validate(),
            Self::Ping(message) => message.validate(),
            Self::Pong(message) => message.validate(),
            Self::Error(message) => message.validate(),
            Self::Bye(message) => message.validate(),
            Self::Input(message) => message.validate(),
            Self::InputReset(message) => message.validate(),
            Self::Pointer(message) => message.validate(),
            Self::Focus(message) => message.validate(),
            Self::Pause(message) => message.validate(),
            Self::State(message) => message.validate(),
            Self::Hud(message) => message.validate(),
            Self::Effects(message) => message.validate(),
            Self::World(message) => message.validate(),
            Self::WorldClose(message) => message.validate(),
            Self::Player(message) => message.validate(),
            Self::SectionUnload(message) => message.validate(),
            Self::BlockDef(message) => message.validate(),
            Self::Switch(message) => message.validate(),
            Self::SwitchAck(message) => message.validate(),
        }
    }
}

/// Decode one JSON control payload.
pub fn decode_message(bytes: &[u8]) -> Result<Message> {
    if bytes.len() > crate::record::MAX_JSON_PAYLOAD {
        return Err(ProtocolError::message_too_large(format!(
            "JSON payload is {} bytes, cap is {}",
            bytes.len(),
            crate::record::MAX_JSON_PAYLOAD
        )));
    }
    let value = json::parse_strict(bytes)?;
    let object = value
        .as_object()
        .ok_or_else(|| ProtocolError::bad_message("control message is not a JSON object"))?;
    let tag = object
        .get("t")
        .ok_or_else(|| ProtocolError::bad_message("control message has no t field"))?
        .as_str()
        .ok_or_else(|| ProtocolError::bad_message("control message t field is not a string"))?
        .to_owned();
    if !MESSAGE_TYPES.contains(&tag.as_str()) {
        return Err(ProtocolError::unknown_message(format!(
            "unknown message type {tag:?}"
        )));
    }
    let message: Message = serde_json::from_value(value)
        .map_err(|error| ProtocolError::bad_message(format!("{tag}: {error}")))?;
    message.validate()?;
    Ok(message)
}

/// Encode one JSON control payload after validating it.
pub fn encode_message(message: &Message) -> Result<Vec<u8>> {
    message.validate()?;
    json::to_vec(message)
}

fn check_string(path: &str, value: &str, min: usize, max: usize) -> Result<()> {
    let length = value.len();
    if length > max {
        return Err(ProtocolError::message_too_large(format!(
            "{path}: {length} bytes, maximum {max}"
        )));
    }
    if length < min {
        return Err(ProtocolError::bad_message(format!(
            "{path}: {length} bytes, minimum {min}"
        )));
    }
    Ok(())
}

fn check_hex32(path: &str, value: &str) -> Result<()> {
    if crate::hex::is_hex32(value) {
        Ok(())
    } else {
        Err(ProtocolError::bad_message(format!(
            "{path}: expected 32 lowercase hexadecimal characters"
        )))
    }
}

fn check_decimal_u64(path: &str, value: &str) -> Result<()> {
    let bytes = value.as_bytes();
    if bytes.is_empty() || bytes.len() > 20 {
        return Err(ProtocolError::bad_message(format!(
            "{path}: expected 1 to 20 decimal digits"
        )));
    }
    if !bytes.iter().all(u8::is_ascii_digit) {
        return Err(ProtocolError::bad_message(format!(
            "{path}: expected decimal digits"
        )));
    }
    if bytes.len() > 1 && bytes[0] == b'0' {
        return Err(ProtocolError::bad_message(format!(
            "{path}: leading zero in decimal uint64"
        )));
    }
    value
        .parse::<u64>()
        .map(|_| ())
        .map_err(|_| ProtocolError::bad_message(format!("{path}: does not fit uint64")))
}

fn check_u53(path: &str, value: u64) -> Result<()> {
    if value > MAX_SAFE_INTEGER {
        return Err(ProtocolError::bad_message(format!(
            "{path}: {value} exceeds {MAX_SAFE_INTEGER}"
        )));
    }
    Ok(())
}

fn check_seq(path: &str, value: u64) -> Result<()> {
    if value == 0 {
        return Err(ProtocolError::bad_message(format!(
            "{path}: sequence starts at 1"
        )));
    }
    check_u53(path, value)
}

fn check_nonzero(path: &str, value: u32) -> Result<()> {
    if value == 0 {
        return Err(ProtocolError::bad_message(format!(
            "{path}: must be nonzero"
        )));
    }
    Ok(())
}

fn check_f32(path: &str, value: f32, min: f32, max: f32) -> Result<()> {
    if !value.is_finite() {
        return Err(ProtocolError::bad_message(format!("{path}: not finite")));
    }
    if value < min || value > max {
        return Err(ProtocolError::bad_message(format!(
            "{path}: {value} outside {min}..={max}"
        )));
    }
    Ok(())
}

fn check_f32s(path: &str, values: &[f32], min: f32, max: f32) -> Result<()> {
    for (index, value) in values.iter().enumerate() {
        check_f32(&format!("{path}[{index}]"), *value, min, max)?;
    }
    Ok(())
}

fn check_f64(path: &str, value: f64, min: f64, max: f64) -> Result<()> {
    if !value.is_finite() {
        return Err(ProtocolError::bad_message(format!("{path}: not finite")));
    }
    if value < min || value > max {
        return Err(ProtocolError::bad_message(format!(
            "{path}: {value} outside {min}..={max}"
        )));
    }
    Ok(())
}

fn check_f64s(path: &str, values: &[f64], min: f64, max: f64) -> Result<()> {
    for (index, value) in values.iter().enumerate() {
        check_f64(&format!("{path}[{index}]"), *value, min, max)?;
    }
    Ok(())
}

impl Hello {
    pub fn validate(&self) -> Result<()> {
        check_hex32("hello.token", &self.token)?;
        if self.side != "ultrakill" {
            return Err(ProtocolError::bad_message(format!(
                "hello.side: expected \"ultrakill\", got {:?}",
                self.side
            )));
        }
        VersionRange::new(self.protocol_min, self.protocol_max)
            .map_err(|error| ProtocolError::bad_message(format!("hello: {error}")))?;
        check_string("hello.plugin", &self.plugin, 1, 64)?;
        check_string("hello.game", &self.game, 1, 64)?;
        if self.pid == 0 {
            return Err(ProtocolError::bad_message("hello.pid: must be nonzero"));
        }
        Ok(())
    }
}

impl FrameDescriptor {
    /// Validate the descriptor for the chosen transport and session.
    pub fn validate(&self, transport: Transport, session: &str) -> Result<()> {
        if self.slot_count != 3 {
            return Err(ProtocolError::bad_message(format!(
                "welcome.frame.slot_count: expected 3, got {}",
                self.slot_count
            )));
        }
        if self.slot_header_size != 128 {
            return Err(ProtocolError::bad_message(format!(
                "welcome.frame.slot_header_size: expected 128, got {}",
                self.slot_header_size
            )));
        }
        if self.slot_stride < crate::frame::MIN_SLOT_STRIDE
            || self.slot_stride > crate::frame::MAX_SLOT_STRIDE
        {
            return Err(ProtocolError::bad_message(format!(
                "welcome.frame.slot_stride: {} outside {}..={}",
                self.slot_stride,
                crate::frame::MIN_SLOT_STRIDE,
                crate::frame::MAX_SLOT_STRIDE
            )));
        }
        if !self.slot_stride.is_multiple_of(64) {
            return Err(ProtocolError::bad_message(
                "welcome.frame.slot_stride: not a multiple of 64",
            ));
        }
        if !(1..=1024).contains(&self.width_max) {
            return Err(ProtocolError::bad_message(
                "welcome.frame.width_max: outside 1..=1024",
            ));
        }
        if !(1..=1024).contains(&self.height_max) {
            return Err(ProtocolError::bad_message(
                "welcome.frame.height_max: outside 1..=1024",
            ));
        }
        if !(1..=3).contains(&self.max_planes) {
            return Err(ProtocolError::bad_message(
                "welcome.frame.max_planes: outside 1..=3",
            ));
        }
        let color = u64::from(self.width_max) * u64::from(self.height_max) * 4;
        let mut planes = color;
        if self.max_planes >= 2 {
            planes += u64::from(align4(u32::from(self.width_max))) * u64::from(self.height_max);
        }
        if self.max_planes >= 3 {
            planes += color;
        }
        if planes > crate::frame::MAX_PLANE_BYTES as u64 {
            return Err(ProtocolError::bad_message(format!(
                "welcome.frame: plane budget {planes} exceeds {}",
                crate::frame::MAX_PLANE_BYTES
            )));
        }
        match transport {
            Transport::Shm => {
                let file = self.file.as_deref().ok_or_else(|| {
                    ProtocolError::bad_message("welcome.frame.file: missing for shm")
                })?;
                check_string("welcome.frame.file", file, 1, 64)?;
                let expected = format!("frame-{session}.bin");
                if file != expected {
                    return Err(ProtocolError::bad_message(format!(
                        "welcome.frame.file: expected {expected:?}, got {file:?}"
                    )));
                }
                let size = self.size.ok_or_else(|| {
                    ProtocolError::bad_message("welcome.frame.size: missing for shm")
                })?;
                let expected_size =
                    crate::frame::SLOT_0_OFFSET as u64 + 3 * u64::from(self.slot_stride);
                if size != expected_size {
                    return Err(ProtocolError::bad_message(format!(
                        "welcome.frame.size: expected {expected_size}, got {size}"
                    )));
                }
                let dev = self.dev.as_deref().ok_or_else(|| {
                    ProtocolError::bad_message("welcome.frame.dev: missing for shm")
                })?;
                let ino = self.ino.as_deref().ok_or_else(|| {
                    ProtocolError::bad_message("welcome.frame.ino: missing for shm")
                })?;
                check_decimal_u64("welcome.frame.dev", dev)?;
                check_decimal_u64("welcome.frame.ino", ino)?;
            }
            Transport::Tcp => {
                for (name, present) in [
                    ("file", self.file.is_some()),
                    ("size", self.size.is_some()),
                    ("dev", self.dev.is_some()),
                    ("ino", self.ino.is_some()),
                ] {
                    if present {
                        return Err(ProtocolError::bad_message(format!(
                            "welcome.frame.{name}: must be absent for tcp"
                        )));
                    }
                }
            }
        }
        Ok(())
    }
}

impl Welcome {
    pub fn validate(&self) -> Result<()> {
        if self.side != "horizon" {
            return Err(ProtocolError::bad_message(format!(
                "welcome.side: expected \"horizon\", got {:?}",
                self.side
            )));
        }
        if self.protocol == 0 {
            return Err(ProtocolError::bad_message(
                "welcome.protocol: must be nonzero",
            ));
        }
        check_hex32("welcome.session", &self.session)?;
        self.frame.validate(self.transport, &self.session)?;
        if !(100..=5000).contains(&self.heartbeat_ms) {
            return Err(ProtocolError::bad_message(
                "welcome.heartbeat_ms: outside 100..=5000",
            ));
        }
        if self.timeout_ms < 2 * self.heartbeat_ms || self.timeout_ms > 30000 {
            return Err(ProtocolError::bad_message(
                "welcome.timeout_ms: outside 2 * heartbeat_ms..=30000",
            ));
        }
        check_string("welcome.mod", &self.mod_version, 1, 64)?;
        Ok(())
    }
}

impl Mapping {
    pub fn validate(&self) -> Result<()> {
        check_decimal_u64("ready.mapping.dev", &self.dev)?;
        check_decimal_u64("ready.mapping.ino", &self.ino)?;
        Ok(())
    }
}

impl Ready {
    pub fn validate(&self) -> Result<()> {
        check_hex32("ready.session", &self.session)?;
        match (self.transport, self.mapping.as_ref()) {
            (Transport::Shm, Some(mapping)) => mapping.validate(),
            (Transport::Shm, None) => Err(ProtocolError::bad_message(
                "ready.mapping: required for shm",
            )),
            (Transport::Tcp, Some(_)) => Err(ProtocolError::bad_message(
                "ready.mapping: must be absent for tcp",
            )),
            (Transport::Tcp, None) => Ok(()),
        }
    }

    /// Compare the plugin's observed mapping with what the mod sent and saw.
    pub fn check_mapping(
        &self,
        frame: &FrameDescriptor,
        own_dev: &str,
        own_ino: &str,
    ) -> Result<()> {
        let mismatch = |detail: String| ProtocolError::new(ErrorCode::MappingMismatch, detail);
        if self.transport == Transport::Tcp {
            return Ok(());
        }
        let mapping = self
            .mapping
            .as_ref()
            .ok_or_else(|| mismatch("ready.mapping is missing for shm".into()))?;
        mapping
            .validate()
            .map_err(|error| mismatch(format!("ready.mapping: {}", error.detail())))?;
        let size = frame
            .size
            .ok_or_else(|| mismatch("welcome.frame.size is missing for shm".into()))?;
        if mapping.size != size {
            return Err(mismatch(format!(
                "ready.mapping.size {} does not match welcome {size}",
                mapping.size
            )));
        }
        let dev = frame
            .dev
            .as_deref()
            .ok_or_else(|| mismatch("welcome.frame.dev is missing for shm".into()))?;
        let ino = frame
            .ino
            .as_deref()
            .ok_or_else(|| mismatch("welcome.frame.ino is missing for shm".into()))?;
        if mapping.dev != own_dev || mapping.dev != dev {
            return Err(mismatch("ready.mapping.dev does not match".into()));
        }
        if mapping.ino != own_ino || mapping.ino != ino {
            return Err(mismatch("ready.mapping.ino does not match".into()));
        }
        Ok(())
    }
}

impl ReadyAck {
    pub fn validate(&self) -> Result<()> {
        check_hex32("ready_ack.session", &self.session)
    }
}

impl Ping {
    pub fn validate(&self) -> Result<()> {
        check_u53("ping.ts", self.ts)
    }
}

impl Pong {
    pub fn validate(&self) -> Result<()> {
        check_u53("pong.ts", self.ts)
    }
}

impl Error {
    pub fn validate(&self) -> Result<()> {
        check_string("error.message", &self.message, 0, 256)?;
        match (
            self.code == ErrorCode::UnsupportedVersion,
            self.min,
            self.max,
        ) {
            (true, Some(min), Some(max)) => {
                if min == 0 {
                    return Err(ProtocolError::bad_message("error.min: must be nonzero"));
                }
                if max < min {
                    return Err(ProtocolError::bad_message(
                        "error.max: must be at least error.min",
                    ));
                }
                Ok(())
            }
            (true, _, _) => Err(ProtocolError::bad_message(
                "error.min and error.max: required when code is unsupported_version",
            )),
            (false, None, None) => Ok(()),
            (false, _, _) => Err(ProtocolError::bad_message(
                "error.min and error.max: only allowed when code is unsupported_version",
            )),
        }
    }
}

impl Bye {
    pub fn validate(&self) -> Result<()> {
        check_string("bye.reason", &self.reason, 0, 64)
    }
}

impl Input {
    pub fn validate(&self) -> Result<()> {
        check_seq("input.seq", self.seq)?;
        check_f32s("input.move", &self.movement, -1.0, 1.0)?;
        check_f32s("input.look", &self.look, -3600.0, 3600.0)?;
        if self.actions.len() > 32 {
            return Err(ProtocolError::message_too_large(format!(
                "input.actions: {} entries, maximum 32",
                self.actions.len()
            )));
        }
        let mut seen = HashSet::new();
        for action in &self.actions {
            if !seen.insert(*action) {
                return Err(ProtocolError::bad_message(format!(
                    "input.actions: duplicate {action:?}"
                )));
            }
        }
        Ok(())
    }
}

impl InputReset {
    pub fn validate(&self) -> Result<()> {
        check_seq("input_reset.seq", self.seq)
    }
}

impl Pointer {
    pub fn validate(&self) -> Result<()> {
        check_seq("pointer.seq", self.seq)?;
        check_f32("pointer.x", self.x, 0.0, 1.0)?;
        check_f32("pointer.y", self.y, 0.0, 1.0)
    }
}

impl Focus {
    pub fn validate(&self) -> Result<()> {
        Ok(())
    }
}

impl Pause {
    pub fn validate(&self) -> Result<()> {
        Ok(())
    }
}

impl State {
    pub fn validate(&self) -> Result<()> {
        check_seq("state.seq", self.seq)?;
        check_nonzero("state.world_id", self.world_id)?;
        check_f64s("state.pos", &self.pos, -30_000_000.0, 30_000_000.0)?;
        check_f32("state.rot[0]", self.rot[0], -180.0, 180.0)?;
        check_f32("state.rot[1]", self.rot[1], -90.0, 90.0)?;
        check_f32("state.rot[2]", self.rot[2], -180.0, 180.0)?;
        check_f32("state.fov", self.fov, 1.0, 179.0)?;
        check_f64s("state.feet", &self.feet, -30_000_000.0, 30_000_000.0)?;
        check_f64s("state.velocity", &self.velocity, -10_000.0, 10_000.0)?;
        Ok(())
    }
}

impl HudStyle {
    pub fn validate(&self) -> Result<()> {
        check_string("hud.style.rank", &self.rank, 0, 4)?;
        check_f32("hud.style.meter", self.meter, 0.0, 1.0)
    }
}

impl HudWeapon {
    pub fn validate(&self) -> Result<()> {
        if !(1..=5).contains(&self.slot) {
            return Err(ProtocolError::bad_message("hud.weapon.slot: outside 1..=5"));
        }
        check_string("hud.weapon.name", &self.name, 0, 32)?;
        if self.ammo < -1 {
            return Err(ProtocolError::bad_message("hud.weapon.ammo: below -1"));
        }
        if self.max_ammo < -1 {
            return Err(ProtocolError::bad_message("hud.weapon.max_ammo: below -1"));
        }
        Ok(())
    }
}

impl HudNotice {
    pub fn validate(&self) -> Result<()> {
        check_string("hud.notice.text", &self.text, 0, 128)
    }
}

impl Hud {
    pub fn validate(&self) -> Result<()> {
        check_seq("hud.seq", self.seq)?;
        check_f32("hud.health", self.health, 0.0, 1_000_000.0)?;
        check_f32("hud.max_health", self.max_health, 0.001, 1_000_000.0)?;
        if let Some(stamina) = self.stamina {
            check_f32("hud.stamina", stamina, 0.0, 1.0)?;
        }
        if let Some(hard_damage) = self.hard_damage {
            check_f32("hud.hard_damage", hard_damage, 0.0, 1_000_000.0)?;
        }
        self.style.validate()?;
        self.weapon.validate()?;
        check_string("hud.arm", &self.arm, 0, 16)?;
        self.notice.validate()
    }
}

impl Effect {
    pub fn validate(&self) -> Result<()> {
        check_nonzero("effect.id", self.id)?;
        check_f64("effect.x", self.x, -30_000_000.0, 30_000_000.0)?;
        check_f64("effect.y", self.y, -30_000_000.0, 30_000_000.0)?;
        check_f64("effect.z", self.z, -30_000_000.0, 30_000_000.0)?;
        for (name, value) in [
            ("rx", self.rx),
            ("ry", self.ry),
            ("rz", self.rz),
            ("rw", self.rw),
        ] {
            check_f32(&format!("effect.{name}"), value, -1.0, 1.0)?;
        }
        for (name, value) in [("vx", self.vx), ("vy", self.vy), ("vz", self.vz)] {
            check_f32(&format!("effect.{name}"), value, -10_000.0, 10_000.0)?;
        }
        check_f32("effect.scale", self.scale, 0.001, 100.0)?;
        if self.ttl_ms > MAX_EFFECT_TTL_MS {
            return Err(ProtocolError::bad_message(format!(
                "effect.ttl_ms: {} above {}",
                self.ttl_ms, MAX_EFFECT_TTL_MS
            )));
        }
        Ok(())
    }
}

impl Effects {
    pub fn validate(&self) -> Result<()> {
        check_seq("effects.seq", self.seq)?;
        check_nonzero("effects.world_id", self.world_id)?;
        if self.items.len() > MAX_EFFECTS {
            return Err(ProtocolError::message_too_large(format!(
                "effects.items: {} entries, maximum {MAX_EFFECTS}",
                self.items.len()
            )));
        }
        let mut ids = HashSet::with_capacity(self.items.len());
        for item in &self.items {
            item.validate()?;
            if !ids.insert(item.id) {
                return Err(ProtocolError::bad_message(format!(
                    "effects.items: id {} appears twice",
                    item.id
                )));
            }
        }
        Ok(())
    }
}

impl World {
    pub fn validate(&self) -> Result<()> {
        check_nonzero("world.id", self.id)?;
        check_string("world.dimension", &self.dimension, 1, 64)?;
        if !(-4096..=4096).contains(&self.min_y) {
            return Err(ProtocolError::bad_message(
                "world.min_y: outside -4096..=4096",
            ));
        }
        if self.max_y < self.min_y || self.max_y > 4096 {
            return Err(ProtocolError::bad_message(
                "world.max_y: outside min_y..=4096",
            ));
        }
        check_f64s("world.at", &self.at, -30_000_000.0, 30_000_000.0)
    }
}

impl WorldClose {
    pub fn validate(&self) -> Result<()> {
        check_nonzero("world_close.id", self.id)
    }
}

impl Player {
    pub fn validate(&self) -> Result<()> {
        check_nonzero("player.world_id", self.world_id)?;
        check_f64s("player.pos", &self.pos, -30_000_000.0, 30_000_000.0)?;
        check_f32("player.rot[0]", self.rot[0], -180.0, 180.0)?;
        check_f32("player.rot[1]", self.rot[1], -90.0, 90.0)?;
        check_f32("player.sky_light", self.sky_light, 0.0, 1.0)?;
        if let Some(block_light) = self.block_light {
            check_f32("player.block_light", block_light, 0.0, 1.0)?;
        }
        if let Some(fps) = self.render_fps
            && !(1..=1000).contains(&fps)
        {
            return Err(ProtocolError::bad_message(format!(
                "player.render_fps: {fps} outside 1..=1000"
            )));
        }
        Ok(())
    }
}

impl SectionUnload {
    pub fn validate(&self) -> Result<()> {
        check_nonzero("section_unload.world_id", self.world_id)?;
        if self.sections.len() > 256 {
            return Err(ProtocolError::message_too_large(format!(
                "section_unload.sections: {} entries, maximum 256",
                self.sections.len()
            )));
        }
        let mut seen = HashSet::new();
        for section in &self.sections {
            if !seen.insert(*section) {
                return Err(ProtocolError::bad_message(format!(
                    "section_unload.sections: duplicate {section:?}"
                )));
            }
        }
        Ok(())
    }
}

impl BlockDef {
    pub fn validate(&self) -> Result<()> {
        check_nonzero("block_def.id", self.id)?;
        check_string("block_def.name", &self.name, 1, 128)?;
        if let Some(boxes) = &self.boxes {
            if boxes.len() > MAX_COLLISION_BOXES {
                return Err(ProtocolError::message_too_large(format!(
                    "block_def.boxes: {} entries, maximum {MAX_COLLISION_BOXES}",
                    boxes.len()
                )));
            }
            for (index, entry) in boxes.iter().enumerate() {
                for (axis, value) in entry.iter().enumerate() {
                    check_f32(
                        &format!("block_def.boxes[{index}][{axis}]"),
                        *value,
                        0.0,
                        1.0,
                    )?;
                }
                for axis in 0..3 {
                    if entry[axis] > entry[axis + 3] {
                        return Err(ProtocolError::bad_message(format!(
                            "block_def.boxes[{index}]: min above max on axis {axis}"
                        )));
                    }
                }
            }
        }
        if self.shape == BlockShape::Custom && self.boxes.is_none() {
            return Err(ProtocolError::bad_message(
                "block_def.boxes: required when shape is custom",
            ));
        }
        Ok(())
    }
}

impl Switch {
    pub fn validate(&self) -> Result<()> {
        check_seq("switch.seq", self.seq)
    }
}

impl SwitchAck {
    pub fn validate(&self) -> Result<()> {
        check_seq("switch_ack.seq", self.seq)?;
        match (self.ok, self.error.as_deref()) {
            (true, Some(_)) => Err(ProtocolError::bad_message(
                "switch_ack.error: must be omitted when ok is true",
            )),
            (false, None) => Err(ProtocolError::bad_message(
                "switch_ack.error: required when ok is false",
            )),
            (_, Some(error)) => check_string("switch_ack.error", error, 0, 128),
            (_, None) => Ok(()),
        }
    }
}

/// Round a byte count up to a multiple of 4.
pub fn align4(value: u32) -> u32 {
    (value + 3) & !3
}

/// Accept an optional field only when it is absent or has its real type.
///
/// Plain `Option<T>` also accepts an explicit JSON `null`, but the protocol
/// treats a conditional field as present or absent, so null is a type error.
fn deserialize_some<'de, D, T>(deserializer: D) -> std::result::Result<Option<T>, D::Error>
where
    D: serde::Deserializer<'de>,
    T: Deserialize<'de>,
{
    T::deserialize(deserializer).map(Some)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn hello() -> Hello {
        Hello {
            token: "0123456789abcdef0123456789abcdef".into(),
            side: "ultrakill".into(),
            protocol_min: 1,
            protocol_max: 1,
            transport: Transport::Shm,
            plugin: "0.1.0".into(),
            game: "1.0".into(),
            pid: 42,
        }
    }

    #[test]
    fn hello_round_trips() {
        let message = Message::Hello(hello());
        let bytes = encode_message(&message).unwrap();
        assert_eq!(decode_message(&bytes).unwrap(), message);
    }

    #[test]
    fn hello_rejects_uppercase_token() {
        let mut value = hello();
        value.token = value.token.to_uppercase();
        assert_eq!(value.validate().unwrap_err().code(), ErrorCode::BadMessage);
    }

    #[test]
    fn unknown_message_type_is_reported() {
        let error = decode_message(br#"{"t":"nope"}"#).unwrap_err();
        assert_eq!(error.code(), ErrorCode::UnknownMessage);
    }

    #[test]
    fn duplicate_keys_are_rejected() {
        let error = decode_message(br#"{"t":"focus","t":"focus","focused":true,"playing":false}"#)
            .unwrap_err();
        assert_eq!(error.code(), ErrorCode::BadMessage);
    }

    #[test]
    fn unknown_fields_are_ignored() {
        let message =
            decode_message(br#"{"t":"focus","focused":true,"playing":false,"future":1}"#).unwrap();
        assert_eq!(
            message,
            Message::Focus(Focus {
                focused: true,
                playing: false
            })
        );
    }

    #[test]
    fn pause_decodes() {
        let message = decode_message(br#"{"t":"pause","paused":true}"#).unwrap();
        assert_eq!(message, Message::Pause(Pause { paused: true }));
    }

    #[test]
    fn missing_field_is_a_bad_message() {
        let error = decode_message(br#"{"t":"focus","focused":true}"#).unwrap_err();
        assert_eq!(error.code(), ErrorCode::BadMessage);
    }

    #[test]
    fn wrong_type_is_a_bad_message() {
        let error = decode_message(br#"{"t":"focus","focused":1,"playing":false}"#).unwrap_err();
        assert_eq!(error.code(), ErrorCode::BadMessage);
    }

    #[test]
    fn long_string_is_message_too_large() {
        let plugin = "x".repeat(65);
        let mut value = hello();
        value.plugin = plugin;
        let error = value.validate().unwrap_err();
        assert_eq!(error.code(), ErrorCode::MessageTooLarge);
        assert!(
            error.detail().contains("hello.plugin"),
            "detail should name the field: {error}"
        );
    }

    #[test]
    fn too_many_actions_is_message_too_large() {
        let input = Input {
            seq: 1,
            movement: [0.0, 0.0],
            look: [0.0, 0.0],
            wheel: 0,
            actions: vec![Action::Forward; 33],
        };
        assert_eq!(
            input.validate().unwrap_err().code(),
            ErrorCode::MessageTooLarge
        );
    }

    #[test]
    fn duplicate_actions_are_rejected() {
        let input = Input {
            seq: 1,
            movement: [0.0, 0.0],
            look: [0.0, 0.0],
            wheel: 0,
            actions: vec![Action::Forward, Action::Forward],
        };
        assert_eq!(input.validate().unwrap_err().code(), ErrorCode::BadMessage);
    }

    #[test]
    fn action_names_match_the_document() {
        let names: Vec<String> = [
            Action::Forward,
            Action::AltFire,
            Action::WeaponNext,
            Action::Weapon1,
            Action::Weapon5,
            Action::Interact,
        ]
        .iter()
        .map(|action| serde_json::to_string(action).unwrap())
        .collect();
        assert_eq!(
            names,
            [
                "\"forward\"",
                "\"alt_fire\"",
                "\"weapon_next\"",
                "\"weapon_1\"",
                "\"weapon_5\"",
                "\"interact\""
            ]
        );
    }

    #[test]
    fn direction_is_checked() {
        let message = Message::Hello(hello());
        assert!(message.check_from(Side::Plugin).is_ok());
        assert_eq!(
            message.check_from(Side::Mod).unwrap_err().code(),
            ErrorCode::HandshakeFailed
        );
        let ping = Message::Ping(Ping { id: 0, ts: 0 });
        assert!(ping.check_from(Side::Mod).is_ok());
        assert!(ping.check_from(Side::Plugin).is_ok());
    }

    #[test]
    fn mapping_must_match_welcome_and_fstat() {
        let frame = FrameDescriptor {
            slot_count: 3,
            slot_header_size: 128,
            slot_stride: 704,
            width_max: 8,
            height_max: 8,
            max_planes: 3,
            file: Some(format!("frame-{}", "0".repeat(32))),
            size: Some(128 + 3 * 704),
            dev: Some("66306".into()),
            ino: Some("1234567".into()),
        };
        let ready = Ready {
            session: "0".repeat(32),
            transport: Transport::Shm,
            mapping: Some(Mapping {
                dev: "66306".into(),
                ino: "1234567".into(),
                size: 128 + 3 * 704,
            }),
        };
        assert!(ready.check_mapping(&frame, "66306", "1234567").is_ok());
        assert_eq!(
            ready
                .check_mapping(&frame, "1", "1234567")
                .unwrap_err()
                .code(),
            ErrorCode::MappingMismatch
        );
        assert_eq!(
            ready
                .check_mapping(&frame, "66306", "1")
                .unwrap_err()
                .code(),
            ErrorCode::MappingMismatch
        );
    }
}
