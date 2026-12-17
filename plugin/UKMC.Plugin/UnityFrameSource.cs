// SPDX-License-Identifier: MIT
// Captures V1's held weapon and arms as frame planes for the Horizon overlay.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UKMC.Protocol;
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
    /// frame is 2.36 MB and the overlay only needs a steady stream.
    /// </summary>
    internal sealed class UnityFrameSource : MonoBehaviour
    {
        private const float IntervalSeconds = 1f / 30f;

        private LinkClient link;
        private Camera camera;
        private Camera viewSource;
        private Camera viewCamera;
        private RenderTexture capture;
        private Texture2D readback;
        private float nextCapture;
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
            source.viewSource = FindViewCamera();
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

            if (Time.unscaledTime < this.nextCapture)
            {
                return;
            }

            this.nextCapture = Time.unscaledTime + IntervalSeconds;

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

                this.readback = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
            }

            this.EnsureViewCamera(source);
            this.viewCamera.Render();

            RenderTexture previous = RenderTexture.active;
            try
            {
                RenderTexture.active = this.capture;
                this.readback.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                this.readback.Apply(false);
            }
            finally
            {
                RenderTexture.active = previous;
            }

            // GetPixels32 returns rows bottom-up, which is BottomLeft on the wire.
            Color32[] colors = this.readback.GetPixels32();
            if (colors == null || colors.Length == 0)
            {
                throw new InvalidOperationException("readback returned no pixels");
            }

            byte[] pixels = new byte[colors.Length * 4];
            int opaque = 0;
            GCHandle handle = GCHandle.Alloc(colors, GCHandleType.Pinned);
            try
            {
                Marshal.Copy(handle.AddrOfPinnedObject(), pixels, 0, pixels.Length);
            }
            finally
            {
                handle.Free();
            }

            for (int i = 3; i < pixels.Length; i += 4 * 256)
            {
                if (pixels[i] != 0)
                {
                    opaque++;
                }
            }

            if (!this.started)
            {
                this.started = true;
                UkmcPlugin.Log.LogInfo(
                    "viewmodel capture started " + width + "x" + height
                    + " source=" + source.name
                    + " mask=" + source.cullingMask
                    + " sampledAlpha=" + opaque);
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

            if (this.readback != null)
            {
                UnityEngine.Object.Destroy(this.readback);
                this.readback = null;
            }
        }
    }
}
