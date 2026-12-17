// SPDX-License-Identifier: MIT
//! Session settings and the settings screen. Values live in atomics because
//! the input, picture and HUD hooks read them from several threads, and they
//! stay for the whole session. The screen is drawn in `screen_render_post`
//! while it is the open mod screen, and Escape closes it.

use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU32, AtomicUsize, Ordering};

use mod_api::{ClientHost, DrawContext, Flow, ScreenKeyPressedPreEvent};
use ukmc_protocol::message::WorldMode;

use crate::MOD_ID;
use crate::link::{Link, LinkStatus, Snapshot, TARGET};

/// Degrees of view turn per raw mouse unit while the pointer is grabbed. The
/// default matches Minecraft's default sensitivity (0.5), where one raw unit is
/// 0.15 degrees, the same unit `player_turn` reports.
pub const DEFAULT_SENSITIVITY: f32 = 0.15;
const MIN_SENSITIVITY: f32 = 0.05;
const MAX_SENSITIVITY: f32 = 2.0;
const ROWS: usize = 8;

/// Which mod screen the player is looking at. Both use the same mod id, so the
/// mod keeps the kind itself.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum Screen {
    #[default]
    None,
    Picture,
    Settings,
}

impl Screen {
    fn code(self) -> u8 {
        match self {
            Self::None => 0,
            Self::Picture => 1,
            Self::Settings => 2,
        }
    }

    fn from_code(code: u8) -> Self {
        match code {
            1 => Self::Picture,
            2 => Self::Settings,
            _ => Self::None,
        }
    }
}

pub struct Settings {
    v1: AtomicBool,
    hud: AtomicBool,
    camera_mc: AtomicBool,
    sensitivity_bits: AtomicU32,
    screen: AtomicU8,
    selected: AtomicUsize,
    want_settings: AtomicBool,
    notice: Mutex<Option<String>>,
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            v1: AtomicBool::new(false),
            hud: AtomicBool::new(true),
            camera_mc: AtomicBool::new(false),
            sensitivity_bits: AtomicU32::new(DEFAULT_SENSITIVITY.to_bits()),
            screen: AtomicU8::new(Screen::None.code()),
            selected: AtomicUsize::new(0),
            want_settings: AtomicBool::new(false),
            notice: Mutex::new(None),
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

    pub fn toggle_v1(&self) -> bool {
        let next = !self.v1();
        self.set_v1(next);
        next
    }

    pub fn hud(&self) -> bool {
        self.hud.load(Ordering::Acquire)
    }

    pub fn set_hud(&self, hud: bool) {
        self.hud.store(hud, Ordering::Release);
    }

    /// Whether Minecraft's camera owns the view instead of V1's. Test
    /// setting: the plugin has a matching config entry that must agree.
    pub fn camera_from_minecraft(&self) -> bool {
        self.camera_mc.load(Ordering::Acquire)
    }

    pub fn toggle_camera(&self) -> bool {
        let next = !self.camera_from_minecraft();
        self.camera_mc.store(next, Ordering::Release);
        next
    }

    pub fn sensitivity(&self) -> f32 {
        f32::from_bits(self.sensitivity_bits.load(Ordering::Acquire))
    }

    pub fn adjust_sensitivity(&self, direction: f32) {
        let next = (self.sensitivity() + direction * 0.05).clamp(MIN_SENSITIVITY, MAX_SENSITIVITY);
        self.sensitivity_bits
            .store(next.to_bits(), Ordering::Release);
    }

    pub fn screen(&self) -> Screen {
        Screen::from_code(self.screen.load(Ordering::Acquire))
    }

    pub fn set_screen(&self, screen: Screen) {
        self.screen.store(screen.code(), Ordering::Release);
    }

    pub fn selected(&self) -> usize {
        self.selected.load(Ordering::Acquire).min(ROWS - 1)
    }

    fn move_selection(&self, delta: isize) {
        let next = (self.selected() as isize + delta).rem_euclid(ROWS as isize);
        self.selected.store(next as usize, Ordering::Release);
    }

    pub fn toggle_settings_request(&self) {
        let current = self.settings_requested();
        self.want_settings.store(!current, Ordering::Release);
    }

