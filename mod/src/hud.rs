// SPDX-License-Identifier: MIT
//! The V1 HUD drawn over the world and over the picture screen in
//! `gui_render_post`: health, weapon and ammo, style rank and meter, crosshair,
//! parry warning and notices. Every text sits on a translucent dark panel with
//! a shadow, so it stays readable over dark and bright backgrounds.
//!
//! Text is measured with `DrawContext::text_width` and clipped to its panel,
//! so a long weapon or notice line never leaves the window.

use mod_api::{ClientHost, DrawContext};
use ukmc_protocol::message::{Hud, WorldMode};

use crate::MOD_ID;
use crate::link::Shared;

const WHITE: u32 = 0xffff_ffff;
const PANEL: u32 = 0x9900_0000;
const HEALTH: u32 = 0xffff_3b30;
const HEALTH_BACK: u32 = 0x6600_0000;
const HARD_DAMAGE: u32 = 0xff7a_1f1f;
const STAMINA: u32 = 0xff38_d430;
const STYLE: u32 = 0xffff_c400;
const PARRY: u32 = 0xffff_e000;
const NOTICE: u32 = 0xffff_ffff;

#[derive(Default)]
pub struct Overlay;

impl Overlay {
    /// Draw the overlay for the latest accepted `hud` snapshot.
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
        let on_our_screen = host.mod_screen() == Some(MOD_ID);
        if !host.playing() && !on_our_screen {
            return;
        }
        if mode != WorldMode::V1 {
            return;
        }
        let layout = Layout::new(size);
        let snapshot = shared.snapshot();
        crosshair(draw, layout);
        if let Some(hud) = &snapshot.hud
            && hud.visible
        {
            health(draw, layout, hud);
            stamina(draw, layout, hud);
            style(draw, layout, hud);
            weapon(draw, layout, hud);
            parry(draw, layout, hud);
            notice(draw, layout, hud);
        }
        if snapshot.status_summary().is_some() {
            status(draw, layout, &snapshot);
        }
    }
}

fn panel(draw: &mut dyn DrawContext, rect: [f32; 4]) {
    draw.fill(rect, PANEL);
}

fn health(draw: &mut dyn DrawContext, layout: Layout, hud: &Hud) {
    let rect = layout.health;
    panel(
        draw,
        [rect[0] - 2.0, rect[1] - 2.0, rect[2] + 4.0, rect[3] + 4.0],
    );
    draw.fill(rect, HEALTH_BACK);
    let fraction = if hud.max_health > 0.0 {
        (hud.health / hud.max_health).clamp(0.0, 1.0)
    } else {
        0.0
    };
    draw.fill([rect[0], rect[1], rect[2] * fraction, rect[3]], HEALTH);
    if let Some(locked) = locked_rect(rect, hud.hard_damage.unwrap_or(0.0), hud.max_health) {
        draw.fill(locked, HARD_DAMAGE);
    }
    let text = format!("{:.0}", hud.health.max(0.0));
    draw.text(
        &text,
        [rect[0] + rect[2] + layout.gap, rect[1]],
        WHITE,
        true,
    );
}

fn stamina(draw: &mut dyn DrawContext, layout: Layout, hud: &Hud) {
    let Some(stamina) = hud.stamina else {
        return;
    };
    let rect = layout.stamina;
    panel(
        draw,
        [rect[0] - 2.0, rect[1] - 2.0, rect[2] + 4.0, rect[3] + 4.0],
    );
    draw.fill(rect, HEALTH_BACK);
    draw.fill(filled(rect, stamina), STAMINA);
}

/// The part of the health bar locked by hard damage, or `None` when nothing
/// is locked.
fn locked_rect(rect: [f32; 4], hard_damage: f32, max_health: f32) -> Option<[f32; 4]> {
    if max_health <= 0.0 || hard_damage <= 0.0 {
        return None;
    }
    let fraction = (hard_damage / max_health).clamp(0.0, 1.0);
    if fraction <= 0.0 {
        return None;
    }
    Some([
        rect[0] + rect[2] * (1.0 - fraction),
        rect[1],
        rect[2] * fraction,
        rect[3],
    ])
}

fn filled(rect: [f32; 4], fraction: f32) -> [f32; 4] {
    [
        rect[0],
        rect[1],
        rect[2] * fraction.clamp(0.0, 1.0),
        rect[3],
    ]
}

fn style(draw: &mut dyn DrawContext, layout: Layout, hud: &Hud) {
    let rect = layout.style;
    panel(draw, rect);
    let rank = if hud.style.rank.is_empty() {
        "-"
    } else {
        hud.style.rank.as_str()
    };
    draw.text(
        rank,
        [rect[0] + layout.gap, rect[1] + layout.gap * 0.5],
        STYLE,
        true,
    );
    let meter = [
        rect[0] + rect[2] * 0.4,
        rect[1] + layout.gap * 0.8,
        rect[2] * 0.55,
        (rect[3] * 0.28).max(3.0),
    ];
    draw.fill(meter, HEALTH_BACK);
    draw.fill(
        [
            meter[0],
            meter[1],
            meter[2] * hud.style.meter.clamp(0.0, 1.0),
            meter[3],
        ],
        STYLE,
    );
    draw.text(
        &hud.style.score.to_string(),
        [rect[0] + layout.gap, rect[1] + rect[3] * 0.5],
        WHITE,
        true,
    );
}

