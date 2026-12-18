// SPDX-License-Identifier: MIT
// Consecutive-frame clipping: one state machine for the grace frame and its log.

namespace UKMC.Plugin.Core
{
    /// <summary>
    /// What one frame of <see cref="ClipTracker.Note"/> decided.
    /// </summary>
    public struct ClipEntry
    {
        /// <summary>The first frame of a clip keeps V1 where it is.</summary>
        public bool Grace;

        /// <summary>Write the visible first line of a clip.</summary>
        public bool LogFirst;

        /// <summary>Write the sustained line at this power-of-two frame.</summary>
        public bool LogAgain;

        /// <summary>Frames in the clip that just ended, 0 while free.</summary>
        public int ClearedAfter;

        /// <summary>Consecutive overlapping frames, including this one.</summary>
        public int Streak;

        /// <summary>Clips hidden since the last visible line.</summary>
        public int Suppressed;
    }

    /// <summary>
    /// Counts consecutive frames where V1's capsule overlaps a streamed
    /// section. The first frame of a clip is graced, and the log lines are
    /// rate-limited, so the grace and its line always describe the same frame.
    /// </summary>
    public sealed class ClipTracker
    {
        /// <summary>Seconds between two visible first lines.</summary>
        public const float InfoInterval = 1f;

        private int streak;
        private int suppressed;
        private float lastLine = float.NegativeInfinity;

        /// <summary>Consecutive overlapping frames, 0 while free.</summary>
        public int Streak
        {
            get { return this.streak; }
        }

        /// <summary>
        /// Record one frame. <paramref name="overlapping"/> is whether V1's
        /// capsule overlaps a streamed section, and <paramref name="now"/> is
        /// the frame time in seconds.
        /// </summary>
        public ClipEntry Note(bool overlapping, float now)
        {
            if (!overlapping)
            {
                var cleared = new ClipEntry { ClearedAfter = this.streak };
                this.streak = 0;
                return cleared;
            }

            this.streak++;
            if (this.streak == 1)
            {
                // One visible line per clip, at most one per interval: a wall
                // brush is a state change, not a per-frame event.
                if (now - this.lastLine >= InfoInterval)
                {
                    this.lastLine = now;
                    int hidden = this.suppressed;
                    this.suppressed = 0;
                    return new ClipEntry
                    {
                        Grace = true,
                        LogFirst = true,
                        Streak = 1,
                        Suppressed = hidden,
                    };
                }

                this.suppressed++;
                return new ClipEntry { Grace = true, Streak = 1 };
            }

            // A sustained clip logs at each power of two, so a long one is one
            // line per doubling instead of a line per frame.
            if ((this.streak & (this.streak - 1)) == 0)
            {
                return new ClipEntry { LogAgain = true, Streak = this.streak };
            }

            return new ClipEntry { Streak = this.streak };
        }

        /// <summary>Forget the current clip, for a mode change or a rescue.</summary>
        public void Reset()
        {
            this.streak = 0;
            this.suppressed = 0;
            this.lastLine = float.NegativeInfinity;
        }
    }
}
