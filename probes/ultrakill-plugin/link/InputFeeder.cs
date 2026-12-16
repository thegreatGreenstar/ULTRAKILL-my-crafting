// SPDX-License-Identifier: MIT
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace UKMC.Link
{
    /// <summary>
    /// Turns link actions into ULTRAKILL input. The game reads Unity's new
    /// Input System, so the same approach as UKPassthrough works here: add a
    /// virtual keyboard and mouse and queue their state before each update.
    /// No game method is called and no device event is forged.
    /// </summary>
    internal sealed class InputFeeder
    {
        private readonly object gate = new object();
        private readonly HashSet<Key> keys = new HashSet<Key>();
        private readonly HashSet<MouseButton> buttons = new HashSet<MouseButton>();
        private Vector2 look;
        private Keyboard keyboard;
        private Mouse mouse;
        private bool started;
        private bool warned;
        private bool actionChecked;

        /// <summary>
        /// Adds the virtual devices once the game's own Input System is up.
        /// Touching InputSystem from BepInEx's Awake runs before the game
        /// initialises it and fails inside the static constructor, so this is
        /// retried from Update and gated on the game's InputManager.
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
                LinkPlugin.Proof("feeder: touching Input System");
                LinkPlugin.Log.LogInfo("input feeder: touching Input System");
                InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
                LinkPlugin.Proof("feeder: adding keyboard");
                LinkPlugin.Log.LogInfo("input feeder: adding keyboard");
                keyboard = InputSystem.AddDevice<Keyboard>("UKMC Link Keyboard");
                LinkPlugin.Proof("feeder: adding mouse");
                LinkPlugin.Log.LogInfo("input feeder: adding mouse");
                mouse = InputSystem.AddDevice<Mouse>("UKMC Link Mouse");
                keyboard.MakeCurrent();
                mouse.MakeCurrent();
                LinkPlugin.Proof("feeder: devices made current");
                LinkPlugin.Log.LogInfo("input feeder: devices made current");
                LinkPlugin.Proof("feeder: subscribing");
                LinkPlugin.Log.LogInfo("input feeder: subscribing");
                InputSystem.onBeforeUpdate += OnBeforeUpdate;
                started = true;
                LinkPlugin.Log.LogInfo("input feeder ready: virtual keyboard and mouse added");
                LinkPlugin.Proof("feeder ready");
                return true;
            }
            catch (System.Exception error)
            {
                LinkPlugin.Proof("feeder failed: " + error);
                if (!warned)
                {
                    warned = true;
                    LinkPlugin.Log.LogWarning("input feeder not ready: " + error.Message);
                }
                return false;
            }
        }

        public void Stop()
        {
            if (!started)
            {
                return;
            }
            InputSystem.onBeforeUpdate -= OnBeforeUpdate;
            if (keyboard != null && keyboard.added)
            {
                InputSystem.RemoveDevice(keyboard);
            }
            if (mouse != null && mouse.added)
            {
                InputSystem.RemoveDevice(mouse);
            }
            started = false;
        }

        private void OnBeforeUpdate()
        {
            if (!actionChecked)
            {
                InputManager manager = MonoSingleton<InputManager>.Instance;
                if (manager != null && manager.InputSource != null
                    && manager.InputSource.Actions.Weapon.PrimaryFire.IsPressed())
                {
                    actionChecked = true;
                    GunControl guns = MonoSingleton<GunControl>.Instance;
                    string weapon = guns != null && guns.currentWeapon != null ? guns.currentWeapon.name : "none";
                    LinkPlugin.Proof("primary fire action is pressed weapon=" + weapon
                        + " activated=" + (guns != null && guns.activated));
                    LinkPlugin.Log.LogInfo("primary fire action is pressed weapon=" + weapon);
                }
            }

            Key[] held;
            ushort mask;
            Vector2 delta;
            lock (gate)
            {
                held = new Key[keys.Count];
                keys.CopyTo(held);
                mask = 0;
                foreach (MouseButton button in buttons)
                {
                    mask |= (ushort)(1 << (int)button);
                }
                delta = look;
                look = Vector2.zero;
            }

            if (keyboard != null && keyboard.added)
            {
                InputSystem.QueueStateEvent(keyboard, new KeyboardState(held));
            }
            if (mouse != null && mouse.added)
            {
                InputSystem.QueueStateEvent(mouse, new MouseState
                {
                    position = new Vector2(Screen.width / 2f, Screen.height / 2f),
                    delta = delta,
                    buttons = mask,
                });
            }
        }

        public void Apply(JObject message)
        {
            lock (gate)
            {
                keys.Clear();
                buttons.Clear();

                if (message["actions"] is JArray actions)
                {
                    foreach (JToken action in actions)
                    {
                        ApplyAction(action.ToString());
                    }
                }

                if (message["move"] is JArray move && move.Count >= 2)
                {
                    float strafe = move[0].Value<float>();
                    float forward = move[1].Value<float>();
                    if (forward > 0.5f) keys.Add(Key.W);
                    if (forward < -0.5f) keys.Add(Key.S);
                    if (strafe > 0.5f) keys.Add(Key.D);
                    if (strafe < -0.5f) keys.Add(Key.A);
                }

                if (message["look"] is JArray lookDelta && lookDelta.Count >= 2)
                {
                    look += new Vector2(lookDelta[0].Value<float>(), lookDelta[1].Value<float>());
                }
            }
        }

        public void ReleaseAll()
        {
            lock (gate)
            {
                keys.Clear();
                buttons.Clear();
                look = Vector2.zero;
            }
        }

        private void ApplyAction(string action)
        {
            switch (action)
            {
                case "forward": keys.Add(Key.W); break;
                case "back": keys.Add(Key.S); break;
                case "left": keys.Add(Key.A); break;
                case "right": keys.Add(Key.D); break;
                case "jump": keys.Add(Key.Space); break;
                case "dash": keys.Add(Key.LeftShift); break;
                case "slide": keys.Add(Key.LeftCtrl); break;
                case "slam": keys.Add(Key.LeftCtrl); break;
                case "fire": buttons.Add(MouseButton.Left); break;
                case "alt_fire": buttons.Add(MouseButton.Right); break;
                case "weapon_next": keys.Add(Key.E); break;
                case "weapon_prev": keys.Add(Key.Q); break;
                case "weapon_1": keys.Add(Key.Digit1); break;
                case "weapon_2": keys.Add(Key.Digit2); break;
                case "weapon_3": keys.Add(Key.Digit3); break;
                case "weapon_4": keys.Add(Key.Digit4); break;
                case "weapon_5": keys.Add(Key.Digit5); break;
                case "punch": keys.Add(Key.F); break;
                case "hook": buttons.Add(MouseButton.Middle); break;
                case "parry": keys.Add(Key.F); break;
                case "interact": keys.Add(Key.E); break;
                default:
                    LinkPlugin.Log.LogWarning("unknown action " + action);
                    break;
            }
        }
    }
}
