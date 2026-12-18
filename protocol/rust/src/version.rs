// SPDX-License-Identifier: MIT
//! Version negotiation.
//!
//! Each side advertises an inclusive range. The link uses the highest version
//! inside both ranges, or is refused when the ranges do not intersect.

use serde::{Deserialize, Serialize};

use crate::error::{ProtocolError, Result};

/// The lowest protocol version this crate speaks.
pub const PROTOCOL_MIN: u16 = 1;

/// The highest protocol version this crate speaks. Version 2 adds the world
/// effect mirror; a peer that only speaks 1 still links and simply never
/// receives effects.
pub const PROTOCOL_VERSION: u16 = 2;

/// An inclusive supported version range.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct VersionRange {
    pub min: u16,
    pub max: u16,
}

impl VersionRange {
    /// Build a range, rejecting an empty or zero range.
    pub fn new(min: u16, max: u16) -> Result<Self> {
        if min == 0 || max == 0 {
            return Err(ProtocolError::unsupported_version(format!(
                "version range {min}..{max} contains 0; versions start at 1"
            )));
        }
        if min > max {
            return Err(ProtocolError::unsupported_version(format!(
                "version range {min}..{max} is empty"
            )));
        }
        Ok(Self { min, max })
    }

    /// The highest common version, if the ranges intersect.
    pub fn negotiate(self, other: Self) -> Option<u16> {
        let lowest = self.min.max(other.min);
        let highest = self.max.min(other.max);
        (lowest <= highest).then_some(highest)
    }
}

impl Default for VersionRange {
    fn default() -> Self {
        Self {
            min: PROTOCOL_MIN,
            max: PROTOCOL_VERSION,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn picks_the_highest_common_version() {
        let a = VersionRange::new(1, 3).unwrap();
        let b = VersionRange::new(2, 5).unwrap();
        assert_eq!(a.negotiate(b), Some(3));
        assert_eq!(b.negotiate(a), Some(3));
    }

    #[test]
    fn refuses_disjoint_ranges() {
        let a = VersionRange::new(1, 2).unwrap();
        let b = VersionRange::new(3, 4).unwrap();
        assert_eq!(a.negotiate(b), None);
    }

    #[test]
    fn rejects_invalid_ranges() {
        assert!(VersionRange::new(0, 1).is_err());
        assert!(VersionRange::new(2, 1).is_err());
        assert!(VersionRange::new(1, 1).is_ok());
    }

    #[test]
    fn default_range_picks_its_highest() {
        assert_eq!(
            VersionRange::default().negotiate(VersionRange::default()),
            Some(PROTOCOL_VERSION)
        );
    }
}
