// SPDX-License-Identifier: MIT
// One captured plane handed to the frame sender.

using System;
using UKMC.Protocol;

namespace UKMC.Plugin
{
    /// <summary>
    /// One plane of a captured frame: its purpose, format, row order and pixels.
    ///
    /// Width and height are not carried here: docs/protocol.md requires every
    /// plane to be exactly the negotiated <c>width_max</c> by <c>height_max</c>,
    /// so the writer takes them from the negotiated limits and checks the pixel
    /// length against them.
    /// </summary>
    public sealed class FramePlane
    {
        /// <summary>A top-left, straight-alpha plane.</summary>
        public FramePlane(PlanePurpose purpose, PlaneFormat format, byte[] pixels)
            : this(purpose, format, PlaneOrigin.TopLeft, pixels, false)
        {
        }

        public FramePlane(
            PlanePurpose purpose,
            PlaneFormat format,
            PlaneOrigin origin,
            byte[] pixels,
            bool premultiplied)
        {
            if (pixels == null)
            {
                throw new ArgumentNullException(nameof(pixels));
            }

            this.Purpose = purpose;
            this.Format = format;
            this.Origin = origin;
            this.Pixels = pixels;
            this.Premultiplied = premultiplied;
        }

        public PlanePurpose Purpose { get; }

        public PlaneFormat Format { get; }

        public PlaneOrigin Origin { get; }

        /// <summary>Packed rows, exactly <c>stride * height_max</c> bytes.</summary>
        public byte[] Pixels { get; }

        public bool Premultiplied { get; }
    }
}
