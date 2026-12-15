// SPDX-License-Identifier: MIT
//! Dynamic texture upload, limit, draw route and frame cost probe.
//!
//! Every step prints one `TEXTURE_PROBE` line to stderr, which the game log keeps.
//! A route line says whether the draw call returned a sprite (`true`) or not
//! (`false`), and a limit line prints the budget the host reports at that point.
//! A failure is printed with its error, never swallowed.
//!
//! The probe needs a world: dynamic textures and mod screens are `WorldOnly`.
//! It creates one small image and draws it in `gui_render_post`, then in a screen
//! opened with `mod_screen_open` and drawn in `screen_render_post` while
//! `render_frame` cancels the world to `gui_only`. Every other draw hook that
//! receives a texture-capable context is exercised when it fires.

use mod_api::{
    BlockScreenEffect, BlockScreenEffectDrawEvent, ClientHost, DrawContext, DynamicTextureError,
    Flow, Identifier,
};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::time::Instant;

/// The mod id, the namespace of the probe image and the name of the mod screen.
const MOD_ID: &str = "ukmc_runtime_probe";
/// The short form of the image id: `DrawContext::sprite` finds this form.
const IMAGE: &str = "ukmc_runtime_probe:probe";
const WIDTH: u32 = 64;
const HEIGHT: u32 = 64;

/// Probe state shared by the hooks, which take `&self`.
#[derive(Default)]
pub struct TextureProbe {
    /// Ticks spent in a world, so loading and the title screen do not count.
    stage: AtomicU32,
    /// Total ticks, used only to space the log lines.
    tick: AtomicU64,
    limits_ran: AtomicBool,
    image_made: AtomicBool,
    gui_logged: AtomicBool,
    screen_logged: AtomicBool,
    screen_attempt_logged: AtomicBool,
    frame_cancel_logged: AtomicBool,
    camera_logged: AtomicBool,
}

impl TextureProbe {
    fn id(name: &str) -> Identifier {
        Identifier::parse(name).unwrap_or_else(|_| panic!("probe id {name} is invalid"))
    }

    /// A checkerboard with a blue gradient and a transparent corner, so the
    /// drawn image shows placement, scaling and alpha.
    fn pixels(width: u32, height: u32) -> Vec<u8> {
        let mut rgba = Vec::with_capacity(width as usize * height as usize * 4);
        for y in 0..height {
            for x in 0..width {
                let checker = (x / 8 + y / 8) % 2 == 0;
                let (red, green) = if checker { (255, 64) } else { (64, 255) };
                let blue = (x * 255 / width.max(1)) as u8;
                let alpha = if x < 8 && y < 8 { 0 } else { 255 };
                rgba.extend_from_slice(&[red, green, blue, alpha]);
            }
        }
        rgba
    }

    fn log_budget(host: &dyn ClientHost, label: &str) {
        match host.dynamic_texture_budget() {
            Ok(budget) => eprintln!(
                "TEXTURE_PROBE budget {label}: images={} bytes={}",
                budget.images, budget.bytes
            ),
            Err(error) => eprintln!("TEXTURE_PROBE budget {label}: FAIL {error}"),
        }
    }

    fn log_result(label: &str, result: Result<(), DynamicTextureError>) {
        match result {
            Ok(()) => eprintln!("TEXTURE_PROBE {label}: ok"),
            Err(error) => eprintln!("TEXTURE_PROBE {label}: FAIL {error}"),
        }
    }

    fn timed(label: &str, work: impl FnOnce() -> Result<(), DynamicTextureError>) {
        let start = Instant::now();
        let result = work();
        let micros = start.elapsed().as_micros();
        match result {
            Ok(()) => eprintln!("TEXTURE_PROBE {label}: ok in {micros} us"),
            Err(error) => {
                eprintln!("TEXTURE_PROBE {label}: FAIL {error} after {micros} us")
            }
        }
    }

    /// One tick in a world: create the image, measure the limits once, then open
    /// the mod screen after a few frames so the first route runs alone.
    pub fn tick(&self, host: &mut dyn ClientHost) {
        let tick = self.tick.fetch_add(1, Ordering::SeqCst);
        if !host.playing() {
            return;
        }
        let stage = self.stage.fetch_add(1, Ordering::SeqCst);

        if stage == 0 {
            let started = Instant::now();
            let created = host.create_dynamic_texture(
                &Self::id(IMAGE),
                WIDTH,
                HEIGHT,
                &Self::pixels(WIDTH, HEIGHT),
            );
            Self::log_result("create probe image 64x64", created);
            self.image_made.store(created.is_ok(), Ordering::SeqCst);
            eprintln!(
                "TEXTURE_PROBE create probe image took {} us",
                started.elapsed().as_micros()
            );
            Self::log_budget(host, "after probe image");
        }

        if stage == 2 && !self.limits_ran.swap(true, Ordering::SeqCst) {
            self.run_limits(host);
        }

        if stage >= 10 && stage.is_multiple_of(20) {
            let opened = host.mod_screen_open(MOD_ID);
            if opened || !self.screen_attempt_logged.swap(true, Ordering::SeqCst) {
                eprintln!("TEXTURE_PROBE mod_screen_open({MOD_ID}) at tick {tick}: {opened}");
            }
        }
    }

