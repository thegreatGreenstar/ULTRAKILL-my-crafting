// SPDX-License-Identifier: MIT
// Build a version 1 frame slot image from captured planes.

using System;
using System.Collections.Generic;
using UKMC.Protocol;

namespace UKMC.Plugin
{
    /// <summary>
    /// The negotiated frame shape, in the same terms as <c>welcome.frame</c>.
    ///
    /// The mod negotiates these limits and the plugin must fit inside them:
    /// every plane is exactly <c>WidthMax</c> by <c>HeightMax</c>, the slot
    /// image is <c>SlotStride</c> bytes and the whole frame stays inside
    /// Horizon's 4 MiB per-mod texture budget.
    /// </summary>
    public static class FrameGeometry
    {
        /// <summary>Bytes per row: <c>align4(width * bytes_per_pixel)</c>.</summary>
        public static uint PlaneStride(uint width, PlaneFormat format)
        {
            return Check.Align4(width * format.BytesPerPixel());
        }

        /// <summary>Exact plane length: <c>stride * height</c>.</summary>
        public static uint PlaneLength(uint width, uint height, PlaneFormat format)
        {
            return PlaneStride(width, format) * height;
        }

        /// <summary>
        /// Largest plane payload for a negotiated shape: the colour plane,
        /// plus the stain mask when <paramref name="maxPlanes"/> allows it, plus
        /// the oil layer when it allows three.
        /// </summary>
        public static uint MaxPlanePayload(uint width, uint height, byte maxPlanes)
        {
            uint total = PlaneLength(width, height, PlaneFormat.Rgba8);
            if (maxPlanes >= 2)
            {
                total += PlaneLength(width, height, PlaneFormat.R8);
            }

            if (maxPlanes >= 3)
            {
                total += PlaneLength(width, height, PlaneFormat.Rgba8);
            }

            return total;
        }

        /// <summary>
        /// The smallest legal slot stride for a negotiated shape:
        /// <c>align_up(128 + max_plane_payload, 64)</c>.
        /// </summary>
        public static uint ExpectedSlotStride(uint width, uint height, byte maxPlanes)
        {
            return Check.AlignUp(
                FrameConstants.SlotHeaderSize + MaxPlanePayload(width, height, maxPlanes),
                64);
        }
    }

    /// <summary>
    /// Writes one complete frame into a slot image.
    ///
    /// The image starts with the explicit <c>UKMCFR01</c> magic and version 1
    /// header, then the declared planes, and is padded to the negotiated
    /// <c>slot_stride</c>. Every image is validated with the shared protocol
    /// validator before it is returned, so a sender bug fails before it can
    /// publish a torn frame.
    /// </summary>
    public sealed class FrameSlotWriter
    {
        private readonly FrameLimits limits;

        public FrameSlotWriter(FrameLimits limits)
        {
            if (limits == null)
            {
                throw new ArgumentNullException(nameof(limits));
            }

            ValidateLimits(limits);
            this.limits = new FrameLimits
            {
                WidthMax = limits.WidthMax,
                HeightMax = limits.HeightMax,
                MaxPlanes = limits.MaxPlanes,
                SlotStride = limits.SlotStride,
            };
        }

        /// <summary>The negotiated limits this writer produces for.</summary>
        public FrameLimits Limits
        {
            get
            {
                return new FrameLimits
                {
                    WidthMax = this.limits.WidthMax,
                    HeightMax = this.limits.HeightMax,
                    MaxPlanes = this.limits.MaxPlanes,
                    SlotStride = this.limits.SlotStride,
                };
            }
        }

        /// <summary>Build and validate one slot image for <paramref name="frameId"/>.</summary>
        public byte[] BuildSlot(ulong frameId, IList<FramePlane> planes)
        {
            var slot = new byte[this.limits.SlotStride];
            this.BuildSlotInto(frameId, planes, slot);
            return slot;
        }

