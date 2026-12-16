// SPDX-License-Identifier: MIT
// The 12-byte TCP record header and the per-kind payload caps.
//
// A record is `magic UKMC`, a kind byte, a flags byte, a reserved u16, a
// little-endian u32 length and then exactly `length` payload bytes.

namespace UKMC.Protocol
{
    /// <summary>Record framing constants and per-kind payload caps.</summary>
    public static class RecordConstants
    {
        /// <summary>Fixed record header size in bytes.</summary>
        public const int RecordHeaderSize = 12;

        /// <summary>ASCII `UKMC`.</summary>
        public static readonly byte[] RecordMagic = { 0x55, 0x4B, 0x4D, 0x43 };

        /// <summary>Maximum JSON control payload.</summary>
        public const int MaxJsonPayload = 16384;

        /// <summary>Maximum binary section payload.</summary>
        public const int MaxSectionPayload = 9240;
    }

    /// <summary>Payload kind of a record.</summary>
    public enum RecordKind : byte
    {
        Json = 1,
        Section = 2,
        Frame = 3,
    }

    /// <summary>Helpers for the record kinds.</summary>
    public static class RecordKindWire
    {
        public static RecordKind? FromByte(byte value)
        {
            switch (value)
            {
                case 1: return RecordKind.Json;
                case 2: return RecordKind.Section;
                case 3: return RecordKind.Frame;
                default: return null;
            }
        }

        public static string Name(this RecordKind kind)
        {
            switch (kind)
            {
                case RecordKind.Json: return "json";
                case RecordKind.Section: return "section";
                case RecordKind.Frame: return "frame";
                default: return null;
            }
        }

        /// <summary>Check a payload length against this kind's cap.</summary>
        /// <remarks>
        /// Kind 3 is exactly `slot_stride` bytes, so the negotiated stride is
        /// required before a frame record can be accepted.
        /// </remarks>
        public static void CheckLength(this RecordKind kind, long length, uint? slotStride)
        {
            switch (kind)
            {
                case RecordKind.Json:
                    if (length < 2 || length > RecordConstants.MaxJsonPayload)
                    {
                        throw ProtocolException.MessageTooLarge(
                            "json payload is " + length + " bytes, allowed 2..="
                            + RecordConstants.MaxJsonPayload);
                    }
                    break;
                case RecordKind.Section:
                    if (length < 20 || length > RecordConstants.MaxSectionPayload)
                    {
                        throw ProtocolException.MessageTooLarge(
                            "section payload is " + length + " bytes, allowed 20..="
                            + RecordConstants.MaxSectionPayload);
                    }
                    break;
                case RecordKind.Frame:
                    if (!slotStride.HasValue)
                    {
                        throw ProtocolException.BadRecord(
                            "frame record arrived before slot_stride was negotiated");
                    }
                    uint stride = slotStride.Value;
                    if (stride < 128 || stride > FrameConstants.MaxSlotStride)
                    {
                        throw ProtocolException.BadRecord(
                            "negotiated slot_stride " + stride + " is outside 128..="
                            + FrameConstants.MaxSlotStride);
                    }
                    if (length != stride)
                    {
                        throw ProtocolException.MessageTooLarge(
                            "frame payload is " + length
                            + " bytes, expected exactly " + stride);
                    }
                    break;
                default:
                    throw ProtocolException.BadRecord("unknown record kind");
            }
        }
    }

    /// <summary>A decoded record header.</summary>
    public sealed class RecordHeader
    {
        public RecordKind Kind { get; set; }

        public uint Length { get; set; }

        public byte[] Encode()
        {
            var bytes = new byte[RecordConstants.RecordHeaderSize];
            for (int index = 0; index < RecordConstants.RecordMagic.Length; index++)
            {
                bytes[index] = RecordConstants.RecordMagic[index];
            }
            bytes[4] = (byte)Kind;
            bytes[5] = 0;
            Binary.PutU16(bytes, 6, 0);
            Binary.PutU32(bytes, 8, Length);
            return bytes;
        }

        /// <summary>
        /// Decode and check one 12-byte header. Length caps need `slot_stride`
        /// and are checked by <see cref="CheckLength"/>.
        /// </summary>
        public static RecordHeader Decode(byte[] bytes)
        {
            if (bytes.Length < RecordConstants.RecordHeaderSize)
            {
                throw ProtocolException.BadRecord(
                    "record header is " + bytes.Length + " bytes, expected "
                    + RecordConstants.RecordHeaderSize);
            }
            if (!Binary.Equal(bytes, 0, RecordConstants.RecordMagic, 0, 4))
            {
                throw ProtocolException.BadRecord("record magic is not UKMC");
            }
            RecordKind? kind = RecordKindWire.FromByte(bytes[4]);
            if (!kind.HasValue)
            {
                throw ProtocolException.BadRecord(
                    "record kind " + bytes[4] + " is not 1, 2 or 3");
            }
            if (bytes[5] != 0)
            {
                throw ProtocolException.BadRecord(
                    "record flags are " + bytes[5] + ", expected 0");
            }
            ushort reserved = Binary.U16At(bytes, 6);
            if (reserved != 0)
            {
                throw ProtocolException.BadRecord(
                    "record reserved field is " + reserved + ", expected 0");
            }
            return new RecordHeader
            {
                Kind = kind.Value,
                Length = Binary.U32At(bytes, 8),
            };
        }

        /// <summary>Check the length against the kind's cap.</summary>
        public void CheckLength(uint? slotStride)
        {
            Kind.CheckLength(Length, slotStride);
        }
    }

    /// <summary>One complete record borrowed from a buffer.</summary>
    public sealed class Record
    {
        public RecordKind Kind { get; set; }

        public byte[] Payload { get; set; }

        /// <summary>
        /// Decode exactly one complete record. Trailing bytes are an error; use
        /// <see cref="RecordHeader.Decode"/> for a stream reader.
        /// </summary>
        public static Record Decode(byte[] bytes, uint? slotStride)
        {
            RecordHeader header = RecordHeader.Decode(bytes);
            header.CheckLength(slotStride);
            long end = RecordConstants.RecordHeaderSize + (long)header.Length;
            if (end > int.MaxValue)
            {
                throw ProtocolException.BadRecord("record length overflows");
            }
            if (bytes.Length != end)
            {
                throw ProtocolException.BadRecord(
                    "record header says " + header.Length
                    + " payload bytes, buffer holds "
                    + (bytes.Length - RecordConstants.RecordHeaderSize));
            }
            return new Record
            {
                Kind = header.Kind,
                Payload = Binary.Slice(
                    bytes, RecordConstants.RecordHeaderSize, (int)header.Length),
            };
        }

        /// <summary>Encode one record after checking its kind's cap.</summary>
        public static byte[] Encode(RecordKind kind, byte[] payload, uint? slotStride)
        {
            kind.CheckLength(payload.Length, slotStride);
            var header = new RecordHeader
            {
                Kind = kind,
                Length = (uint)payload.Length,
            };
            var bytes = new byte[RecordConstants.RecordHeaderSize + payload.Length];
            byte[] headerBytes = header.Encode();
            for (int index = 0; index < headerBytes.Length; index++)
            {
                bytes[index] = headerBytes[index];
            }
            for (int index = 0; index < payload.Length; index++)
            {
                bytes[RecordConstants.RecordHeaderSize + index] = payload[index];
            }
            return bytes;
        }
    }
}
