// SPDX-License-Identifier: MIT
//! V1 input capture. Horizon's hooks are translated into the logical actions,
//! look deltas and wheel steps of `docs/protocol.md`, queued on the link, and
//! the vanilla action is cancelled so Steve does not move or act in V1 mode.
//!
//! Escape and the inventory stay reachable: Escape closes the picture screen and
//! returns to Steve mode, and the inventory key closes it and opens the player
//! inventory instead. In the picture screen the pointer is grabbed, so look
//! comes from `mod_screen_mouse_motion`; in the world it comes from
//! `player_turn`, whose Entity.turn units feed ULTRAKILL's mouse as-is.

use std::collections::HashMap;
use std::sync::Mutex;
use std::time::{Duration, Instant};

use mod_api::{
    ClientHost, Flow, InputKeyEvent, KeyAction, KeyMappingPreEvent, MouseButtonPreEvent,
    MouseScrollingEvent, MovementInputEvent, PlayerTurnEvent, ScreenKeyPressedPreEvent,
    ScreenMouseScrolledPreEvent,
};
use ukmc_protocol::message::{Action, Input as InputMessage, InputReset, Message, ResetReason};

use crate::MOD_ID;
use crate::link::Link;
use crate::settings::Settings;

const SNAPSHOT_INTERVAL: Duration = Duration::from_millis(100);

#[derive(Default)]
struct State {
    held: Vec<Action>,
    look: [f32; 2],
    wheel: i32,
    wheel_fraction: f64,
    last_motion: Option<[f64; 2]>,
    input_seq: u64,
    reset_seq: u64,
    last_actions: Vec<Action>,
    last_move: [f32; 2],
    last_sent: Option<Instant>,
    active: bool,
    bindings: HashMap<String, Vec<String>>,
    id_key: HashMap<String, String>,
    ticks: u64,
    pending_inventory: bool,
}

pub struct Input {
    state: Mutex<State>,
}

impl Default for Input {
    fn default() -> Self {
        Self::new()
    }
}

impl Input {
    pub fn new() -> Self {
        Self {
            state: Mutex::new(State::default()),
        }
    }

    pub fn pending_inventory(&self) -> bool {
        self.state.lock().unwrap().pending_inventory
    }

    /// Refresh bindings, read raw pointer motion, flush one snapshot. Runs in
    /// `client_tick_post`, the only hook with `&mut ClientHost`.
    pub fn tick(&self, host: &mut dyn ClientHost, link: &Link, settings: &Settings) {
        let v1 = settings.v1();
        let our_screen = host.mod_screen() == Some(MOD_ID);
        let other_screen = host.current_screen().is_some() && !our_screen;
        let focused = host.window_focused();
        let playing = play_surface(host.playing(), our_screen);
        let active = v1 && playing && focused && !other_screen;

        let mut state = self.state.lock().unwrap();
        state.ticks = state.ticks.wrapping_add(1);
        if state.ticks % 60 == 1 {
            refresh_bindings(host, &mut state);
        }
        if our_screen {
            if let Some(motion) = host.mod_screen_mouse_motion(MOD_ID) {
                if let Some(last) = state.last_motion {
                    let dx = (motion[0] - last[0]) as f32;
                    let dy = (motion[1] - last[1]) as f32;
                    state.look[0] += dx * settings.sensitivity();
                    state.look[1] += dy * settings.sensitivity();
                }
                state.last_motion = Some(motion);
            }
        } else {
            state.last_motion = None;
        }

        if state.pending_inventory && our_screen {
            host.mod_screen_close(MOD_ID);
            state.pending_inventory = false;
            if !host.open_inventory() {
                state.pending_inventory = true;
            }
        }

        if !active {
            if state.active {
                state.active = false;
                state.reset_seq += 1;
                let reason = if !focused {
                    ResetReason::FocusLost
                } else if other_screen {
                    ResetReason::ScreenOpen
                } else if !playing {
                    ResetReason::WorldUnload
                } else {
                    ResetReason::SwitchToSteve
                };
                link.outbox().send(Message::InputReset(InputReset {
                    seq: state.reset_seq,
                    reason,
                }));
                state.held.clear();
                state.look = [0.0, 0.0];
                state.wheel = 0;
                state.wheel_fraction = 0.0;
                state.last_sent = None;
            }
            return;
        }
        state.active = true;
        publish(link, &mut state);
    }

