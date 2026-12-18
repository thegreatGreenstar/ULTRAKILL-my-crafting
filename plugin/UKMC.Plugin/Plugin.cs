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
        private static bool sceneHook;
        private static UnityInputFeeder feeder;
        private static LinkClient link;
        private static UnityBlockWorld blockWorld;
        private static ArenaStripper arena;
        private static bool lastV1Mode;
        private static bool devAutoPlayOn;

        /// <summary>Whether the test-only autoplay hook is on.</summary>
        internal static bool DevAutoPlayOn
        {
            get { return devAutoPlayOn; }
        }

        /// <summary>Whether V1 mode is driving right now.</summary>
        internal static bool V1ModeOn
        {
            get { return link != null && link.V1Mode; }
        }

        private ConfigEntry<string> transport;
        private ConfigEntry<string> focusSource;
        private ConfigEntry<bool> cameraFromMinecraft;
        private ConfigEntry<int> handshakeTimeoutMs;
        private ConfigEntry<int> reconnectDelayMs;
        private ConfigEntry<string> rendezvousDirectory;
        private ConfigEntry<bool> logProtocolRecords;
        private ConfigEntry<bool> devAutoPlay;
        private ConfigEntry<bool> devDropTest;
        private static bool devDropTestOn;
        private static int devDropTick;
        private static UnityEngine.Collider devDropCollider;
        private static int pendingPause = -1;
        private static bool momentumFrozen;
        private static bool frozenKinematic;
        private static UnityEngine.Vector3 frozenVelocity;
        private static UnityEngine.Vector3 frozenAngular;
        private static float nextUpdateLog;
        private static bool pauseReported;
        private static bool pauseReportKnown;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            // ULTRAKILL runs hidden behind Horizon's window, so it must keep
            // ticking while it does not have focus.
            UnityEngine.Application.runInBackground = true;

            this.BindConfig();

            // ULTRAKILL destroys this component when a level loads, so the
            // per-frame work runs on its own hidden object instead.
            var ticker = new UnityEngine.GameObject("ukmc plugin ticker");
            ticker.hideFlags = UnityEngine.HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(ticker);
            ticker.AddComponent<UkmcTicker>();

            devAutoPlayOn = this.devAutoPlay != null && this.devAutoPlay.Value;
            devDropTestOn = this.devDropTest != null && this.devDropTest.Value;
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
                prefix: new HarmonyMethod(
                    typeof(NewMovementUpdatePatch),
                    nameof(NewMovementUpdatePatch.Prefix)),
                postfix: new HarmonyMethod(
                    typeof(NewMovementUpdatePatch),
                    nameof(NewMovementUpdatePatch.Postfix)));
            Harmony.Patch(
                cameraTarget,
                postfix: new HarmonyMethod(
                    typeof(CameraLateUpdatePatch),
                    nameof(CameraLateUpdatePatch.Postfix)));
            MethodInfo handleInputs = AccessTools.Method(typeof(NewMovement), "HandleInputs");
            if (handleInputs != null)
            {
                Harmony.Patch(
                    handleInputs,
                    postfix: new HarmonyMethod(
                        typeof(HandleInputsPatch),
                        nameof(HandleInputsPatch.Postfix)));
            }

            MethodInfo move = AccessTools.Method(typeof(NewMovement), "Move");
            if (move != null)
            {
                Harmony.Patch(
                    move,
                    prefix: new HarmonyMethod(
                        typeof(MovePatch),
                        nameof(MovePatch.Prefix)),
                    postfix: new HarmonyMethod(
                        typeof(MovePatch),
                        nameof(MovePatch.Postfix)));
            }
            else
            {
                Logger.LogWarning("Harmony target not found: NewMovement.Move");
            }

            HookScenes();
            if (arena == null)
            {
                arena = new ArenaStripper();
            }

            if (!linkStarted)
            {
                linkStarted = true;
                feeder = new UnityInputFeeder();
                blockWorld = new UnityBlockWorld();
                link = new LinkClient(
                    options,
                    feeder,
                    new UnityGameSnapshot(blockWorld),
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

        private void Update()
        {
            // Replaced by the persistent ticker below; kept empty so a scene
            // that re-enables the component does not double the work.
        }

        /// <summary>
        /// Per-frame plugin work, driven by the persistent ticker because
        /// ULTRAKILL destroys the plugin component when a level loads.
        /// </summary>
        internal static void UpdateWork()
        {
            AutoPlay();
            ApplyPendingPause();
            ReportPause();
            if (UnityEngine.Time.realtimeSinceStartup >= nextUpdateLog)
            {
                nextUpdateLog = UnityEngine.Time.realtimeSinceStartup + 5f;
                OptionsManager options = MonoSingleton<OptionsManager>.Instance;
                Log.LogInfo(
                    "update alive: pending " + pendingPause
                    + ", timeScale " + UnityEngine.Time.timeScale
                    + ", game paused " + (options != null && options.paused)
                    + ", momentum frozen " + momentumFrozen);
            }
        }

        /// <summary>Queued from the link thread; applied on the main thread.</summary>
        internal static void RequestPause(bool paused)
        {
            UkmcPlugin.Log.LogInfo("pause from the wire: " + paused);
            System.Threading.Interlocked.Exchange(ref pendingPause, paused ? 1 : 0);
        }

        /// <summary>
        /// Freeze V1's momentum while the other game is paused, and give it
        /// back on resume. This is deliberately not a pause: cross-pausing is
        /// off until both games are fully initialized (V1 landed and movement
        /// is live), and freezing only stops V1 drifting or falling while
        /// Minecraft is away. Menus are left alone, since a game can only be
        /// paused in gameplay.
        /// </summary>
        private static void ApplyPendingPause()
        {
            int request = System.Threading.Interlocked.Exchange(ref pendingPause, -1);
            if (request < 0)
            {
                return;
            }

            NewMovement v1 = MonoSingleton<NewMovement>.Instance;
            string scene = SceneHelper.CurrentScene;
            bool menu = string.IsNullOrEmpty(scene)
                || scene.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0;
            if (v1 == null || v1.rb == null || menu)
            {
                return;
            }

            if (request == 1 && !momentumFrozen)
            {
                momentumFrozen = true;
                frozenKinematic = v1.rb.isKinematic;
                frozenVelocity = v1.rb.velocity;
                frozenAngular = v1.rb.angularVelocity;
                v1.rb.isKinematic = true;
                Log.LogInfo("pause: minecraft paused, V1 momentum frozen at " + frozenVelocity.ToString("0.0"));
            }
            else if (request == 0 && momentumFrozen)
            {
                momentumFrozen = false;
                v1.rb.isKinematic = frozenKinematic;
                v1.rb.velocity = frozenVelocity;
                v1.rb.angularVelocity = frozenAngular;
                Log.LogInfo("pause: minecraft resumed, V1 momentum restored");
            }
        }

        /// <summary>Send this game's own pause changes to the mod.</summary>
        private static void ReportPause()
        {
            if (link == null)
            {
                return;
            }

            OptionsManager options = MonoSingleton<OptionsManager>.Instance;
            if (options == null)
            {
                return;
            }

            bool paused = options.paused;
            if (pauseReportKnown && paused != pauseReported)
            {
                link.SendPause(paused);
            }

            pauseReported = paused;
            pauseReportKnown = true;
        }

        private void OnDestroy()
        {
            Log.LogInfo("ukmc plugin component destroyed");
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
            if (link != null)
            {
                // Real input is switched off only while the Minecraft window
                // is the one in focus: there the virtual devices drive. With
                // ULTRAKILL in focus the player uses it directly.
                feeder.SetPhysicalOff(link.V1Mode && link.Focus.Focused);
            }
            UnityFrameSource.Ensure(link);
            AutoPlay();
            DropTest();
            link.Tick();
            if (blockWorld != null)
            {
                // Walking in Steve mode moves the puppet away from the last
                // pairing, so a mode change re-pairs it with V1.
                if (link.V1Mode != lastV1Mode)
                {
                    lastV1Mode = link.V1Mode;
                    blockWorld.RequestReanchor();
                }
            }

            if (arena != null)
            {
                // Keep ULTRAKILL's own floor until the pairing exists: V1
                // would otherwise fall out of the sandbox while the streamed
                // section is still on its way.
                arena.Keep(link.V1Mode && blockWorld != null && blockWorld.Anchored);
            }

            if (blockWorld != null)
            {
                blockWorld.GroundNets(link.V1Mode);
                blockWorld.ReportGroundUnderV1();
            }

            if (blockWorld != null)
            {
                blockWorld.Drain();
            }
        }

        /// <summary>
        /// Subscribe once to scene loads. The plugin object does not survive a
        /// scene load, so the handler is static and the guard is a static flag.
        /// </summary>
        private static void HookScenes()
        {
            if (sceneHook)
            {
                return;
            }

            sceneHook = true;
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;
        }

        private static void OnSceneLoaded(
            UnityEngine.SceneManagement.Scene scene,
            UnityEngine.SceneManagement.LoadSceneMode mode)
        {
            if (arena != null)
            {
                arena.OnSceneLoaded();
            }

            if (blockWorld != null)
            {
                blockWorld.OnSceneLoaded();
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

        /// <summary>
        /// Test-only: an unattended run boots into a scene with the pause menu
        /// over it, and no person can dismiss it. UnPause restores the play
        /// state, so the scripted inputs reach V1.
        /// </summary>
        /// <summary>
        /// Test-only: prove the streamed section is the only ground by
        /// removing it for three frames. V1 must fall while it is gone and
        /// land back on the same surface when it returns. It runs every
        /// frame, not from the once-a-second autoplay tick.
        /// </summary>
        private static void DropTest()
        {
            if (!devDropTestOn || link == null || !link.V1Mode)
            {
                return;
            }

            NewMovement nm = MonoSingleton<NewMovement>.Instance;
            if (nm == null || nm.playerCollider == null || nm.rb == null)
            {
                return;
            }

            devDropTick++;
            int phase = devDropTick % 600;
            bool deep = devDropTick / 600 == 9;
            int window = deep ? 180 : 3;
            string tag = deep ? "dev deep drop: " : "dev drop test: ";
            // Right after a restore V1 is a little airborne, so the game's
            // own slam runs into the section below and its landing path is
            // exercised without a person at the controls.
            if (phase == 130 && !nm.gc.heavyFall)
            {
                nm.Slamdown(100f);
                Log.LogInfo("dev slam test: slammed from feet "
                    + nm.playerCollider.bounds.min.y.ToString("0.00"));
            }
            if (phase == 120)
            {
                UnityEngine.RaycastHit hit;
                bool found = UnityEngine.Physics.Raycast(
                    nm.playerCollider.bounds.min + UnityEngine.Vector3.up * 0.05f,
                    UnityEngine.Vector3.down,
                    out hit,
                    1f,
                    1 << 8,
                    UnityEngine.QueryTriggerInteraction.Ignore);
                if (found && hit.collider != null && hit.collider.name.StartsWith("ukmc-section"))
                {
                    devDropCollider = hit.collider;
                    devDropCollider.enabled = false;
                    Log.LogInfo(tag + "removed " + devDropCollider.name
                        + ", feet " + nm.playerCollider.bounds.min.y.ToString("0.00"));
                }
            }
            else if ((phase == 120 + window || phase == 500) && devDropCollider != null)
            {
                devDropCollider.enabled = true;
                Log.LogInfo(tag + "restored " + devDropCollider.name
                    + ", feet " + nm.playerCollider.bounds.min.y.ToString("0.00")
                    + ", v " + nm.rb.velocity.ToString("0.0"));
                devDropCollider = null;
            }
        }

        private static void AutoPlay()
        {
            if (!devAutoPlayOn)
            {
                return;
            }

            if (UnityEngine.Time.unscaledTime < nextAutoPlayLog)
            {
                return;
            }

            nextAutoPlayLog = UnityEngine.Time.unscaledTime + 1f;
            OptionsManager options = MonoSingleton<OptionsManager>.Instance;
            if (options == null)
            {
                Log.LogInfo("dev autoplay: no OptionsManager");
                return;
            }

            object paused = typeof(OptionsManager)
                .GetField("paused", BindingFlags.NonPublic | BindingFlags.Instance)
                ?.GetValue(options);
            InputManager input = MonoSingleton<InputManager>.Instance;
            if (input != null && input.InputSource != null)
            {
                input.InputSource.Actions.asset.Enable();
            }

            NewMovement nm = MonoSingleton<NewMovement>.Instance;
            if (nm != null && !nm.activated)
            {
                nm.activated = true;
                Log.LogInfo("dev autoplay: activated the player");
            }

            if (nm != null)
            {
                // frozen and slowMode may be declared on a base class, so
                // the field search walks the hierarchy and sets by FieldInfo.
                System.Reflection.FieldInfo frozen = HarmonyLib.AccessTools.Field(typeof(NewMovement), "frozen");
                System.Reflection.FieldInfo slow = HarmonyLib.AccessTools.Field(typeof(NewMovement), "slowMode");
                Log.LogInfo("dev autoplay gates: frozen field " + (frozen != null)
                    + (frozen != null ? ", value " + frozen.GetValue(nm) : string.Empty)
                    + ", slowMode field " + (slow != null)
                    + (slow != null ? ", value " + slow.GetValue(nm) : string.Empty));
                if (frozen != null)
                {
                    frozen.SetValue(nm, false);
                }

                if (slow != null)
                {
                    slow.SetValue(nm, false);
                }
            }

            if (nm != null && nm.rb != null && nm.rb.isKinematic)
            {
                Log.LogInfo("dev autoplay: rb was kinematic, unfreezing");
                nm.rb.isKinematic = false;
            }

            if (nm != null && nm.rb != null
                && nm.rb.constraints != UnityEngine.RigidbodyConstraints.FreezeRotation)
            {
                Log.LogInfo("dev autoplay: constraints " + nm.rb.constraints + " -> FreezeRotation");
                nm.rb.constraints = UnityEngine.RigidbodyConstraints.FreezeRotation;
            }

            if (nm != null && nm.gameObject.GetComponent<ContactProbe>() == null)
            {
                nm.gameObject.AddComponent<ContactProbe>();
                Log.LogInfo("dev autoplay: contact probe attached");
            }

            if (nm != null && nm.rb != null)
            {
                Log.LogInfo(
                    "dev autoplay rb: kinematic " + nm.rb.isKinematic
                    + ", constraints " + nm.rb.constraints
                    + ", detect " + nm.rb.detectCollisions
                    + ", gravity " + nm.rb.useGravity
                    + ", v " + nm.rb.velocity.ToString("0.0"));
            }

            GameStateManager states = GameStateManager.Instance;
            Log.LogInfo(
                "dev autoplay: paused " + (paused ?? "?")
                + ", pauseMenu " + (options.pauseMenu != null && options.pauseMenu.activeSelf)
                + ", optionsMenu " + (options.optionsMenu != null && options.optionsMenu.gameObject.activeSelf)
                + ", timeScale " + UnityEngine.Time.timeScale
                + ", cursor " + UnityEngine.Cursor.lockState
                + ", inputLocked " + (states != null && states.PlayerInputLocked)
                + ", dead " + (MonoSingleton<NewMovement>.Instance != null && MonoSingleton<NewMovement>.Instance.dead)
                + ", enabled " + (MonoSingleton<NewMovement>.Instance != null && MonoSingleton<NewMovement>.Instance.enabled)
                + ", gc onGround " + (MonoSingleton<NewMovement>.Instance != null && MonoSingleton<NewMovement>.Instance.gc.onGround)
                + ", applied " + (link != null ? link.AppliedInputs.ToString() : "none")
                + ", inputDir " + (nm != null && HarmonyLib.AccessTools.Field(typeof(NewMovement), "inputDir") != null
                    ? ((UnityEngine.Vector3)HarmonyLib.AccessTools.Field(typeof(NewMovement), "inputDir").GetValue(nm)).ToString("0.0")
                    : "none")
                + ", handleInputs " + HandleInputsPatch.Calls
                + ", post " + HandleInputsPatch.Last
                + ", update entry " + NewMovementUpdatePatch.Entry
                + ", move probe " + MovePatch.Calls + " " + MovePatch.Last
                + ", contact " + ContactProbe.Last
                + ", camera " + (MonoSingleton<CameraController>.Instance != null && MonoSingleton<CameraController>.Instance.activated)
                + ", move " + (input != null && input.InputSource != null ? input.InputSource.Move.Action.ReadValue<UnityEngine.Vector2>().ToString("0.0") : "none")
                + ", jump " + (input != null && input.InputSource != null ? input.InputSource.Jump.Action.ReadValue<float>().ToString("0.0") : "none")
                + ", dodge " + (input != null && input.InputSource != null ? input.InputSource.Dodge.ReadValue<float>().ToString("0.0") : "none")
                + ", rb v " + (MonoSingleton<NewMovement>.Instance != null && MonoSingleton<NewMovement>.Instance.rb != null ? MonoSingleton<NewMovement>.Instance.rb.velocity.ToString("0.0") : "none")
                + ", feeder updates " + (feeder != null ? feeder.Updates.ToString() : "none")
                + ", kb " + (UnityEngine.InputSystem.Keyboard.current != null ? UnityEngine.InputSystem.Keyboard.current.name : "none")
               );
            // The menu pauses itself every frame (mainMenu), so unpausing it
            // just re-opens it: only force the play state in gameplay.
            string scene = SceneHelper.CurrentScene;
            bool menu = string.IsNullOrEmpty(scene)
                || scene.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!menu)
            {
                if (states != null && states.PlayerInputLocked)
                {
                    var active = typeof(GameStateManager)
                        .GetField("activeStates", BindingFlags.NonPublic | BindingFlags.Instance)
                        ?.GetValue(states) as System.Collections.IDictionary;
                    if (active != null)
                    {
                        var keys = new System.Collections.Generic.List<string>();
                        foreach (object key in active.Keys)
                        {
                            keys.Add(key as string ?? string.Empty);
                        }

                        foreach (string key in keys)
                        {
                            if (!string.IsNullOrEmpty(key))
                            {
                                states.PopState(key);
                                Log.LogInfo("dev autoplay: popped state " + key);
                            }
                        }
                    }
                }

                // The paused flag lives on a base class, so it is not read here:
                // just force the play state every second while autoplaying.
                options.UnPause();
                Log.LogInfo("dev autoplay: forced unpause");
            }

            // A direct --scene boot skips initialisation the game needs for
            // input, so the level is loaded from a normal boot instead, once
            // the menus are out of the way.
            if (autoSceneAt == 0f)
            {
                autoSceneAt = UnityEngine.Time.unscaledTime + 8f;
            }

            if (!autoSceneLoaded
                && !options.pauseMenu.activeSelf
                && UnityEngine.Time.unscaledTime >= autoSceneAt)
            {
                autoSceneLoaded = true;
                Log.LogInfo("dev autoplay: loading uk_construct from a normal boot");
                SceneHelper.LoadScene("uk_construct");
            }
        }

        private static float nextAutoPlayLog;
        private static float autoSceneAt;
        private static bool autoSceneLoaded;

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
            this.devAutoPlay = this.Config.Bind(
                "Debug",
                "DevAutoPlay",
                false,
                "Test-only: dismiss the pause menu so an unattended run reaches the play state.");
            this.devDropTest = this.Config.Bind(
                "Debug",
                "DevDropTest",
                false,
                "Test-only: briefly disable the streamed section under V1 to prove it falls, then lands back on it.");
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

    /// <summary>Per-frame driver that outlives the plugin component.</summary>
    internal sealed class UkmcTicker : UnityEngine.MonoBehaviour
    {
        private void Update()
        {
            UkmcPlugin.UpdateWork();
        }
    }
}