    pub(crate) fn settings_requested(&self) -> bool {
        self.want_settings.load(Ordering::Acquire)
    }

    fn clear_settings_request(&self) {
        self.want_settings.store(false, Ordering::Release);
    }

    pub fn notice(&self) -> Option<String> {
        self.notice.lock().unwrap().clone()
    }

    pub fn set_notice(&self, notice: impl Into<String>) {
        *self.notice.lock().unwrap() = Some(notice.into());
    }

    fn clear_notice(&self) {
        *self.notice.lock().unwrap() = None;
    }

    /// Open or close the settings screen in `client_tick_post`.
    pub fn tick(&self, host: &mut dyn ClientHost) {
        if self.screen() == Screen::Settings && host.mod_screen() != Some(MOD_ID) {
            // Escape closed the screen in Horizon; return to the picture.
            self.set_screen(Screen::None);
        }
        if !self.settings_requested() {
            return;
        }
        if self.screen() == Screen::Settings {
            if host.mod_screen() == Some(MOD_ID) {
                let _ = host.mod_screen_grab_pointer(MOD_ID, false);
                host.mod_screen_close(MOD_ID);
            }
            self.set_screen(Screen::None);
            self.clear_settings_request();
            return;
        }
        if host.mod_screen().is_some() {
            // Close the picture first; the settings screen opens next tick.
            if host.mod_screen() == Some(MOD_ID) {
                let _ = host.mod_screen_grab_pointer(MOD_ID, false);
                host.mod_screen_close(MOD_ID);
            }
            self.set_screen(Screen::None);
            return;
        }
        if !host.playing() {
            // The picture screen may still be closing; keep the request and
            // try again on the next tick.
            return;
        }
        if host.mod_screen_open(MOD_ID) {
            self.set_screen(Screen::Settings);
            self.clear_notice();
            self.clear_settings_request();
            log::info!(target: TARGET, "settings screen opened");
        } else {
            self.set_notice("The settings screen could not open here");
            self.clear_settings_request();
        }
    }

    /// Keys while the settings screen is open. Escape is not cancelled, so
    /// Horizon closes the screen and the picture returns when V1 mode is on.
    pub fn key(
        &self,
        host: &dyn ClientHost,
        event: &ScreenKeyPressedPreEvent<'_>,
        link: &Link,
    ) -> Flow {
        if host.mod_screen() != Some(MOD_ID) || self.screen() != Screen::Settings {
            return Flow::Continue;
        }
        match event.key {
            "key.keyboard.escape" => {
                // Let Horizon close the screen. The screen kind is cleared on
                // the next tick, and the picture reopens when V1 mode is on.
                Flow::Continue
            }
            "key.keyboard.up" => {
                self.move_selection(-1);
                Flow::Cancel
            }
            "key.keyboard.down" => {
                self.move_selection(1);
                Flow::Cancel
            }
            "key.keyboard.left" => {
                if self.selected() == 2 {
                    self.adjust_sensitivity(-1.0);
                }
                Flow::Cancel
            }
            "key.keyboard.right" => {
                if self.selected() == 2 {
                    self.adjust_sensitivity(1.0);
                }
                Flow::Cancel
            }
            "key.keyboard.enter" | "key.keyboard.space" => {
                self.activate(link);
                Flow::Cancel
            }
            _ => Flow::Continue,
        }
    }

    fn activate(&self, link: &Link) {
        match self.selected() {
            0 => {
                if !self.v1() && !matches!(link.shared().status(), LinkStatus::Connected { .. }) {
                    self.set_notice("ULTRAKILL is not connected, staying in Steve");
                    return;
                }
                self.toggle_v1();
            }
            1 => self.set_hud(!self.hud()),
            2 => self.adjust_sensitivity(1.0),
            3 => {
                self.toggle_camera();
            }
            _ => {}
        }
    }

