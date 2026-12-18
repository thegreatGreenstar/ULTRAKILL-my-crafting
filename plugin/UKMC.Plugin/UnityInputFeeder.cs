// SPDX-License-Identifier: MIT
// The Unity input feeder: the mod's logical actions become virtual device state.

using System.Collections.Generic;
using UKMC.Protocol;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace UKMC.Plugin.BepInEx
{
    /// <summary>
    /// Turns link actions into ULTRAKILL input.
    ///
    /// The game reads Unity's new Input System, so this adds a virtual keyboard
    /// and mouse and queues their state before each update, the same approach
    /// as UKPassthrough [UKP-HOW]. No game method is called and no device event
    /// is forged. <see cref="Apply"/> and <see cref="ReleaseAll"/> run on the
    /// link thread and only touch locked collections; the device work runs on
    /// the Unity main thread from <see cref="OnBeforeUpdate"/>.
    /// </summary>
    internal sealed class UnityInputFeeder : IInputFeeder
    {
        private readonly object gate = new object();
        private readonly HashSet<string> logged = new HashSet<string>();
        private ushort lastMask;
        private readonly HashSet<Key> keys = new HashSet<Key>();
        private readonly HashSet<MouseButton> buttons = new HashSet<MouseButton>();
        private Vector2 look;
        private int wheel;
        private volatile bool pointerVisible = true;
        private Keyboard keyboard;
        private Mouse mouse;
        private bool started;
        private bool warned;
        private readonly List<InputDevice> switchedOff = new List<InputDevice>();
        private bool physicalOff;
        private volatile bool active;
        private volatile bool releasePending;
        private int updates;

        /// <summary>How many times the queued device state was flushed.</summary>
        public int Updates
        {
            get { return this.updates; }
        }

        /// <summary>
        /// Add the virtual devices once the game's Input System is up.
        ///
        /// Touching InputSystem from BepInEx's Awake runs before the game
        /// initialises it and fails in the static constructor, so this is
        /// retried from Update and gated on the player existing.
        /// </summary>
        public bool EnsureStarted()
        {
            if (started)
            {
                return true;
            }

            try
            {
                if (MonoSingleton<NewMovement>.Instance == null)
                {
                    return false;
                }

                InputSystem.settings.backgroundBehavior =
                    InputSettings.BackgroundBehavior.IgnoreFocus;
                keyboard = InputSystem.AddDevice<Keyboard>("UKMC Keyboard");
                mouse = InputSystem.AddDevice<Mouse>("UKMC Mouse");
                keyboard.MakeCurrent();
                mouse.MakeCurrent();
                InputSystem.onBeforeUpdate += this.OnBeforeUpdate;
                started = true;
                GameBindings.LogOnce();
                UkmcPlugin.Log.LogInfo("input feeder ready: virtual keyboard and mouse added");
                return true;
            }
            catch (System.Exception error)
            {
                if (!warned)
                {
                    warned = true;
                    UkmcPlugin.Log.LogWarning("input feeder not ready: " + error);
                }

                return false;
            }
        }

        public void Apply(Input input)
        {
            lock (this.gate)
            {
                this.keys.Clear();
                this.buttons.Clear();
                if (input.Actions != null)
                {
                    foreach (Action action in input.Actions)
                    {
                        this.ApplyAction(action);
                    }
                }

                if (input.Move != null && input.Move.Length >= 2)
                {
                    float strafe = input.Move[0];
                    float forward = input.Move[1];
                    if (forward > 0.5f)
                    {
                        this.keys.Add(Key.W);
                    }

                    if (forward < -0.5f)
                    {
                        this.keys.Add(Key.S);
                    }

                    if (strafe > 0.5f)
                    {
                        this.keys.Add(Key.D);
                    }

                    if (strafe < -0.5f)
                    {
                        this.keys.Add(Key.A);
                    }
                }

                if (input.Look != null && input.Look.Length >= 2)
                {
                    this.look += new Vector2(input.Look[0], input.Look[1]);
                }

                this.wheel += input.Wheel;
            }
        }

        /// <summary>
        /// Turn the real keyboard and mouse off while V1 drives: the game's
        /// bindings resolve to them otherwise and the virtual devices are
        /// never read. Upstream does the same (InputFeeder.cs, "the real ones
        /// would double up whatever Minecraft forwards").
        /// </summary>
        public void SetPhysicalOff(bool off)
        {
            if (off == this.physicalOff || !this.started)
            {
                return;
            }

            if (off)
            {
                foreach (InputDevice device in InputSystem.devices)
                {
                    if ((device is Keyboard || device is Mouse)
                        && device != this.keyboard
                        && device != this.mouse
                        && device.enabled)
                    {
                        InputSystem.DisableDevice(device);
                        this.switchedOff.Add(device);
                    }
                }

                this.keyboard.MakeCurrent();
                this.mouse.MakeCurrent();
                this.physicalOff = true;
            }
            else
            {
                foreach (InputDevice device in this.switchedOff)
                {
                    if (device.added)
                    {
                        InputSystem.EnableDevice(device);
                        device.MakeCurrent();
                    }
                }

                this.switchedOff.Clear();
                this.physicalOff = false;
            }
        }

        /// <summary>
        /// Only queue virtual keyboard and mouse state while V1 mode is
        /// actively receiving forwarded input. Leaving the virtual devices
        /// quiet otherwise keeps ULTRAKILL's own menus and window responsive
        /// to the player's real keyboard and mouse.
        /// </summary>
        public void SetActive(bool isActive)
        {
            if (isActive == this.active)
            {
                return;
            }

            this.active = isActive;
            if (!isActive)
            {
                this.ReleaseAll();
                this.releasePending = true;
            }
        }

        public void ReleaseAll()
        {
            lock (this.gate)
            {
                this.keys.Clear();
                this.buttons.Clear();
                this.look = Vector2.zero;
                this.wheel = 0;
            }
        }

        public void SetPointerVisible(bool visible)
        {
            // Cursor is a Unity API, so the value is applied on the main thread.
            this.pointerVisible = visible;
        }

        public void Stop()
        {
            if (!this.started)
            {
                return;
            }

            this.SetPhysicalOff(false);
            InputSystem.onBeforeUpdate -= this.OnBeforeUpdate;
            if (this.keyboard != null && this.keyboard.added)
            {
                InputSystem.RemoveDevice(this.keyboard);
            }

            if (this.mouse != null && this.mouse.added)
            {
                InputSystem.RemoveDevice(this.mouse);
            }

            this.started = false;
        }

        /// <summary>Log a line once per distinct content, for input diagnostics.</summary>
        private void LogOnce(string line)
        {
            if (this.logged.Add(line))
            {
                UkmcPlugin.Log.LogInfo(line);
            }
        }

        private void OnBeforeUpdate()
        {
            this.updates++;
            if (Cursor.visible != this.pointerVisible)
            {
                Cursor.visible = this.pointerVisible;
            }

            bool flushRelease = false;
            if (!this.active)
            {
                if (!this.releasePending)
                {
                    return;
                }

                this.releasePending = false;
                flushRelease = true;
            }

            var keyState = default(KeyboardState);
            ushort mask;
            Vector2 delta;
            int scroll;
            if (flushRelease)
            {
                mask = 0;
                delta = Vector2.zero;
                scroll = 0;
            }
            else
            {
                lock (this.gate)
                {
                    foreach (Key key in this.keys)
                    {
                        keyState.Set(key, true);
                    }

                    mask = 0;
                    foreach (MouseButton button in this.buttons)
                    {
                        mask |= (ushort)(1 << (int)button);
                    }

                    // Minecraft reports pitch positive-down, Unity's mouse axis
                    // is up-positive, so the vertical delta is negated once here,
                    // as upstream's feeder does.
                    delta = new Vector2(this.look.x, -this.look.y);
                    this.look = Vector2.zero;
                    scroll = this.wheel;
                    this.wheel = 0;
                }
            }

            if (this.keyboard != null && this.keyboard.added)
            {
                InputSystem.QueueStateEvent(this.keyboard, keyState);
            }

            if (this.mouse != null && this.mouse.added)
            {
                if (mask != this.lastMask)
                {
                    this.LogOnce("mouse buttons " + this.lastMask + " -> " + mask);
                    this.lastMask = mask;
                }

                InputSystem.QueueStateEvent(this.mouse, new MouseState
                {
                    position = new Vector2(Screen.width / 2f, Screen.height / 2f),
                    delta = delta,
                    scroll = new Vector2(0f, scroll),
                    buttons = mask,
                });
            }
        }

        // TODO(#57): Refresh bindings from ULTRAKILL's InputManager on scene
        // load and menu close instead of falling back to hardcoded defaults,
        // and keep OnBeforeUpdate allocation-free using KeyboardState.Set.
        private void ApplyAction(Action action)
        {
            switch (action)
            {
                case Action.Forward: this.AddMove("up", Key.W); break;
                case Action.Back: this.AddMove("down", Key.S); break;
                case Action.Left: this.AddMove("left", Key.A); break;
                case Action.Right: this.AddMove("right", Key.D); break;
                case Action.Jump: this.AddKey("Movement", "Jump", Key.Space); break;
                case Action.Dash: this.AddKey("Movement", "Dodge", Key.LeftShift); break;
                case Action.Slide: this.AddKey("Movement", "Slide", Key.LeftCtrl); break;
                case Action.Slam: this.AddKey("Movement", "Slide", Key.LeftCtrl); break;
                case Action.Fire: this.AddButton("Weapon", "Primary Fire", MouseButton.Left); break;
                case Action.AltFire: this.AddButton("Weapon", "Secondary Fire", MouseButton.Right); break;
                case Action.WeaponNext: this.AddKey("Weapon", "Next Variation", Key.E); break;
                case Action.WeaponPrev: this.AddKey("Weapon", "Previous Variation", Key.Q); break;
                case Action.Weapon1: this.AddKey("Weapon", "Revolver", Key.Digit1); break;
                case Action.Weapon2: this.AddKey("Weapon", "Shotgun", Key.Digit2); break;
                case Action.Weapon3: this.AddKey("Weapon", "Nailgun", Key.Digit3); break;
                case Action.Weapon4: this.AddKey("Weapon", "Railcannon", Key.Digit4); break;
                case Action.Weapon5: this.AddKey("Weapon", "Rocket Launcher", Key.Digit5); break;
                case Action.Weapon6: this.AddKey("Weapon", "Spawner Arm", Key.Digit6); break;
                case Action.Punch: this.AddKey("Fist", "Punch", Key.F); break;
                case Action.PunchFeedbacker:
                    this.AddKey("Fist", "Punch (Feedbacker)", Key.F);
                    break;
                case Action.PunchKnuckleblaster:
                    this.AddKey("Fist", "Punch (Knuckleblaster)", Key.G);
                    break;
                case Action.ArmNext: this.AddKey("Fist", "Change Fist", Key.G); break;
                case Action.Hook: this.AddKey("Fist", "Hook", Key.R); break;
                case Action.Parry: this.AddKey("Fist", "Punch", Key.F); break;
                case Action.Interact: this.keys.Add(Key.E); break;
                default:
                    UkmcPlugin.Log.LogWarning("unknown action " + action);
                    break;
            }
        }

        /// <summary>
        /// Press the game's own binding. When the binding asset exists but the
        /// action is unbound, nothing is pressed instead of a guessed key.
        /// </summary>
        private void AddKey(string map, string action, Key fallback)
        {
            Key key;
            if (GameBindings.TryKey(map, action, out key))
            {
                this.LogOnce("press " + map + "/" + action + " -> " + key);
                this.keys.Add(key);
                return;
            }

            if (!GameBindings.Available)
            {
                this.keys.Add(fallback);
            }
        }

        private void AddMove(string part, Key fallback)
        {
            Key key;
            if (GameBindings.TryMove(part, out key))
            {
                this.keys.Add(key);
                return;
            }

            if (!GameBindings.Available)
            {
                this.keys.Add(fallback);
            }
        }

        private void AddButton(string map, string action, MouseButton fallback)
        {
            MouseButton button;
            if (GameBindings.TryButton(map, action, out button))
            {
                this.LogOnce("press " + map + "/" + action + " -> " + button);
                this.buttons.Add(button);
                return;
            }

            if (!GameBindings.Available)
            {
                this.buttons.Add(fallback);
            }
        }
    }
}
