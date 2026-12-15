// SPDX-License-Identifier: MIT
//! Input probe: logs every input hook the host fires and drives a mod screen so
//! pointer grab and raw motion can be checked at runtime.
//!
//! Environment:
//!
//! * `INPUT_PROBE_SCENARIO=screen` opens a mod screen at `INPUT_PROBE_OPEN_TICK`
//!   (default 100), grabs the pointer at `INPUT_PROBE_GRAB_TICK` (default 140)
//!   and closes the screen at `INPUT_PROBE_CLOSE_TICK` (default 900). The
//!   default scenario only logs.
//! * `INPUT_PROBE_CANCEL` is a comma-separated list of things to cancel: a
//!   mapping name (`key.forward`, `key.inventory`), `mouse` for every mouse
//!   button, `scroll` for the wheel, a screen key name
//!   (`key.keyboard.escape`), `grab` for `mouse_grab_pre`, `turn` for
//!   `player_turn`, or `move` for the movement axes.
//!
//! Every line starts with `INPUT_PROBE` and goes through the `log` facade under
//! the `ukmc_runtime_probe` target.

use std::sync::Mutex;

use mod_api::{
    ClientHost, ClientModifiers, Flow, InputKeyEvent, KeyConflictContext, KeyMappingPreEvent,
    KeyRegistration, MouseButtonPostEvent, MouseButtonPreEvent, MouseGrabPreEvent,
    MouseScrollingEvent, MovementInputEvent, PlayerTurnEvent, Registrar, ScreenCharTypedPreEvent,
    ScreenKeyPressedPreEvent, ScreenKeyReleasedPreEvent, ScreenMouseButtonPressedPreEvent,
    ScreenMouseButtonReleasedPreEvent, ScreenMouseDraggedPreEvent, ScreenMouseScrolledPreEvent,
};

/// The id the probe mod runs under.
pub const MOD_ID: &str = "ukmc_runtime_probe";
const TARGET: &str = "ukmc_runtime_probe";
const MAPPING_ID: &str = "probe";
const MAPPINGS: [&str; 3] = ["probe", "probe_shift", "probe_gui"];

fn env_u64(name: &str, default: u64) -> u64 {
    std::env::var(name)
        .ok()
        .and_then(|value| value.parse().ok())
        .unwrap_or(default)
}

fn env_list(name: &str) -> Vec<String> {
    std::env::var(name)
        .unwrap_or_default()
        .split(',')
        .map(str::trim)
        .filter(|entry| !entry.is_empty())
        .map(str::to_owned)
        .collect()
}

/// What the probe does on a tick besides logging.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Scenario {
    /// Log only.
    Events,
    /// Open, grab and close a mod screen on fixed ticks.
    Screen,
}

/// State that changes while the probe runs.
#[derive(Default)]
struct Tracked {
    tick: u64,
    screen: Option<String>,
    motion: Option<[f64; 2]>,
    mappings: Vec<(&'static str, bool)>,
    grabbed: Option<bool>,
    focused: Option<bool>,
    movement: Option<(u32, u32, bool, bool, bool, bool, bool, bool, bool)>,
    turn_zero: bool,
    turn_screen: Option<String>,
    forward_down: Option<bool>,
    forward_physical: Option<bool>,
}

/// The input probe, created once at mod startup.
pub struct InputProbe {
    cancel: Vec<String>,
    scenario: Scenario,
    open_tick: u64,
    grab_tick: u64,
    close_tick: u64,
    rebind: bool,
    tracked: Mutex<Tracked>,
}

impl Default for InputProbe {
    fn default() -> Self {
        Self {
            cancel: env_list("INPUT_PROBE_CANCEL"),
            scenario: if std::env::var("INPUT_PROBE_SCENARIO").as_deref() == Ok("screen") {
                Scenario::Screen
            } else {
                Scenario::Events
            },
            open_tick: env_u64("INPUT_PROBE_OPEN_TICK", 100),
            grab_tick: env_u64("INPUT_PROBE_GRAB_TICK", 140),
            close_tick: env_u64("INPUT_PROBE_CLOSE_TICK", 900),
            rebind: std::env::var_os("INPUT_PROBE_REBIND").is_some(),
            tracked: Mutex::new(Tracked::default()),
        }
    }
}

impl InputProbe {
    fn cancels(&self, what: &str) -> bool {
        self.cancel.iter().any(|entry| entry == what)
    }

