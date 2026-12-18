// SPDX-License-Identifier: MIT
//! The link status line drawn in `gui_render_post`.
//!
//! ULTRAKILL's own HUD is captured into the picture, so this overlay does not
//! mirror health, stamina, weapon, parry, notices or the crosshair. It keeps
//! only our own link diagnostics, which ULTRAKILL cannot draw.

use mod_api::{ClientHost, DrawContext};
use ukmc_protocol::message::WorldMode;

use crate::link::Shared;

const WHITE: u32 = 0xffff_ffff;
const PANEL: u32 = 0x9900_0000;

#[derive(Default)]
pub struct Overlay;

impl Overlay {
    /// Draw the link status line, if any, for the current snapshot.
    pub fn draw(
        &self,
        host: &dyn ClientHost,
        draw: &mut dyn DrawContext,
        shared: &Shared,
        mode: WorldMode,
    ) {
        let size = draw.size();
        if size[0] < 1.0 || size[1] < 1.0 {
            return;
        }
        let on_our_screen = host.mod_screen() == Some(crate::MOD_ID);
        if !host.playing() && !on_our_screen {
            return;
        }
        if mode != WorldMode::V1 {
            return;
        }
        let layout = Layout::new(size);
        let snapshot = shared.snapshot();
        if snapshot.status_summary().is_some() {
            status(draw, layout, &snapshot);
        }
    }
}

fn status(draw: &mut dyn DrawContext, layout: Layout, snapshot: &crate::link::Snapshot) {
    let Some(line) = snapshot.status_summary() else {
        return;
    };
    let width = draw.text_width(&line).min(layout.size[0] * 0.9);
    let rect = [layout.gap, layout.gap, width, layout.unit * 10.0];
    draw.fill(rect, PANEL);
    let _ = draw.push_clip(rect);
    draw.text(
        &line,
        [rect[0] + layout.gap * 0.5, rect[1] + layout.gap * 0.5],
        WHITE,
        true,
    );
    let _ = draw.pop_clip();
}

/// Positions in GUI pixels, derived from the drawable size so the line keeps
/// its share of the window at every resolution and GUI scale.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Layout {
    pub size: [f32; 2],
    pub unit: f32,
    pub gap: f32,
}

impl Layout {
    pub fn new(size: [f32; 2]) -> Self {
        let width = size[0].max(1.0);
        let height = size[1].max(1.0);
        let unit = (width.min(height) / 360.0).clamp(1.0, 4.0);
        Self {
            size: [width, height],
            unit,
            gap: unit * 2.0,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn layout_follows_the_drawable_size() {
        for size in [
            [427.0, 240.0],
            [640.0, 360.0],
            [1280.0, 720.0],
            [2560.0, 1440.0],
        ] {
            let layout = Layout::new(size);
            assert_eq!(layout.size, size);
            assert!(layout.gap >= 2.0);
            assert!(layout.unit <= 4.0);
        }
    }

    #[test]
    fn unit_stays_inside_its_clamp() {
        assert_eq!(Layout::new([100.0, 100.0]).unit, 1.0);
        assert_eq!(Layout::new([8000.0, 8000.0]).unit, 4.0);
    }
}
