// SPDX-License-Identifier: MIT
// Frame transport structures: the segment header, the exchange mailbox, the
// slot header and the plane descriptors.
//
// All fields are little-endian. Offsets in a plane descriptor are relative to
// the start of the slot, not the segment.

using System.Collections.Generic;

namespace UKMC.Protocol
{
    /// <summary>Frame segment and slot layout constants.</summary>
    public static class FrameConstants
    {
        /// <summary>ASCII `UKMCSEG1`.</summary>
        public static readonly byte[] SegmentMagic =
        {
            0x55, 0x4B, 0x4D, 0x43, 0x53, 0x45, 0x47, 0x31,
        };

        /// <summary>Segment header size in bytes.</summary>
        public const int SegmentHeaderSize = 64;

        /// <summary>Offset of the 32-bit mailbox word.</summary>
        public const int MailboxOffset = 64;

        /// <summary>Offset of slot 0.</summary>
        public const uint Slot0Offset = 128;

        /// <summary>Number of slots in the exchange mailbox.</summary>
        public const uint SlotCount = 3;

        /// <summary>Size of one slot's frame header.</summary>
        public const uint SlotHeaderSize = 128;

        /// <summary>Little-endian marker `0x01020304`.</summary>
        public const uint EndianMarker = 0x01020304;

        /// <summary>Segment layout version.</summary>
        public const uint LayoutVersion = 1;

        /// <summary>ASCII `UKMCFR01`.</summary>
        public static readonly byte[] FrameMagic =
        {
            0x55, 0x4B, 0x4D, 0x43, 0x46, 0x52, 0x30, 0x31,
        };

        /// <summary>Frame header size in bytes.</summary>
        public const int FrameHeaderSize = 128;

        /// <summary>Size of one plane descriptor.</summary>
        public const int PlaneDescriptorSize = 32;

        /// <summary>Maximum bytes for one plane.</summary>
        public const uint MaxPlaneBytes = 4194304;

        /// <summary>Maximum width or height of one plane.</summary>
        public const uint MaxPlaneDimension = 1024;

        /// <summary>Maximum number of planes in one frame.</summary>
        public const byte MaxPlanes = 3;

        /// <summary>Size of the mailbox word in bytes.</summary>
        public const int MailboxWordSize = ProtocolConstants.MailboxWordSize;

        /// <summary>Minimum slot stride: `align_up(128 + 4, 64)`, one 1x1 RGBA plane.</summary>
        public const uint MinSlotStride = ProtocolConstants.MinSlotStride;

        /// <summary>Maximum slot stride: `align_up(128 + 4 MiB, 64)`.</summary>
        public const uint MaxSlotStride =
            (SlotHeaderSize + MaxPlaneBytes + 63) / 64 * 64;

        /// <summary>Maximum segment size: `128 + 3 * MaxSlotStride`.</summary>
        public const ulong MaxSegmentSize = Slot0Offset + 3UL * MaxSlotStride;
    }

    /// <summary>The 64-byte header at the start of the frame segment.</summary>
    public sealed class SegmentHeader
    {
        public ushort Version { get; set; }

        public ushort HeaderSize { get; set; }

        public uint EndianMarker { get; set; }

        public uint LayoutVersion { get; set; }

        public uint SlotCount { get; set; }

        public uint SlotHeaderSize { get; set; }

        public uint SlotStride { get; set; }

        public ulong SegmentSize { get; set; }

        /// <summary>Binary 16 bytes of the session id.</summary>
        public byte[] SessionId { get; set; }

        public ulong Reserved { get; set; }

        public static SegmentHeader Decode(byte[] bytes)
        {
            if (bytes.Length < FrameConstants.SegmentHeaderSize)
            {
                throw ProtocolException.FrameInvalid(
                    "segment header is " + bytes.Length + " bytes, expected "
                    + FrameConstants.SegmentHeaderSize);
            }
            if (!Binary.Equal(bytes, 0, FrameConstants.SegmentMagic, 0, 8))
            {
                throw ProtocolException.FrameInvalid("segment magic is not UKMCSEG1");
            }
            var header = new SegmentHeader();
            header.Version = Binary.U16At(bytes, 8);
            header.HeaderSize = Binary.U16At(bytes, 10);
            header.EndianMarker = Binary.U32At(bytes, 12);
            header.LayoutVersion = Binary.U32At(bytes, 16);
            header.SlotCount = Binary.U32At(bytes, 20);
            header.SlotHeaderSize = Binary.U32At(bytes, 24);
            header.SlotStride = Binary.U32At(bytes, 28);
            header.SegmentSize = Binary.U64At(bytes, 32);
            header.SessionId = Binary.Slice(bytes, 40, 16);
            header.Reserved = Binary.U64At(bytes, 56);
            header.Validate();
            return header;
        }

