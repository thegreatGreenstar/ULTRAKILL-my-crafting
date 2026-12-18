// SPDX-License-Identifier: MIT
// Maps Minecraft's light to the light the ULTRAKILL viewmodel is captured under.

using System;

namespace UKMC.Plugin
{
    /// <summary>
    /// The light a captured viewmodel is lit by, derived from Minecraft's
    /// normalized sky light instead of ULTRAKILL's own scene lighting.
    ///
    /// The picture is a flat capture of ULTRAKILL's weapon layer, so it cannot
    /// receive Minecraft's shader pack, ray tracing or global illumination.
    /// What it can do is stop using ULTRAKILL's lighting and follow the light the
    /// player actually stands in: this maps the wire's <c>sky_light</c> (0..1)
    /// to an ambient fill, a key light and a colour. Block light is not on the
    /// wire yet, so a dark cave at sky light 0 keeps a dim neutral fill rather
    /// than going black.
    /// </summary>
    public static class ViewmodelLight
    {
        /// <summary>Ambient fill at sky light 0, so a night capture stays readable.</summary>
        public const float NightAmbient = 0.10f;

        /// <summary>Ambient fill in full daylight.</summary>
        public const float DayAmbient = 0.55f;

        /// <summary>Extra ambient fill from full block light.</summary>
        public const float BlockAmbient = 0.25f;

        /// <summary>Key light at sky light 0.</summary>
        public const float NightKey = 0.15f;

        /// <summary>Key light in full daylight.</summary>
        public const float DayKey = 1.0f;

        /// <summary>Warm fill from full block light.</summary>
        public const float BlockFill = 0.45f;

        /// <summary>Clamp a wire value to its documented 0..1 range.</summary>
        public static float Clamp(float skyLight)
        {
            if (float.IsNaN(skyLight))
            {
                return 0f;
            }

            if (skyLight < 0f)
            {
                return 0f;
            }

            if (skyLight > 1f)
            {
                return 1f;
            }

            return skyLight;
        }

        /// <summary>The ambient fill for a sky light and block light.</summary>
        public static float Ambient(float skyLight, float blockLight)
        {
            return Ambient(skyLight) + BlockAmbient * Clamp(blockLight);
        }

        /// <summary>The ambient fill for a sky light alone.</summary>
        public static float Ambient(float skyLight)
        {
            float value = Clamp(skyLight);
            return NightAmbient + (DayAmbient - NightAmbient) * value;
        }

        /// <summary>The warm fill from block light.</summary>
        public static float Fill(float blockLight)
        {
            return BlockFill * Clamp(blockLight);
        }

        /// <summary>The key light for a sky light.</summary>
        public static float Key(float skyLight)
        {
            float value = Clamp(skyLight);
            return NightKey + (DayKey - NightKey) * value;
        }

        /// <summary>
        /// The light colour: a cool moonlit tint at night, neutral white in
        /// daylight, warmed toward torch light by block light.
        /// </summary>
        public static void Color(float skyLight, float blockLight, out float red, out float green, out float blue)
        {
            float value = Clamp(skyLight);
            const float NightRed = 0.55f;
            const float NightGreen = 0.65f;
            const float NightBlue = 1.0f;
            red = NightRed + (1f - NightRed) * value;
            green = NightGreen + (1f - NightGreen) * value;
            blue = NightBlue + (1f - NightBlue) * value;

            float warm = Clamp(blockLight) * 0.6f;
            const float TorchRed = 1.0f;
            const float TorchGreen = 0.62f;
            const float TorchBlue = 0.28f;
            red += (TorchRed - red) * warm;
            green += (TorchGreen - green) * warm;
            blue += (TorchBlue - blue) * warm;
        }
    }
}