    /// Declares the probe's own Controls mapping.
    pub fn register(&self, registrar: &mut dyn Registrar) {
        log::info!(
            target: TARGET,
            "INPUT_PROBE config screen={} open={} grab={} close={} cancel={:?}",
            self.scenario == Scenario::Screen,
            self.open_tick,
            self.grab_tick,
            self.close_tick,
            self.cancel
        );
        registrar.register_key_mapping(
            KeyRegistration::new(MAPPING_ID, "key.keyboard.p")
                .label("probe key")
                .category("probe"),
        );
        registrar.register_key_mapping(
            KeyRegistration::new("probe_shift", "key.keyboard.o")
                .label("probe shift key")
                .modifiers(ClientModifiers::new(1))
                .category("probe"),
        );
        registrar.register_key_mapping(
            KeyRegistration::new("probe_gui", "key.keyboard.i")
                .label("probe gui key")
                .context(KeyConflictContext::Gui)
                .category("probe"),
        );
        log::info!(
            target: TARGET,
            "INPUT_PROBE registered mappings probe=key.keyboard.p probe_shift=shift+key.keyboard.o probe_gui=gui+key.keyboard.i rebind={}",
            self.rebind
        );
    }

    /// Runs every tick: drives the screen scenario and logs state changes.
    pub fn tick(&self, host: &mut dyn ClientHost) {
        let tick = {
            let mut tracked = self.tracked.lock().unwrap();
            tracked.tick += 1;
            tracked.tick
        };
        if tick == 1 {
            for bind in host.all_keybinds() {
                if bind.owner == MOD_ID {
                    log::info!(
                        target: TARGET,
                        "INPUT_PROBE keybind owner={:?} id={:?} key={:?} default={:?} context={:?} category={:?} label={:?}",
                        bind.owner,
                        bind.id,
                        bind.key,
                        bind.default_key,
                        bind.context,
                        bind.category,
                        bind.label
                    );
                }
            }
        }
        if self.scenario == Scenario::Screen {
            if tick + 10 == self.open_tick {
                let released = host.set_mouse_grabbed(false);
                log::info!(
                    target: TARGET,
                    "INPUT_PROBE set_mouse_grabbed(false) -> {released} grabbed={}",
                    host.mouse_grabbed()
                );
            }
            if tick + 5 == self.open_tick {
                let grabbed = host.set_mouse_grabbed(true);
                log::info!(
                    target: TARGET,
                    "INPUT_PROBE set_mouse_grabbed(true) -> {grabbed} grabbed={}",
                    host.mouse_grabbed()
                );
            }
            if tick == self.open_tick {
                let opened = host.mod_screen_open(MOD_ID);
                log::info!(
                    target: TARGET,
                    "INPUT_PROBE mod_screen_open -> {opened} focused={} grabbed={}",
                    host.window_focused(),
                    host.mouse_grabbed()
                );
            }
            if tick == self.grab_tick {
                let grabbed = host.mod_screen_grab_pointer(MOD_ID, true);
                log::info!(
                    target: TARGET,
                    "INPUT_PROBE mod_screen_grab_pointer(true) -> {grabbed} focused={} cursor={:?}",
                    host.window_focused(),
                    host.cursor()
                );
            }
            if tick == self.grab_tick + 100 {
                let grabbed = host.mod_screen_grab_pointer(MOD_ID, false);
                log::info!(
                    target: TARGET,
                    "INPUT_PROBE mod_screen_grab_pointer(false) -> {grabbed} cursor={:?}",
                    host.cursor()
                );
            }
            if tick == self.grab_tick + 200 {
                let grabbed = host.mod_screen_grab_pointer(MOD_ID, true);
                log::info!(
                    target: TARGET,
                    "INPUT_PROBE mod_screen_grab_pointer(true) again -> {grabbed} cursor={:?}",
                    host.cursor()
                );
            }
            if tick == self.close_tick {
                host.mod_screen_close(MOD_ID);
                log::info!(
                    target: TARGET,
                    "INPUT_PROBE mod_screen_close grabbed_after={}",
                    host.mouse_grabbed()
                );
            }
        }

        let mut tracked = self.tracked.lock().unwrap();
        let screen = host.mod_screen().map(str::to_owned);
        if tracked.screen != screen {
            log::info!(
                target: TARGET,
                "INPUT_PROBE screen changed from {:?} to {:?} at tick {tick} playing={}",
                tracked.screen,
                screen,
                host.playing()
            );
            tracked.screen = screen;
        }
        if tracked.screen.as_deref() == Some(MOD_ID)
            && let Some(motion) = host.mod_screen_mouse_motion(MOD_ID)
            && tracked.motion != Some(motion)
        {
            log::info!(
                target: TARGET,
                "INPUT_PROBE mod_screen_mouse_motion -> {motion:?} grabbed={}",
                host.mouse_grabbed()
            );
            tracked.motion = Some(motion);
        }
        for id in MAPPINGS {
            let down = host.is_down(MOD_ID, id);
            let index = tracked.mappings.iter().position(|(name, _)| *name == id);
            if index.is_none_or(|index| tracked.mappings[index].1 != down) {
                log::info!(
                    target: TARGET,
                    "INPUT_PROBE mapping {id} down={down} key={:?}",
                    host.mod_key(MOD_ID, id)
                );
                match index {
                    Some(index) => tracked.mappings[index].1 = down,
                    None => tracked.mappings.push((id, down)),
                }
            }
            if host.consume_click(MOD_ID, id) {
                log::info!(target: TARGET, "INPUT_PROBE mapping {id} click consumed");
                if id == MAPPING_ID && self.rebind {
                    let before = host.mod_key(MOD_ID, id);
                    let rebound = host.set_keybind(MOD_ID, id, "key.keyboard.l", 0);
                    log::info!(
                        target: TARGET,
                        "INPUT_PROBE set_keybind({id}, key.keyboard.l) -> {rebound} before={before:?} after={:?}",
                        host.mod_key(MOD_ID, id)
                    );
                }
            }
        }
        let focused = host.window_focused();
        if tracked.focused != Some(focused) {
            log::info!(
                target: TARGET,
                "INPUT_PROBE window focused={focused} grabbed={}",
                host.mouse_grabbed()
            );
            tracked.focused = Some(focused);
        }
        let grabbed = host.mouse_grabbed();
        if tracked.grabbed != Some(grabbed) {
            log::info!(
                target: TARGET,
                "INPUT_PROBE pointer grabbed={grabbed} focused={}",
                host.window_focused()
            );
            tracked.grabbed = Some(grabbed);
        }
        if let Ok(mapping) = host.mapping("key.forward") {
            let down = mapping.map(|mapping| mapping.down);
            if tracked.forward_down != down {
                log::info!(
                    target: TARGET,
                    "INPUT_PROBE key.forward mapping down={down:?}"
                );
                tracked.forward_down = down;
            }
        }
        if let Ok(down) = host.mapping_physical_down("key.forward")
            && tracked.forward_physical != down
        {
            log::info!(
                target: TARGET,
                "INPUT_PROBE key.forward physical_down={down:?}"
            );
            tracked.forward_physical = down;
        }
    }