        public void Validate()
        {
            if (Version != 1)
            {
                throw ProtocolException.FrameInvalid(
                    "segment version is " + Version + ", expected 1");
            }
            if (HeaderSize != FrameConstants.SegmentHeaderSize)
            {
                throw ProtocolException.FrameInvalid(
                    "segment header_size is " + HeaderSize + ", expected "
                    + FrameConstants.SegmentHeaderSize);
            }
            if (EndianMarker != FrameConstants.EndianMarker)
            {
                throw ProtocolException.FrameInvalid(
                    "segment endian marker is 0x" + EndianMarker.ToString("x8")
                    + ", expected 0x" + FrameConstants.EndianMarker.ToString("x8"));
            }
            if (LayoutVersion != FrameConstants.LayoutVersion)
            {
                throw ProtocolException.FrameInvalid(
                    "segment layout version is " + LayoutVersion + ", expected "
                    + FrameConstants.LayoutVersion);
            }
            if (SlotCount != FrameConstants.SlotCount)
            {
                throw ProtocolException.FrameInvalid(
                    "segment slot count is " + SlotCount + ", expected "
                    + FrameConstants.SlotCount);
            }
            if (SlotHeaderSize != FrameConstants.SlotHeaderSize)
            {
                throw ProtocolException.FrameInvalid(
                    "segment slot header size is " + SlotHeaderSize + ", expected "
                    + FrameConstants.SlotHeaderSize);
            }
            if (SlotStride < FrameConstants.MinSlotStride
                || SlotStride > FrameConstants.MaxSlotStride
                || SlotStride % 64 != 0)
            {
                throw ProtocolException.FrameInvalid(
                    "segment slot stride " + SlotStride + " is outside "
                    + FrameConstants.MinSlotStride + "..=" + FrameConstants.MaxSlotStride
                    + " or not a multiple of 64");
            }
            ulong expectedSize = FrameConstants.Slot0Offset + 3UL * SlotStride;
            if (SegmentSize != expectedSize)
            {
                throw ProtocolException.FrameInvalid(
                    "segment size is " + SegmentSize + ", expected " + expectedSize);
            }
            if (Reserved != 0)
            {
                throw ProtocolException.FrameInvalid("segment reserved field is nonzero");
            }
        }

        public byte[] Encode()
        {
            Validate();
            var bytes = new byte[FrameConstants.SegmentHeaderSize];
            for (int index = 0; index < FrameConstants.SegmentMagic.Length; index++)
            {
                bytes[index] = FrameConstants.SegmentMagic[index];
            }
            Binary.PutU16(bytes, 8, Version);
            Binary.PutU16(bytes, 10, HeaderSize);
            Binary.PutU32(bytes, 12, EndianMarker);
            Binary.PutU32(bytes, 16, LayoutVersion);
            Binary.PutU32(bytes, 20, SlotCount);
            Binary.PutU32(bytes, 24, SlotHeaderSize);
            Binary.PutU32(bytes, 28, SlotStride);
            Binary.PutU64(bytes, 32, SegmentSize);
            for (int index = 0; index < 16; index++)
            {
                bytes[40 + index] = SessionId[index];
            }
            Binary.PutU64(bytes, 56, Reserved);
            return bytes;
        }
    }

    /// <summary>The 32-bit mailbox word that hands a slot from producer to consumer.</summary>
    public sealed class Mailbox
    {
        public static readonly Mailbox Initial = new Mailbox
        {
            Front = 0,
            Back = 0,
            New = false,
        };

        /// <summary>Slot the consumer last took, 0 to 2.</summary>
        public byte Front { get; set; }

        /// <summary>Slot the producer last published, 0 to 2.</summary>
        public byte Back { get; set; }

        /// <summary>True when `back` holds a frame the consumer has not taken.</summary>
        public bool New { get; set; }

