// SPDX-License-Identifier: MIT
// The BepInEx 5 host: config, Harmony setup and the startup log line.

using System;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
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

        private ConfigEntry<string> transport;
        private ConfigEntry<int> handshakeTimeoutMs;
        private ConfigEntry<int> reconnectDelayMs;
        private ConfigEntry<string> rendezvousDirectory;
        private ConfigEntry<bool> logProtocolRecords;
        private Harmony harmony;
        private bool probeFired;
        private bool probeUnpatchPending;

        private void Awake()
        {
            Instance = this;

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

            this.harmony = new Harmony(PluginIdentity.Id);
            this.harmony.PatchAll(typeof(CameraControllerLateUpdatePatch));

            Logger.LogInfo(StartupReport.Format(options));
            Logger.LogInfo("Harmony patch applied: CameraController.LateUpdate");
            if (options.LogProtocolRecords)
            {
                Logger.LogInfo("protocol record logging is on");
            }
        }

        private void Update()
        {
            if (!this.probeUnpatchPending)
            {
                return;
            }

            this.probeUnpatchPending = false;
            MethodInfo target = AccessTools.Method(typeof(CameraController), "LateUpdate");
            if (target != null && this.harmony != null)
            {
                this.harmony.Unpatch(target, HarmonyPatchType.Postfix, PluginIdentity.Id);
                this.Logger.LogInfo("Harmony probe removed after its first call");
            }
        }

        private void OnDestroy()
        {
            if (this.harmony != null)
            {
                this.harmony.UnpatchSelf();
                this.harmony = null;
            }

            if (Instance == this)
            {
                Instance = null;
            }
        }

        /// <summary>Record the first call of the startup Harmony probe, once.</summary>
        internal void NoteHarmonyProbeFired()
        {
            if (this.probeFired)
            {
                return;
            }

            this.probeFired = true;
            this.probeUnpatchPending = true;
            this.Logger.LogInfo("Harmony patch fired: CameraController.LateUpdate");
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
                HandshakeTimeoutMs = this.handshakeTimeoutMs.Value,
                ReconnectDelayMs = this.reconnectDelayMs.Value,
                RendezvousDirectory = this.rendezvousDirectory.Value ?? string.Empty,
                LogProtocolRecords = this.logProtocolRecords.Value,
            };
        }
    }
}
