// SPDX-License-Identifier: MIT
using System;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace UKMC.Link
{
    /// <summary>
    /// BepInEx entry point of the link proof. It starts the link thread, the
    /// virtual input feeder and the Harmony observers. ULTRAKILL does not
    /// deliver Update to behaviours added at runtime, so the per-frame work
    /// hangs off CameraController.LateUpdate, the same target the frame probe
    /// uses. The game also destroys the plugin object on a scene load, so all
    /// state lives for the process, not for the component.
    /// </summary>
    [BepInPlugin("dev.ukmc.link", "UKMC Link Probe", "0.1.0")]
    public sealed class LinkPlugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;

        private static InputFeeder feeder;
        private static LinkClient link;
        private static bool started;
        private static bool frameLogged;

        /// <summary>
        /// Appends one line to the host-readable proof transcript. BepInEx's
        /// log can be lost when the game dies before it flushes, so the proof
        /// keeps its own file in shared memory.
        /// </summary>
        internal static void Proof(string text)
        {
            try
            {
                File.AppendAllText(
                    @"Z:\dev\shm\ukmc-plugin-proof.log",
                    DateTime.UtcNow.ToString("HH:mm:ss.fff ") + text + "\n");
            }
            catch
            {
                // the transcript is best effort
            }
        }

        private void Awake()
        {
            Log = Logger;
            Proof("plugin awake");
            Application.runInBackground = true;
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += (scene, mode) =>
                Proof("scene loaded " + scene.name + " mode=" + mode);
            if (started)
            {
                return;
            }
            started = true;
            feeder = new InputFeeder();
            link = new LinkClient(feeder);
            link.Start();
            Harmony.CreateAndPatchAll(typeof(FrameDriverPatch), null);
            AttackPatches.Apply();
        }

        /// <summary>Runs on the Unity main thread from the LateUpdate postfix.</summary>
        internal static void Frame()
        {
            if (feeder == null || link == null)
            {
                return;
            }
            if (!frameLogged)
            {
                frameLogged = true;
                Log.LogInfo("frame driver running");
                Proof("frame driver running");
            }
            feeder.EnsureStarted();
            link.Tick();
        }

        private void OnDestroy()
        {
            // The plugin object goes away on a scene load, long before the
            // process. The link thread and the input feeder are process-wide,
            // so there is nothing to stop here.
            Proof("plugin object destroyed");
        }
    }

    [HarmonyPatch(typeof(NewMovement), "Update")]
    internal static class FrameDriverPatch
    {
        private static void Postfix()
        {
            LinkPlugin.Frame();
        }
    }
}
