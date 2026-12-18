// SPDX-License-Identifier: MIT
//! The 12-byte TCP record header and the per-kind payload caps.
//!
//! A record is `magic UKMC`, a kind byte, a flags byte, a reserved u16, a
//! little-endian u32 length and then exactly `length` payload bytes.

use crate::error::{ProtocolError, Result};
use crate::frame::{MAX_SLOT_STRIDE, MIN_SLOT_STRIDE};
use crate::message::Transport;

/// Fixed record header size in bytes.
pub const RECORD_HEADER_SIZE: usize = 12;
/// ASCII `UKMC`.
pub const RECORD_MAGIC: [u8; 4] = *b"UKMC";
/// Maximum JSON control payload.
pub const MAX_JSON_PAYLOAD: usize = 16_384;
/// Maximum binary section payload.
pub const MAX_SECTION_PAYLOAD: usize = 9_240;

/// What the record layer knows about the session when a record arrives.
///
/// A frame record is valid only on a `tcp` session, so the negotiated
/// transport and slot stride travel with the decode call.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct RecordContext {
    pub transport: Option<Transport>,
    pub slot_stride: Option<u32>,
}

impl RecordContext {
    /// No session yet: only kind 1 and 2 records can be accepted.
    pub const fn control() -> Self {
        Self {
            transport: None,
            slot_stride: None,
        }
    }

    /// A negotiated session.
    pub const fn session(transport: Transport, slot_stride: u32) -> Self {
        Self {
            transport: Some(transport),
            slot_stride: Some(slot_stride),
        }
    }
}

/// Payload kind of a record.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RecordKind {
    Json = 1,
    Section = 2,
    Frame = 3,
    Effects = 4,
}

impl RecordKind {
    pub fn from_u8(value: u8) -> Option<Self> {
        match value {
            1 => Some(Self::Json),
            2 => Some(Self::Section),
            3 => Some(Self::Frame),
            4 => Some(Self::Effects),
            _ => None,
        }
    }

    pub const fn as_u8(self) -> u8 {
        self as u8
    }

    pub const fn name(self) -> &'static str {
        match self {
            Self::Json => "json",
            Self::Section => "section",
            Self::Frame => "frame",
            Self::Effects => "effects",
        }
    }

    /// Check a payload length against this kind's range.
    ///
    /// A length below the minimum is `bad_record`; a length above the
    /// maximum is `message_too_large`. Kind 3 is exactly `slot_stride`
    /// bytes and only valid on a `tcp` session.
    pub fn check_length(self, length: usize, context: RecordContext) -> Result<()> {
        match self {
            Self::Json => {
                if length < 2 {
                    return Err(ProtocolError::bad_record(format!(
                        "json payload is {length} bytes, minimum 2"
                    )));
                }
                if length > MAX_JSON_PAYLOAD {
                    return Err(ProtocolError::message_too_large(format!(
                        "json payload is {length} bytes, maximum {MAX_JSON_PAYLOAD}"
                    )));
                }
            }
            Self::Section => {
                if length < 20 {
                    return Err(ProtocolError::bad_record(format!(
                        "section payload is {length} bytes, minimum 20"
                    )));
                }
                if length > MAX_SECTION_PAYLOAD {
                    return Err(ProtocolError::message_too_large(format!(
                        "section payload is {length} bytes, maximum {MAX_SECTION_PAYLOAD}"
                    )));
                }
            }
            Self::Frame => {
                if context.transport != Some(Transport::Tcp) {
                    return Err(ProtocolError::bad_record(
                        "kind 3 is only valid on the tcp transport",
                    ));
                }
                let stride = context.slot_stride.ok_or_else(|| {
                    ProtocolError::bad_record(
                        "frame record arrived before slot_stride was negotiated",
                    )
                })?;
                if !(MIN_SLOT_STRIDE..=MAX_SLOT_STRIDE).contains(&stride) {
                    return Err(ProtocolError::bad_record(format!(
                        "negotiated slot_stride {stride} is outside {MIN_SLOT_STRIDE}..={MAX_SLOT_STRIDE}"
                    )));
                }
                if length < stride as usize {
                    return Err(ProtocolError::bad_record(format!(
                        "frame payload is {length} bytes, minimum {stride}"
                    )));
                }
                if length > stride as usize {
                    return Err(ProtocolError::message_too_large(format!(
                        "frame payload is {length} bytes, maximum {stride}"
                    )));
                }
            }
            Self::Effects => {
                if length < crate::effect_record::EFFECTS_HEADER_SIZE {
                    return Err(ProtocolError::bad_record(format!(
                        "effects payload is {length} bytes, minimum {}",
                        crate::effect_record::EFFECTS_HEADER_SIZE
                    )));
                }
                if length > crate::effect_record::MAX_EFFECTS_PAYLOAD {
                    return Err(ProtocolError::message_too_large(format!(
                        "effects payload is {length} bytes, maximum {}",
                        crate::effect_record::MAX_EFFECTS_PAYLOAD
                    )));
                }
            }
        }
        Ok(())
    }
}

