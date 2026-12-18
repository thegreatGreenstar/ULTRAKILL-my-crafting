// SPDX-License-Identifier: MIT
// Version negotiation.
//
// Each side advertises an inclusive range. The link uses the highest version
// inside both ranges, or is refused when the ranges do not intersect.

namespace UKMC.Protocol
{
    /// <summary>An inclusive supported version range.</summary>
    public sealed class VersionRange
    {
        /// <summary>The lowest protocol version this library speaks.</summary>
        public const ushort ProtocolMin = 1;

        /// <summary>
        /// The highest protocol version this library speaks. Version 2 adds
        /// the world effect mirror; a peer that only speaks 1 still links.
        /// </summary>
        public const ushort ProtocolVersion = 2;

        public ushort Min { get; private set; }

        public ushort Max { get; private set; }

        private VersionRange(ushort min, ushort max)
        {
            Min = min;
            Max = max;
        }

        /// <summary>The range 1..=2.</summary>
        public static VersionRange Default
        {
            get { return new VersionRange(ProtocolMin, ProtocolVersion); }
        }

        /// <summary>
        /// Build a range, rejecting an empty or zero range with
        /// `unsupported_version`.
        /// </summary>
        public static VersionRange New(ushort min, ushort max)
        {
            if (min == 0 || max == 0)
            {
                throw ProtocolException.UnsupportedVersion(
                    "version range " + min + ".." + max
                    + " contains 0; versions start at 1");
            }
            if (min > max)
            {
                throw ProtocolException.UnsupportedVersion(
                    "version range " + min + ".." + max + " is empty");
            }
            return new VersionRange(min, max);
        }

        /// <summary>The highest common version, if the ranges intersect.</summary>
        public ushort? Negotiate(VersionRange other)
        {
            ushort lowest = Min > other.Min ? Min : other.Min;
            ushort highest = Max < other.Max ? Max : other.Max;
            return lowest <= highest ? highest : (ushort?)null;
        }
    }
}
