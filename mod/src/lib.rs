// SPDX-License-Identifier: MIT
//! The Horizon half of ULTRAKILL-my-crafting.
//!
//! Horizon runs Minecraft natively on Linux; ULTRAKILL runs hidden beside it and
//! supplies V1's movement, weapons and HUD over the version 1 link in
//! `docs/protocol.md`. This crate owns the link, the V1 picture and HUD, input
//! capture and the V1/Steve switch. The ULTRAKILL side lives under `plugin/`.

mod frame;
mod hud;
mod link;
mod picture;

use std::sync::Mutex;

use hud::Overlay;
use link::{Link, LinkConfig, LinkStatus, TARGET};
use mod_api::{
    ClientHost, ClientSetupEvent, ClientStoppingEvent, ClientTickPostEvent, Flow,
    GuiRenderPostEvent, Hooks, RenderFrameEvent, ScreenRenderPostEvent, Text,
};
use picture::Picture;
use ukmc_protocol::message::{Focus, Message, World, WorldClose};

/// The mod id: the owner of the key mappings, textures and mod screen.
pub const MOD_ID: &str = "ukmc_horizon";

#[derive(Default)]
struct Mod {
    link: Link,
    picture: Picture,
    hud: Overlay,
    last_status: Mutex<Option<LinkStatus>>,
    world: Mutex<WorldSync>,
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
        self.sync_world(host);
        self.link.outbox().set_focus(Focus {
            focused: host.window_focused(),
            playing: host.playing(),
        });
        self.report_status(host);
        let shared = self.link.shared();
        let frame = shared.take_frame();
        let mode = shared.snapshot().requested_mode;
        self.picture.tick(host, mode, frame);
    }

    fn screen_render_post(&self, host: &dyn ClientHost, event: &mut ScreenRenderPostEvent<'_>) {
        self.picture.draw(host, event.draw);
    }

    fn gui_render_post(&self, host: &dyn ClientHost, event: &mut GuiRenderPostEvent<'_>) {
        let shared = self.link.shared();
        let mode = shared.snapshot().requested_mode;
        self.hud.draw(host, event.batch, &shared, mode);
    }

    fn render_frame(&self, host: &dyn ClientHost, _: &mut RenderFrameEvent) -> Flow {
        self.picture.frame(host)
    }
}

impl Mod {
    fn sync_world(&self, host: &mut dyn ClientHost) {
        let playing = host.playing();
        let dimension = playing.then(|| host.dimension().to_string());
        let camera = if playing { host.camera() } else { None };
        let mut world = self.world.lock().unwrap();
        if let (Some(dimension), Some(camera)) = (dimension, camera) {
            let changed = !world.open || world.dimension != dimension;
            if changed {
                world.next_id = world.next_id.wrapping_add(1).max(1);
                world.id = world.next_id;
                world.dimension = dimension.clone();
                world.open = true;
                self.link.outbox().send(Message::World(World {
                    id: world.id,
                    dimension,
                    min_y: -64,
                    max_y: 320,
                    at: camera.position,
                }));
                self.link.shared().set_world(world.id);
            }
        } else if world.open {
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
            } => Some(format!(
                "ULTRAKILL link ready: protocol {protocol}, {transport:?} frames"
            )),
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