fn weapon(draw: &mut dyn DrawContext, layout: Layout, hud: &Hud) {
    let rect = layout.weapon;
    panel(draw, rect);
    let _ = draw.push_clip(rect);
    let flags = format!(
        "{}{}",
        hud.weapon.variation,
        if hud.weapon.alt { " alt" } else { "" }
    );
    let flags = flags.trim();
    let inner = (rect[2] - layout.gap * 2.0).max(0.0);
    let flags_room = if flags.is_empty() {
        0.0
    } else {
        draw.text_width(flags) + layout.gap
    };
    let name = if hud.weapon.name.is_empty() {
        format!("Slot {}", hud.weapon.slot)
    } else {
        hud.weapon.name.clone()
    };
    let name = fit_text(&name, inner - flags_room, |text| draw.text_width(text));
    draw.text(
        &name,
        [rect[0] + layout.gap, rect[1] + layout.gap * 0.5],
        WHITE,
        true,
    );
    let ammo = ammo_label(hud.weapon.ammo, hud.weapon.max_ammo);
    draw.text(
        &ammo,
        [rect[0] + layout.gap, rect[1] + rect[3] * 0.5],
        STYLE,
        true,
    );
    if !flags.is_empty() {
        draw.text(
            flags,
            [
                (rect[0] + rect[2] - layout.gap - draw.text_width(flags)).max(rect[0] + layout.gap),
                rect[1] + rect[3] * 0.5,
            ],
            WHITE,
            true,
        );
    }

    let _ = draw.pop_clip();
}

/// Cut `text` to what fits `room` under `measure`, so it never leaves its panel.
fn fit_text(text: &str, room: f32, measure: impl Fn(&str) -> f32) -> String {
    if measure(text) <= room {
        return text.to_string();
    }

    let mut out = String::new();
    for ch in text.chars() {
        let mut candidate = out.clone();
        candidate.push(ch);
        if measure(&candidate) > room {
            break;
        }

        out = candidate;
    }

    out
}

/// The weapon's ammo line. A negative ammo means the game has no generic
/// count for this weapon, so nothing is shown instead of a made-up label.
fn ammo_label(ammo: i32, max_ammo: i32) -> String {
    if ammo < 0 {
        String::new()
    } else if max_ammo > 0 {
        format!("{ammo}/{max_ammo}")
    } else {
        ammo.to_string()
    }
}

fn parry(draw: &mut dyn DrawContext, layout: Layout, hud: &Hud) {
    if !hud.parry.warning {
        return;
    }
    let centre = layout.center;
    let width = layout.unit * 20.0;
    let height = layout.unit * 4.0;
    let rect = [
        centre[0] - width * 0.5,
        centre[1] - height * 6.0,
        width,
        height,
    ];
    draw.fill(rect, PARRY);
    draw.text(
        &format!("PARRY {}", hud.parry.window_ms),
        [rect[0] + layout.gap, rect[1] + layout.gap * 0.25],
        0xff00_0000,
        false,
    );
}

fn notice(draw: &mut dyn DrawContext, layout: Layout, hud: &Hud) {
    if hud.notice.text.is_empty() {
        return;
    }
    let width = draw.text_width(&hud.notice.text).min(layout.size[0] * 0.9);
    let rect = [
        (layout.size[0] - width) * 0.5,
        layout.size[1] * 0.72,
        width,
        layout.unit * 10.0,
    ];
    panel(draw, rect);
    let _ = draw.push_clip(rect);
    draw.text(
        &hud.notice.text,
        [rect[0] + layout.gap, rect[1] + layout.gap * 0.5],
        NOTICE,
        true,
    );
    let _ = draw.pop_clip();
}

fn crosshair(draw: &mut dyn DrawContext, layout: Layout) {
    let [cx, cy] = layout.center;
    let gap = layout.unit * 2.0;
    let length = layout.unit * 3.0;
    let thick = (layout.unit * 0.75).max(1.0);
    for (x, y, w, h) in [
        (cx - gap - length, cy - thick * 0.5, length, thick),
        (cx + gap, cy - thick * 0.5, length, thick),
        (cx - thick * 0.5, cy - gap - length, thick, length),
        (cx - thick * 0.5, cy + gap, thick, length),
    ] {
        draw.fill([x - 1.0, y - 1.0, w + 2.0, h + 2.0], 0xcc00_0000);
        draw.fill([x, y, w, h], WHITE);
    }
}