        public static Mailbox Decode(uint word)
        {
            if ((word >> 5) != 0)
            {
                throw ProtocolException.FrameInvalid(
                    "mailbox reserved bits are 0x" + (word >> 5).ToString("x")
                    + ", expected 0");
            }
            var mailbox = new Mailbox
            {
                Front = (byte)(word & 0b11),
                Back = (byte)((word >> 2) & 0b11),
                New = (word & 0b10000) != 0,
            };
            mailbox.Validate();
            return mailbox;
        }

        public uint Encode()
        {
            Validate();
            return (uint)Front | ((uint)Back << 2) | (New ? 1u << 4 : 0u);
        }

        public void Validate()
        {
            if (Front > 2)
            {
                throw ProtocolException.FrameInvalid(
                    "mailbox front is " + Front + ", expected 0..=2");
            }
            if (Back > 2)
            {
                throw ProtocolException.FrameInvalid(
                    "mailbox back is " + Back + ", expected 0..=2");
            }
        }

        /// <summary>The slot the producer may write next: neither front nor back.</summary>
        public byte FreeSlot()
        {
            return Front == Back
                ? (byte)((Front + 1) % 3)
                : (byte)(3 - Front - Back);
        }

        /// <summary>The consumer's take: front moves to back and NEW clears.</summary>
        public Mailbox Take()
        {
            return new Mailbox
            {
                Front = Back,
                Back = Back,
                New = false,
            };
        }

        /// <summary>The producer's publish of <paramref name="slot"/>.</summary>
        public Mailbox Publish(byte slot)
        {
            if (slot > 2)
            {
                throw ProtocolException.FrameInvalid(
                    "mailbox publish slot is " + slot + ", expected 0..=2");
            }
            if (slot == Front)
            {
                throw ProtocolException.FrameInvalid(
                    "mailbox publish would overwrite the front slot");
            }
            return new Mailbox
            {
                Front = Front,
                Back = slot,
                New = true,
            };
        }
    }

    /// <summary>Pixel format of a plane.</summary>
    public enum PlaneFormat : byte
    {
        Rgba8 = 1,
        R8 = 2,
    }

    /// <summary>Row order of a plane.</summary>
    public enum PlaneOrigin : byte
    {
        TopLeft = 0,
        BottomLeft = 1,
    }

    /// <summary>Colour space of a plane.</summary>
    public enum ColorSpace : byte
    {
        Srgb = 0,
        Linear = 1,
    }

    /// <summary>What a plane carries.</summary>
    public enum PlanePurpose : byte
    {
        SceneColor = 1,
        StainMask = 2,
        OilLayer = 3,
    }

    /// <summary>Helpers for the plane enum wire values.</summary>
    public static class PlaneWire
    {
        public static PlaneFormat? FormatFromByte(byte value)
        {
            switch (value)
            {
                case 1: return PlaneFormat.Rgba8;
                case 2: return PlaneFormat.R8;
                default: return null;
            }
        }

        public static PlaneOrigin? OriginFromByte(byte value)
        {
            switch (value)
            {
                case 0: return PlaneOrigin.TopLeft;
                case 1: return PlaneOrigin.BottomLeft;
                default: return null;
            }
        }

        public static ColorSpace? ColorSpaceFromByte(byte value)
        {
            switch (value)
            {
                case 0: return ColorSpace.Srgb;
                case 1: return ColorSpace.Linear;
                default: return null;
            }
        }

        public static PlanePurpose? PurposeFromByte(byte value)
        {
            switch (value)
            {
                case 1: return PlanePurpose.SceneColor;
                case 2: return PlanePurpose.StainMask;
                case 3: return PlanePurpose.OilLayer;
                default: return null;
            }
        }

        public static uint BytesPerPixel(this PlaneFormat format)
        {
            return format == PlaneFormat.Rgba8 ? 4u : 1u;
        }

        public static string Name(this PlaneFormat format)
        {
            return format == PlaneFormat.Rgba8 ? "Rgba8" : "R8";
        }

        public static string Name(this PlanePurpose purpose)
        {
            switch (purpose)
            {
                case PlanePurpose.SceneColor: return "SceneColor";
                case PlanePurpose.StainMask: return "StainMask";
                case PlanePurpose.OilLayer: return "OilLayer";
                default: return purpose.ToString();
            }
        }
    }

