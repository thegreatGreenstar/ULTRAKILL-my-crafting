// SPDX-License-Identifier: MIT
// Focus policy tests: the mod's signal decides input, and the shipped plugin
// carries no Win32 window call.

using System;
using System.IO;
using UKMC.Plugin;

internal static class FocusTests
{
    public static void Register(Action<string, Action> run)
    {
        run("focus defaults to the mod signal", DefaultsToModSignal);
        run("focus accepts only focused and playing", AcceptsOnlyFocusedAndPlaying);
        run("focus releases once on the edge", ReleasesOnceOnTheEdge);
        run("focus always mode ignores the report", AlwaysModeIgnoresTheReport);
        run("focus source names round-trip", FocusSourceNamesRoundTrip);
        run("plugin has no Win32 window import", PluginHasNoWin32WindowImport);
    }

    private static void DefaultsToModSignal()
    {
        var policy = new FocusPolicy();
        Equal(FocusSource.Mod, policy.Source, "default source");
        True(!policy.AcceptsInput, "no input before the first report");
        True(!policy.PointerVisible, "pointer hidden before the first report");
        Equal("mod", FocusPolicy.FocusSourceName(policy.Source), "default name");
    }

    private static void AcceptsOnlyFocusedAndPlaying()
    {
        var policy = new FocusPolicy(FocusSource.Mod);
        True(!policy.Apply(true, true), "the first accepted report is not a release");
        True(policy.AcceptsInput, "focused and playing");
        True(policy.PointerVisible, "pointer visible while focused");
        True(policy.Apply(false, true), "losing focus releases");
        True(!policy.AcceptsInput, "unfocused");
        True(!policy.PointerVisible, "pointer hidden while unfocused");
        True(!policy.Apply(true, false), "closing the world does not release twice");
        True(!policy.AcceptsInput, "not playing");
        True(!policy.Apply(true, true), "regaining focus accepts without a release");
        True(policy.AcceptsInput, "focused and playing again");
        True(policy.Apply(false, false), "losing both releases");
    }

    private static void ReleasesOnceOnTheEdge()
    {
        var policy = new FocusPolicy(FocusSource.Mod);
        policy.Apply(true, true);
        True(policy.Apply(false, true), "first unfocused report releases");
        True(!policy.Apply(false, true), "repeating the report does not release again");
        True(policy.Apply(true, true) == false, "regaining focus does not release");
    }

    private static void AlwaysModeIgnoresTheReport()
    {
        var policy = new FocusPolicy(FocusSource.Always);
        True(policy.AcceptsInput, "always accepts from the start");
        True(!policy.Apply(false, false), "a report never releases in always mode");
        True(policy.AcceptsInput, "still accepting");
        True(!policy.Focused, "the report is still recorded");
        True(!policy.Playing, "the play state is still recorded");
        Contains(policy.Describe(), "source=always", "describe names the source");
        Contains(policy.Describe(), "input=on", "describe names the decision");
    }

    private static void FocusSourceNamesRoundTrip()
    {
        Equal(FocusSource.Mod, FocusPolicy.ParseFocusSource("mod"), "mod");
        Equal(FocusSource.Mod, FocusPolicy.ParseFocusSource(" MOD "), "mod is trimmed and case-insensitive");
        Equal(FocusSource.Mod, FocusPolicy.ParseFocusSource(null), "null means mod");
        Equal(FocusSource.Always, FocusPolicy.ParseFocusSource("always"), "always");
        Throws<ArgumentException>(() => FocusPolicy.ParseFocusSource("window"), "unknown source");
        foreach (FocusSource source in Enum.GetValues(typeof(FocusSource)))
        {
            Equal(source, FocusPolicy.ParseFocusSource(FocusPolicy.FocusSourceName(source)), "round trip " + source);
        }
    }

    private static void PluginHasNoWin32WindowImport()
    {
        string root = FindRepositoryRoot();
        string[] directories =
        {
            Path.Combine(root, "plugin", "UKMC.Plugin.Core"),
            Path.Combine(root, "plugin", "UKMC.Plugin"),
        };
        // Window ownership calls only. The link may use other Win32 families,
        // such as GetFileInformationByHandle for the mapping identity.
        string[] forbidden =
        {
            "user32",
            "GetForegroundWindow",
            "GetActiveWindow",
            "GetWindowThreadProcessId",
            "EnumWindows",
            "SetWindowPos",
            "SetForegroundWindow",
            "ShowWindow",
        };
        int scanned = 0;
        foreach (string directory in directories)
        {
            foreach (string path in Directory.GetFiles(directory, "*.cs", SearchOption.AllDirectories))
            {
                if (path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                    || path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
                {
                    continue;
                }

                scanned++;
                string text = File.ReadAllText(path).ToLowerInvariant();
                foreach (string word in forbidden)
                {
                    True(
                        text.IndexOf(word.ToLowerInvariant(), StringComparison.Ordinal) < 0,
                        Path.GetFileName(path) + " contains " + word);
                }
            }
        }

        True(scanned >= 5, "scanned the plugin sources, found " + scanned);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "plugin", "UKMC.Plugin.Core", "FocusPolicy.cs")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("repository root not found above " + AppContext.BaseDirectory);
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

    private static void Contains(string text, string part, string what)
    {
        if (text.IndexOf(part, StringComparison.Ordinal) < 0)
        {
            throw new Exception(what + ": \"" + part + "\" missing from \"" + text + "\"");
        }
    }

    private static void Throws<T>(Action action, string what) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception error)
        {
            throw new Exception(what + ": expected " + typeof(T).Name + ", got " + error.GetType().Name);
        }

        throw new Exception(what + ": expected " + typeof(T).Name + ", nothing was thrown");
    }
}