    /// Draw the settings panel over the world.
    pub fn draw(&self, host: &dyn ClientHost, draw: &mut dyn DrawContext, snapshot: &Snapshot) {
        if host.mod_screen() != Some(MOD_ID) || self.screen() != Screen::Settings {
            return;
        }
        let size = draw.size();
        let width = (size[0] * 0.6).clamp(260.0, 560.0);
        let row_height = 18.0;
        let height = row_height * (ROWS as f32 + 3.0);
        let left = (size[0] - width) * 0.5;
        let top = (size[1] - height) * 0.5;
        draw.fill([left, top, width, height], 0xdd10_1010);
        draw.text(
            "ULTRAKILL-my-crafting",
            [left + 8.0, top + 6.0],
            0xffff_ffff,
            true,
        );
        let rows = [
            format!("V1 mode: {}", on_off(self.v1())),
            format!("HUD overlay: {}", on_off(self.hud())),
            format!("Look sensitivity: {:.2}", self.sensitivity()),
            format!(
                "Camera: {}",
                if self.camera_from_minecraft() {
                    "Minecraft"
                } else {
                    "ULTRAKILL"
                }
            ),
            format!("Frame transport: {}", transport(snapshot)),
            "Keys: F7 V1/Steve, F6 settings".to_string(),
            "Picture: 1024x576, upscaled".to_string(),
            format!("Link: {}", link_line(snapshot)),
        ];
        for (index, row) in rows.iter().enumerate() {
            let y = top + row_height * (index as f32 + 1.5);
            let selected = index == self.selected();
            if selected {
                draw.fill([left + 4.0, y - 2.0, width - 8.0, row_height], 0x44ff_ffff);
            }
            let marker = if selected { "> " } else { "  " };
            let color = if index < 4 { 0xffff_ffff } else { 0xffb0_b0b0 };
            draw.text(&format!("{marker}{row}"), [left + 8.0, y], color, true);
        }
        draw.text(
            "Up/Down select  Left/Right change  Enter toggle  Escape close",
            [left + 8.0, top + height - row_height],
            0xffb0_b0b0,
            true,
        );
        if let Some(notice) = self.notice() {
            draw.text(
                &notice,
                [left + 8.0, top + height - row_height * 2.0],
                0xffff_8000,
                true,
            );
        }
    }
}

fn on_off(value: bool) -> &'static str {
    if value { "on" } else { "off" }
}

fn transport(snapshot: &Snapshot) -> String {
    match &snapshot.status {
        LinkStatus::Connected { transport, .. } => format!("{transport:?} (connected)"),
        _ => "auto (shm, tcp fallback)".into(),
    }
}

fn link_line(snapshot: &Snapshot) -> String {
    snapshot
        .status_summary()
        .unwrap_or_else(|| "ready".to_string())
}

/// Map the settings mode to the wire mode.
pub fn mode(settings: &Settings) -> WorldMode {
    if settings.v1() {
        WorldMode::V1
    } else {
        WorldMode::Steve
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn toggles_and_clamps_sensitivity() {
        let settings = Settings::default();
        assert!(!settings.v1());
        assert!(settings.toggle_v1());
        assert!(!settings.toggle_v1());
        assert!(settings.hud());
        settings.set_hud(false);
        assert!(!settings.hud());
        assert_eq!(settings.sensitivity(), DEFAULT_SENSITIVITY);
        for _ in 0..100 {
            settings.adjust_sensitivity(1.0);
        }
        assert_eq!(settings.sensitivity(), MAX_SENSITIVITY);
        for _ in 0..100 {
            settings.adjust_sensitivity(-1.0);
        }
        assert_eq!(settings.sensitivity(), MIN_SENSITIVITY);
    }

    #[test]
    fn selection_wraps() {
        let settings = Settings::default();
        settings.move_selection(-1);
        assert_eq!(settings.selected(), ROWS - 1);
        settings.move_selection(1);
        assert_eq!(settings.selected(), 0);
    }

    #[test]
    fn screen_codes_round_trip() {
        for screen in [Screen::None, Screen::Picture, Screen::Settings] {
            assert_eq!(Screen::from_code(screen.code()), screen);
        }
    }

    #[test]
    fn mode_follows_v1() {
        let settings = Settings::default();
        assert_eq!(mode(&settings), WorldMode::Steve);
        settings.set_v1(true);
        assert_eq!(mode(&settings), WorldMode::V1);
    }
}