    /// Every limit and refusal the API documents, measured instead of assumed.
    ///
    /// `TEXTURE_PROBE_SCENARIO=slots` measures the page's slot cap alone, on a
    /// fresh page; the default measures the byte and image budgets, then
    /// recreates the probe image for the draw routes.
    fn run_limits(&self, host: &mut dyn ClientHost) {
        let scenario = std::env::var("TEXTURE_PROBE_SCENARIO").unwrap_or_else(|_| "all".to_owned());
        eprintln!("TEXTURE_PROBE limits start scenario={scenario}");
        if scenario == "draw" {
            eprintln!("TEXTURE_PROBE limits skipped for the draw run");
            return;
        }
        Self::log_budget(host, "start");

        // Refusals that need an existing image: the probe image from the first tick.
        Self::log_result(
            "create the same id again (expect NameTaken)",
            host.create_dynamic_texture(
                &Self::id(IMAGE),
                WIDTH,
                HEIGHT,
                &Self::pixels(WIDTH, HEIGHT),
            ),
        );
        Self::log_result(
            "create in minecraft namespace (expect NotOwned)",
            host.create_dynamic_texture(&Self::id("minecraft:probe"), 1, 1, &[0, 0, 0, 255]),
        );
        Self::log_result(
            "create with short pixels (expect BadSize)",
            host.create_dynamic_texture(&Self::id("ukmc_runtime_probe:bad-size"), 2, 2, &[0; 3]),
        );
        Self::log_result(
            "create with a zero side (expect BadSize)",
            host.create_dynamic_texture(&Self::id("ukmc_runtime_probe:zero"), 0, 0, &[]),
        );
        Self::log_result(
            "create 1025 pixels wide (expect TooLarge)",
            host.create_dynamic_texture(
                &Self::id("ukmc_runtime_probe:too-large"),
                1025,
                1,
                &Self::pixels(1025, 1),
            ),
        );
        Self::log_result(
            "update an unknown id (expect Unknown)",
            host.update_dynamic_texture(
                &Self::id("ukmc_runtime_probe:missing"),
                1,
                1,
                &[0, 0, 0, 255],
            ),
        );
        Self::log_result(
            "free an unknown id (expect Unknown)",
            host.free_dynamic_texture(&Self::id("ukmc_runtime_probe:missing")),
        );
        Self::log_result(
            "free the probe image",
            host.free_dynamic_texture(&Self::id(IMAGE)),
        );
        Self::log_budget(host, "with no images held");

        if scenario == "slots" {
            self.run_slots(host);
        } else {
            self.run_bytes(host);
            self.run_images(host);
        }

        let recreated = host.create_dynamic_texture(
            &Self::id(IMAGE),
            WIDTH,
            HEIGHT,
            &Self::pixels(WIDTH, HEIGHT),
        );
        Self::log_result("create the probe image again 64x64", recreated);
        self.image_made.store(recreated.is_ok(), Ordering::SeqCst);
        Self::log_budget(host, "end");
        eprintln!("TEXTURE_PROBE limits done");
    }

    /// The byte budget and the cost of an upload, on a page with no images held.
    fn run_bytes(&self, host: &mut dyn ClientHost) {
        let full = Self::id("ukmc_runtime_probe:full");
        let full_pixels = Self::pixels(1024, 1024);
        Self::timed("create 1024x1024, the whole 4 MiB budget", || {
            host.create_dynamic_texture(&full, 1024, 1024, &full_pixels)
        });
        Self::log_budget(host, "after 1024x1024");
        Self::log_result(
            "create 1x1 over the byte budget (expect OverBudget)",
            host.create_dynamic_texture(
                &Self::id("ukmc_runtime_probe:over"),
                1,
                1,
                &[1, 2, 3, 255],
            ),
        );
        Self::log_result(
            "update to 1025x1 (expect TooLarge)",
            host.update_dynamic_texture(&full, 1025, 1, &Self::pixels(1025, 1)),
        );
        Self::timed("update 1024x1024 in place", || {
            host.update_dynamic_texture(&full, 1024, 1024, &full_pixels)
        });

        let frame = Self::pixels(1024, 576);
        Self::timed("update 1024x576, a 16:9 frame", || {
            host.update_dynamic_texture(&full, 1024, 576, &frame)
        });
        let mut samples = Vec::new();
        for _ in 0..5 {
            let start = Instant::now();
            match host.update_dynamic_texture(&full, 1024, 576, &frame) {
                Ok(()) => samples.push(start.elapsed().as_micros()),
                Err(error) => {
                    eprintln!("TEXTURE_PROBE repeat update 1024x576: FAIL {error}");
                    break;
                }
            }
        }
        eprintln!("TEXTURE_PROBE update 1024x576 samples us: {samples:?}");
        Self::log_budget(host, "after resize to 1024x576");
        Self::log_result("free the 4 MiB image", host.free_dynamic_texture(&full));
        Self::log_budget(host, "after free");
    }

