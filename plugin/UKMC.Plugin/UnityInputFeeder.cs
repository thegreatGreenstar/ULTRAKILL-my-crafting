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
        private readonly HashSet<Key> keys = new HashSet<Key>();
        private readonly HashSet<MouseButton> buttons = new HashSet<MouseButton>();
        private Vector2 look;
        private int wheel;
        private volatile bool pointerVisible = true;
        private Keyboard keyboard;
        private Mouse mouse;
        private bool started;
        private bool warned;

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

        private void OnBeforeUpdate()
        {
            if (Cursor.visible != this.pointerVisible)
            {
                Cursor.visible = this.pointerVisible;
            }

            Key[] held;
            ushort mask;
            Vector2 delta;
            int scroll;
            lock (this.gate)
            {
                held = new Key[this.keys.Count];
                this.keys.CopyTo(held);
                mask = 0;
                foreach (MouseButton button in this.buttons)
                {
                    mask |= (ushort)(1 << (int)button);
                }

                delta = this.look;
                this.look = Vector2.zero;
                scroll = this.wheel;
                this.wheel = 0;
            }

            if (this.keyboard != null && this.keyboard.added)
            {
                InputSystem.QueueStateEvent(this.keyboard, new KeyboardState(held));
            }

            if (this.mouse != null && this.mouse.added)
            {
                InputSystem.QueueStateEvent(this.mouse, new MouseState
                {
                    position = new Vector2(Screen.width / 2f, Screen.height / 2f),
                    delta = delta,
                    scroll = new Vector2(0f, scroll),
                    buttons = mask,
                });
            }
        }

        private void ApplyAction(Action action)
        {
            switch (action)
            {
                case Action.Forward: this.keys.Add(Key.W); break;
                case Action.Back: this.keys.Add(Key.S); break;
                case Action.Left: this.keys.Add(Key.A); break;
                case Action.Right: this.keys.Add(Key.D); break;
                case Action.Jump: this.keys.Add(Key.Space); break;
                case Action.Dash: this.keys.Add(Key.LeftShift); break;
                case Action.Slide: this.keys.Add(Key.LeftCtrl); break;
                case Action.Slam: this.keys.Add(Key.LeftCtrl); break;
                case Action.Fire: this.buttons.Add(MouseButton.Left); break;
                case Action.AltFire: this.buttons.Add(MouseButton.Right); break;
                case Action.WeaponNext: this.keys.Add(Key.E); break;
                case Action.WeaponPrev: this.keys.Add(Key.Q); break;
                case Action.Weapon1: this.keys.Add(Key.Digit1); break;
                case Action.Weapon2: this.keys.Add(Key.Digit2); break;
                case Action.Weapon3: this.keys.Add(Key.Digit3); break;
                case Action.Weapon4: this.keys.Add(Key.Digit4); break;
                case Action.Weapon5: this.keys.Add(Key.Digit5); break;
                case Action.Punch: this.keys.Add(Key.F); break;
                case Action.Hook: this.buttons.Add(MouseButton.Middle); break;
                case Action.Parry: this.keys.Add(Key.F); break;
                case Action.Interact: this.keys.Add(Key.E); break;
                default:
                    UkmcPlugin.Log.LogWarning("unknown action " + action);
                    break;
            }
        }
    }
}