    pub fn input_key(&self, event: &InputKeyEvent<'_>) {
        log::info!(
            target: TARGET,
            "INPUT_PROBE input_key key={:?} layout={:?} raw={} action={:?} modifiers={:#x}",
            event.key,
            event.layout_key,
            event.raw_code,
            event.action,
            event.modifiers
        );
    }

    pub fn key_mapping_pre(&self, event: &mut KeyMappingPreEvent<'_>) -> Flow {
        let cancel = self.cancels(event.mapping);
        log::info!(
            target: TARGET,
            "INPUT_PROBE key_mapping_pre mapping={:?} pressed={} cancel={cancel}",
            event.mapping,
            event.pressed
        );
        if cancel { Flow::Cancel } else { Flow::Continue }
    }

    pub fn mouse_button_pre(&self, event: &mut MouseButtonPreEvent) -> Flow {
        let cancel = self.cancels("mouse");
        log::info!(
            target: TARGET,
            "INPUT_PROBE mouse_button_pre button={} pressed={} modifiers={:#x} cancel={cancel}",
            event.button,
            event.pressed,
            event.modifiers
        );
        if cancel { Flow::Cancel } else { Flow::Continue }
    }

    pub fn mouse_button_post(&self, event: &MouseButtonPostEvent) {
        log::info!(
            target: TARGET,
            "INPUT_PROBE mouse_button_post button={} pressed={} modifiers={:#x}",
            event.button,
            event.pressed,
            event.modifiers
        );
    }

    pub fn mouse_scrolling(&self, event: &mut MouseScrollingEvent) -> Flow {
        let cancel = self.cancels("scroll");
        log::info!(
            target: TARGET,
            "INPUT_PROBE mouse_scrolling scroll={:?} accumulated={:?} cursor={:?} cancel={cancel}",
            event.scroll,
            event.accumulated,
            event.cursor
        );
        if cancel { Flow::Cancel } else { Flow::Continue }
    }

    pub fn mouse_grab_pre(&self, event: &mut MouseGrabPreEvent) -> Flow {
        let cancel = self.cancels("grab");
        log::info!(
            target: TARGET,
            "INPUT_PROBE mouse_grab_pre cancelled={} cancel={cancel}",
            event.cancelled
        );
        if cancel { Flow::Cancel } else { Flow::Continue }
    }