    /// <summary>One 32-byte plane descriptor inside a frame header.</summary>
    public sealed class PlaneDescriptor
    {
        /// <summary>Byte offset from slot start, at least 128, multiple of 4.</summary>
        public uint Offset { get; set; }

        /// <summary>Exact plane byte length, equals `stride * height`.</summary>
        public uint ByteLength { get; set; }

        public uint Width { get; set; }

        public uint Height { get; set; }

        /// <summary>Bytes per row, exactly `align4(width * bytes_per_pixel)`.</summary>
        public uint Stride { get; set; }

        public PlaneFormat Format { get; set; }

        public PlaneOrigin Origin { get; set; }

        public ColorSpace ColorSpace { get; set; }

        public PlanePurpose Purpose { get; set; }

        /// <summary>Bit 0 premultiplied alpha, other bits must be 0.</summary>
        public uint Flags { get; set; }

        public uint Reserved { get; set; }

        public static PlaneDescriptor Decode(byte[] bytes, int start)
        {
            if (bytes.Length < start + FrameConstants.PlaneDescriptorSize)
            {
                throw ProtocolException.FrameInvalid(
                    "plane descriptor is shorter than 32 bytes");
            }
            PlaneFormat? format = PlaneWire.FormatFromByte(bytes[start + 20]);
            if (!format.HasValue)
            {
                throw ProtocolException.FrameInvalid(
                    "plane format " + bytes[start + 20] + " is unknown");
            }
            PlaneOrigin? origin = PlaneWire.OriginFromByte(bytes[start + 21]);
            if (!origin.HasValue)
            {
                throw ProtocolException.FrameInvalid(
                    "plane origin " + bytes[start + 21] + " is unknown");
            }
            ColorSpace? colorSpace = PlaneWire.ColorSpaceFromByte(bytes[start + 22]);
            if (!colorSpace.HasValue)
            {
                throw ProtocolException.FrameInvalid(
                    "plane color space " + bytes[start + 22] + " is unknown");
            }
            PlanePurpose? purpose = PlaneWire.PurposeFromByte(bytes[start + 23]);
            if (!purpose.HasValue)
            {
                throw ProtocolException.FrameInvalid(
                    "plane purpose " + bytes[start + 23] + " is unknown");
            }
            return new PlaneDescriptor
            {
                Offset = Binary.U32At(bytes, start),
                ByteLength = Binary.U32At(bytes, start + 4),
                Width = Binary.U32At(bytes, start + 8),
                Height = Binary.U32At(bytes, start + 12),
                Stride = Binary.U32At(bytes, start + 16),
                Format = format.Value,
                Origin = origin.Value,
                ColorSpace = colorSpace.Value,
                Purpose = purpose.Value,
                Flags = Binary.U32At(bytes, start + 24),
                Reserved = Binary.U32At(bytes, start + 28),
            };
        }

        public byte[] Encode()
        {
            var bytes = new byte[FrameConstants.PlaneDescriptorSize];
            Encode(bytes, 0);
            return bytes;
        }

        public void Encode(byte[] bytes, int start)
        {
            Binary.PutU32(bytes, start, Offset);
            Binary.PutU32(bytes, start + 4, ByteLength);
            Binary.PutU32(bytes, start + 8, Width);
            Binary.PutU32(bytes, start + 12, Height);
            Binary.PutU32(bytes, start + 16, Stride);
            bytes[start + 20] = (byte)Format;
            bytes[start + 21] = (byte)Origin;
            bytes[start + 22] = (byte)ColorSpace;
            bytes[start + 23] = (byte)Purpose;
            Binary.PutU32(bytes, start + 24, Flags);
            Binary.PutU32(bytes, start + 28, Reserved);
        }

