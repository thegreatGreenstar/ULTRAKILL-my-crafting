// SPDX-License-Identifier: MIT
//! The Horizon half of ULTRAKILL-my-crafting.
//!
//! Horizon runs Minecraft natively on Linux; ULTRAKILL runs hidden beside it and
//! supplies V1's movement, weapons and HUD over the version 1 link in
//! `docs/protocol.md`. This crate owns the link, the V1 picture and HUD, input
//! capture and the V1/Steve switch. The ULTRAKILL side lives under `plugin/`.

mod dev;
mod frame;
mod hud;
mod input;
mod link;
mod picture;
mod puppet;
mod settings;
mod world;

use std::sync::atomic::{AtomicBool, AtomicU16, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use hud::Overlay;
use input::Input;
use link::{Link, LinkConfig, LinkStatus, TARGET};
use mod_api::{
    BlockChangedEvent, CameraPoseEvent, ClientHost, ClientSetupEvent, ClientStoppingEvent,
    ClientTickPostEvent, ComputeFovEvent, Flow, GuiRenderPostEvent, Hooks, HumanoidPart,
    InputKeyEvent, KeyAction, KeyMappingPreEvent, KeyRegistration, LevelHost, MouseButtonPreEvent,
    MouseScrollingEvent, MovementInputEvent, PlayerTurnEvent, Registrar, RegistrationContext,
    RenderFramePreEvent, RenderHandEvent, RenderPlayerPreEvent, ScreenKeyPressedPreEvent,
    ScreenMouseScrolledPreEvent, ScreenRenderPostEvent, ServerHost, ServerTickEvent, Text,
};
use picture::Picture;
use puppet::Puppet;
use settings::{Settings, mode};
use ukmc_protocol::message::{Focus, Message, Pause, SwitchReason, World, WorldClose, WorldMode};

/// The mod id: the owner of the key mappings, textures and mod screen.
pub const MOD_ID: &str = "ukmc_horizon";

/// The local pause state last sent, and whether one was sent yet.
static PAUSE: AtomicBool = AtomicBool::new(false);
static PAUSE_KNOWN: AtomicBool = AtomicBool::new(false);
/// Horizon's measured render rate (frames per second), 0 before the first window.
static RENDER_FPS: AtomicU16 = AtomicU16::new(0);

#[derive(Default)]
struct Mod {
    link: Link,
    picture: Picture,
    hud: Overlay,
    input: Input,
    puppet: Puppet,
    streamer: world::Streamer,
    settings: Arc<Settings>,
    last_status: Mutex<Option<LinkStatus>>,
    last_mode: Mutex<Option<bool>>,
    world: Mutex<WorldSync>,
    fps_meter: Mutex<FpsMeter>,
}

struct FpsMeter {
    window_start: Instant,
    frames: u32,
}

impl Default for FpsMeter {
    fn default() -> Self {
        Self {
            window_start: Instant::now(),
            frames: 0,
        }
    }
}

/// Horizon's last measured render rate, or `None` before the first 500 ms window.
pub(crate) fn measured_render_fps() -> Option<u16> {
    match RENDER_FPS.load(Ordering::Relaxed) {
        0 => None,
        fps => Some(fps),
    }
}

#[derive(Default)]
struct WorldSync {
    open: bool,
    id: u32,
    next_id: u32,
    dimension: String,
}

#[mod_api::horizon_mod]
impl Hooks for Mod {
    fn register(&self, registrar: &mut dyn Registrar, _: &RegistrationContext) {
        registrar.register_key_mapping(
            KeyRegistration::new("toggle_v1", "key.keyboard.f7")
                .label("Toggle V1 / Steve")
                .category("ULTRAKILL-my-crafting"),
        );
        registrar.register_key_mapping(
            KeyRegistration::new("open_settings", "key.keyboard.f6")
                .label("Open settings")
                .category("ULTRAKILL-my-crafting"),
        );
        registrar.register_key_mapping(
            KeyRegistration::new("whiplash", "key.keyboard.r")
                .label("Whiplash")
                .category("ULTRAKILL-my-crafting"),
        );
        registrar.register_key_mapping(
            KeyRegistration::new("punch_feedbacker", "key.keyboard.f")
                .label("Punch (Feedbacker)")
                .category("ULTRAKILL-my-crafting"),
        );
        registrar.register_key_mapping(
            KeyRegistration::new("punch_knuckleblaster", "key.keyboard.g")
                .label("Punch (Knuckleblaster)")
                .category("ULTRAKILL-my-crafting"),
        );
        registrar.register_key_mapping(
            KeyRegistration::new("arm_next", "key.keyboard.v")
                .label("Change arm")
                .category("ULTRAKILL-my-crafting"),
        );
    }

    fn client_setup(&self, _host: &mut dyn ClientHost, _: &mut ClientSetupEvent) {
        log::info!(target: TARGET, "ULTRAKILL-my-crafting starting");
        self.link.start(LinkConfig::default());
    }

    fn client_stopping(&self, host: &mut dyn ClientHost, _: &mut ClientStoppingEvent) {
        log::info!(target: TARGET, "ULTRAKILL-my-crafting stopping");
        self.picture.stop(host);
        self.link.stop();
    }

    fn client_tick_post(&self, host: &mut dyn ClientHost, _: &mut ClientTickPostEvent) {
        self.settings.tick(host);
        self.sync_world(host);
        self.streamer.client_tick(host, &self.link);
        dev::client_tick(&self.link, &self.settings);
        self.sync_mode();
        self.link.outbox().set_focus(Focus {
            focused: host.window_focused(),
            playing: input::play_surface(host.playing(), host.mod_screen() == Some(MOD_ID)),
        });
        // The pause state goes one way for now: ULTRAKILL can be paused from
        // here, but the API cannot force Minecraft to pause (no key or screen
        // injection), so the plugin's own pause is only recorded over there.
        let paused = host.is_paused();
        let known = PAUSE_KNOWN.swap(true, Ordering::AcqRel);
        let previous = PAUSE.swap(paused, Ordering::AcqRel);
        if !known || previous != paused {
            self.link.outbox().send(Message::Pause(Pause { paused }));
        }
        self.report_status(host);
        self.fallback_after_switch(host);
        self.input.tick(host, &self.link, &self.settings);
        self.puppet.client_tick(host, &self.link, &self.settings);
        self.picture.tick(
            host,
            &self.settings,
            None,
            !self.input.pending_inventory() && !self.settings.settings_requested(),
        );
    }

    /// Measure Horizon's render rate and upload the newest V1 viewmodel frame
    /// every render frame instead of waiting for the 20 Hz client tick.
    fn render_frame_pre(&self, host: &mut dyn ClientHost, _: &mut RenderFramePreEvent) {
        if let Ok(mut meter) = self.fps_meter.try_lock() {
            meter.frames += 1;
            let elapsed = meter.window_start.elapsed();
            if elapsed >= Duration::from_millis(500) {
                let fps = (f64::from(meter.frames) / elapsed.as_secs_f64())
                    .round()
                    .clamp(1.0, 1000.0) as u16;
                RENDER_FPS.store(fps, Ordering::Relaxed);
                meter.window_start = Instant::now();
                meter.frames = 0;
            }
        }
        if !self.settings.v1() {
            return;
        }
        if let Some(frame) = self.link.shared().take_frame() {
            self.picture.upload_frame(host, frame);
        }
    }

    fn server_tick(&self, host: &mut dyn ServerHost, _: &mut ServerTickEvent) {
        self.puppet.server_tick(host, &self.link, &self.settings);
        self.streamer.server_tick(host, &self.link);
    }

    /// A committed block change: resend its section on the next server tick.
    fn block_changed(&self, _level: &dyn LevelHost, event: &mut BlockChangedEvent) {
        self.streamer.block_changed(event.pos);
    }

    fn input_key(&self, host: &mut dyn ClientHost, event: &mut InputKeyEvent<'_>) {
        if event.action == KeyAction::Press {
            match event.key {
                "key.keyboard.f7" => {
                    self.toggle_v1(host);
                    return;
                }
                "key.keyboard.f6" => {
                    self.settings.toggle_settings_request();
                    return;
                }
                _ => {}
            }
        }
        self.input
            .input_key(host, event, &self.settings, &self.link);
    }

    fn key_mapping_pre(
        &self,
        _host: &mut dyn ClientHost,
        event: &mut KeyMappingPreEvent<'_>,
    ) -> Flow {
        self.input
            .key_mapping_pre(event, &self.settings, &self.link)
    }

    fn mouse_button_pre(&self, host: &mut dyn ClientHost, event: &mut MouseButtonPreEvent) -> Flow {
        self.input
            .mouse_button_pre(host, event, &self.settings, &self.link)
    }

    fn mouse_scrolling(&self, _host: &mut dyn ClientHost, event: &mut MouseScrollingEvent) -> Flow {
        self.input
            .mouse_scrolling(event, &self.settings, &self.link)
    }

    fn player_turn(&self, _host: &dyn ClientHost, event: &mut PlayerTurnEvent) -> Flow {
        self.input.player_turn(event, &self.settings, &self.link)
    }

    /// V1 owns the view, so the Minecraft camera is placed from its pose.
    fn camera_pose(&self, _host: &dyn ClientHost, event: &mut CameraPoseEvent<'_>) {
        self.puppet.camera_pose(event, &self.link, &self.settings);
    }

    /// The view's field of view is V1's too.
    fn compute_fov(&self, _host: &dyn ClientHost, event: &mut ComputeFovEvent) {
        self.puppet.compute_fov(event, &self.link, &self.settings);
    }

    fn movement_input(&self, _host: &dyn ClientHost, event: &mut MovementInputEvent) {
        self.input.movement_input(event, &self.link, &self.settings);
    }

    /// V1 mode draws V1's own weapon and arms, so Steve's first-person hand and
    /// held item are hidden, as upstream hides them.
    fn render_hand(&self, _host: &dyn ClientHost, _event: &mut RenderHandEvent<'_, '_>) -> Flow {
        if self.settings.v1() {
            Flow::Cancel
        } else {
            Flow::Continue
        }
    }

    /// While V1 drives, the player is V1, so Steve's model is not drawn.
    fn render_player_pre(
        &self,
        _host: &dyn ClientHost,
        event: &mut RenderPlayerPreEvent<'_>,
    ) -> Flow {
        if !event.who.local || !Puppet::driving(&self.link, &self.settings) {
            return Flow::Continue;
        }

        for part in [
            HumanoidPart::Head,
            HumanoidPart::Hat,
            HumanoidPart::Body,
            HumanoidPart::Jacket,
            HumanoidPart::RightArm,
            HumanoidPart::LeftArm,
            HumanoidPart::RightLeg,
            HumanoidPart::LeftLeg,
        ] {
            event.hidden.hide(part);
        }

        Flow::Continue
    }

    fn screen_key_pressed_pre(
        &self,
        host: &dyn ClientHost,
        event: &mut ScreenKeyPressedPreEvent<'_>,
    ) -> Flow {
        let flow = self.settings.key(host, event, &self.link);
        if flow == Flow::Cancel {
            return flow;
        }
        self.input
            .screen_key_pressed_pre(host, event, &self.settings)
    }

    fn screen_mouse_scrolled_pre(
        &self,
        host: &dyn ClientHost,
        event: &mut ScreenMouseScrolledPreEvent<'_>,
    ) -> Flow {
        self.input
            .screen_mouse_scrolled_pre(host, event, &self.settings)
    }

    fn screen_render_post(&self, host: &dyn ClientHost, event: &mut ScreenRenderPostEvent<'_>) {
        self.picture.draw(host, event.draw, &self.settings);
        self.settings
            .draw(host, event.draw, &self.link.shared().snapshot());
    }

    fn gui_render_post(&self, host: &dyn ClientHost, event: &mut GuiRenderPostEvent<'_>) {
        if event.gui_hidden {
            return;
        }

        self.picture.draw_overlay(host, event.batch, &self.settings);
        if !self.settings.hud() {
            return;
        }
        let shared = self.link.shared();
        self.hud
            .draw(host, event.batch, &shared, mode(&self.settings));
    }
}

impl Mod {
    /// F7 enters V1 only with a live link; without ULTRAKILL it stays in Steve
    /// and says so. Leaving V1 always works.
    fn toggle_v1(&self, host: &mut dyn ClientHost) {
        if !self.settings.v1()
            && !matches!(self.link.shared().status(), LinkStatus::Connected { .. })
        {
            let _ = host.chat_line(Text::literal(
                "ULTRAKILL is not connected, staying in Steve",
            ));
            return;
        }
        self.settings.toggle_v1();
    }

    /// A refused or timed-out switch leaves V1 and returns to Steve.
    fn fallback_after_switch(&self, host: &mut dyn ClientHost) {
        if !self.settings.v1() {
            return;
        }
        let Some(error) = self.link.shared().snapshot().switch_error else {
            return;
        };
        self.settings.set_v1(false);
        let _ = host.chat_line(Text::literal(format!(
            "ULTRAKILL switch failed: {error}; back to Steve"
        )));
    }

    fn sync_mode(&self) {
        let v1 = self.settings.v1();
        let mut last = self.last_mode.lock().unwrap();
        match *last {
            None => *last = Some(v1),
            Some(previous) if previous != v1 => {
                *last = Some(v1);
                self.link.shared().clear_state();
                self.link.shared().set_requested_mode(if v1 {
                    WorldMode::V1
                } else {
                    WorldMode::Steve
                });
                self.link.outbox().request_switch(v1, SwitchReason::Toggle);
                log::info!(target: TARGET, "V1 mode {} by toggle", if v1 { "on" } else { "off" });
            }
            _ => {}
        }
    }

    fn sync_world(&self, host: &mut dyn ClientHost) {
        // A world is present exactly while a local player is logged in. The
        // player is still logged in behind a menu or the picture screen.
        let in_world = host.local_player().is_some();
        let dimension = in_world.then(|| host.dimension().to_string());
        let camera = if in_world { host.camera() } else { None };
        let mut world = self.world.lock().unwrap();
        if let Some(dimension) = dimension {
            let changed = !world.open || world.dimension != dimension;
            if changed {
                world.next_id = world.next_id.wrapping_add(1).max(1);
                world.id = world.next_id;
                world.dimension = dimension.clone();
                world.open = true;
                self.streamer.open_world(world.id, &dimension);
                self.link.outbox().send(Message::World(World {
                    id: world.id,
                    dimension,
                    min_y: -64,
                    max_y: 320,
                    at: camera
                        .map(|camera| camera.position)
                        .unwrap_or([0.0, 0.0, 0.0]),
                }));
                self.link.shared().set_world(world.id);
            }
        } else if world.open {
            self.streamer.close_world();
            self.link
                .outbox()
                .send(Message::WorldClose(WorldClose { id: world.id }));
            self.link.shared().set_world(0);
            world.open = false;
            world.dimension.clear();
        }
    }

    fn report_status(&self, host: &mut dyn ClientHost) {
        let status = self.link.shared().status();
        let mut last = self.last_status.lock().unwrap();
        if last.as_ref() == Some(&status) {
            return;
        }
        let line = match &status {
            LinkStatus::Connected {
                protocol,
                transport,
            } => {
                if self.settings.v1() {
                    let shared = self.link.shared();
                    shared.set_requested_mode(WorldMode::V1);
                    self.link
                        .outbox()
                        .request_switch(true, SwitchReason::LinkReady);
                }
                Some(format!(
                    "ULTRAKILL link ready: protocol {protocol}, {transport:?} frames"
                ))
            }
            LinkStatus::Failed { detail } => Some(format!("ULTRAKILL link failed: {detail}")),
            LinkStatus::Stopped => None,
            _ => None,
        };
        *last = Some(status.clone());
        drop(last);
        if let Some(line) = line {
            log::info!(target: TARGET, "{line}");
            let _ = host.chat_line(Text::literal(line));
        }
    }
}
