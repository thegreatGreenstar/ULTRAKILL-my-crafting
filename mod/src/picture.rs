// SPDX-License-Identifier: MIT
//! The V1 picture: one 1024x576 dynamic texture uploaded from the newest link
//! frame, drawn with its alpha over the Minecraft world in `gui_render_post`
//! and on the optional full-window picture screen. The size route is (a) from
//! `docs/direction.md`: render
//! at a 1024-pixel longest side and upscale in `sprite`, because one RGBA frame
//! is 2.36 MB inside the 4 MiB budget and a 1024x576 update measured 50 to 60
//! microseconds in the Horizon texture probe.

use std::sync::atomic::{AtomicBool, Ordering};

use mod_api::{ClientHost, DrawContext, Identifier};
use ukmc_protocol::message::WorldMode;

use crate::MOD_ID;
use crate::frame::Frame;
use crate::link::{FRAME_HEIGHT, FRAME_WIDTH, TARGET};
use crate::settings::{Screen, Settings, mode};

/// The dynamic texture name, in the short form `sprite` resolves.
const TEXTURE: &str = "ukmc_horizon:frame";

#[derive(Default)]
pub struct Picture {
    created: AtomicBool,
    create_failed: AtomicBool,
    update_failed: AtomicBool,
    drew: AtomicBool,
}

impl Picture {
    /// Upload a new frame and keep the picture screen in step with the mode.
    /// Called from `client_tick_post`, the only hook with `&mut ClientHost`.
    pub fn tick(
        &self,
        host: &mut dyn ClientHost,
        settings: &Settings,
        frame: Option<Frame>,
        _open_allowed: bool,
    ) {
        let mode = mode(settings);
        let screen = settings.screen();
        if !host.playing() && host.mod_screen() != Some(MOD_ID) {
            return;
        }
        // The Minecraft world stays the play surface in V1 mode, as upstream
        // keeps Minecraft's picture and composites V1's view into it. The
        // full-window picture screen is not opened automatically; the HUD
        // draws over the world instead.
        if mode != WorldMode::V1 && host.mod_screen() == Some(MOD_ID) && screen == Screen::Picture {
            let _ = host.mod_screen_grab_pointer(MOD_ID, false);
            host.mod_screen_close(MOD_ID);
            settings.set_screen(Screen::None);
            log::info!(target: TARGET, "picture screen closed for Steve mode");
        }
        if let Some(frame) = frame {
            self.upload(host, frame);
        }
    }

    /// Upload a freshly received viewmodel frame from `render_frame_pre`.
    pub fn upload_frame(&self, host: &mut dyn ClientHost, frame: Frame) {
        self.upload(host, frame);
    }

    fn upload(&self, host: &mut dyn ClientHost, frame: Frame) {
        let id = Identifier::parse(TEXTURE).expect("the picture texture id is valid");
        if !self.created.load(Ordering::Acquire) {
            match host.create_dynamic_texture(&id, frame.width, frame.height, &frame.rgba) {
                Ok(()) => {
                    self.created.store(true, Ordering::Release);
                    log::info!(target: TARGET,
                        "picture texture created {}x{} from frame {}",
                        frame.width, frame.height, frame.id
                    );
                }
                Err(error) => {
                    if !self.create_failed.swap(true, Ordering::AcqRel) {
                        log::warn!(target: TARGET, "picture texture create failed: {error}");
                    }
                }
            }
            return;
        }
        match host.update_dynamic_texture(&id, frame.width, frame.height, &frame.rgba) {
            Ok(()) => {
                self.update_failed.store(false, Ordering::Release);
            }
            Err(error) => {
                if !self.update_failed.swap(true, Ordering::AcqRel) {
                    log::warn!(target: TARGET, "picture texture update failed: {error}; recreating");
                }
                let _ = host.free_dynamic_texture(&id);
                self.created.store(false, Ordering::Release);
            }
        }
    }

