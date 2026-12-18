// SPDX-License-Identifier: MIT
// A movement watchdog: flag a displacement too large to be gameplay.

using System;

namespace UKMC.Plugin.Core
{
    /// <summary>
    /// What one frame of <see cref="MoveWatch.Note"/> found. Both ends are
    /// carried so a teleport or a bad clip resolution can be traced.
    /// </summary>
    public struct MoveReport
    {
        /// <summary>True when the window held an impossible displacement.</summary>
        public bool Excessive;

        public float FromX;
        public float FromY;
        public float FromZ;
        public float ToX;
        public float ToY;
        public float ToZ;

        /// <summary>Distance in blocks between the two ends.</summary>
        public float Distance;

        /// <summary>Seconds the displacement happened in.</summary>
        public float Seconds;
    }

    /// <summary>
    /// A tumbling one-second window over positions. A displacement beyond
    /// <see cref="MaxDistance"/> is reported once with both ends, then the
    /// window restarts from the new position.
    /// </summary>
    public sealed class MoveWatch
    {
        /// <summary>Longest window a displacement is measured over.</summary>
        public const float WindowSeconds = 1f;

        /// <summary>
        /// Displacement in blocks that no movement tech explains, so it is a
        /// teleport, a bad pose or a clip resolved the wrong way.
        /// </summary>
        public const float MaxDistance = 500f;

        private bool started;
        private float startTime;
        private float startX;
        private float startY;
        private float startZ;

        /// <summary>
        /// Record one position at <paramref name="now"/> seconds. Returns an
        /// excessive report on the frame it is detected, otherwise default.
        /// </summary>
        public MoveReport Note(float x, float y, float z, float now)
        {
            if (!this.started)
            {
                this.Restart(x, y, z, now);
                return default;
            }

            float dx = x - this.startX;
            float dy = y - this.startY;
            float dz = z - this.startZ;
            float distance = (float)Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
            float seconds = now - this.startTime;
            if (distance > MaxDistance)
            {
                var report = new MoveReport
                {
                    Excessive = true,
                    FromX = this.startX,
                    FromY = this.startY,
                    FromZ = this.startZ,
                    ToX = x,
                    ToY = y,
                    ToZ = z,
                    Distance = distance,
                    Seconds = seconds,
                };
                this.Restart(x, y, z, now);
                return report;
            }

            if (seconds >= WindowSeconds)
            {
                this.Restart(x, y, z, now);
            }

            return default;
        }

        /// <summary>Forget the window, for a mode change.</summary>
        public void Reset()
        {
            this.started = false;
        }

        private void Restart(float x, float y, float z, float now)
        {
            this.started = true;
            this.startTime = now;
            this.startX = x;
            this.startY = y;
            this.startZ = z;
        }
    }
}
