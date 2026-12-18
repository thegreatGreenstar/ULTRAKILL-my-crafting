// SPDX-License-Identifier: MIT
// Clip tracker tests: the grace frame, the log rate limit and the streak count.

using System;
using UKMC.Plugin.Core;

internal static class ClipTrackerTests
{
    public static void Register(Action<string, Action> run)
    {
        run("clip grace covers only the first frame", OnlyTheFirstFrameIsGraced);
        run("clip log is rate limited and counts suppressed clips", LogIsRateLimited);
        run("clip logs a sustained clip per doubling", SustainedClipLogsPerDoubling);
        run("clip reset starts a fresh window", ResetStartsAFreshWindow);
    }

    private static void OnlyTheFirstFrameIsGraced()
    {
        var clip = new ClipTracker();
        Equal(false, clip.Note(false, 0f).Grace, "free frame");
        ClipEntry first = clip.Note(true, 0.1f);
        Equal(true, first.Grace, "first clip frame");
        Equal(true, first.LogFirst, "first clip frame is logged");
        Equal(false, clip.Note(true, 0.2f).Grace, "second clip frame");
        ClipEntry cleared = clip.Note(false, 0.3f);
        Equal(2, cleared.ClearedAfter, "the cleared streak");
        Equal(0, clip.Streak, "free again");
    }

    private static void LogIsRateLimited()
    {
        var clip = new ClipTracker();
        clip.Note(true, 0f);
        clip.Note(false, 0.1f);
        // A second clip inside the interval still gets its grace, but no line.
        ClipEntry quick = clip.Note(true, 0.2f);
        Equal(true, quick.Grace, "quick clip grace");
        Equal(false, quick.LogFirst, "quick clip line");
        clip.Note(false, 0.3f);
        // After the interval the line comes back and reports what it hid.
        ClipEntry later = clip.Note(true, ClipTracker.InfoInterval + 0.5f);
        Equal(true, later.LogFirst, "later clip line");
        Equal(1, later.Suppressed, "suppressed count");
    }

    private static void SustainedClipLogsPerDoubling()
    {
        var clip = new ClipTracker();
        clip.Note(true, 0f);
        Equal(true, clip.Note(true, 0f).LogAgain, "second frame is a doubling");
        Equal(false, clip.Note(true, 0f).LogAgain, "third frame is not");
        Equal(true, clip.Note(true, 0f).LogAgain, "fourth frame is a doubling");
    }

    private static void ResetStartsAFreshWindow()
    {
        var clip = new ClipTracker();
        clip.Note(true, 0f);
        clip.Note(false, 0.1f);
        clip.Reset();
        ClipEntry first = clip.Note(true, 0.2f);
        Equal(true, first.LogFirst, "reset clip line");
        Equal(0, first.Suppressed, "reset suppressed count");
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!Equals(expected, actual))
        {
            throw new Exception(what + ": expected " + expected + ", got " + actual);
        }
    }
}
