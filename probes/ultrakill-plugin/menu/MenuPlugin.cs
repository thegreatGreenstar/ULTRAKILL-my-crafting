// SPDX-License-Identifier: MIT
using System.Linq;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace UKMC.Menu
{
    /// <summary>
    /// Main-menu proof: on entering the "Main Menu" scene, find the game's root
    /// Canvas and add a checkerboard over its right half. The pattern and the
    /// injection follow the approach used by AngryLevelLoader's main-menu UI,
    /// with the scene hook taken from IntroSkip.
    /// </summary>
    [BepInPlugin("dev.ukmc.menu", "UKMC Menu Probe", "0.1.0")]
    public sealed class MenuPlugin : BaseUnityPlugin
    {
        private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("UKMC Menu");
        private static Texture2D pattern;
        private static bool injected;
        private float retry;
        private float logTimer;
        private int frames;

        private void Awake()
        {
            pattern = CreatePattern();
            SceneManager.sceneLoaded += OnSceneLoaded;
            TryInject();
            Log.LogInfo("menu probe awake, scene=" + SafeScene());
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (mode != LoadSceneMode.Single)
            {
                return;
            }
            injected = false;
            TryInject();
        }

        private static void TryInject()
        {
            if (injected || pattern == null || SafeScene() != "Main Menu")
            {
                return;
            }

            GameObject canvas = SceneManager.GetActiveScene().GetRootGameObjects()
                .FirstOrDefault(obj => obj.name == "Canvas");
            if (canvas == null)
            {
                return;
            }

            var go = new GameObject("UKMC Pattern", typeof(RectTransform));
            go.transform.SetParent(canvas.transform, false);
            go.transform.SetAsLastSibling();
            var image = go.AddComponent<RawImage>();
            image.texture = pattern;
            image.raycastTarget = false;
            RectTransform rect = image.rectTransform;
            rect.anchorMin = new Vector2(0.5f, 0f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            injected = true;
            Log.LogInfo("pattern injected under main menu Canvas, canvas children=" + canvas.transform.childCount);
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

        private static Texture2D CreatePattern()
        {
            var texture = new Texture2D(64, 64, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Repeat,
            };
            var magenta = new Color32(255, 0, 255, 255);
            var cyan = new Color32(0, 255, 255, 255);
            for (int y = 0; y < 64; y++)
            {
                for (int x = 0; x < 64; x++)
                {
                    texture.SetPixel(x, y, ((x / 8) + (y / 8)) % 2 == 0 ? magenta : cyan);
                }
            }
            texture.Apply();
            return texture;
        }

        private void Update()
        {
            frames++;
            retry += Time.unscaledDeltaTime;
            logTimer += Time.unscaledDeltaTime;
            if (!injected && retry >= 1f)
            {
                retry = 0f;
                TryInject();
            }
            if (logTimer >= 5f)
            {
                Log.LogInfo("alive frames=" + frames + " scene=" + SafeScene() + " injected=" + injected);
                frames = 0;
                logTimer = 0f;
            }
        }
    }
}