        internal void Validate(FrameLimits limits)
        {
            if (Width == 0
                || Height == 0
                || Width > FrameConstants.MaxPlaneDimension
                || Height > FrameConstants.MaxPlaneDimension)
            {
                throw ProtocolException.FrameInvalid(
                    "plane " + Width + "x" + Height + " is outside 1..="
                    + FrameConstants.MaxPlaneDimension);
            }
            if (Width != limits.WidthMax || Height != limits.HeightMax)
            {
                throw ProtocolException.FrameInvalid(
                    "plane " + Width + "x" + Height
                    + " differs from negotiated " + limits.WidthMax + "x" + limits.HeightMax);
            }
            if (ColorSpace != ColorSpace.Srgb)
            {
                throw ProtocolException.FrameInvalid(
                    "plane color space must be 0 (sRGB) in version 1");
            }
            bool validPair =
                (Format == PlaneFormat.Rgba8
                    && (Purpose == PlanePurpose.SceneColor || Purpose == PlanePurpose.OilLayer))
                || (Format == PlaneFormat.R8 && Purpose == PlanePurpose.StainMask);
            if (!validPair)
            {
                throw ProtocolException.FrameInvalid(
                    "plane format " + Format.Name()
                    + " is not valid for purpose " + Purpose.Name());
            }
            uint expectedStride = Check.Align4(Width * Format.BytesPerPixel());
            if (Stride != expectedStride)
            {
                throw ProtocolException.FrameInvalid(
                    "plane stride is " + Stride + ", expected " + expectedStride);
            }
            ulong expectedLength = (ulong)Stride * Height;
            if (ByteLength != expectedLength)
            {
                throw ProtocolException.FrameInvalid(
                    "plane byte length is " + ByteLength
                    + ", expected " + expectedLength);
            }
            if (ByteLength > FrameConstants.MaxPlaneBytes)
            {
                throw ProtocolException.FrameInvalid(
                    "plane byte length " + ByteLength + " exceeds "
                    + FrameConstants.MaxPlaneBytes);
            }
            if (Offset < FrameConstants.SlotHeaderSize)
            {
                throw ProtocolException.FrameInvalid(
                    "plane offset " + Offset + " is below 128");
            }
            if (Offset % 4 != 0)
            {
                throw ProtocolException.FrameInvalid(
                    "plane offset " + Offset + " is not a multiple of 4");
            }
            if ((ulong)Offset + ByteLength > limits.SlotStride)
            {
                throw ProtocolException.FrameInvalid(
                    "plane does not fit inside the slot");
            }
            if ((Flags & ~1u) != 0)
            {
                throw ProtocolException.FrameInvalid(
                    "plane flags 0x" + Flags.ToString("x") + " use undefined bits");
            }
            if ((Flags & 1u) != 0 && Format != PlaneFormat.Rgba8)
            {
                throw ProtocolException.FrameInvalid(
                    "plane premultiplied flag is only valid for RGBA8");
            }
            if (Reserved != 0)
            {
                throw ProtocolException.FrameInvalid("plane reserved field is nonzero");
            }
        }
    }

    /// <summary>The 128-byte frame header at the start of every slot.</summary>
    public sealed class FrameHeader
    {
        public byte PlaneCount { get; set; }

        /// <summary>Producer frame counter, starts at 1 and increases by 1.</summary>
        public ulong FrameId { get; set; }

        public List<PlaneDescriptor> Planes { get; set; }

        public static FrameHeader Decode(byte[] bytes)
        {
            if (bytes.Length < FrameConstants.FrameHeaderSize)
            {
                throw ProtocolException.FrameInvalid(
                    "frame header is " + bytes.Length + " bytes, expected "
                    + FrameConstants.FrameHeaderSize);
            }
            if (!Binary.Equal(bytes, 0, FrameConstants.FrameMagic, 0, 8))
            {
                throw ProtocolException.FrameInvalid("frame magic is not UKMCFR01");
            }
            if (Binary.U16At(bytes, 8) != 1)
            {
                throw ProtocolException.FrameInvalid("frame version is not 1");
            }
            if (Binary.U16At(bytes, 10) != FrameConstants.FrameHeaderSize)
            {
                throw ProtocolException.FrameInvalid("frame header_size is not 128");
            }
            byte planeCount = bytes[12];
            if (planeCount < 1 || planeCount > FrameConstants.MaxPlanes)
            {
                throw ProtocolException.FrameInvalid(
                    "frame plane count is " + planeCount + ", expected 1..="
                    + FrameConstants.MaxPlanes);
            }
            if (bytes[13] != 0)
            {
                throw ProtocolException.FrameInvalid("frame flags are nonzero");
            }
            if (Binary.U16At(bytes, 14) != 0)
            {
                throw ProtocolException.FrameInvalid("frame reserved field is nonzero");
            }
            if (Binary.U64At(bytes, 24) != 0)
            {
                throw ProtocolException.FrameInvalid("frame reserved2 field is nonzero");
            }
            var planes = new List<PlaneDescriptor>();
            for (int index = 0; index < planeCount; index++)
            {
                int start = 32 + index * FrameConstants.PlaneDescriptorSize;
                planes.Add(PlaneDescriptor.Decode(bytes, start));
            }
            for (int index = planeCount; index < 3; index++)
            {
                int start = 32 + index * FrameConstants.PlaneDescriptorSize;
                for (int offset = 0; offset < FrameConstants.PlaneDescriptorSize; offset++)
                {
                    if (bytes[start + offset] != 0)
                    {
                        throw ProtocolException.FrameInvalid(
                            "plane descriptor " + index
                            + " is nonzero above plane_count");
                    }
                }
            }
            return new FrameHeader
            {
                PlaneCount = planeCount,
                FrameId = Binary.U64At(bytes, 16),
                Planes = planes,
            };
        }

