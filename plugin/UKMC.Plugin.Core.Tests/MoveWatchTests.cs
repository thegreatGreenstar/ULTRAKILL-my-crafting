// SPDX-License-Identifier: MIT
// Move watch tests: the one-second window and the excessive report.

using System;
using UKMC.Plugin.Core;

internal static class MoveWatchTests
{
    public static void Register(Action<string, Action> run)
    {
        run("move watch ignores normal movement", IgnoresNormalMovement);
        run("move watch reports a teleport with both ends", ReportsATeleport);
        run("move watch restarts after a report", RestartsAfterAReport);
        run("move watch restarts every second", RestartsEverySecond);
    }

    private static void IgnoresNormalMovement()
    {
        var watch = new MoveWatch();
        for (int frame = 0; frame < 120; frame++)
        {
            MoveReport report = watch.Note(frame * 0.5f, 0f, 0f, frame / 60f);
            Equal(false, report.Excessive, "normal frame " + frame);
        }
    }

    private static void ReportsATeleport()
    {
        var watch = new MoveWatch();
        watch.Note(0f, 0f, 0f, 0f);
        watch.Note(10f, 0f, 0f, 0.5f);
        MoveReport report = watch.Note(510f, 0f, 0f, 0.9f);
        Equal(true, report.Excessive, "teleport");
        Equal(0f, report.FromX, "from");
        Equal(510f, report.ToX, "to");
        Equal(510f, report.Distance, "distance");
    }

    private static void RestartsAfterAReport()
    {
        var watch = new MoveWatch();
        watch.Note(0f, 0f, 0f, 0f);
        Equal(true, watch.Note(600f, 0f, 0f, 0.5f).Excessive, "first jump");
        Equal(false, watch.Note(610f, 0f, 0f, 0.6f).Excessive, "window restarted at the jump");
    }

    private static void RestartsEverySecond()
    {
        var watch = new MoveWatch();
        watch.Note(0f, 0f, 0f, 0f);
        // 400 blocks in the first second, then 400 more: neither window is over
        // the limit even though the total is.
        Equal(false, watch.Note(400f, 0f, 0f, 1.1f).Excessive, "first second");
        Equal(false, watch.Note(800f, 0f, 0f, 2.1f).Excessive, "second second");
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!Equals(expected, actual))
        {
            throw new Exception(what + ": expected " + expected + ", got " + actual);
        }
    }
}