    /// The image count, with 1x1 images that fit the page easily.
    fn run_images(&self, host: &mut dyn ClientHost) {
        let mut made = 0u32;
        let mut image_error = None;
        for index in 0..1025u32 {
            let name = format!("ukmc_runtime_probe:many/{index}");
            match host.create_dynamic_texture(&Self::id(&name), 1, 1, &[255, 0, 255, 255]) {
                Ok(()) => made += 1,
                Err(error) => {
                    image_error = Some(error);
                    break;
                }
            }
        }
        eprintln!("TEXTURE_PROBE image cap: created={made} next={image_error:?}");
        Self::log_budget(host, "at the image cap");
        for index in 0..made {
            let _ =
                host.free_dynamic_texture(&Self::id(&format!("ukmc_runtime_probe:many/{index}")));
        }
        Self::log_budget(host, "after freeing the 1x1 images");
    }

    /// The page's slot cap: a 1x1024 strip is 4 KiB of pixels, so the 4 MiB
    /// budget allows 1024 of them, but the 1056x1056 half-page holds far fewer.
    fn run_slots(&self, host: &mut dyn ClientHost) {
        let strip = Self::pixels(1, 1024);
        let mut strips = 0u32;
        let mut slot_error = None;
        for index in 0..1100u32 {
            let name = format!("ukmc_runtime_probe:strip/{index}");
            match host.create_dynamic_texture(&Self::id(&name), 1, 1024, &strip) {
                Ok(()) => strips += 1,
                Err(error) => {
                    slot_error = Some(error);
                    break;
                }
            }
        }
        eprintln!("TEXTURE_PROBE slot cap: created={strips} next={slot_error:?}");
        Self::log_budget(host, "at the slot cap");
        for index in 0..strips {
            let _ =
                host.free_dynamic_texture(&Self::id(&format!("ukmc_runtime_probe:strip/{index}")));
        }
        Self::log_budget(host, "after freeing the strips");
    }

    /// The HUD overlay route.
    pub fn gui(&self, _host: &dyn ClientHost, batch: &mut dyn DrawContext) {
        if !self.image_made.load(Ordering::SeqCst) {
            return;
        }
        let start = Instant::now();
        let drawn = batch.sprite(
            IMAGE,
            [0.0, 0.0, WIDTH as f32, HEIGHT as f32],
            [8.0, 8.0, 128.0, 128.0],
            None,
        );
        let micros = start.elapsed().as_micros();
        if !self.gui_logged.swap(true, Ordering::SeqCst) {
            eprintln!("TEXTURE_PROBE gui_render_post sprite: {drawn} in {micros} us");
        }
    }

    /// The mod screen route: only draws while our own screen is the open one.
    pub fn screen(&self, host: &dyn ClientHost, draw: &mut dyn DrawContext) {
        if host.mod_screen() != Some(MOD_ID) {
            return;
        }
        let [width, height] = draw.size();
        draw.fill([0.0, 0.0, width, height], 0x40000000);
        let drawn = draw.sprite(
            IMAGE,
            [0.0, 0.0, WIDTH as f32, HEIGHT as f32],
            [width * 0.5 - 64.0, 8.0, 128.0, 128.0],
            None,
        );
        if !self.screen_logged.swap(true, Ordering::SeqCst) {
            eprintln!("TEXTURE_PROBE screen_render_post sprite: {drawn}");
        }
    }

    /// The `render_frame` cancel to `gui_only` while the mod screen is open.
    pub fn frame(&self, host: &dyn ClientHost) -> Flow {
        if host.mod_screen() == Some(MOD_ID) {
            if !self.frame_cancel_logged.swap(true, Ordering::SeqCst) {
                eprintln!(
                    "TEXTURE_PROBE render_frame: cancel to gui_only while the mod screen is open"
                );
            }
            Flow::Cancel
        } else {
            Flow::Continue
        }
    }

    /// The camera-space route. It only fires for fire, water or a block effect,
    /// so this logs whether it fired and whether the dynamic texture resolved.
    pub fn block_effect(&self, _host: &dyn ClientHost, event: &mut BlockScreenEffectDrawEvent<'_>) {
        if !self.image_made.load(Ordering::SeqCst) {
            return;
        }
        let drawn = event.draw.sprite(
            IMAGE,
            [
                [-0.5, -0.5, -0.5],
                [0.5, -0.5, -0.5],
                [0.5, 0.5, -0.5],
                [-0.5, 0.5, -0.5],
            ],
            [[0.0, 1.0], [1.0, 1.0], [1.0, 0.0], [0.0, 0.0]],
            0xffffffff,
        );
        let effect = match &event.effect {
            BlockScreenEffect::Fire => "fire",
            BlockScreenEffect::Block => "block",
            BlockScreenEffect::Water => "water",
        };
        if !self.camera_logged.swap(true, Ordering::SeqCst) {
            eprintln!(
                "TEXTURE_PROBE CameraDrawContext::sprite in block_screen_effect_draw ({effect}): {drawn}"
            );
        }
    }
}
