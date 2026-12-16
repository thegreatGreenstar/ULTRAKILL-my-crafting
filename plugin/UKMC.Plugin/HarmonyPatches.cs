// SPDX-License-Identifier: MIT
// A bounded Harmony probe: it fires once, proves the patch chain reaches game
// code, then the host removes it on the next frame.

using HarmonyLib;

namespace UKMC.Plugin.BepInEx
{
    /// <summary>
    /// Postfix on ULTRAKILL's per-frame camera update.
    ///
    /// LateUpdate runs every frame, so it is a reliable first call after the
    /// plugin has loaded. The host unpatches this postfix after the first call,
    /// so the frame path carries no permanent overhead.
    /// </summary>
    [HarmonyPatch(typeof(CameraController), "LateUpdate")]
    internal static class CameraControllerLateUpdatePatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            UkmcPlugin instance = UkmcPlugin.Instance;
            if (instance != null)
            {
                instance.NoteHarmonyProbeFired();
            }
        }
    }
}
