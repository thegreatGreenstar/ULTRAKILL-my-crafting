// SPDX-License-Identifier: MIT
// Input focus policy fed by the Horizon mod instead of a Win32 foreground check.

using System;

namespace UKMC.Plugin
{
    /// <summary>Where the plugin learns whether V1 may take input.</summary>
    public enum FocusSource
    {
        /// <summary>Use the mod's `focus` messages, as docs/protocol.md defines.</summary>
        Mod,

        /// <summary>Assume focused and playing, for a mod that cannot report focus.</summary>
        Always,
    }

    /// <summary>
    /// Tracks window and play focus for virtual input injection.
    ///
    /// Upstream checks the Win32 foreground window before it hands input to
    /// ULTRAKILL. Through Wine that check describes the Windows-side window,
    /// not the native Wayland Horizon window that really has focus, so this
    /// policy reads the mod's `focus` message instead. It never touches a
    /// window handle. <see cref="FocusSource.Always"/> is the config escape
    /// hatch for a mod or platform that cannot report focus.
    ///
    /// The pointer follows the same decision: docs/protocol.md says the plugin
    /// hides it whenever focus or play is lost, like an `input_reset`.
    /// </summary>
    public sealed class FocusPolicy
    {
        /// <summary>Create a policy for one focus source.</summary>
        public FocusPolicy(FocusSource source = FocusSource.Mod)
        {
            if (!Enum.IsDefined(typeof(FocusSource), source))
            {
                throw new ArgumentOutOfRangeException(nameof(source));
            }

            this.Source = source;
        }

        /// <summary>The configured source of focus state.</summary>
        public FocusSource Source { get; }

        /// <summary>The last reported window focus. False until the first report.</summary>
        public bool Focused { get; private set; }

        /// <summary>The last reported play state. False until the first report.</summary>
        public bool Playing { get; private set; }

        /// <summary>Whether virtual input may be applied right now.</summary>
        public bool AcceptsInput
        {
            get
            {
                return this.Source == FocusSource.Always
                    || (this.Focused && this.Playing);
            }
        }

        /// <summary>Whether the pointer may stay visible right now.</summary>
        public bool PointerVisible
        {
            get { return this.AcceptsInput; }
        }

        /// <summary>
        /// Apply one `focus` report.
        ///
        /// Returns true when input was accepted before this report and must be
        /// released now, so the caller releases once on the edge instead of on
        /// every message. The reported values are kept even in
        /// <see cref="FocusSource.Always"/> so a later switch back to the mod's
        /// signal starts from the truth.
        /// </summary>
        public bool Apply(bool focused, bool playing)
        {
            bool before = this.AcceptsInput;
            this.Focused = focused;
            this.Playing = playing;
            return before && !this.AcceptsInput;
        }

        /// <summary>One line for the log, without any secret.</summary>
        public string Describe()
        {
            return "focus source=" + FocusSourceName(this.Source)
                + " focused=" + (this.Focused ? "true" : "false")
                + " playing=" + (this.Playing ? "true" : "false")
                + " input=" + (this.AcceptsInput ? "on" : "off");
        }

        /// <summary>Parse the config file's focus source name.</summary>
        public static FocusSource ParseFocusSource(string value)
        {
            switch ((value ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "":
                case "mod":
                    return FocusSource.Mod;
                case "always":
                    return FocusSource.Always;
                default:
                    throw new ArgumentException(
                        "focus source: expected mod or always, got \"" + value + "\"");
            }
        }

        /// <summary>The config file's name for a focus source.</summary>
        public static string FocusSourceName(FocusSource value)
        {
            switch (value)
            {
                case FocusSource.Mod:
                    return "mod";
                case FocusSource.Always:
                    return "always";
                default:
                    throw new ArgumentException("focus source: unknown value " + (int)value);
            }
        }
    }
}