    /// Draw the V1 weapon and arms over the world, with the frame's alpha.
    /// Called from `gui_render_post`, before the HUD.
    pub fn draw_overlay(
        &self,
        host: &dyn ClientHost,
        draw: &mut dyn DrawContext,
        settings: &Settings,
    ) {
        if mode(settings) != WorldMode::V1 || !host.playing() {
            return;
        }
        if !self.created.load(Ordering::Acquire) {
            return;
        }
        let size = draw.size();
        if size[0] < 1.0 || size[1] < 1.0 {
            return;
        }
        let dst = fit_16_9(size);
        let _ = draw.sprite(
            TEXTURE,
            [0.0, 0.0, FRAME_WIDTH as f32, FRAME_HEIGHT as f32],
            dst,
            None,
        );
    }

    /// Draw the picture on our own mod screen only.
    pub fn draw(&self, host: &dyn ClientHost, draw: &mut dyn DrawContext, settings: &Settings) {
        if host.mod_screen() != Some(MOD_ID) || settings.screen() != Screen::Picture {
            return;
        }
        let size = draw.size();
        draw.fill([0.0, 0.0, size[0], size[1]], 0xff000000);
        if !self.created.load(Ordering::Acquire) {
            return;
        }
        let dst = fit_16_9(size);
        let drawn = draw.sprite(
            TEXTURE,
            [0.0, 0.0, FRAME_WIDTH as f32, FRAME_HEIGHT as f32],
            dst,
            None,
        );
        if !self.drew.swap(true, Ordering::AcqRel) {
            log::info!(target: TARGET,
                "picture drawn at [{:.1},{:.1},{:.1},{:.1}] in a {}x{} drawable: {drawn}",
                dst[0], dst[1], dst[2], dst[3], size[0], size[1]
            );
        }
    }

    /// Cancel the world while the picture screen is open.
    /// Free the texture and close the screen on shutdown.
    pub fn stop(&self, host: &mut dyn ClientHost) {
        if host.mod_screen() == Some(MOD_ID) {
            let _ = host.mod_screen_grab_pointer(MOD_ID, false);
            host.mod_screen_close(MOD_ID);
        }
        if self.created.swap(false, Ordering::AcqRel)
            && let Ok(id) = Identifier::parse(TEXTURE)
        {
            let _ = host.free_dynamic_texture(&id);
        }
    }
}

/// The largest 16:9 rectangle centred in `size`, in GUI pixels.
fn fit_16_9(size: [f32; 2]) -> [f32; 4] {
    let width = size[0].max(0.0);
    let height = size[1].max(0.0);
    let target = FRAME_WIDTH as f32 / FRAME_HEIGHT as f32;
    let (w, h) = if width / height.max(1.0) > target {
        (height * target, height)
    } else {
        (width, width / target)
    };
    [(width - w) * 0.5, (height - h) * 0.5, w, h]
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fits_16_9_inside_any_window() {
        let rect = fit_16_9([1920.0, 1080.0]);
        assert_eq!(rect, [0.0, 0.0, 1920.0, 1080.0]);
        let rect = fit_16_9([1000.0, 1000.0]);
        assert!((rect[2] - 1000.0).abs() < 0.01);
        assert!((rect[3] - 562.5).abs() < 0.01);
        assert!((rect[1] - (1000.0 - 562.5) / 2.0).abs() < 0.01);
        let rect = fit_16_9([2000.0, 500.0]);
        assert!((rect[2] - 888.888_9).abs() < 0.01);
        assert!((rect[3] - 500.0).abs() < 0.01);
        assert!((rect[0] - (2000.0 - 888.888_9) / 2.0).abs() < 0.01);
    }

    #[test]
    fn degenerate_size_does_not_panic() {
        let rect = fit_16_9([0.0, 0.0]);
        assert_eq!(rect, [0.0, 0.0, 0.0, 0.0]);
    }
}
