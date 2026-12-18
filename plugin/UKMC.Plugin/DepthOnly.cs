// SPDX-License-Identifier: MIT
// A colourless material that only writes depth, for Minecraft occluders.

using UnityEngine;
using UnityEngine.Rendering;

namespace UKMC.Plugin.BepInEx
{
    /// <summary>
    /// The material the streamed Minecraft section meshes use while the V1
    /// picture is captured: it writes depth and nothing else, so ULTRAKILL's
    /// own view is hidden behind the Minecraft blocks without drawing them.
    /// </summary>
    internal static class DepthOnly
    {
        private static Material material;
        private static bool failed;

        internal static Material Material()
        {
            if (material != null || failed)
            {
                return material;
            }

            Shader shader = Shader.Find("Hidden/Internal-Colored");
            if (shader == null)
            {
                failed = true;
                UkmcPlugin.Log.LogWarning(
                    "depth-only shader missing; Minecraft blocks will not occlude ULTRAKILL");
                return null;
            }

            material = new Material(shader)
            {
                hideFlags = HideFlags.HideAndDontSave,
                color = new Color(0f, 0f, 0f, 0f),
            };
            // Transparent black with depth writes: even if the shader ignores
            // the colour mask, the blend leaves the picture untouched.
            material.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            material.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            material.SetInt("_Cull", (int)CullMode.Back);
            material.SetInt("_ZWrite", 1);
            material.SetInt("_ZTest", (int)CompareFunction.LessEqual);
            material.SetInt("_ColorMask", 0);
            return material;
        }
    }
}
