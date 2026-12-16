// SPDX-License-Identifier: MIT
//! The 12-byte TCP record header and the per-kind payload caps.
//!
//! A record is `magic UKMC`, a kind byte, a flags byte, a reserved u16, a
//! little-endian u32 length and then exactly `length` payload bytes.

use crate::error::{ProtocolError, Result};
use crate::frame::MAX_SLOT_STRIDE;

/// Fixed record header size in bytes.
pub const RECORD_HEADER_SIZE: usize = 12;
/// ASCII `UKMC`.
pub const RECORD_MAGIC: [u8; 4] = *b"UKMC";
/// Maximum JSON control payload.
pub const MAX_JSON_PAYLOAD: usize = 16_384;
/// Maximum binary section payload.
pub const MAX_SECTION_PAYLOAD: usize = 9_240;

/// Payload kind of a record.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RecordKind {
    Json = 1,
    Section = 2,
    Frame = 3,
}

impl RecordKind {
    pub fn from_u8(value: u8) -> Option<Self> {
        match value {
            1 => Some(Self::Json),
            2 => Some(Self::Section),
            3 => Some(Self::Frame),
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
        }
    }

    /// Check a payload length against this kind's cap.
    ///
    /// Kind 3 is exactly `slot_stride` bytes, so the negotiated stride is
    /// required before a frame record can be accepted.
    pub fn check_length(self, length: usize, slot_stride: Option<u32>) -> Result<()> {
        match self {
            Self::Json => {
                if !(2..=MAX_JSON_PAYLOAD).contains(&length) {
                    return Err(ProtocolError::message_too_large(format!(
                        "json payload is {length} bytes, allowed 2..={MAX_JSON_PAYLOAD}"
                    )));
                }
            }
            Self::Section => {
                if !(20..=MAX_SECTION_PAYLOAD).contains(&length) {
                    return Err(ProtocolError::message_too_large(format!(
                        "section payload is {length} bytes, allowed 20..={MAX_SECTION_PAYLOAD}"
                    )));
                }
            }
            Self::Frame => {
                let stride = slot_stride.ok_or_else(|| {
                    ProtocolError::bad_record(
                        "frame record arrived before slot_stride was negotiated",
                    )
                })?;
                if !(128..=MAX_SLOT_STRIDE).contains(&stride) {
                    return Err(ProtocolError::bad_record(format!(
                        "negotiated slot_stride {stride} is outside 128..={MAX_SLOT_STRIDE}"
                    )));
                }
                if length != stride as usize {
                    return Err(ProtocolError::message_too_large(format!(
                        "frame payload is {length} bytes, expected exactly {stride}"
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
            ProtocolError::bad_record(format!("record kind {} is not 1, 2 or 3", bytes[4]))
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

    /// Check the length against the kind's cap.
    pub fn check_length(&self, slot_stride: Option<u32>) -> Result<()> {
        self.kind.check_length(self.length as usize, slot_stride)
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
pub fn decode_record(bytes: &[u8], slot_stride: Option<u32>) -> Result<Record<'_>> {
    let header = RecordHeader::decode(bytes)?;
    header.check_length(slot_stride)?;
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

/// Encode one record after checking its kind's cap.
pub fn encode_record(
    kind: RecordKind,
    payload: &[u8],
    slot_stride: Option<u32>,
) -> Result<Vec<u8>> {
    kind.check_length(payload.len(), slot_stride)?;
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
        let bytes = encode_record(RecordKind::Json, br#"{"t":"bye","reason":""}"#, None).unwrap();
        let record = decode_record(&bytes, None).unwrap();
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
        let error = encode_record(RecordKind::Json, &payload, None).unwrap_err();
        assert_eq!(error.code(), ErrorCode::MessageTooLarge);

        let header = RecordHeader {
            kind: RecordKind::Json,
            length: (MAX_JSON_PAYLOAD + 1) as u32,
        };
        assert_eq!(
            header.check_length(None).unwrap_err().code(),
            ErrorCode::MessageTooLarge
        );
    }

    #[test]
    fn frame_length_must_equal_negotiated_stride() {
        let stride = 256u32;
        let payload = vec![0u8; stride as usize];
        assert!(encode_record(RecordKind::Frame, &payload, Some(stride)).is_ok());
        assert_eq!(
            encode_record(RecordKind::Frame, &payload[..255], Some(stride))
                .unwrap_err()
                .code(),
            ErrorCode::MessageTooLarge
        );
        assert_eq!(
            encode_record(RecordKind::Frame, &payload, None)
                .unwrap_err()
                .code(),
            ErrorCode::BadRecord
        );
    }

    #[test]
    fn rejects_a_truncated_record() {
        let bytes = encode_record(RecordKind::Json, br#"{"t":"bye","reason":""}"#, None).unwrap();
        let error = decode_record(&bytes[..bytes.len() - 1], None).unwrap_err();
        assert_eq!(error.code(), ErrorCode::BadRecord);
    }
}
