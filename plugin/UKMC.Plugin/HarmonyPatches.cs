// SPDX-License-Identifier: MIT
// A bounded Harmony probe: it fires once and proves the patch chain reaches
// game code.

namespace UKMC.Plugin.BepInEx
{
    /// <summary>
    /// Postfix on the player movement update.
    ///
    /// NewMovement.Update runs every frame while a level is active, and the
    /// existing link probe uses the same target, so this is a reliable first
    /// call after the plugin has loaded. The postfix only records the first
    /// call: it changes no state and logs nothing per frame.
    /// </summary>
    internal static class NewMovementUpdatePatch
    {
        internal static void Postfix()
        {
            UkmcPlugin.NoteHarmonyProbeFired();
            UkmcPlugin.Frame();
        }
    }

    /// <summary>
    /// Postfix on the camera's own late update, so a camera the Minecraft
    /// side owns is applied after the game has placed it, not before.
    /// </summary>
    internal static class CameraLateUpdatePatch
    {
        internal static void Postfix()
        {
            UkmcPlugin.FollowCamera();
        }
    }
}
