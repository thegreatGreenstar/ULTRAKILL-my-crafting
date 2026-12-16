// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace UKMC.Frame
{
    /// <summary>
    /// Picture-path probe: capture ULTRAKILL's screen, downscale it to the
    /// Horizon texture size (1024x576 RGBA), and write it with a versioned
    /// header into the file-backed shared mapping a native process can read.
    /// On Linux the path is Z:\dev\shm\ukmc-frame.bin, the host /dev/shm.
    /// The capture runs from a Harmony postfix because this game does not
    /// deliver Unity messages or coroutines to dynamically added behaviours.
    /// </summary>
    [BepInPlugin("dev.ukmc.frame", "UKMC Frame Probe", "0.1.0")]
    public sealed class FramePlugin : BaseUnityPlugin
    {
        private void Awake()
        {
            Harmony.CreateAndPatchAll(typeof(FramePatch), null);
            Logger.LogInfo("frame probe awake, patched CameraController.LateUpdate");
        }
    }

    internal static class FramePatch
    {
        private const int Width = 1024;
        private const int Height = 576;
        private const string MappingPath = @"Z:\dev\shm\ukmc-frame.bin";
        private const float Interval = 2f;

        private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("UKMC Frame");
        private static float next;
        private static ulong frameId;

        [HarmonyPatch(typeof(CameraController), "LateUpdate")]
        [HarmonyPostfix]
        private static void Postfix()
        {
            if (Time.unscaledTime < next)
            {
                return;
            }
            next = Time.unscaledTime + Interval;
            try
            {
                Capture();
            }
            catch (Exception error)
            {
                Log.LogError(error);
                next = Time.unscaledTime + 10f;
            }
        }

        private static void Capture()
        {
            string scene = SafeScene();
            Texture2D source = ScreenCapture.CaptureScreenshotAsTexture();
            if (source == null)
            {
                Log.LogWarning("capture returned null");
                return;
            }

            RenderTexture target = RenderTexture.GetTemporary(Width, Height, 0, RenderTextureFormat.ARGB32);
            Graphics.Blit(source, target);
            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = target;
            var small = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
            small.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
            small.Apply();
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(target);

            byte[] pixels = small.GetRawTextureData();
            UnityEngine.Object.Destroy(source);
            UnityEngine.Object.Destroy(small);
            Write(scene, pixels);
            Log.LogInfo("frame " + frameId + " written " + Width + "x" + Height + " scene=" + scene + " bytes=" + pixels.Length);
        }

        private static void Write(string scene, byte[] pixels)
        {
            frameId++;
            using (var stream = new FileStream(MappingPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(Encoding.ASCII.GetBytes("UKMCFRM1"));
                writer.Write(1u);                    // version
                writer.Write((uint)Width);
                writer.Write((uint)Height);
                writer.Write(1u);                    // format: RGBA8
                writer.Write(0u);                    // rows: 0 bottom-up (ReadPixels)
                writer.Write(frameId);
                writer.Write((ulong)DateTime.UtcNow.Ticks);
                var sceneBytes = new byte[64];
                byte[] name = Encoding.UTF8.GetBytes(scene ?? string.Empty);
                Array.Copy(name, sceneBytes, Math.Min(name.Length, sceneBytes.Length - 1));
                writer.Write(sceneBytes);
                writer.Write(pixels);
                writer.Write(Encoding.ASCII.GetBytes("UKMCEND!"));
            }
        }

        private static string SafeScene()
        {
            try
            {
                return SceneHelper.CurrentScene;
            }
            catch
            {
                return null;
            }
        }
    }
}