fn status(draw: &mut dyn DrawContext, layout: Layout, snapshot: &crate::link::Snapshot) {
    let Some(line) = snapshot.status_summary() else {
        return;
    };
    let width = draw.text_width(&line).min(layout.size[0] * 0.9);
    let rect = [layout.gap, layout.gap, width, layout.unit * 10.0];
    panel(draw, rect);
    let _ = draw.push_clip(rect);
    draw.text(
        &line,
        [rect[0] + layout.gap * 0.5, rect[1] + layout.gap * 0.5],
        WHITE,
        true,
    );
    let _ = draw.pop_clip();
}

/// Positions in GUI pixels, derived from the drawable size so the HUD keeps
/// its share of the window at every resolution and GUI scale.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Layout {
    pub size: [f32; 2],
    pub unit: f32,
    pub gap: f32,
    pub char_width: f32,
    pub health: [f32; 4],
    pub stamina: [f32; 4],
    pub style: [f32; 4],
    pub weapon: [f32; 4],
    pub center: [f32; 2],
}

impl Layout {
    pub fn new(size: [f32; 2]) -> Self {
        let width = size[0].max(1.0);
        let height = size[1].max(1.0);
        let unit = (width.min(height) / 360.0).clamp(1.0, 4.0);
        let gap = unit * 2.0;
        let margin = unit * 4.0;
        let health_max = width * 0.45;
        let health_min = (unit * 80.0).min(health_max);
        let health_width = (width * 0.32).clamp(health_min, health_max);
        let health = [
            margin,
            height - margin - unit * 8.0,
            health_width,
            unit * 8.0,
        ];
        Self {
            size: [width, height],
            unit,
            gap,
            char_width: unit * 6.0,
            health,
            stamina: [
                margin,
                health[1] - unit * 5.0 - gap,
                health_width * 0.8,
                unit * 4.0,
            ],
            style: [
                (width - margin - unit * 100.0).max(0.0),
                margin,
                unit * 100.0,
                unit * 26.0,
            ],
            weapon: [
                (width - margin - unit * 110.0).max(0.0),
                height - margin - unit * 26.0,
                unit * 110.0,
                unit * 22.0,
            ],
            center: [width * 0.5, height * 0.5],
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
            assert!(layout.health[0] >= 0.0);
            assert!(layout.health[1] >= 0.0);
            assert!(layout.health[0] + layout.health[2] <= size[0] + 0.01);
            assert!(layout.health[1] + layout.health[3] <= size[1] + 0.01);
            assert!(layout.stamina[0] + layout.stamina[2] <= size[0] + 0.01);
            assert!(layout.stamina[1] + layout.stamina[3] <= layout.health[1] + 0.01);
            assert!(layout.style[0] >= 0.0);
            assert!(layout.style[0] + layout.style[2] <= size[0] + 0.01);
            assert!(layout.weapon[0] >= 0.0);
            assert!(layout.weapon[0] + layout.weapon[2] <= size[0] + 0.01);
            assert!(layout.weapon[1] + layout.weapon[3] <= size[1] + 0.01);
            assert_eq!(layout.center, [size[0] * 0.5, size[1] * 0.5]);
        }
    }

    #[test]
    fn unit_stays_inside_its_clamp() {
        let small = Layout::new([100.0, 100.0]);
        assert_eq!(small.unit, 1.0);
        let huge = Layout::new([8000.0, 8000.0]);
        assert_eq!(huge.unit, 4.0);
    }

    #[test]
    fn bars_stay_inside_the_health_bar() {
        let rect = [10.0, 20.0, 200.0, 8.0];
        assert_eq!(filled(rect, 0.5), [10.0, 20.0, 100.0, 8.0]);
        assert_eq!(filled(rect, -1.0), [10.0, 20.0, 0.0, 8.0]);
        assert_eq!(filled(rect, 2.0), [10.0, 20.0, 200.0, 8.0]);
        assert_eq!(locked_rect(rect, 0.0, 100.0), None);
        let locked = locked_rect(rect, 25.0, 100.0).unwrap();
        assert!((locked[0] - 160.0).abs() < 0.01);
        assert!((locked[2] - 50.0).abs() < 0.01);
        assert_eq!(locked_rect(rect, 200.0, 100.0).unwrap(), rect);
        assert_eq!(locked_rect(rect, 10.0, 0.0), None);
    }

    #[test]
    fn long_weapon_names_are_cut_to_the_panel() {
        let measure = |text: &str| text.chars().count() as f32 * 6.0;
        assert_eq!(fit_text("abc", 30.0, measure), "abc");
        assert_eq!(
            fit_text("Railcannon Electric(Clone)", 30.0, measure),
            "Railc"
        );
        assert_eq!(fit_text("abc", 0.0, measure), "");
    }

    #[test]
    fn ammo_shows_only_a_real_count() {
        assert_eq!(ammo_label(6, 12), "6/12");
        assert_eq!(ammo_label(3, 0), "3");
        // Not applicable is blank, never a made-up "heat" label.
        assert_eq!(ammo_label(-1, -1), "");
    }
}
