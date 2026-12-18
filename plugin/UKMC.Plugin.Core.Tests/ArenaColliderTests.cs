// SPDX-License-Identifier: MIT
// Arena sweep tests: the keep/disable policy for ULTRAKILL colliders.

using System;
using UKMC.Plugin.Core;

internal static class ArenaColliderTests
{
    public static void Register(Action<string, Action> run)
    {
        run("arena sweep keeps triggers", KeepsTriggers);
        run("arena sweep keeps the player", KeepsPlayer);
        run("arena sweep keeps streamed sections", KeepsSections);
        run("arena sweep keeps moving actors", KeepsActors);
        run("arena sweep disables static level geometry", DisablesStaticGeometry);
        run("arena sweep disables kill volumes", DisablesKillVolumes);
    }

    private static void KeepsTriggers()
    {
        Equal(false, new ArenaCollider(true, false, false, false, false).ShouldDisable, "a hurt zone stays");
    }

    private static void KeepsPlayer()
    {
        Equal(false, new ArenaCollider(false, true, false, false, false).ShouldDisable, "V1's own collider stays");
    }

    private static void KeepsSections()
    {
        Equal(false, new ArenaCollider(false, false, true, false, false).ShouldDisable, "Minecraft sections stay");
    }

    private static void KeepsActors()
    {
        Equal(false, new ArenaCollider(false, false, false, true, false).ShouldDisable, "an enemy body stays");
    }

    private static void DisablesStaticGeometry()
    {
        Equal(true, new ArenaCollider(false, false, false, false, false).ShouldDisable, "a level wall goes");
    }

    private static void DisablesKillVolumes()
    {
        Equal(true, new ArenaCollider(true, false, false, false, true).ShouldDisable, "a kill floor goes");
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!Equals(expected, actual))
        {
            throw new Exception(what + ": expected " + expected + ", got " + actual);
        }
    }
}
