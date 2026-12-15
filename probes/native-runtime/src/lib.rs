// SPDX-License-Identifier: MIT
//! The smallest native Horizon mod that proves the host process capabilities the
//! project depends on: a worker thread, a loopback TCP connection and a child process.
//! It also carries the dynamic texture and overlay drawing probe in `texture.rs`
//! and the input probe in `input.rs`.
//!
//! The probe logic lives in `probe.rs`, `texture.rs` and `input.rs`, so the same
//! files run in the in-repo host examples used for the runtime proofs.

mod input;
mod probe;
mod texture;

use input::InputProbe;
use mod_api::{
    BlockScreenEffectDrawEvent as BlockEffectEvent, ClientHost, ClientSetupEvent,
    ClientTickPostEvent, Flow, GuiRenderPostEvent, Hooks, InputKeyEvent, KeyMappingPreEvent,
    MouseButtonPostEvent, MouseButtonPreEvent, MouseGrabPreEvent, MouseScrollingEvent,
    MovementInputEvent, PlayerTurnEvent, Registrar, RegistrationContext, RenderFrameEvent,
    ScreenCharTypedPreEvent, ScreenKeyPressedPreEvent, ScreenKeyReleasedPreEvent,
    ScreenMouseButtonPressedPreEvent, ScreenMouseButtonReleasedPreEvent,
    ScreenMouseDraggedPreEvent, ScreenMouseScrolledPreEvent, ScreenRenderPostEvent,
};
use texture::TextureProbe;

#[derive(Default)]
struct Mod {
    input: InputProbe,
    texture: TextureProbe,
}

#[mod_api::horizon_mod]
impl Hooks for Mod {
    fn register(&self, registrar: &mut dyn Registrar, _: &RegistrationContext) {
        self.input.register(registrar);
    }

    fn client_setup(&self, _host: &mut dyn ClientHost, _: &mut ClientSetupEvent) {
        probe::run();
    }

    fn client_tick_post(&self, host: &mut dyn ClientHost, _: &mut ClientTickPostEvent) {
        self.input.tick(host);
        self.texture.tick(host);
    }

    fn input_key(&self, _host: &mut dyn ClientHost, event: &mut InputKeyEvent<'_>) {
        self.input.input_key(event);
    }

    fn key_mapping_pre(
        &self,
        _host: &mut dyn ClientHost,
        event: &mut KeyMappingPreEvent<'_>,
    ) -> Flow {
        self.input.key_mapping_pre(event)
    }

    fn mouse_button_pre(
        &self,
        _host: &mut dyn ClientHost,
        event: &mut MouseButtonPreEvent,
    ) -> Flow {
        self.input.mouse_button_pre(event)
    }

    fn mouse_button_post(&self, _host: &mut dyn ClientHost, event: &mut MouseButtonPostEvent) {
        self.input.mouse_button_post(event);
    }

    fn mouse_scrolling(&self, _host: &mut dyn ClientHost, event: &mut MouseScrollingEvent) -> Flow {
        self.input.mouse_scrolling(event)
    }

    fn mouse_grab_pre(&self, _host: &dyn ClientHost, event: &mut MouseGrabPreEvent) -> Flow {
        self.input.mouse_grab_pre(event)
    }

    fn player_turn(&self, host: &dyn ClientHost, event: &mut PlayerTurnEvent) -> Flow {
        self.input.player_turn(host, event)
    }

    fn movement_input(&self, _host: &dyn ClientHost, event: &mut MovementInputEvent) {
        self.input.movement_input(event);
    }

    fn screen_key_pressed_pre(
        &self,
        _host: &dyn ClientHost,
        event: &mut ScreenKeyPressedPreEvent<'_>,
    ) -> Flow {
        self.input.screen_key_pressed_pre(event)
    }

    fn screen_key_released_pre(
        &self,
        _host: &dyn ClientHost,
        event: &mut ScreenKeyReleasedPreEvent<'_>,
    ) -> Flow {
        self.input.screen_key_released_pre(event)
    }

    fn screen_char_typed_pre(
        &self,
        _host: &dyn ClientHost,
        event: &mut ScreenCharTypedPreEvent<'_>,
    ) -> Flow {
        self.input.screen_char_typed_pre(event)
    }

    fn screen_mouse_button_pressed_pre(
        &self,
        _host: &dyn ClientHost,
        event: &mut ScreenMouseButtonPressedPreEvent<'_>,
    ) -> Flow {
        self.input.screen_mouse_button_pressed_pre(event)
    }

    fn screen_mouse_button_released_pre(
        &self,
        _host: &dyn ClientHost,
        event: &mut ScreenMouseButtonReleasedPreEvent<'_>,
    ) -> Flow {
        self.input.screen_mouse_button_released_pre(event)
    }

    fn screen_mouse_dragged_pre(
        &self,
        _host: &dyn ClientHost,
        event: &mut ScreenMouseDraggedPreEvent<'_>,
    ) -> Flow {
        self.input.screen_mouse_dragged_pre(event)
    }

    fn screen_mouse_scrolled_pre(
        &self,
        _host: &dyn ClientHost,
        event: &mut ScreenMouseScrolledPreEvent<'_>,
    ) -> Flow {
        self.input.screen_mouse_scrolled_pre(event)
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