        public byte[] Encode()
        {
            if (PlaneCount != Planes.Count || PlaneCount > FrameConstants.MaxPlanes)
            {
                throw ProtocolException.FrameInvalid(
                    "frame plane count " + PlaneCount + " does not match "
                    + Planes.Count + " descriptors");
            }
            var bytes = new byte[FrameConstants.FrameHeaderSize];
            for (int index = 0; index < FrameConstants.FrameMagic.Length; index++)
            {
                bytes[index] = FrameConstants.FrameMagic[index];
            }
            Binary.PutU16(bytes, 8, 1);
            Binary.PutU16(bytes, 10, FrameConstants.FrameHeaderSize);
            bytes[12] = PlaneCount;
            Binary.PutU64(bytes, 16, FrameId);
            for (int index = 0; index < Planes.Count; index++)
            {
                Planes[index].Encode(bytes, 32 + index * FrameConstants.PlaneDescriptorSize);
            }
            return bytes;
        }
    }

    /// <summary>Limits negotiated in `welcome` that a slot must respect.</summary>
    public sealed class FrameLimits
    {
        public ushort WidthMax { get; set; }

        public ushort HeightMax { get; set; }

        public byte MaxPlanes { get; set; }

        public uint SlotStride { get; set; }
    }

    /// <summary>One validated plane with its byte range inside the slot.</summary>
    public sealed class ValidatedPlane
    {
        public PlaneDescriptor Descriptor { get; set; }

        /// <summary>First byte of the plane inside the slot.</summary>
        public int Start { get; set; }

        /// <summary>One past the last byte of the plane inside the slot.</summary>
        public int End { get; set; }
    }

    /// <summary>A slot that passed every check.</summary>
    public sealed class ValidatedFrame
    {
        public ulong FrameId { get; set; }

        /// <summary>Validated planes, sorted by their start offset.</summary>
        public List<ValidatedPlane> Planes { get; set; }

        /// <summary>The required purpose 1 scene colour plane.</summary>
        public ValidatedPlane Color()
        {
            foreach (ValidatedPlane plane in Planes)
            {
                if (plane.Descriptor.Purpose == PlanePurpose.SceneColor)
                {
                    return plane;
                }
            }
            throw ProtocolException.FrameInvalid("frame has no scene colour plane");
        }

        public bool IsNewerThan(ulong lastFrameId)
        {
            return FrameId > lastFrameId;
        }
    }

    /// <summary>Expected identity of a mapped frame segment.</summary>
    public sealed class SegmentExpectations
    {
        /// <summary>Session identifier, 32 lowercase hex characters.</summary>
        public string Session { get; set; }

        /// <summary>Slot stride negotiated in `welcome`.</summary>
        public uint SlotStride { get; set; }

        /// <summary>Size of the mapped segment in bytes.</summary>
        public ulong SegmentSize { get; set; }
    }

    /// <summary>A segment prefix that passed every check.</summary>
    public sealed class ValidatedSegmentPrefix
    {
        public SegmentHeader Header { get; set; }

        public Mailbox Mailbox { get; set; }
    }