    /// Held state from every key, on any screen. The screen hooks also see keys
    /// a menu consumed, so this is the one path that works in and out of the
    /// picture screen.
    pub fn input_key(
        &self,
        host: &dyn ClientHost,
        event: &InputKeyEvent<'_>,
        settings: &Settings,
        link: &Link,
    ) {
        if !settings.v1() {
            return;
        }
        let pressed = event.action != KeyAction::Release;
        let mut state = self.state.lock().unwrap();
        let mappings = state.bindings.get(event.key).cloned().unwrap_or_default();
        for mapping in mappings {
            if let Some(action) = action_for(&mapping) {
                set_held(&mut state.held, action, pressed);
            }
        }
        // The mod's own registered keys (rebindable in Controls): the player's
        // key decides the action, and the plugin presses the game's binding.
        if let Some(action) = registered_action(host, event.key) {
            set_held(&mut state.held, action, pressed);
        }
        if state.active {
            publish(link, &mut state);
        }
    }

    pub fn key_mapping_pre(
        &self,
        event: &mut KeyMappingPreEvent<'_>,
        settings: &Settings,
        link: &Link,
    ) -> Flow {
        if !settings.v1() {
            return Flow::Continue;
        }
        // The inventory must stay reachable, so its key is never cancelled.
        if event.mapping == "key.inventory" {
            return Flow::Continue;
        }
        let Some(action) = action_for(event.mapping) else {
            return Flow::Continue;
        };
        let driving = crate::puppet::Puppet::driving(link, settings);
        if !cancels_vanilla(event.mapping, driving) {
            // Movement still moves the player in the world while V1 is not
            // driving (for example in Minecraft-camera test mode); the action
            // is forwarded to ULTRAKILL regardless.
            let mut state = self.state.lock().unwrap();
            set_held(&mut state.held, action, event.pressed);
            if state.active {
                publish(link, &mut state);
            }
            return Flow::Continue;
        }
        let mut state = self.state.lock().unwrap();
        set_held(&mut state.held, action, event.pressed);
        if state.active {
            publish(link, &mut state);
        }
        Flow::Cancel
    }

    pub fn mouse_button_pre(
        &self,
        host: &mut dyn ClientHost,
        event: &mut MouseButtonPreEvent,
        settings: &Settings,
        link: &Link,
    ) -> Flow {
        if !settings.v1() {
            return Flow::Continue;
        }
        let our_screen = host.mod_screen() == Some(MOD_ID);
        if host.current_screen().is_some() && !our_screen {
            return Flow::Continue;
        }
        let action = match event.button {
            0 => Some(Action::Fire),
            1 => Some(Action::AltFire),
            2 => Some(Action::Punch),
            _ => None,
        };
        let Some(action) = action else {
            return Flow::Continue;
        };
        let mut state = self.state.lock().unwrap();
        set_held(&mut state.held, action, event.pressed);
        if state.active {
            publish(link, &mut state);
        }
        Flow::Cancel
    }

    pub fn mouse_scrolling(
        &self,
        event: &mut MouseScrollingEvent,
        settings: &Settings,
        link: &Link,
    ) -> Flow {
        if !settings.v1() {
            return Flow::Continue;
        }
        let mut state = self.state.lock().unwrap();
        state.wheel = state.wheel.saturating_add(event.accumulated[1]);
        if state.active {
            publish(link, &mut state);
        }
        Flow::Cancel
    }

    pub fn player_turn(
        &self,
        event: &mut PlayerTurnEvent,
        settings: &Settings,
        link: &Link,
    ) -> Flow {
        if !settings.v1() || (event.xo == 0.0 && event.yo == 0.0) {
            return Flow::Continue;
        }
        if settings.camera_from_minecraft() {
            // The Minecraft camera owns the view in this test mode: its turn
            // stays and no look is forwarded, so V1 does not turn from the
            // mouse. The plugin snaps V1 to the player's rotation instead.
            return Flow::Continue;
        }
        if !crate::puppet::Puppet::driving(link, settings) {
            // No fresh V1 pose (a menu, a pause): nothing mirrors the view,
            // so Minecraft's own turn must keep working.
            return Flow::Continue;
        }
        let mut state = self.state.lock().unwrap();
        // Entity.turn units are already about one mouse pixel each at
        // Minecraft's default sensitivity, which is the unit ULTRAKILL's
        // Input System expects. Converting them to degrees first made the
        // look far slower than the real game.
        state.look[0] += event.xo as f32;
        state.look[1] += event.yo as f32;
        if state.active {
            publish(link, &mut state);
        }
        // V1 owns the view: the look goes to ULTRAKILL through the virtual
        // mouse, V1 turns there, and the puppet mirrors V1's rotation back
        // onto the player so the camera follows. Minecraft's own turn must
        // not compete, so it is cancelled.
        Flow::Cancel
    }

