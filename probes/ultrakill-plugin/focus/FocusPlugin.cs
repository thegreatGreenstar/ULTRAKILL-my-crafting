// SPDX-License-Identifier: MIT
// BepInEx probe for the Win32 window and foreground calls under Proton.

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using BepInEx;
using UnityEngine;

namespace UKMC.Focus
{
    /// <summary>
    /// Logs what the upstream window calls return inside ULTRAKILL under
    /// Proton. A background thread does the sampling, so the probe does not
    /// depend on Unity delivering Update to a plugin added at runtime.
    ///
    /// It writes the transcript to Z:\dev\shm\ukmc-focus-proof.log, which is
    /// /dev/shm/ukmc-focus-proof.log on the host, because BepInEx's own log can
    /// be lost when the game exits.
    /// </summary>
    [BepInPlugin("dev.ukmc.focus", "UKMC Focus Probe", "0.1.0")]
    public sealed class FocusPlugin : BaseUnityPlugin
    {
        private const int Samples = 30;
        private const int StackAt = 10;
        private const int RestoreAt = 15;

        private static readonly object Gate = new object();
        private static bool started;
        private static uint processId;

        private void Awake()
        {
            Application.runInBackground = true;
            processId = (uint)Process.GetCurrentProcess().Id;
            Proof("plugin awake pid=" + processId
                + " runInBackground=" + Application.runInBackground
                + " isFocused=" + Application.isFocused
                + " screen=" + Screen.width + "x" + Screen.height
                + " mode=" + Screen.fullScreenMode);

            lock (Gate)
            {
                if (started)
                {
                    return;
                }

                started = true;
            }

            var thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "ukmc-focus-probe",
            };
            thread.Start();
        }

        private void OnDestroy()
        {
            // The game destroys the plugin object on a scene load. The probe
            // thread is process-wide and keeps sampling.
            Proof("plugin object destroyed");
        }

        private static void Run()
        {
            try
            {
                string previous = string.Empty;
                for (int second = 1; second <= Samples; second++)
                {
                    IntPtr game = WindowProbe.FindGameWindow(processId);
                    string line = WindowProbe.Describe(game, processId);
                    if (line != previous)
                    {
                        Proof(second + "s " + line);
                        previous = line;
                    }
                    else if (second % 10 == 0)
                    {
                        Proof(second + "s heartbeat " + line);
                    }

                    if (second == StackAt && game != IntPtr.Zero)
                    {
                        Proof("stack SetWindowPos(HWND_BOTTOM)=" + WindowProbe.SendToBottom(game));
                        Proof("stack after bottom " + WindowProbe.Describe(game, processId));
                    }

                    if (second == RestoreAt && game != IntPtr.Zero)
                    {
                        Proof("stack SetWindowPos(HWND_TOP,NOACTIVATE)=" + WindowProbe.BringToTop(game));
                        Proof("stack after top " + WindowProbe.Describe(game, processId));
                    }

                    Thread.Sleep(1000);
                }

                Proof("done");
            }
            catch (Exception error)
            {
                Proof("probe failed: " + error);
            }
        }

        /// <summary>Append one line to the host-readable transcript.</summary>
        private static void Proof(string text)
        {
            try
            {
                File.AppendAllText(
                    @"Z:\dev\shm\ukmc-focus-proof.log",
                    DateTime.UtcNow.ToString("HH:mm:ss.fff ") + text + "\n");
            }
            catch
            {
                // the transcript is best effort
            }
        }
    }
}
