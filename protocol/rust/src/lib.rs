// SPDX-License-Identifier: MIT
//! Protocol version 1 types shared by the Horizon mod and the ULTRAKILL plugin.
//!
//! The contract is `docs/protocol.md`. This crate implements the JSON control
//! messages, the binary block section, the TCP record framing, the rendezvous
//! file and the frame transport headers. The C# half under `protocol/csharp`
//! implements the same types against the same fixtures in `protocol/fixtures`.
//!
//! Decoding is strict: payloads with a byte-order mark, duplicate object keys,
//! more than four levels of nesting, unknown message types, out-of-range
//! fields or malformed binary records are rejected with a [`ProtocolError`]
//! carrying the protocol error code.

pub mod constants;
pub mod effect_record;
pub mod error;
pub mod frame;
pub mod hex;
pub mod json;
pub mod message;
pub mod record;
pub mod rendezvous;
pub mod section;
pub mod version;

pub use effect_record::{EFFECT_ENTRY_SIZE, EFFECTS_HEADER_SIZE, decode_effects, encode_effects};
pub use error::{ErrorCode, ProtocolError, Result};
pub use message::{Message, decode_message, encode_message};
pub use record::{Record, RecordHeader, RecordKind, decode_record, encode_record};
pub use rendezvous::Rendezvous;
pub use section::Section;
pub use version::{PROTOCOL_MIN, PROTOCOL_VERSION, VersionRange};