    pub fn movement_input(&self, event: &mut MovementInputEvent, link: &Link, settings: &Settings) {
        if !crate::puppet::Puppet::driving(link, settings) {
            return;
        }
        // V1 drives the body while active, so vanilla movement must not
        // compete with the puppet mirror or trigger client-side jump/sneak.
        event.forward = 0.0;
        event.strafe = 0.0;
        event.jump = false;
        event.sneak = false;
        event.sprint = false;
        event.forward_key = false;
        event.backward_key = false;
        event.left_key = false;
        event.right_key = false;
    }

    /// Escape leaves V1 (so the pause menu is reachable), and the inventory key
    /// closes the picture screen and opens the real inventory.
    pub fn screen_key_pressed_pre(
        &self,
        host: &dyn ClientHost,
        event: &mut ScreenKeyPressedPreEvent<'_>,
        settings: &Settings,
    ) -> Flow {
        if host.mod_screen() != Some(MOD_ID) {
            return Flow::Continue;
        }
        if settings.screen() == crate::settings::Screen::Settings {
            return Flow::Continue;
        }
        if event.key == "key.keyboard.escape" {
            settings.set_v1(false);
            return Flow::Continue;
        }
        let mut state = self.state.lock().unwrap();
        let inventory_key = state.id_key.get("key.inventory").cloned();
        if inventory_key.as_deref() == Some(event.key) {
            state.pending_inventory = true;
            return Flow::Cancel;
        }
        Flow::Continue
    }

    pub fn screen_mouse_scrolled_pre(
        &self,
        host: &dyn ClientHost,
        event: &mut ScreenMouseScrolledPreEvent<'_>,
        settings: &Settings,
    ) -> Flow {
        if host.mod_screen() != Some(MOD_ID)
            || settings.screen() != crate::settings::Screen::Picture
            || !settings.v1()
        {
            return Flow::Continue;
        }
        let mut state = self.state.lock().unwrap();
        state.wheel_fraction += event.scroll[1];
        let steps = state.wheel_fraction.trunc();
        state.wheel_fraction -= steps;
        state.wheel = state.wheel.saturating_add(steps as i32);
        Flow::Cancel
    }
}

/// Send the current snapshot when it changed. Called from the tick and from
/// every input hook, so a press leaves at once instead of waiting for the
/// next 20 Hz tick.
fn publish(link: &Link, state: &mut State) {
    let actions = state.held.clone();
    let movement = axes(&actions);
    let look = [
        state.look[0].clamp(-3600.0, 3600.0),
        state.look[1].clamp(-3600.0, 3600.0),
    ];
    state.look[0] -= look[0];
    state.look[1] -= look[1];
    let wheel = state.wheel;
    state.wheel = 0;
    let due = state
        .last_sent
        .is_none_or(|sent| sent.elapsed() >= SNAPSHOT_INTERVAL);
    let changed = actions != state.last_actions
        || movement != state.last_move
        || look != [0.0, 0.0]
        || wheel != 0;
    if changed || due {
        state.input_seq += 1;
        let message = InputMessage {
            seq: state.input_seq,
            movement,
            look,
            wheel,
            actions: actions.clone(),
        };
        link.outbox().send(Message::Input(message));
        state.last_actions = actions;
        state.last_move = movement;
        state.last_sent = Some(Instant::now());
    }
}

fn refresh_bindings(host: &dyn ClientHost, state: &mut State) {
    let mut bindings: HashMap<String, Vec<String>> = HashMap::new();
    let mut id_key = HashMap::new();
    for bind in host.all_keybinds() {
        if !bind.owner.is_empty() {
            continue;
        }
        bindings
            .entry(bind.key.clone())
            .or_default()
            .push(bind.id.clone());
        id_key.insert(bind.id, bind.key);
    }
    state.bindings = bindings;
    state.id_key = id_key;
}

/// A mod screen puts `playing()` false, but the picture screen is the V1 play
/// surface, so it counts as playing. The plugin gates V1 input on the same flag
/// reported in the focus message, so both callers share this rule.
pub(crate) fn play_surface(playing: bool, our_screen: bool) -> bool {
    playing || our_screen
}

/// Whether V1 mode takes the key away from vanilla. Combat and weapon keys go
/// to ULTRAKILL only; movement keys are also cancelled while V1 drives the
/// body, and stay with vanilla only when V1 is not driving.
fn cancels_vanilla(mapping: &str, driving: bool) -> bool {
    driving
        || !matches!(
            mapping,
            "key.forward"
                | "key.back"
                | "key.left"
                | "key.right"
                | "key.jump"
                | "key.sneak"
                | "key.sprint"
        )
}

