// SPDX-License-Identifier: MIT
//! Session settings. The values live in atomics because the input, picture and
//! HUD hooks read them from several threads. The settings screen edits them in
//! issue 12.

use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};

/// Degrees of view turn per raw mouse unit while the pointer is grabbed. The
/// default matches Minecraft's default sensitivity (0.5), where one raw unit is
/// 0.15 degrees, the same unit `player_turn` reports.
pub const DEFAULT_SENSITIVITY: f32 = 0.15;

pub struct Settings {
    v1: AtomicBool,
    sensitivity_bits: AtomicU32,
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            v1: AtomicBool::new(false),
            sensitivity_bits: AtomicU32::new(DEFAULT_SENSITIVITY.to_bits()),
        }
    }
}

impl Settings {
    pub fn v1(&self) -> bool {
        self.v1.load(Ordering::Acquire)
    }

    pub fn set_v1(&self, v1: bool) {
        self.v1.store(v1, Ordering::Release);
    }

    pub fn sensitivity(&self) -> f32 {
        f32::from_bits(self.sensitivity_bits.load(Ordering::Acquire))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mode_is_shared_and_sensitivity_has_its_default() {
        let settings = Settings::default();
        assert!(!settings.v1());
        settings.set_v1(true);
        assert!(settings.v1());
        assert_eq!(settings.sensitivity(), DEFAULT_SENSITIVITY);
    }
}
