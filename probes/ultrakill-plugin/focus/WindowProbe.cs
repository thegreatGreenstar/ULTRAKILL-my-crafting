// SPDX-License-Identifier: MIT
// The two upstream Win32 patterns, isolated so their Proton behavior can be read.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace UKMC.Focus
{
    /// <summary>
    /// The window calls UKPassthrough's Window.cs and InputFeeder.cs make:
    /// enumerate top-level windows, match the game's process and class, read
    /// the foreground window's process, and restack the game window.
    /// Nothing here is used by the shipped plugin.
    /// </summary>
    internal static class WindowProbe
    {
        private const uint SwpNoSize = 0x1;
        private const uint SwpNoMove = 0x2;
        private const uint SwpNoActivate = 0x10;

        private static readonly IntPtr HwndBottom = new IntPtr(1);
        private static readonly IntPtr HwndTop = IntPtr.Zero;

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hwnd, StringBuilder name, int capacity);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out WindowRect rect);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(
            IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        /// <summary>First visible top-level window of our process with class UnityWndClass.</summary>
        public static IntPtr FindGameWindow(uint processId)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows(
                delegate (IntPtr hwnd, IntPtr parameter)
                {
                    uint owner;
                    GetWindowThreadProcessId(hwnd, out owner);
                    if (owner != processId || !IsWindowVisible(hwnd))
                    {
                        return true;
                    }

                    if (ClassName(hwnd) != "UnityWndClass")
                    {
                        return true;
                    }

                    found = hwnd;
                    return false;
                },
                IntPtr.Zero);
            return found;
        }

        /// <summary>One line with the game window, the foreground window and the check's answer.</summary>
        public static string Describe(IntPtr game, uint processId)
        {
            IntPtr foreground = GetForegroundWindow();
            uint foregroundProcess;
            GetWindowThreadProcessId(foreground, out foregroundProcess);
            bool inForeground = foregroundProcess == processId;

            return "game=" + Handle(game)
                + " visible=" + (game != IntPtr.Zero && IsWindowVisible(game))
                + " class=" + ClassName(game)
                + " rect=" + Rect(game)
                + " foreground=" + Handle(foreground)
                + " fg_pid=" + foregroundProcess
                + " fg_class=" + ClassName(foreground)
                + " InForeground=" + inForeground;
        }

        /// <summary>Window.cs's SendToBack call: HWND_BOTTOM, no move, size or activate.</summary>
        public static bool SendToBottom(IntPtr hwnd)
        {
            return SetWindowPos(hwnd, HwndBottom, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);
        }

        /// <summary>Undo the stacking test so the window is not left buried.</summary>
        public static bool BringToTop(IntPtr hwnd)
        {
            return SetWindowPos(hwnd, HwndTop, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);
        }

        private static string ClassName(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return "none";
            }

            var name = new StringBuilder(256);
            GetClassNameW(hwnd, name, name.Capacity);
            return name.Length == 0 ? "empty" : name.ToString();
        }

        private static string Rect(IntPtr hwnd)
        {
            WindowRect rect;
            if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out rect))
            {
                return "none";
            }

            return "(" + rect.Left + "," + rect.Top + ")-(" + rect.Right + "," + rect.Bottom + ")";
        }

        private static string Handle(IntPtr hwnd)
        {
            return "0x" + hwnd.ToInt64().ToString("x");
        }
    }
}