/// The action of one of the mod's own registered key mappings.
fn registered_action(host: &dyn ClientHost, key: &str) -> Option<Action> {
    const KEYS: [(&str, Action); 4] = [
        ("whiplash", Action::Hook),
        ("punch_feedbacker", Action::PunchFeedbacker),
        ("punch_knuckleblaster", Action::PunchKnuckleblaster),
        ("arm_next", Action::ArmNext),
    ];
    for (id, action) in KEYS {
        if let Some((bound, _)) = host.mod_key(MOD_ID, id)
            && bound == key
        {
            return Some(action);
        }
    }
    None
}

fn action_for(mapping: &str) -> Option<Action> {
    Some(match mapping {
        "key.forward" => Action::Forward,
        "key.back" => Action::Back,
        "key.left" => Action::Left,
        "key.right" => Action::Right,
        "key.jump" => Action::Jump,
        // V1 mode follows ULTRAKILL's layout, not Minecraft's meaning: Shift
        // is the game's Dodge and Ctrl its Slide, so the physical keys keep
        // doing what the game binds them to.
        "key.sneak" => Action::Dash,
        "key.sprint" => Action::Slide,
        "key.attack" => Action::Fire,
        "key.use" => Action::AltFire,
        "key.swapOffhand" => Action::Parry,
        "key.pickItem" => Action::Punch,
        "key.hotbar.1" => Action::Weapon1,
        "key.hotbar.2" => Action::Weapon2,
        "key.hotbar.3" => Action::Weapon3,
        "key.hotbar.4" => Action::Weapon4,
        "key.hotbar.5" => Action::Weapon5,
        "key.hotbar.6" => Action::Weapon6,
        _ => return None,
    })
}

fn set_held(held: &mut Vec<Action>, action: Action, pressed: bool) {
    let index = held.iter().position(|entry| *entry == action);
    match (pressed, index) {
        (true, None) => held.push(action),
        (false, Some(index)) => {
            held.remove(index);
        }
        _ => {}
    }
}

fn axes(actions: &[Action]) -> [f32; 2] {
    let has = |action: Action| actions.contains(&action);
    let forward = f32::from(has(Action::Forward) as u8) - f32::from(has(Action::Back) as u8);
    let strafe = f32::from(has(Action::Right) as u8) - f32::from(has(Action::Left) as u8);
    [strafe, forward]
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn held_actions_are_unique_and_released() {
        let mut held = Vec::new();
        set_held(&mut held, Action::Forward, true);
        set_held(&mut held, Action::Forward, true);
        set_held(&mut held, Action::Jump, true);
        assert_eq!(held, vec![Action::Forward, Action::Jump]);
        set_held(&mut held, Action::Forward, false);
        assert_eq!(held, vec![Action::Jump]);
    }

    #[test]
    fn axes_cancel_opposites() {
        assert_eq!(axes(&[Action::Forward]), [0.0, 1.0]);
        assert_eq!(axes(&[Action::Back]), [0.0, -1.0]);
        assert_eq!(axes(&[Action::Forward, Action::Back]), [0.0, 0.0]);
        assert_eq!(axes(&[Action::Right, Action::Left]), [0.0, 0.0]);
        assert_eq!(axes(&[Action::Right]), [1.0, 0.0]);
    }

    #[test]
    fn movement_keys_cancel_only_while_v1_drives() {
        assert!(!cancels_vanilla("key.forward", false));
        assert!(!cancels_vanilla("key.jump", false));
        assert!(cancels_vanilla("key.forward", true));
        assert!(cancels_vanilla("key.jump", true));
        assert!(cancels_vanilla("key.attack", false));
        assert!(cancels_vanilla("key.hotbar.1", false));
    }

    #[test]
    fn v1_follows_the_ultrakill_key_layout() {
        // Shift is Dodge and Ctrl is Slide in the game.
        assert_eq!(action_for("key.sneak"), Some(Action::Dash));
        assert_eq!(action_for("key.sprint"), Some(Action::Slide));
    }

    #[test]
    fn the_picture_screen_counts_as_playing() {
        // The world is the play surface.
        assert!(play_surface(true, false));
        // A mod screen reports playing() false, but ours is where V1 is played.
        assert!(play_surface(false, true));
        // A vanilla screen or the title screen is not.
        assert!(!play_surface(false, false));
    }

    #[test]
    fn vanilla_mappings_map_to_actions() {
        assert_eq!(action_for("key.forward"), Some(Action::Forward));
        assert_eq!(action_for("key.attack"), Some(Action::Fire));
        assert_eq!(action_for("key.hotbar.5"), Some(Action::Weapon5));
        assert_eq!(action_for("key.inventory"), None);
        assert_eq!(action_for("key.chat"), None);
    }
}
