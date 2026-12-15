// SPDX-License-Identifier: MIT
//! The smallest native Horizon mod that proves the host process capabilities the
//! project depends on: a worker thread, a loopback TCP connection and a child process.
//! It also carries the dynamic texture and overlay drawing probe in `texture.rs`.
//!
//! The probe logic lives in `probe.rs` and `texture.rs`, so the same files run in
//! the in-repo host examples used for the runtime proofs.

mod probe;
mod texture;

use mod_api::{
    BlockScreenEffectDrawEvent as BlockEffectEvent, ClientHost, ClientSetupEvent,
    ClientTickPostEvent, Flow, GuiRenderPostEvent, Hooks, RenderFrameEvent, ScreenRenderPostEvent,
};
use texture::TextureProbe;

#[derive(Default)]
struct Mod {
    texture: TextureProbe,
}

#[mod_api::horizon_mod]
impl Hooks for Mod {
    fn client_setup(&self, _host: &mut dyn ClientHost, _: &mut ClientSetupEvent) {
        probe::run();
    }

    fn client_tick_post(&self, host: &mut dyn ClientHost, _: &mut ClientTickPostEvent) {
        self.texture.tick(host);
    }

    fn gui_render_post(&self, host: &dyn ClientHost, event: &mut GuiRenderPostEvent<'_>) {
        self.texture.gui(host, event.batch);
    }

    fn screen_render_post(&self, host: &dyn ClientHost, event: &mut ScreenRenderPostEvent<'_>) {
        self.texture.screen(host, event.draw);
    }

    fn render_frame(&self, host: &dyn ClientHost, _: &mut RenderFrameEvent) -> Flow {
        self.texture.frame(host)
    }

    fn block_screen_effect_draw(&self, host: &dyn ClientHost, event: &mut BlockEffectEvent<'_>) {
        self.texture.block_effect(host, event);
    }
}
