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
        private Camera camera;
        private Camera viewSource;
        private Camera viewCamera;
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

        /// <summary>Attach to the main camera once it exists, and keep the link current.</summary>
        internal static void Ensure(LinkClient link)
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
            this.viewCamera.Render();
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
            this.viewCamera.targetTexture = this.capture;
            this.viewCamera.clearFlags = CameraClearFlags.SolidColor;
            this.viewCamera.backgroundColor = new Color(0f, 0f, 0f, 0f);
            this.viewCamera.transform.position = source.transform.position;
            this.viewCamera.transform.rotation = source.transform.rotation;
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

        private void OnDestroy()
        {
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
