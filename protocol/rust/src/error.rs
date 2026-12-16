// SPDX-License-Identifier: MIT
//! The protocol error codes and the error type both halves report.
//!
//! The codes are the closed set in `docs/protocol.md`. Every error carries a
//! code from that set and a short detail naming the record, message or field
//! that failed, so a log line is enough to find the bug.

use std::fmt;

use serde::{Deserialize, Serialize};

/// One of the error codes defined by protocol version 1.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ErrorCode {
    AuthFailed,
    UnsupportedVersion,
    TransportUnavailable,
    MappingMismatch,
    HandshakeFailed,
    Busy,
    UnknownMessage,
    BadMessage,
    MessageTooLarge,
    BadRecord,
    FrameInvalid,
    DisplayFailed,
    Timeout,
    ProtocolError,
    InternalError,
    ShuttingDown,
}

impl ErrorCode {
    /// The wire name of this code, for logs and `error` messages.
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::AuthFailed => "auth_failed",
            Self::UnsupportedVersion => "unsupported_version",
            Self::TransportUnavailable => "transport_unavailable",
            Self::MappingMismatch => "mapping_mismatch",
            Self::HandshakeFailed => "handshake_failed",
            Self::Busy => "busy",
            Self::UnknownMessage => "unknown_message",
            Self::BadMessage => "bad_message",
            Self::MessageTooLarge => "message_too_large",
            Self::BadRecord => "bad_record",
            Self::FrameInvalid => "frame_invalid",
            Self::DisplayFailed => "display_failed",
            Self::Timeout => "timeout",
            Self::ProtocolError => "protocol_error",
            Self::InternalError => "internal_error",
            Self::ShuttingDown => "shutting_down",
        }
    }

    /// Parse a wire name. Unknown names are `None`.
    pub fn parse(value: &str) -> Option<Self> {
        Some(match value {
            "auth_failed" => Self::AuthFailed,
            "unsupported_version" => Self::UnsupportedVersion,
            "transport_unavailable" => Self::TransportUnavailable,
            "mapping_mismatch" => Self::MappingMismatch,
            "handshake_failed" => Self::HandshakeFailed,
            "busy" => Self::Busy,
            "unknown_message" => Self::UnknownMessage,
            "bad_message" => Self::BadMessage,
            "message_too_large" => Self::MessageTooLarge,
            "bad_record" => Self::BadRecord,
            "frame_invalid" => Self::FrameInvalid,
            "display_failed" => Self::DisplayFailed,
            "timeout" => Self::Timeout,
            "protocol_error" => Self::ProtocolError,
            "internal_error" => Self::InternalError,
            "shutting_down" => Self::ShuttingDown,
            _ => return None,
        })
    }

    /// All codes, in the order of the table in `docs/protocol.md`.
    pub const ALL: [Self; 16] = [
        Self::AuthFailed,
        Self::UnsupportedVersion,
        Self::TransportUnavailable,
        Self::MappingMismatch,
        Self::HandshakeFailed,
        Self::Busy,
        Self::UnknownMessage,
        Self::BadMessage,
        Self::MessageTooLarge,
        Self::BadRecord,
        Self::FrameInvalid,
        Self::DisplayFailed,
        Self::Timeout,
        Self::ProtocolError,
        Self::InternalError,
        Self::ShuttingDown,
    ];
}

impl fmt::Display for ErrorCode {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str(self.as_str())
    }
}

/// A protocol failure with its wire code and a human-readable detail.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ProtocolError {
    code: ErrorCode,
    detail: String,
}

impl ProtocolError {
    pub fn new(code: ErrorCode, detail: impl Into<String>) -> Self {
        Self {
            code,
            detail: detail.into(),
        }
    }

    pub fn bad_message(detail: impl Into<String>) -> Self {
        Self::new(ErrorCode::BadMessage, detail)
    }

    pub fn message_too_large(detail: impl Into<String>) -> Self {
        Self::new(ErrorCode::MessageTooLarge, detail)
    }

    pub fn bad_record(detail: impl Into<String>) -> Self {
        Self::new(ErrorCode::BadRecord, detail)
    }

    pub fn unknown_message(detail: impl Into<String>) -> Self {
        Self::new(ErrorCode::UnknownMessage, detail)
    }

    pub fn frame_invalid(detail: impl Into<String>) -> Self {
        Self::new(ErrorCode::FrameInvalid, detail)
    }

    pub fn unsupported_version(detail: impl Into<String>) -> Self {
        Self::new(ErrorCode::UnsupportedVersion, detail)
    }

    pub fn code(&self) -> ErrorCode {
        self.code
    }

    pub fn detail(&self) -> &str {
        &self.detail
    }
}

impl fmt::Display for ProtocolError {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(formatter, "{}: {}", self.code, self.detail)
    }
}

impl std::error::Error for ProtocolError {}

/// Result alias for protocol work.
pub type Result<T> = std::result::Result<T, ProtocolError>;

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn error_codes_round_trip() {
        for code in ErrorCode::ALL {
            assert_eq!(ErrorCode::parse(code.as_str()), Some(code));
            let json = serde_json::to_string(&code).unwrap();
            assert_eq!(json, format!("\"{}\"", code.as_str()));
            let back: ErrorCode = serde_json::from_str(&json).unwrap();
            assert_eq!(back, code);
        }
        assert_eq!(ErrorCode::parse("not_a_code"), None);
    }

    #[test]
    fn display_names_the_code_and_detail() {
        let error = ProtocolError::bad_message("hello.plugin: 65 bytes");
        assert_eq!(error.to_string(), "bad_message: hello.plugin: 65 bytes");
        assert_eq!(error.code(), ErrorCode::BadMessage);
    }
}
