// SPDX-License-Identifier: MIT
//! The rendezvous file that tells the plugin where the control port is.

use serde::{Deserialize, Serialize};

use crate::error::{ProtocolError, Result};
use crate::hex;
use crate::json;
use crate::version::VersionRange;

/// The only rendezvous file format version.
pub const RENDEZVOUS_VERSION: u8 = 1;
/// The rendezvous file marker.
pub const RENDEZVOUS_MAGIC: &str = "UKMC";

/// Contents of `rendezvous.json` in the private runtime directory.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Rendezvous {
    pub magic: String,
    pub version: u8,
    pub protocol_min: u16,
    pub protocol_max: u16,
    pub session: String,
    pub port: u16,
    pub token: String,
    pub pid: u32,
}

impl Rendezvous {
    /// Decode and validate a rendezvous file.
    pub fn decode(bytes: &[u8]) -> Result<Self> {
        let value = json::parse_strict(bytes)?;
        let rendezvous: Self = serde_json::from_value(value)
            .map_err(|error| ProtocolError::bad_message(format!("rendezvous: {error}")))?;
        rendezvous.validate()?;
        Ok(rendezvous)
    }

    /// Validate and encode a rendezvous file.
    pub fn encode(&self) -> Result<Vec<u8>> {
        self.validate()?;
        json::to_vec(self)
    }

    pub fn validate(&self) -> Result<()> {
        if self.magic != RENDEZVOUS_MAGIC {
            return Err(ProtocolError::bad_message(format!(
                "rendezvous.magic: expected {RENDEZVOUS_MAGIC:?}, got {:?}",
                self.magic
            )));
        }
        if self.version != RENDEZVOUS_VERSION {
            return Err(ProtocolError::bad_message(format!(
                "rendezvous.version: expected {RENDEZVOUS_VERSION}, got {}",
                self.version
            )));
        }
        VersionRange::new(self.protocol_min, self.protocol_max)
            .map_err(|error| ProtocolError::bad_message(format!("rendezvous: {error}")))?;
        if !hex::is_hex32(&self.session) {
            return Err(ProtocolError::bad_message(
                "rendezvous.session: expected 32 lowercase hex characters",
            ));
        }
        if self.port == 0 {
            return Err(ProtocolError::bad_message(
                "rendezvous.port: must be nonzero",
            ));
        }
        if !hex::is_hex32(&self.token) {
            return Err(ProtocolError::bad_message(
                "rendezvous.token: expected 32 lowercase hex characters",
            ));
        }
        if self.pid == 0 {
            return Err(ProtocolError::bad_message(
                "rendezvous.pid: must be nonzero",
            ));
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::error::ErrorCode;

    fn sample() -> Rendezvous {
        Rendezvous {
            magic: "UKMC".into(),
            version: 1,
            protocol_min: 1,
            protocol_max: 1,
            session: "0123456789abcdef0123456789abcdef".into(),
            port: 32123,
            token: "fedcba9876543210fedcba9876543210".into(),
            pid: 1234,
        }
    }

    #[test]
    fn round_trips() {
        let file = sample();
        assert_eq!(Rendezvous::decode(&file.encode().unwrap()).unwrap(), file);
    }

    #[test]
    fn rejects_wrong_magic_and_version() {
        let mut file = sample();
        file.magic = "NOPE".into();
        assert_eq!(file.validate().unwrap_err().code(), ErrorCode::BadMessage);
        let mut file = sample();
        file.version = 2;
        assert_eq!(file.validate().unwrap_err().code(), ErrorCode::BadMessage);
    }

    #[test]
    fn rejects_bad_ranges_and_ids() {
        let mut file = sample();
        file.protocol_min = 3;
        file.protocol_max = 2;
        assert_eq!(file.validate().unwrap_err().code(), ErrorCode::BadMessage);
        let mut file = sample();
        file.token = file.token.to_uppercase();
        assert_eq!(file.validate().unwrap_err().code(), ErrorCode::BadMessage);
        let mut file = sample();
        file.port = 0;
        assert_eq!(file.validate().unwrap_err().code(), ErrorCode::BadMessage);
    }

    #[test]
    fn rejects_duplicate_keys() {
        let text = br#"{"magic":"UKMC","magic":"UKMC","version":1,"protocol_min":1,"protocol_max":1,"session":"0123456789abcdef0123456789abcdef","port":1,"token":"fedcba9876543210fedcba9876543210","pid":1}"#;
        assert_eq!(
            Rendezvous::decode(text).unwrap_err().code(),
            ErrorCode::BadMessage
        );
    }
}