    /// <summary>Validate a complete slot image against the negotiated limits.</summary>
    public static class FrameValidation
    {
        /// <summary>
        /// Validate the first 128 bytes of a mapped segment before trusting
        /// the mailbox: the header, the session identity, the mailbox word and
        /// the reserved zero bytes at 68 to 127.
        /// </summary>
        public static ValidatedSegmentPrefix ValidateSegmentPrefix(
            byte[] bytes, SegmentExpectations expected)
        {
            if (bytes.Length < FrameConstants.Slot0Offset)
            {
                throw ProtocolException.FrameInvalid(
                    "segment prefix is " + bytes.Length + " bytes, expected at least "
                    + FrameConstants.Slot0Offset);
            }
            SegmentHeader header = SegmentHeader.Decode(bytes);
            if (header.SlotStride != expected.SlotStride)
            {
                throw ProtocolException.FrameInvalid(
                    "segment slot stride " + header.SlotStride
                    + " does not match welcome " + expected.SlotStride);
            }
            if (header.SegmentSize != expected.SegmentSize)
            {
                throw ProtocolException.FrameInvalid(
                    "segment size " + header.SegmentSize
                    + " does not match mapped size " + expected.SegmentSize);
            }
            byte[] session;
            try
            {
                session = Hex.DecodeHex32(expected.Session);
            }
            catch (ProtocolException error)
            {
                throw ProtocolException.FrameInvalid("session id: " + error.Detail);
            }
            if (!Binary.Equal(header.SessionId, session))
            {
                throw ProtocolException.FrameInvalid(
                    "segment session id does not match the rendezvous session");
            }
            Mailbox mailbox = Mailbox.Decode(
                Binary.U32At(bytes, FrameConstants.MailboxOffset));
            for (int index = FrameConstants.MailboxOffset + FrameConstants.MailboxWordSize;
                 index < FrameConstants.Slot0Offset;
                 index++)
            {
                if (bytes[index] != 0)
                {
                    throw ProtocolException.FrameInvalid(
                        "segment bytes 68 to 127 are nonzero");
                }
            }
            return new ValidatedSegmentPrefix
            {
                Header = header,
                Mailbox = mailbox,
            };
        }

        public static ValidatedFrame ValidateSlot(byte[] slot, FrameLimits limits)
        {
            if (limits.SlotStride < FrameConstants.MinSlotStride
                || limits.SlotStride > FrameConstants.MaxSlotStride
                || limits.SlotStride % 64 != 0)
            {
                throw ProtocolException.FrameInvalid(
                    "slot stride " + limits.SlotStride + " is outside "
                    + FrameConstants.MinSlotStride + "..=" + FrameConstants.MaxSlotStride
                    + " or not a multiple of 64");
            }
            if (slot.Length < limits.SlotStride)
            {
                throw ProtocolException.FrameInvalid(
                    "slot is " + slot.Length + " bytes, negotiated stride is "
                    + limits.SlotStride);
            }
            FrameHeader header = FrameHeader.Decode(slot);
            if (header.PlaneCount < 1 || header.PlaneCount > FrameConstants.MaxPlanes)
            {
                throw ProtocolException.FrameInvalid(
                    "frame plane count is " + header.PlaneCount + ", expected 1..="
                    + FrameConstants.MaxPlanes);
            }
            if (header.PlaneCount > limits.MaxPlanes)
            {
                throw ProtocolException.FrameInvalid(
                    "frame plane count " + header.PlaneCount
                    + " exceeds negotiated " + limits.MaxPlanes);
            }
            if (header.FrameId == 0)
            {
                throw ProtocolException.FrameInvalid("frame id is 0");
            }

            var planes = new List<ValidatedPlane>();
            var purposes = new List<PlanePurpose>();
            ulong total = 0;
            foreach (PlaneDescriptor plane in header.Planes)
            {
                plane.Validate(limits);
                if (purposes.Contains(plane.Purpose))
                {
                    throw ProtocolException.FrameInvalid(
                        "duplicate plane purpose " + plane.Purpose.Name());
                }
                purposes.Add(plane.Purpose);
                total += plane.ByteLength;
                planes.Add(new ValidatedPlane
                {
                    Start = (int)plane.Offset,
                    End = (int)(plane.Offset + plane.ByteLength),
                    Descriptor = plane,
                });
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
            planes.Sort((left, right) => left.Start.CompareTo(right.Start));
            for (int index = 1; index < planes.Count; index++)
            {
                if (planes[index - 1].End > planes[index].Start)
                {
                    throw ProtocolException.FrameInvalid("planes overlap");
                }
            }
            return new ValidatedFrame
            {
                FrameId = header.FrameId,
                Planes = planes,
            };
        }
    }
}