/// A decoded record header.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RecordHeader {
    pub kind: RecordKind,
    pub length: u32,
}

impl RecordHeader {
    pub fn encode(&self) -> [u8; RECORD_HEADER_SIZE] {
        let mut bytes = [0u8; RECORD_HEADER_SIZE];
        bytes[0..4].copy_from_slice(&RECORD_MAGIC);
        bytes[4] = self.kind.as_u8();
        bytes[5] = 0;
        bytes[6..8].copy_from_slice(&0u16.to_le_bytes());
        bytes[8..12].copy_from_slice(&self.length.to_le_bytes());
        bytes
    }

    /// Decode and check one 12-byte header. Length caps need `slot_stride`
    /// and are checked by [`RecordHeader::check_length`].
    pub fn decode(bytes: &[u8]) -> Result<Self> {
        if bytes.len() < RECORD_HEADER_SIZE {
            return Err(ProtocolError::bad_record(format!(
                "record header is {} bytes, expected {RECORD_HEADER_SIZE}",
                bytes.len()
            )));
        }
        if bytes[0..4] != RECORD_MAGIC {
            return Err(ProtocolError::bad_record("record magic is not UKMC"));
        }
        let kind = RecordKind::from_u8(bytes[4]).ok_or_else(|| {
            ProtocolError::bad_record(format!("record kind {} is not 1 to 4", bytes[4]))
        })?;
        if bytes[5] != 0 {
            return Err(ProtocolError::bad_record(format!(
                "record flags are {}, expected 0",
                bytes[5]
            )));
        }
        let reserved = u16::from_le_bytes([bytes[6], bytes[7]]);
        if reserved != 0 {
            return Err(ProtocolError::bad_record(format!(
                "record reserved field is {reserved}, expected 0"
            )));
        }
        let length = u32::from_le_bytes([bytes[8], bytes[9], bytes[10], bytes[11]]);
        Ok(Self { kind, length })
    }

    /// Check the length against the kind's range.
    pub fn check_length(&self, context: RecordContext) -> Result<()> {
        self.kind.check_length(self.length as usize, context)
    }
}

/// One complete record borrowed from a buffer.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Record<'a> {
    pub kind: RecordKind,
    pub payload: &'a [u8],
}

/// Decode exactly one complete record. Trailing bytes are an error; use
/// [`RecordHeader::decode`] for a stream reader.
pub fn decode_record(bytes: &[u8], context: RecordContext) -> Result<Record<'_>> {
    let header = RecordHeader::decode(bytes)?;
    header.check_length(context)?;
    let end = RECORD_HEADER_SIZE
        .checked_add(header.length as usize)
        .ok_or_else(|| ProtocolError::bad_record("record length overflows"))?;
    if bytes.len() != end {
        return Err(ProtocolError::bad_record(format!(
            "record header says {} payload bytes, buffer holds {}",
            header.length,
            bytes.len().saturating_sub(RECORD_HEADER_SIZE)
        )));
    }
    Ok(Record {
        kind: header.kind,
        payload: &bytes[RECORD_HEADER_SIZE..end],
    })
}

