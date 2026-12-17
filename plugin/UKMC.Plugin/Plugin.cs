// SPDX-License-Identifier: MIT
// The BepInEx 5 host: config, Harmony setup and the startup log line.

using System;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace UKMC.Plugin.BepInEx
{
    /// <summary>
    /// The ULTRAKILL BepInEx plugin.
    ///
    /// This host owns only what needs the game: BepInEx config, Harmony and the
    /// Unity lifecycle. The validated settings and the startup line live in
    /// UKMC.Plugin.Core, and the link client will join them there.
    /// </summary>
    [BepInPlugin(PluginIdentity.Id, PluginIdentity.Name, PluginIdentity.Version)]
    public sealed class UkmcPlugin : BaseUnityPlugin
    {
        /// <summary>The live plugin, for Harmony patches.</summary>
        internal static UkmcPlugin Instance { get; private set; }

        /// <summary>The BepInEx log source, for code that has no plugin instance.</summary>
        internal static ManualLogSource Log { get; private set; }

        /// <summary>
        /// The Harmony instance lives for the process, not the plugin object.
        ///
        /// BepInEx's plugin object is destroyed on a scene load while the process
        /// keeps running, so a patch must not depend on the object or be removed
        /// in its OnDestroy.
        /// </summary>
        internal static Harmony Harmony { get; private set; }

        /// <summary>
        /// The focus policy the input loop reads.
        ///
        /// It is fed by the mod's `focus` message, not by a Win32 foreground
        /// check, and the input loop releases every virtual device when it
        /// stops accepting input.
        /// </summary>
        internal static FocusPolicy Focus { get; private set; }

        private static bool probeFired;
        private static bool linkStarted;
        private static UnityInputFeeder feeder;
        private static LinkClient link;
        private static UnityBlockWorld blockWorld;

        private ConfigEntry<string> transport;
        private ConfigEntry<string> focusSource;
        private ConfigEntry<bool> cameraFromMinecraft;
        private ConfigEntry<int> handshakeTimeoutMs;
        private ConfigEntry<int> reconnectDelayMs;
        private ConfigEntry<string> rendezvousDirectory;
        private ConfigEntry<bool> logProtocolRecords;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            // ULTRAKILL runs hidden behind Horizon's window, so it must keep
            // ticking while it does not have focus.
            UnityEngine.Application.runInBackground = true;

            this.BindConfig();

            PluginOptions options;
            try
            {
                options = this.ReadOptions();
                options.Validate();
            }
            catch (Exception error)
            {
                Logger.LogError("invalid configuration, the link stays off: " + error.Message);
                return;
            }

            Harmony = new Harmony(PluginIdentity.Id);
            MethodInfo target = AccessTools.Method(typeof(NewMovement), "Update");
            MethodInfo cameraTarget = AccessTools.Method(typeof(CameraController), "LateUpdate");
            if (target == null || cameraTarget == null)
            {
                Logger.LogError("Harmony target not found: NewMovement.Update or CameraController.LateUpdate");
                return;
            }

            Harmony.Patch(
                target,
                postfix: new HarmonyMethod(
                    typeof(NewMovementUpdatePatch),
                    nameof(NewMovementUpdatePatch.Postfix)));
            Harmony.Patch(
                cameraTarget,
                postfix: new HarmonyMethod(
                    typeof(CameraLateUpdatePatch),
                    nameof(CameraLateUpdatePatch.Postfix)));

            if (!linkStarted)
            {
                linkStarted = true;
                feeder = new UnityInputFeeder();
                blockWorld = new UnityBlockWorld();
                link = new LinkClient(
                    options,
                    feeder,
                    new UnityGameSnapshot(),
                    blockWorld.Listener,
                    string.IsNullOrEmpty(UnityEngine.Application.version)
                        ? "ULTRAKILL"
                        : "ULTRAKILL " + UnityEngine.Application.version,
                    new BepInExLinkLog(Logger));
                link.Start();
            }

            Focus = link.Focus;
            Logger.LogInfo(StartupReport.Format(options));
            Logger.LogInfo(Focus.Describe());
            Logger.LogInfo("Harmony patch applied: " + target.DeclaringType.FullName + "." + target.Name);
            foreach (MethodBase patched in Harmony.GetPatchedMethods())
            {
                Logger.LogInfo("Harmony owns: " + patched.DeclaringType.FullName + "." + patched.Name);
            }
            if (options.LogProtocolRecords)
            {
                Logger.LogInfo("protocol record logging is on");
            }
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
        }

        /// <summary>Run the per-frame link work from the main thread.</summary>
        internal static void Frame()
        {
            if (feeder == null || link == null)
            {
                return;
            }

            feeder.EnsureStarted();
            UnityFrameSource.Ensure(link);
            link.Tick();
            if (blockWorld != null)
            {
                blockWorld.Drain();
            }
        }

        /// <summary>
        /// Apply the Minecraft-owned camera after the game placed it.
        /// Runs from the CameraController.LateUpdate postfix.
        /// </summary>
        internal static void FollowCamera()
        {
            if (blockWorld == null || Instance == null || Instance.cameraFromMinecraft == null)
            {
                return;
            }

            blockWorld.FollowMinecraftCamera(Instance.cameraFromMinecraft.Value);
        }

        /// <summary>Record the first call of the startup Harmony probe, once.</summary>
        internal static void NoteHarmonyProbeFired()
        {
            if (probeFired)
            {
                return;
            }

            probeFired = true;
            Log.LogInfo("Harmony patch fired: NewMovement.Update");
        }

        private void BindConfig()
        {
            this.transport = this.Config.Bind(
                "Link",
                "Transport",
                "auto",
                new ConfigDescription(
                    "Frame transport preference: auto, shm or tcp.",
                    new AcceptableValueList<string>("auto", "shm", "tcp")));
            this.focusSource = this.Config.Bind(
                "Input",
                "FocusSource",
                "mod",
                new ConfigDescription(
                    "Where focus comes from: mod uses the Horizon focus message, always forces input on.",
                    new AcceptableValueList<string>("mod", "always")));
            this.cameraFromMinecraft = this.Config.Bind(
                "Input",
                "CameraFromMinecraft",
                false,
                "Test mode: let the Minecraft camera own the view and snap V1 to it. Must match the mod's Camera setting.");
            this.handshakeTimeoutMs = this.Config.Bind(
                "Link",
                "HandshakeTimeoutMs",
                PluginOptions.DefaultHandshakeTimeoutMs,
                new ConfigDescription(
                    "Handshake and per-record timeout in milliseconds.",
                    new AcceptableValueRange<int>(PluginOptions.MinTimeoutMs, PluginOptions.MaxTimeoutMs)));
            this.reconnectDelayMs = this.Config.Bind(
                "Link",
                "ReconnectDelayMs",
                PluginOptions.DefaultReconnectDelayMs,
                new ConfigDescription(
                    "Delay before re-reading a stale rendezvous file, in milliseconds.",
                    new AcceptableValueRange<int>(PluginOptions.MinTimeoutMs, PluginOptions.MaxTimeoutMs)));
            this.rendezvousDirectory = this.Config.Bind(
                "Link",
                "RendezvousDirectory",
                string.Empty,
                "Directory holding rendezvous.json. Empty uses the platform default.");
            this.logProtocolRecords = this.Config.Bind(
                "Debug",
                "LogProtocolRecords",
                false,
                "Log a summary of every control record. Secrets are still never logged.");
        }

        private PluginOptions ReadOptions()
        {
            return new PluginOptions
            {
                Transport = PluginOptions.ParseTransport(this.transport.Value),
                Focus = FocusPolicy.ParseFocusSource(this.focusSource.Value),
                HandshakeTimeoutMs = this.handshakeTimeoutMs.Value,
                ReconnectDelayMs = this.reconnectDelayMs.Value,
                RendezvousDirectory = this.rendezvousDirectory.Value ?? string.Empty,
                LogProtocolRecords = this.logProtocolRecords.Value,
            };
        }
    }
}
