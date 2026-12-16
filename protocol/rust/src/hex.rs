// SPDX-License-Identifier: MIT
//! Lowercase hexadecimal helpers for session and token identifiers.

use crate::error::{ProtocolError, Result};

/// Longest identifier accepted: 32 hex characters for a 128-bit value.
pub const HEX_ID_LEN: usize = 32;

/// True when `value` is exactly 32 lowercase hexadecimal characters.
pub fn is_hex32(value: &str) -> bool {
    value.len() == HEX_ID_LEN
        && value
            .bytes()
            .all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
}

/// Parse a 128-bit identifier written as 32 lowercase hex characters.
pub fn decode_hex32(value: &str) -> Result<[u8; 16]> {
    if !is_hex32(value) {
        return Err(ProtocolError::bad_message(format!(
            "expected 32 lowercase hexadecimal characters, got {value:?}"
        )));
    }
    let mut bytes = [0u8; 16];
    for (index, byte) in bytes.iter_mut().enumerate() {
        *byte = u8::from_str_radix(&value[index * 2..index * 2 + 2], 16)
            .expect("validated hex pairs always parse");
    }
    Ok(bytes)
}

/// Format bytes as lowercase hexadecimal.
pub fn encode_hex(bytes: &[u8]) -> String {
    let mut text = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        use std::fmt::Write;
        write!(text, "{byte:02x}").expect("writing to a String cannot fail");
    }
    text
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn round_trips_128_bits() {
        let bytes = [
            0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd,
            0xee, 0xff,
        ];
        let text = encode_hex(&bytes);
        assert_eq!(text, "00112233445566778899aabbccddeeff");
        assert_eq!(decode_hex32(&text).unwrap(), bytes);
    }

    #[test]
    fn rejects_bad_identifiers() {
        assert!(decode_hex32("").is_err());
        assert!(decode_hex32("00112233445566778899AABBCCDDEEFF").is_err());
        assert!(decode_hex32("00112233445566778899aabbccddee").is_err());
        assert!(decode_hex32("00112233445566778899aabbccddeefg").is_err());
    }
}
