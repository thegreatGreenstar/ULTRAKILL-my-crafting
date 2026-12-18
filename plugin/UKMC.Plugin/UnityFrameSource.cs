// SPDX-License-Identifier: MIT
// Captures V1's held weapon and arms as frame planes for the Horizon overlay.

using System;
using System.Collections.Generic;
using UKMC.Protocol;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace UKMC.Plugin.BepInEx
{
    /// <summary>
    /// The frame producer: renders V1's held weapon and arms, on a transparent
    /// background, into the negotiated plane size and submits it to the link.
    ///
    /// ULTRAKILL draws the weapon and arm on a dedicated layer from a HUD camera
    /// that renders only that layer with a depth clear. A private camera copies
    /// that camera and renders the same layer into our texture, so the world
    /// never reaches the picture. The readback is throttled: a 1024x576 RGBA
    /// frame is 2.36 MB and the overlay only needs a steady stream. It is also
    /// asynchronous: the GPU copy is requested after the render and the pixels
    /// arrive in a callback, so the main thread never waits for the GPU. Only
    /// one request is in flight at a time, because the texture must not change
    /// while it is being read.
    ///
    /// TODO(#55): When adding main-camera effects (muzzle flashes, beams,
    /// coins, explosions), do NOT re-enable full Main Camera rendering in
    /// Plugin.SyncHiddenMainCamera: culling the hidden world doubles ULTRAKILL
    /// FPS. Capture effect layers with a dedicated transparent camera or mask
    /// out static environment layers, and stay within Horizon's 1024 px / 4 MiB
    /// dynamic texture budget.
    /// </summary>
    internal sealed class UnityFrameSource : MonoBehaviour
    {
        private const float IntervalSeconds = 1f / 60f;

        private LinkClient link;
        private UnityBlockWorld blockWorld;
        private Camera camera;
        private Camera viewSource;
        private Camera viewCamera;
        private Camera worldCamera;
        private RenderTexture capture;
        private bool pending;
        private byte[] pixels;
        private float nextCapture;
        private int frames;
        private float rateStart;
        private bool rateLogged;
        private bool started;
        private bool failed;
        private bool loggedScene;
        private HudCanvas[] hudCanvases;
        private HudCapture activeHud;
        private float nextCanvasRefresh;
        private string loggedCanvases;
        private Camera effectCamera;
        private int effectMask;
        private float nextEffectRefresh;
        private int loggedEffectMask;

        /// <summary>Attach to the main camera once it exists, and keep the link current.</summary>
        internal static void Ensure(LinkClient link, UnityBlockWorld blockWorld)
        {
            CameraController controller = MonoSingleton<CameraController>.Instance;
            if (controller == null || controller.cam == null)
            {
                return;
            }

            UnityFrameSource source = controller.cam.GetComponent<UnityFrameSource>();
            if (source == null)
            {
                source = controller.cam.gameObject.AddComponent<UnityFrameSource>();
            }

            source.link = link;
            source.blockWorld = blockWorld;
            source.camera = controller.cam;
            if (source.viewSource == null)
            {
                source.viewSource = FindViewCamera();
            }
        }

        /// <summary>The camera that renders only the weapon and arm layer.</summary>
        private static Camera FindViewCamera()
        {
            Camera[] cameras = Camera.allCameras;
            int weaponLayer = -1;
            GunControl guns = MonoSingleton<GunControl>.Instance;
            if (guns != null && guns.currentWeapon != null)
            {
                weaponLayer = guns.currentWeapon.gameObject.layer;
            }

            foreach (Camera cam in cameras)
            {
                if (weaponLayer >= 0
                    && cam.cullingMask == (1 << weaponLayer)
                    && cam.clearFlags == CameraClearFlags.Depth)
                {
                    return cam;
                }
            }

            foreach (Camera cam in cameras)
            {
                if (cam.name.IndexOf("HUD", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return cam;
                }
            }

            return null;
        }

        private void Update()
        {
            if (this.link == null || this.camera == null)
            {
                return;
            }

            if (!this.loggedScene)
            {
                this.loggedScene = true;
                this.LogScene();
            }

            if (!this.link.V1Mode)
            {
                this.ReleaseHud();
                return;
            }

            if (Time.unscaledTime < this.nextCapture)
            {
                return;
            }

            int activeTarget = Application.targetFrameRate;
            float interval = activeTarget > 0 && activeTarget < 60
                ? 1f / activeTarget
                : IntervalSeconds;
            this.nextCapture = Time.unscaledTime + interval;

            FrameLimits limits;
            try
            {
                limits = this.link.FrameLimits;
            }
            catch (Exception)
            {
                return;
            }

            if (limits == null)
            {
                return;
            }

            try
            {
                this.Capture(limits);
                this.failed = false;
            }
            catch (Exception error)
            {
                if (!this.failed)
                {
                    this.failed = true;
                    UkmcPlugin.Log.LogWarning("frame capture failed: " + error);
                }
            }
        }

        private void Capture(FrameLimits limits)
        {
            if (this.pending)
            {
                return;
            }

            Camera source = this.viewSource != null ? this.viewSource : FindViewCamera();
            if (source == null)
            {
                throw new InvalidOperationException("no viewmodel camera found");
            }

            int width = limits.WidthMax;
            int height = limits.HeightMax;
            if (this.capture == null || this.capture.width != width || this.capture.height != height)
            {
                this.ReleaseTextures();
                this.capture = new RenderTexture(
                    width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                this.capture.Create();
                if (!this.capture.IsCreated())
                {
                    throw new InvalidOperationException("capture texture could not be created");
                }
            }

            this.EnsureViewCamera(source);
            this.EnsureHudCanvases();
            // The weapon light is stubbed for later (ViewmodelLighting.cs).
            this.EnsureWorldCamera();
            if (this.blockWorld != null)
            {
                this.blockWorld.SetOccluders(true);
            }

            try
            {
                // ULTRAKILL's real view over a transparent sky. The streamed
                // Minecraft sections write depth only, so wherever a Minecraft
                // block is in front ULTRAKILL draws nothing and the world shows.
                this.worldCamera.Render();
            }
            finally
            {
                if (this.blockWorld != null)
                {
                    this.blockWorld.SetOccluders(false);
                }
            }

            this.viewCamera.Render();
            if (this.hudCanvases.Length > 0)
            {
                if (this.activeHud == null)
                {
                    this.activeHud = new HudCapture(this.viewCamera, source, this.hudCanvases);
                }

                CameraClearFlags savedClear = this.viewCamera.clearFlags;
                try
                {
                    this.viewCamera.clearFlags = CameraClearFlags.Depth;
                    this.viewCamera.Render();
                }
                finally
                {
                    this.viewCamera.clearFlags = savedClear;
                }
            }

            this.pending = true;
            AsyncGPUReadback.Request(
                this.capture,
                0,
                TextureFormat.RGBA32,
                request => this.OnReadback(request, width, height));
        }

        /// <summary>Submit the pixels once the GPU copy has finished.</summary>
        private void OnReadback(AsyncGPUReadbackRequest request, int width, int height)
        {
            this.pending = false;
            if (request.hasError)
            {
                if (!this.failed)
                {
                    this.failed = true;
                    UkmcPlugin.Log.LogWarning("frame readback failed on the GPU");
                }

                return;
            }

            NativeArray<Color32> colors = request.GetData<Color32>();
            if (colors.Length == 0)
            {
                return;
            }

            // The readback rows already match the BottomLeft wire order on this
            // setup (a flip made the picture upside down in game), so the bytes
            // are copied as they are. SubmitFrame serializes the plane before
            // returning, so one buffer is reused instead of 2.36 MB per frame.
            if (this.pixels == null || this.pixels.Length != colors.Length * 4)
            {
                this.pixels = new byte[colors.Length * 4];
            }

            byte[] pixels = this.pixels;
            using (NativeArray<byte> bytes = colors.Reinterpret<byte>(4))
            {
                bytes.CopyTo(pixels);
            }

            if (this.frames == 0)
            {
                this.rateStart = Time.unscaledTime;
            }

            this.frames++;
            float elapsed = Time.unscaledTime - this.rateStart;
            if (!this.rateLogged && elapsed >= 5f)
            {
                this.rateLogged = true;
                UkmcPlugin.Log.LogInfo(
                    "viewmodel capture " + (this.frames / elapsed).ToString("0.0")
                    + " fps over " + elapsed.ToString("0.0") + " s");
            }

            if (!this.started)
            {
                int opaque = 0;
                for (int i = 3; i < pixels.Length; i += 4 * 256)
                {
                    if (pixels[i] != 0)
                    {
                        opaque++;
                    }
                }

                this.started = true;
                UkmcPlugin.Log.LogInfo(
                    "viewmodel capture started " + width + "x" + height
                    + " sampledAlpha=" + opaque);
            }

            if (this.link == null || !this.link.Connected || this.link.FrameLimits == null)
            {
                return;
            }

            var planes = new List<FramePlane>(1)
            {
                new FramePlane(
                    PlanePurpose.SceneColor,
                    PlaneFormat.Rgba8,
                    PlaneOrigin.BottomLeft,
                    pixels,
                    false),
            };
            this.link.SubmitFrame(planes);
        }

        private void EnsureViewCamera(Camera source)
        {
            if (this.viewCamera == null)
            {
                var go = new GameObject("UKMC viewmodel capture");
                go.hideFlags = HideFlags.HideAndDontSave;
                this.viewCamera = go.AddComponent<Camera>();
                this.viewCamera.enabled = false;
            }

            this.viewCamera.CopyFrom(source);
            this.viewCamera.enabled = false;
            this.viewCamera.allowHDR = false;
            this.viewCamera.allowMSAA = false;
            this.viewCamera.targetTexture = this.capture;
            // Depth only: the world pass already filled the colour.
            this.viewCamera.clearFlags = CameraClearFlags.Depth;
            this.viewCamera.transform.position = source.transform.position;
            this.viewCamera.transform.rotation = source.transform.rotation;
        }

        /// <summary>
        /// Track the layers ULTRAKILL's effect objects occupy, refreshed every
        /// two seconds, and log them so a run shows what the picture includes.
        /// The objects themselves are ULTRAKILL's; nothing is copied.
        /// </summary>
        private void EnsureEffectLayers()
        {
            if (Time.unscaledTime < this.nextEffectRefresh)
            {
                return;
            }

            this.nextEffectRefresh = Time.unscaledTime + 2f;
            this.effectMask = WorldEffects.LayerMask();
            if (this.effectMask == this.loggedEffectMask)
            {
                return;
            }

            this.loggedEffectMask = this.effectMask;
            var names = new List<string>();
            for (int layer = 0; layer < 32; layer++)
            {
                if ((this.effectMask & (1 << layer)) != 0)
                {
                    names.Add(layer + "(" + LayerMask.LayerToName(layer) + ")");
                }
            }

            UkmcPlugin.Log.LogInfo(
                "effect layers: " + (names.Count == 0 ? "none" : string.Join(",", names.ToArray())));
        }

        /// <summary>
        /// A camera copying the real Main Camera, drawing only the effect
        /// layers into the picture after the weapon with a depth clear.
        /// </summary>
        private void EnsureEffectCamera()
        {
            if (this.effectCamera == null)
            {
                var go = new GameObject("UKMC effect capture");
                go.hideFlags = HideFlags.HideAndDontSave;
                this.effectCamera = go.AddComponent<Camera>();
                this.effectCamera.enabled = false;
            }

            this.effectCamera.CopyFrom(this.camera);
            this.effectCamera.enabled = false;
            this.effectCamera.targetTexture = this.capture;
            this.effectCamera.clearFlags = CameraClearFlags.Depth;
            this.effectCamera.cullingMask = this.effectMask;
            this.effectCamera.allowHDR = false;
            this.effectCamera.allowMSAA = false;
            this.effectCamera.transform.position = this.camera.transform.position;
            this.effectCamera.transform.rotation = this.camera.transform.rotation;
        }

        /// <summary>
        /// A camera copying the real Main Camera, drawing ULTRAKILL's view into
        /// the picture over a transparent sky.
        /// </summary>
        private void EnsureWorldCamera()
        {
            if (this.worldCamera == null)
            {
                var go = new GameObject("UKMC world capture");
                go.hideFlags = HideFlags.HideAndDontSave;
                this.worldCamera = go.AddComponent<Camera>();
                this.worldCamera.enabled = false;
            }

            this.worldCamera.CopyFrom(this.camera);
            this.worldCamera.enabled = false;
            this.worldCamera.targetTexture = this.capture;
            this.worldCamera.clearFlags = CameraClearFlags.SolidColor;
            this.worldCamera.cullingMask = UkmcPlugin.MainCameraCullingMask;
            this.worldCamera.backgroundColor = new Color(0f, 0f, 0f, 0f);
            this.worldCamera.allowHDR = false;
            this.worldCamera.allowMSAA = false;
            DisablePostProcessing(this.worldCamera);
            this.worldCamera.transform.position = this.camera.transform.position;
            this.worldCamera.transform.rotation = this.camera.transform.rotation;
        }

        /// <summary>
        /// URP's post-processing pass fills alpha with 1 over the whole frame,
        /// which would turn the transparent sky into an opaque wall, so it is
        /// switched off on a capture camera through reflection.
        /// </summary>
        private static void DisablePostProcessing(Camera camera)
        {
            if (camera == null)
            {
                return;
            }

            Component data = camera.GetComponent("UniversalAdditionalCameraData");
            if (data == null)
            {
                return;
            }

            System.Type type = data.GetType();
            System.Reflection.PropertyInfo property = type.GetProperty("renderPostProcessing");
            if (property != null && property.CanWrite)
            {
                property.SetValue(data, false, null);
            }

            property = type.GetProperty("antialiasing");
            if (property != null && property.CanWrite)
            {
                property.SetValue(data, 0, null);
            }
        }

        /// <summary>
        /// The HUD canvases to composite into the picture, refreshed every two
        /// seconds because scenes add and drop them. Only root, active,
        /// non-world canvases qualify; each carries the layers its tree uses.
        /// </summary>
        private void EnsureHudCanvases()
        {
            if (this.hudCanvases != null && Time.unscaledTime < this.nextCanvasRefresh)
            {
                return;
            }

            this.nextCanvasRefresh = Time.unscaledTime + 2f;
            var candidates = new List<Canvas>();
            HudController hud = HudController.Instance;
            if (hud != null)
            {
                CollectCanvases(candidates, hud.gameObject);
                CollectCanvases(candidates, hud.gunCanvas);
                CollectCanvases(candidates, hud.styleMeter);
                CollectCanvases(candidates, hud.styleInfo);
            }

            CanvasController canvasController = UnityEngine.Object.FindObjectOfType<CanvasController>();
            if (canvasController != null && canvasController.crosshair != null)
            {
                CollectCanvases(candidates, canvasController.crosshair.gameObject);
            }

            if (candidates.Count == 0)
            {
                // No HUD controller in this scene: fall back to every root
                // screen canvas.
                foreach (Canvas canvas in UnityEngine.Object.FindObjectsOfType<Canvas>())
                {
                    if (canvas != null && canvas.rootCanvas == canvas)
                    {
                        candidates.Add(canvas);
                    }
                }
            }

            var found = new List<HudCanvas>();
            var names = new List<string>();
            var seen = new HashSet<int>();
            foreach (Canvas canvas in candidates)
            {
                if (canvas == null
                    || !canvas.isActiveAndEnabled
                    || !canvas.gameObject.activeInHierarchy
                    || canvas.renderMode == RenderMode.WorldSpace
                    || !seen.Add(canvas.GetInstanceID()))
                {
                    continue;
                }

                int mask = 0;
                foreach (Transform child in canvas.GetComponentsInChildren<Transform>(true))
                {
                    mask |= 1 << child.gameObject.layer;
                }

                found.Add(new HudCanvas(canvas, mask));
                names.Add(
                    canvas.name + "(" + canvas.renderMode + ",order " + canvas.sortingOrder + ")");
            }

            string signature = string.Join(",", names.ToArray());
            if (signature != this.loggedCanvases)
            {
                this.ReleaseHud();
                this.loggedCanvases = signature;
                UkmcPlugin.Log.LogInfo(
                    "hud canvases: " + (signature.Length == 0 ? "none" : signature));
            }

            this.hudCanvases = found.ToArray();
        }

        /// <summary>Every canvas under a HUD object, active or not yet checked.</summary>
        private static void CollectCanvases(List<Canvas> into, GameObject root)
        {
            if (root == null)
            {
                return;
            }

            foreach (Canvas canvas in root.GetComponentsInChildren<Canvas>(true))
            {
                into.Add(canvas);
            }
        }

        /// <summary>One root canvas and the layers its tree occupies.</summary>
        private readonly struct HudCanvas
        {
            internal HudCanvas(Canvas canvas, int mask)
            {
                this.Canvas = canvas;
                this.Mask = mask;
            }

            internal Canvas Canvas { get; }

            internal int Mask { get; }
        }

        /// <summary>
        /// Points the HUD canvases at the capture camera for one render and
        /// restores every changed value afterwards. Overlay canvases are drawn
        /// by no camera, so they are switched to camera mode for the capture;
        /// camera canvases already aimed at ULTRAKILL's HUD camera are
        /// retargeted to ours.
        /// </summary>
        private sealed class HudCapture : IDisposable
        {
            private readonly Camera camera;
            private readonly HudCanvas[] canvases;
            private readonly RenderMode[] modes;
            private readonly Camera[] worldCameras;
            private readonly float[] planes;
            private readonly int cullingMask;
            private bool disposed;

            internal HudCapture(Camera camera, Camera source, HudCanvas[] canvases)
            {
                this.camera = camera;
                this.canvases = canvases;
                this.cullingMask = camera.cullingMask;
                this.modes = new RenderMode[canvases.Length];
                this.worldCameras = new Camera[canvases.Length];
                this.planes = new float[canvases.Length];
                int layers = 0;
                for (int index = 0; index < canvases.Length; index++)
                {
                    layers |= canvases[index].Mask;
                    Canvas canvas = canvases[index].Canvas;
                    if (canvas == null)
                    {
                        continue;
                    }

                    this.modes[index] = canvas.renderMode;
                    this.worldCameras[index] = canvas.worldCamera;
                    this.planes[index] = canvas.planeDistance;
                    if (canvas.renderMode == RenderMode.ScreenSpaceOverlay)
                    {
                        canvas.renderMode = RenderMode.ScreenSpaceCamera;
                        canvas.worldCamera = camera;
                        canvas.planeDistance = Mathf.Clamp(camera.nearClipPlane + 0.3f, 0.1f, 10f);
                    }
                    else if (canvas.renderMode == RenderMode.ScreenSpaceCamera
                        && canvas.worldCamera == source)
                    {
                        canvas.worldCamera = camera;
                    }
                }

                camera.cullingMask = layers;
            }

            public void Dispose()
            {
                if (this.disposed)
                {
                    return;
                }

                this.disposed = true;
                this.camera.cullingMask = this.cullingMask;
                for (int index = 0; index < this.canvases.Length; index++)
                {
                    Canvas canvas = this.canvases[index].Canvas;
                    if (canvas == null)
                    {
                        continue;
                    }

                    canvas.worldCamera = this.worldCameras[index];
                    canvas.planeDistance = this.planes[index];
                    // Mode last: leaving camera mode rebuilds the canvas.
                    canvas.renderMode = this.modes[index];
                }
            }
        }

        /// <summary>Log the cameras and the layers of the held weapon and arm once.</summary>
        private void LogScene()
        {
            Camera[] cameras = Camera.allCameras;
            UkmcPlugin.Log.LogInfo("scene cameras: " + cameras.Length);
            foreach (Camera cam in cameras)
            {
                UkmcPlugin.Log.LogInfo(
                    "camera " + cam.name + " depth=" + cam.depth
                    + " mask=" + cam.cullingMask
                    + " clear=" + cam.clearFlags
                    + " target=" + (cam.targetTexture == null ? "screen" : cam.targetTexture.name));
            }

            GunControl guns = MonoSingleton<GunControl>.Instance;
            if (guns != null && guns.currentWeapon != null)
            {
                UkmcPlugin.Log.LogInfo(
                    "weapon " + guns.currentWeapon.name + " layers: "
                    + Layers(guns.currentWeapon.transform));
            }

            FistControl fists = MonoSingleton<FistControl>.Instance;
            if (fists != null && fists.currentArmObject != null)
            {
                UkmcPlugin.Log.LogInfo(
                    "arm " + fists.currentArmObject.name + " layers: "
                    + Layers(fists.currentArmObject.transform));
            }
        }

        private static string Layers(Transform root)
        {
            var layers = new List<int>();
            CollectLayers(root, layers, 0);
            var names = new List<string>(layers.Count);
            foreach (int layer in layers)
            {
                names.Add(layer + "(" + LayerMask.LayerToName(layer) + ")");
            }

            return string.Join(",", names.ToArray());
        }

        private static void CollectLayers(Transform root, List<int> layers, int depth)
        {
            if (root == null || depth > 4)
            {
                return;
            }

            if (!layers.Contains(root.gameObject.layer))
            {
                layers.Add(root.gameObject.layer);
            }

            for (int i = 0; i < root.childCount; i++)
            {
                CollectLayers(root.GetChild(i), layers, depth + 1);
            }
        }

        private void ReleaseHud()
        {
            if (this.activeHud != null)
            {
                this.activeHud.Dispose();
                this.activeHud = null;
            }
        }

        private void OnDestroy()
        {
            this.ReleaseHud();
            if (this.worldCamera != null)
            {
                UnityEngine.Object.Destroy(this.worldCamera.gameObject);
                this.worldCamera = null;
            }
            if (this.effectCamera != null)
            {
                UnityEngine.Object.Destroy(this.effectCamera.gameObject);
                this.effectCamera = null;
            }
            this.ReleaseTextures();
            if (this.viewCamera != null)
            {
                UnityEngine.Object.Destroy(this.viewCamera.gameObject);
                this.viewCamera = null;
            }
        }

        private void ReleaseTextures()
        {
            if (this.capture != null)
            {
                this.capture.Release();
                UnityEngine.Object.Destroy(this.capture);
                this.capture = null;
            }

        }
    }
}