/// Encode one record after checking its kind's range.
pub fn encode_record(kind: RecordKind, payload: &[u8], context: RecordContext) -> Result<Vec<u8>> {
    kind.check_length(payload.len(), context)?;
    let header = RecordHeader {
        kind,
        length: payload.len() as u32,
    };
    let mut bytes = Vec::with_capacity(RECORD_HEADER_SIZE + payload.len());
    bytes.extend_from_slice(&header.encode());
    bytes.extend_from_slice(payload);
    Ok(bytes)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::error::ErrorCode;

    #[test]
    fn json_record_round_trips() {
        let bytes = encode_record(
            RecordKind::Json,
            br#"{"t":"bye","reason":""}"#,
            RecordContext::control(),
        )
        .unwrap();
        let record = decode_record(&bytes, RecordContext::control()).unwrap();
        assert_eq!(record.kind, RecordKind::Json);
        assert_eq!(record.payload, br#"{"t":"bye","reason":""}"#);
    }

    #[test]
    fn header_is_little_endian_with_zero_flags() {
        let bytes = RecordHeader {
            kind: RecordKind::Section,
            length: 0x0102_0304,
        }
        .encode();
        assert_eq!(&bytes[0..4], b"UKMC");
        assert_eq!(bytes[4], 2);
        assert_eq!(bytes[5], 0);
        assert_eq!(&bytes[6..8], &[0, 0]);
        assert_eq!(&bytes[8..12], &[4, 3, 2, 1]);
    }

    #[test]
    fn rejects_bad_magic_kind_flags_and_reserved() {
        let good = RecordHeader {
            kind: RecordKind::Json,
            length: 2,
        }
        .encode();
        for (index, value) in [(0, b'X'), (4, 9), (5, 1), (6, 1)] {
            let mut bytes = good;
            bytes[index] = value;
            let error = RecordHeader::decode(&bytes).unwrap_err();
            assert_eq!(error.code(), ErrorCode::BadRecord);
        }
    }

    #[test]
    fn rejects_oversize_json_before_allocating() {
        let payload = vec![b' '; MAX_JSON_PAYLOAD + 1];
        let error =
            encode_record(RecordKind::Json, &payload, RecordContext::control()).unwrap_err();
        assert_eq!(error.code(), ErrorCode::MessageTooLarge);

        let header = RecordHeader {
            kind: RecordKind::Json,
            length: (MAX_JSON_PAYLOAD + 1) as u32,
        };
        assert_eq!(
            header
                .check_length(RecordContext::control())
                .unwrap_err()
                .code(),
            ErrorCode::MessageTooLarge
        );

        let short = RecordHeader {
            kind: RecordKind::Json,
            length: 1,
        };
        assert_eq!(
            short
                .check_length(RecordContext::control())
                .unwrap_err()
                .code(),
            ErrorCode::BadRecord
        );
    }

    #[test]
    fn frame_length_must_equal_negotiated_stride() {
        let stride = 256u32;
        let payload = vec![0u8; stride as usize];
        let tcp = RecordContext::session(Transport::Tcp, stride);
        assert!(encode_record(RecordKind::Frame, &payload, tcp).is_ok());
        assert_eq!(
            encode_record(RecordKind::Frame, &payload[..255], tcp)
                .unwrap_err()
                .code(),
            ErrorCode::BadRecord
        );
        assert_eq!(
            encode_record(RecordKind::Frame, &payload[..255], RecordContext::control())
                .unwrap_err()
                .code(),
            ErrorCode::BadRecord
        );
        assert_eq!(
            encode_record(
                RecordKind::Frame,
                &payload,
                RecordContext::session(Transport::Shm, stride)
            )
            .unwrap_err()
            .code(),
            ErrorCode::BadRecord
        );
        let mut oversized = payload.clone();
        oversized.push(0);
        assert_eq!(
            encode_record(RecordKind::Frame, &oversized, tcp)
                .unwrap_err()
                .code(),
            ErrorCode::MessageTooLarge
        );
    }

    #[test]
    fn rejects_a_truncated_record() {
        let bytes = encode_record(
            RecordKind::Json,
            br#"{"t":"bye","reason":""}"#,
            RecordContext::control(),
        )
        .unwrap();
        let error = decode_record(&bytes[..bytes.len() - 1], RecordContext::control()).unwrap_err();
        assert_eq!(error.code(), ErrorCode::BadRecord);
    }
}
