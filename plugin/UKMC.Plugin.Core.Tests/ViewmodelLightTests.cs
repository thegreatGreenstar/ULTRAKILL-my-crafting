// SPDX-License-Identifier: MIT
// The viewmodel light follows Minecraft's sky light, not ULTRAKILL's scene.

using System;
using UKMC.Plugin;

internal static class ViewmodelLightTests
{
    public static void Register(Action<string, Action> run)
    {
        run("viewmodel light clamps the wire value", Clamps);
        run("viewmodel light grows with the sky", GrowsWithTheSky);
        run("viewmodel light warms with block light", WarmsWithBlockLight);
        run("viewmodel light is cool at night and neutral by day", Colours);
        run("viewmodel light never goes fully black", NeverBlack);
    }

    private static void Clamps()
    {
        Equal(0f, ViewmodelLight.Clamp(-3f), "below zero");
        Equal(1f, ViewmodelLight.Clamp(9f), "above one");
        Equal(0f, ViewmodelLight.Clamp(float.NaN), "not a number");
        Equal(0.5f, ViewmodelLight.Clamp(0.5f), "inside");
        Equal(ViewmodelLight.Ambient(0f, 0f), ViewmodelLight.Ambient(-3f, 0f), "ambient clamps");
        Equal(ViewmodelLight.Ambient(1f, 0f), ViewmodelLight.Ambient(1f, -3f), "block clamps");
        Equal(ViewmodelLight.Key(1f), ViewmodelLight.Key(9f), "key clamps");
    }

    private static void WarmsWithBlockLight()
    {
        True(
            ViewmodelLight.Ambient(0f, 1f) > ViewmodelLight.Ambient(0f, 0f),
            "block light adds ambient");
        True(ViewmodelLight.Fill(1f) > 0f, "block light adds fill");
        True(ViewmodelLight.Fill(0f) == 0f, "no fill without block light");
        float red;
        float green;
        float blue;
        ViewmodelLight.Color(0f, 1f, out red, out green, out blue);
        True(red > blue, "torch light is warm");
        True(red > green, "torch light is yellow");
    }

    private static void GrowsWithTheSky()
    {
        float lastAmbient = -1f;
        float lastKey = -1f;
        for (int step = 0; step <= 10; step++)
        {
            float sky = step / 10f;
            float ambient = ViewmodelLight.Ambient(sky, 0f);
            float key = ViewmodelLight.Key(sky);
            True(ambient >= lastAmbient, "ambient does not fall");
            True(key >= lastKey, "key does not fall");
            True(ambient >= ViewmodelLight.NightAmbient && ambient <= ViewmodelLight.DayAmbient, "ambient in range");
            True(key >= ViewmodelLight.NightKey && key <= ViewmodelLight.DayKey, "key in range");
            lastAmbient = ambient;
            lastKey = key;
        }
    }

    private static void Colours()
    {
        float red;
        float green;
        float blue;
        ViewmodelLight.Color(0f, 0f, out red, out green, out blue);
        True(blue > red, "night is cool");
        ViewmodelLight.Color(1f, 0f, out red, out green, out blue);
        Equal(1f, red, "day red");
        Equal(1f, green, "day green");
        Equal(1f, blue, "day blue");
    }

    private static void NeverBlack()
    {
        True(ViewmodelLight.Ambient(0f, 0f) > 0f, "ambient fill at night");
        True(ViewmodelLight.Key(0f) > 0f, "key light at night");
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!Equals(expected, actual))
        {
            throw new Exception(what + ": expected " + expected + ", got " + actual);
        }
    }

    private static void True(bool value, string what)
    {
        if (!value)
        {
            throw new Exception(what);
        }
    }
}