    pub fn player_turn(&self, host: &dyn ClientHost, event: &mut PlayerTurnEvent) -> Flow {
        let cancel = self.cancels("turn");
        let screen = host.mod_screen().map(str::to_owned);
        let mut tracked = self.tracked.lock().unwrap();
        let zero = event.xo == 0.0 && event.yo == 0.0;
        if zero && tracked.turn_zero && tracked.turn_screen == screen {
            return Flow::Continue;
        }
        log::info!(
            target: TARGET,
            "INPUT_PROBE player_turn xo={} yo={} screen={screen:?} cancel={cancel}",
            event.xo,
            event.yo
        );
        tracked.turn_zero |= zero;
        tracked.turn_screen = screen;
        drop(tracked);
        if cancel { Flow::Cancel } else { Flow::Continue }
    }

    pub fn movement_input(&self, event: &mut MovementInputEvent) {
        if self.cancels("move") {
            event.forward = 0.0;
            event.strafe = 0.0;
            event.jump = false;
        }
        let state = (
            event.forward.to_bits(),
            event.strafe.to_bits(),
            event.jump,
            event.sneak,
            event.forward_key,
            event.backward_key,
            event.left_key,
            event.right_key,
            event.sprint,
        );
        let mut tracked = self.tracked.lock().unwrap();
        if tracked.movement != Some(state) {
            log::info!(
                target: TARGET,
                "INPUT_PROBE movement_input forward={} strafe={} jump={} sneak={} keys=[{} {} {} {}] sprint={}",
                event.forward,
                event.strafe,
                event.jump,
                event.sneak,
                event.forward_key,
                event.backward_key,
                event.left_key,
                event.right_key,
                event.sprint
            );
            tracked.movement = Some(state);
        }
    }

    pub fn screen_key_pressed_pre(&self, event: &mut ScreenKeyPressedPreEvent<'_>) -> Flow {
        let cancel = self.cancels(event.key);
        log::info!(
            target: TARGET,
            "INPUT_PROBE screen_key_pressed_pre screen={:?} key={:?} repeat={} cancel={cancel}",
            event.screen.id,
            event.key,
            event.repeat
        );
        if cancel { Flow::Cancel } else { Flow::Continue }
    }

    pub fn screen_key_released_pre(&self, event: &mut ScreenKeyReleasedPreEvent<'_>) -> Flow {
        log::info!(
            target: TARGET,
            "INPUT_PROBE screen_key_released_pre screen={:?} key={:?}",
            event.screen.id,
            event.key
        );
        Flow::Continue
    }

    pub fn screen_char_typed_pre(&self, event: &mut ScreenCharTypedPreEvent<'_>) -> Flow {
        log::info!(
            target: TARGET,
            "INPUT_PROBE screen_char_typed_pre screen={:?} c={:?} focused_field={}",
            event.screen.id,
            event.c,
            event.field.is_some()
        );
        Flow::Continue
    }

    pub fn screen_mouse_button_pressed_pre(
        &self,
        event: &mut ScreenMouseButtonPressedPreEvent<'_>,
    ) -> Flow {
        log::info!(
            target: TARGET,
            "INPUT_PROBE screen_mouse_button_pressed_pre screen={:?} button={} modifiers={:#x} mouse={:?}",
            event.screen.id,
            event.button,
            event.modifiers,
            event.screen.mouse
        );
        Flow::Continue
    }

    pub fn screen_mouse_button_released_pre(
        &self,
        event: &mut ScreenMouseButtonReleasedPreEvent<'_>,
    ) -> Flow {
        log::info!(
            target: TARGET,
            "INPUT_PROBE screen_mouse_button_released_pre screen={:?} button={}",
            event.screen.id,
            event.button
        );
        Flow::Continue
    }

    pub fn screen_mouse_dragged_pre(&self, event: &mut ScreenMouseDraggedPreEvent<'_>) -> Flow {
        log::info!(
            target: TARGET,
            "INPUT_PROBE screen_mouse_dragged_pre screen={:?} button={} delta={:?}",
            event.screen.id,
            event.button,
            event.delta
        );
        Flow::Continue
    }

    pub fn screen_mouse_scrolled_pre(&self, event: &mut ScreenMouseScrolledPreEvent<'_>) -> Flow {
        log::info!(
            target: TARGET,
            "INPUT_PROBE screen_mouse_scrolled_pre screen={:?} scroll={:?}",
            event.screen.id,
            event.scroll
        );
        Flow::Continue
    }
}