        /// <summary>
        /// Build and validate one slot image into a caller-owned buffer of size
        /// <c>SlotStride</c>, avoiding per-frame 2.36 MB GC allocations on SHM.
        /// </summary>
        public void BuildSlotInto(ulong frameId, IList<FramePlane> planes, byte[] slot)
        {
            if (slot == null || slot.Length != this.limits.SlotStride)
            {
                throw ProtocolException.FrameInvalid(
                    "destination slot buffer length must equal " + this.limits.SlotStride);
            }

            if (frameId == 0)
            {
                throw ProtocolException.FrameInvalid("frame id is 0");
            }

            if (planes == null || planes.Count < 1)
            {
                throw ProtocolException.FrameInvalid("frame has no planes");
            }

            if (planes.Count > this.limits.MaxPlanes
                || planes.Count > FrameConstants.MaxPlanes)
            {
                throw ProtocolException.FrameInvalid(
                    "frame has " + planes.Count + " planes, negotiated maximum is "
                    + this.limits.MaxPlanes);
            }

            var descriptors = new List<PlaneDescriptor>();
            var purposes = new HashSet<PlanePurpose>();
            var pixels = new List<byte[]>();
            uint offset = FrameConstants.Slot0Offset;
            ulong total = 0;
            foreach (FramePlane plane in planes)
            {
                if (plane == null)
                {
                    throw ProtocolException.FrameInvalid("frame has a null plane");
                }

                if (!IsValidPair(plane.Format, plane.Purpose))
                {
                    throw ProtocolException.FrameInvalid(
                        "plane format " + plane.Format.Name()
                        + " is not valid for purpose " + plane.Purpose.Name());
                }

                if (!purposes.Add(plane.Purpose))
                {
                    throw ProtocolException.FrameInvalid(
                        "duplicate plane purpose " + plane.Purpose.Name());
                }

                uint stride = FrameGeometry.PlaneStride(this.limits.WidthMax, plane.Format);
                ulong length = (ulong)stride * this.limits.HeightMax;
                if ((ulong)plane.Pixels.Length != length)
                {
                    throw ProtocolException.FrameInvalid(
                        "plane " + plane.Purpose.Name() + " has " + plane.Pixels.Length
                        + " pixel bytes, expected " + length);
                }

                if ((ulong)offset + length > this.limits.SlotStride)
                {
                    throw ProtocolException.FrameInvalid(
                        "plane " + plane.Purpose.Name()
                        + " does not fit inside the negotiated slot stride "
                        + this.limits.SlotStride);
                }

                descriptors.Add(new PlaneDescriptor
                {
                    Offset = offset,
                    ByteLength = (uint)length,
                    Width = this.limits.WidthMax,
                    Height = this.limits.HeightMax,
                    Stride = stride,
                    Format = plane.Format,
                    Origin = plane.Origin,
                    ColorSpace = ColorSpace.Srgb,
                    Purpose = plane.Purpose,
                    Flags = plane.Premultiplied ? 1u : 0u,
                    Reserved = 0,
                });
                pixels.Add(plane.Pixels);
                total += length;
                offset += (uint)length;
            }

            if (!purposes.Contains(PlanePurpose.SceneColor))
            {
                throw ProtocolException.FrameInvalid("frame has no scene colour plane");
            }

            if (total > FrameConstants.MaxPlaneBytes)
            {
                throw ProtocolException.FrameInvalid(
                    "frame plane bytes " + total + " exceed "
                    + FrameConstants.MaxPlaneBytes);
            }

            var header = new FrameHeader
            {
                PlaneCount = (byte)descriptors.Count,
                FrameId = frameId,
                Planes = descriptors,
            };

            byte[] headerBytes = header.Encode();
            Array.Copy(headerBytes, slot, headerBytes.Length);
            for (int index = 0; index < descriptors.Count; index++)
            {
                Array.Copy(
                    pixels[index],
                    0,
                    slot,
                    descriptors[index].Offset,
                    descriptors[index].ByteLength);
            }

            // Zero any trailing alignment padding past the last plane.
            if (offset < this.limits.SlotStride)
            {
                Array.Clear(slot, (int)offset, (int)(this.limits.SlotStride - offset));
            }

            // The same validator the Horizon side runs: fail closed on our own bug.
            FrameValidation.ValidateSlot(slot, this.limits);
        }

        private static bool IsValidPair(PlaneFormat format, PlanePurpose purpose)
        {
            return (format == PlaneFormat.Rgba8
                    && (purpose == PlanePurpose.SceneColor
                        || purpose == PlanePurpose.OilLayer))
                || (format == PlaneFormat.R8 && purpose == PlanePurpose.StainMask);
        }

        private static void ValidateLimits(FrameLimits limits)
        {
            if (limits.WidthMax < 1 || limits.WidthMax > FrameConstants.MaxPlaneDimension)
            {
                throw ProtocolException.FrameInvalid(
                    "width_max " + limits.WidthMax + " is outside 1..="
                    + FrameConstants.MaxPlaneDimension);
            }

            if (limits.HeightMax < 1 || limits.HeightMax > FrameConstants.MaxPlaneDimension)
            {
                throw ProtocolException.FrameInvalid(
                    "height_max " + limits.HeightMax + " is outside 1..="
                    + FrameConstants.MaxPlaneDimension);
            }

            if (limits.MaxPlanes < 1 || limits.MaxPlanes > FrameConstants.MaxPlanes)
            {
                throw ProtocolException.FrameInvalid(
                    "max_planes " + limits.MaxPlanes + " is outside 1..="
                    + FrameConstants.MaxPlanes);
            }

            if (limits.SlotStride < FrameConstants.MinSlotStride
                || limits.SlotStride > FrameConstants.MaxSlotStride
                || limits.SlotStride % 64 != 0)
            {
                throw ProtocolException.FrameInvalid(
                    "slot stride " + limits.SlotStride + " is outside "
                    + FrameConstants.MinSlotStride + "..=" + FrameConstants.MaxSlotStride
                    + " or not a multiple of 64");
            }
        }
    }
}
