// SPDX-License-Identifier: MIT
// For later: light the captured weapon from Minecraft instead of ULTRAKILL.
//
// Nothing is applied today. The maintainer cut the weapon light until it is
// worth the trouble, so this file only keeps the plan and its references.
//
// The goal is that the weapon follows the world's light: cool at night, neutral
// by day, warm near torches, with reflections tinted by the same environment.
// Ray tracing or a shader pack cannot cross from Horizon's renderer into
// ULTRAKILL's Unity process, so the honest target is an approximation.
//
// What the pinned Horizon SDK offers (mod/.horizon/sdk/api, surveyed
// 2026-12-18):
//   - Real light reads at a position: LevelRef::brightness(LightLayer::Sky |
//     Block, pos) returns 0..15, and raw_brightness(pos, sky_darken) returns the
//     combined lightmap value. Get_sky_darken gives the time of day.
//   - Packed light for the hand: HandRender.packed_light (block << 4 | sky << 20).
//   - Draw light: BlockEntityDrawContext::light / set_light, LightCoords,
//     SceneBlock::with_light.
//   - Shader and sky surfaces: shader_params (8 vec4 into the frame),
//     sky_environment (day/rain/thunder override), compute_fog_color and
//     render_fog (FogData).
//   - visuals with ColoredLight is camera-local visual light only.
//   - No reflection probe, cubemap or environment radiance API was found.
//
// Intended shape when it returns:
//   1. The mod sends Minecraft sky light, block light and a colour/direction
//      hint in the existing `player` message (sky_light and block_light are
//      already on the wire).
//   2. The plugin drives ULTRAKILL's ambient, key and fill light from them and
//      binds a small tinted cubemap for the weapon's reflections during the
//      capture.
//   3. ULTRAKILL's own lights, ambient, reflections, fog and post-processing
//      stay off for that capture.
//
// The earlier implementation is in git history before this stub.

namespace UKMC.Plugin.BepInEx
{
    /// <summary>Reserved for the Minecraft-driven weapon light. Applies nothing yet.</summary>
    internal static class ViewmodelLighting
    {
    }
}
