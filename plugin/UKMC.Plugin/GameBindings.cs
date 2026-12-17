// SPDX-License-Identifier: MIT
// Reads the game's own input bindings, so injected input follows the player's settings.

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace UKMC.Plugin.BepInEx
{
    /// <summary>
    /// The game's effective key bindings.
    ///
    /// The game keeps its bindings in an Input System asset, and the player may
    /// rebind every action. The feeder presses these keys instead of fixed
    /// defaults, and an unbound action is skipped rather than guessed.
    /// </summary>
    internal static class GameBindings
    {
        private static bool logged;

        /// <summary>Log every action's effective bindings once.</summary>
        internal static void LogOnce()
        {
            if (logged)
            {
                return;
            }

            logged = true;
            try
            {
                UnityEngine.Object[] objects =
                    Resources.FindObjectsOfTypeAll(typeof(InputActionAsset));
                if (objects == null || objects.Length == 0)
                {
                    UkmcPlugin.Log.LogWarning("input bindings: no InputActionAsset in memory");
                    return;
                }

                for (int index = 0; index < objects.Length; index++)
                {
                    var asset = objects[index] as InputActionAsset;
                    if (asset == null)
                    {
                        continue;
                    }

                    UkmcPlugin.Log.LogInfo(
                        "bindings asset " + index + " name=" + asset.name
                        + " instance=" + asset.GetInstanceID());
                    foreach (InputActionMap map in asset.actionMaps)
                    {
                        foreach (InputAction action in map.actions)
                        {
                            var paths = new List<string>();
                            foreach (InputBinding binding in action.bindings)
                            {
                                if (!binding.isComposite && !string.IsNullOrEmpty(binding.effectivePath))
                                {
                                    paths.Add(binding.effectivePath);
                                }
                            }

                            if (paths.Count > 0)
                            {
                                UkmcPlugin.Log.LogInfo(
                                    "bind " + index + " " + map.name + "/" + action.name + " = "
                                    + string.Join(",", paths.ToArray()));
                            }
                        }
                    }
                }
            }
            catch (Exception error)
            {
                UkmcPlugin.Log.LogWarning("input bindings: dump failed: " + error);
            }
        }

        /// <summary>Whether the game's binding asset was found.</summary>
        internal static bool Available
        {
            get { return FindAsset() != null; }
        }

        /// <summary>The key bound to a keyboard action, if it is bound.</summary>
        internal static bool TryKey(string map, string action, out Key key)
        {
            key = default;
            InputAction found = Find(map, action);
            if (found == null)
            {
                return false;
            }

            foreach (InputBinding binding in found.bindings)
            {
                if (binding.isComposite || string.IsNullOrEmpty(binding.effectivePath))
                {
                    continue;
                }

                if (TryKeyboard(binding.effectivePath, out key))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>The mouse button bound to an action, if it is bound.</summary>
        internal static bool TryButton(string map, string action, out MouseButton button)
        {
            button = default;
            InputAction found = Find(map, action);
            if (found == null)
            {
                return false;
            }

            foreach (InputBinding binding in found.bindings)
            {
                if (binding.isComposite || string.IsNullOrEmpty(binding.effectivePath))
                {
                    continue;
                }

                if (TryMouse(binding.effectivePath, out button))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>The key bound to one part (up, down, left, right) of Move.</summary>
        internal static bool TryMove(string part, out Key key)
        {
            key = default;
            InputAction move = Find("Movement", "Move");
            if (move == null)
            {
                return false;
            }

            foreach (InputBinding binding in move.bindings)
            {
                if (!binding.isPartOfComposite
                    || string.IsNullOrEmpty(binding.effectivePath)
                    || !string.Equals(binding.name, part, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryKeyboard(binding.effectivePath, out key))
                {
                    return true;
                }
            }

            return false;
        }

        private static InputAction Find(string map, string action)
        {
            InputActionAsset asset = FindAsset();
            if (asset == null)
            {
                return null;
            }

            InputActionMap actionMap = asset.FindActionMap(map, false);
            return actionMap != null ? actionMap.FindAction(action, false) : null;
        }

        private static bool TryKeyboard(string path, out Key key)
        {
            key = default;
            if (!path.StartsWith("<Keyboard>/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string name = path.Substring(path.LastIndexOf('/') + 1);
            return Enum.TryParse(name, true, out key);
        }

        private static bool TryMouse(string path, out MouseButton button)
        {
            button = default;
            if (!path.StartsWith("<Mouse>/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string name = path.Substring(path.LastIndexOf('/') + 1);
            return Enum.TryParse(name, true, out button);
        }

        private static InputActionAsset FindAsset()
        {
            UnityEngine.Object[] objects =
                Resources.FindObjectsOfTypeAll(typeof(InputActionAsset));
            if (objects != null && objects.Length > 0)
            {
                return objects[0] as InputActionAsset;
            }

            return null;
        }
    }
}
