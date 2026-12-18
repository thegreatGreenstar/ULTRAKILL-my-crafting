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
        Effects = 4,
    }

    /// <summary>
    /// What the record layer knows about the session when a record arrives.
    ///
    /// A frame record is valid only on a `tcp` session, so the negotiated
    /// transport and slot stride travel with the decode call.
    /// </summary>
    public sealed class RecordContext
    {
        /// <summary>Negotiated transport, <c>null</c> before `welcome`.</summary>
        public Transport? Transport { get; set; }

        /// <summary>Negotiated slot stride, <c>null</c> before `welcome`.</summary>
        public uint? SlotStride { get; set; }

        /// <summary>No session yet: only kind 1 and 2 records can be accepted.</summary>
        public static RecordContext Control()
        {
            return new RecordContext();
        }

        /// <summary>A negotiated session.</summary>
        public static RecordContext Session(Transport transport, uint slotStride)
        {
            return new RecordContext
            {
                Transport = transport,
                SlotStride = slotStride,
            };
        }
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
                case 4: return RecordKind.Effects;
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
                case RecordKind.Effects: return "effects";
                default: return null;
            }
        }

        /// <summary>
        /// Check a payload length against this kind's range.
        ///
        /// A length below the minimum is `bad_record`; a length above the
        /// maximum is `message_too_large`. Kind 3 is exactly `slot_stride`
        /// bytes and only valid on a `tcp` session.
        /// </summary>
        public static void CheckLength(this RecordKind kind, long length, RecordContext context)
        {
            switch (kind)
            {
                case RecordKind.Json:
                    if (length < 2)
                    {
                        throw ProtocolException.BadRecord(
                            "json payload is " + length + " bytes, minimum 2");
                    }
                    if (length > RecordConstants.MaxJsonPayload)
                    {
                        throw ProtocolException.MessageTooLarge(
                            "json payload is " + length + " bytes, maximum "
                            + RecordConstants.MaxJsonPayload);
                    }
                    break;
                case RecordKind.Section:
                    if (length < 20)
                    {
                        throw ProtocolException.BadRecord(
                            "section payload is " + length + " bytes, minimum 20");
                    }
                    if (length > RecordConstants.MaxSectionPayload)
                    {
                        throw ProtocolException.MessageTooLarge(
                            "section payload is " + length + " bytes, maximum "
                            + RecordConstants.MaxSectionPayload);
                    }
                    break;
                case RecordKind.Frame:
                    if (context.Transport != Transport.Tcp)
                    {
                        throw ProtocolException.BadRecord(
                            "kind 3 is only valid on the tcp transport");
                    }
                    if (!context.SlotStride.HasValue)
                    {
                        throw ProtocolException.BadRecord(
                            "frame record arrived before slot_stride was negotiated");
                    }
                    uint stride = context.SlotStride.Value;
                    if (stride < FrameConstants.MinSlotStride
                        || stride > FrameConstants.MaxSlotStride)
                    {
                        throw ProtocolException.BadRecord(
                            "negotiated slot_stride " + stride + " is outside "
                            + FrameConstants.MinSlotStride + "..="
                            + FrameConstants.MaxSlotStride);
                    }
                    if (length < stride)
                    {
                        throw ProtocolException.BadRecord(
                            "frame payload is " + length + " bytes, minimum " + stride);
                    }
                    if (length > stride)
                    {
                        throw ProtocolException.MessageTooLarge(
                            "frame payload is " + length + " bytes, maximum " + stride);
                    }
                    break;
                case RecordKind.Effects:
                    if (length < EffectsRecord.HeaderSize)
                    {
                        throw ProtocolException.BadRecord(
                            "effects payload is " + length + " bytes, minimum "
                            + EffectsRecord.HeaderSize);
                    }
                    if (length > EffectsRecord.MaxPayload)
                    {
                        throw ProtocolException.MessageTooLarge(
                            "effects payload is " + length + " bytes, maximum "
                            + EffectsRecord.MaxPayload);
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
        /// Decode and check one 12-byte header. Length caps need the record
        /// context and are checked by <see cref="CheckLength"/>.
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
                    "record kind " + bytes[4] + " is not 1 to 4");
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

        /// <summary>Check the length against the kind's range.</summary>
        public void CheckLength(RecordContext context)
        {
            Kind.CheckLength(Length, context);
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
        public static Record Decode(byte[] bytes, RecordContext context)
        {
            RecordHeader header = RecordHeader.Decode(bytes);
            header.CheckLength(context);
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

        /// <summary>Encode one record after checking its kind's range.</summary>
        public static byte[] Encode(RecordKind kind, byte[] payload, RecordContext context)
        {
            kind.CheckLength(payload.Length, context);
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
