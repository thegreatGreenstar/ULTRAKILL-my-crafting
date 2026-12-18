// SPDX-License-Identifier: MIT
// The binary effects record: a header plus one fixed 64-byte entry per object.
//
// JSON repeats a field name per object and is capped at 16 KiB, so a few
// hundred effects already do not fit. The layout is documented in
// docs/protocol.md and mirrored by protocol/rust/src/effect_record.rs:
//
//   offset size field
//   0      8    seq, u64
//   8      4    world_id, u32
//   12     4    count, u32, 1..=4096
//   16     64*n entries
//
// Entry fields are little-endian: id u32, kind u8, flags u8, ttl_10ms u16,
// x/y/z f64, rx/ry/rz/rw f32, vx/vy/vz f32, scale f32.

using System;
using System.Collections.Generic;

namespace UKMC.Protocol
{
    /// <summary>Encoder and decoder for the binary effects record.</summary>
    public static class EffectsRecord
    {
        public const int HeaderSize = 16;
        public const int EntrySize = 64;
        public const int MaxEffects = 4096;
        public const int MaxPayload = HeaderSize + MaxEffects * EntrySize;

        private const byte StuckFlag = 1;

        public static byte[] Encode(Effects effects)
        {
            effects.Validate();
            var bytes = new byte[HeaderSize + effects.Items.Count * EntrySize];
            Binary.PutU64(bytes, 0, effects.Seq);
            Binary.PutU32(bytes, 8, effects.WorldId);
            Binary.PutU32(bytes, 12, (uint)effects.Items.Count);
            for (int index = 0; index < effects.Items.Count; index++)
            {
                Effect effect = effects.Items[index];
                int at = HeaderSize + index * EntrySize;
                Binary.PutU32(bytes, at, effect.Id);
                bytes[at + 4] = KindCode(effect.Kind);
                bytes[at + 5] = effect.Stuck ? StuckFlag : (byte)0;
                Binary.PutU16(bytes, at + 6, (ushort)Math.Min(effect.TtlMs / 10, ushort.MaxValue));
                PutF64(bytes, at + 8, effect.X);
                PutF64(bytes, at + 16, effect.Y);
                PutF64(bytes, at + 24, effect.Z);
                PutF32(bytes, at + 32, effect.Rx);
                PutF32(bytes, at + 36, effect.Ry);
                PutF32(bytes, at + 40, effect.Rz);
                PutF32(bytes, at + 44, effect.Rw);
                PutF32(bytes, at + 48, effect.Vx);
                PutF32(bytes, at + 52, effect.Vy);
                PutF32(bytes, at + 56, effect.Vz);
                PutF32(bytes, at + 60, effect.Scale);
            }

            return bytes;
        }

        public static Effects Decode(byte[] payload)
        {
            if (payload.Length < HeaderSize)
            {
                throw ProtocolException.BadRecord(
                    "effects payload is " + payload.Length + " bytes, minimum " + HeaderSize);
            }

            ulong seq = Binary.U64At(payload, 0);
            uint worldId = Binary.U32At(payload, 8);
            uint count = Binary.U32At(payload, 12);
            if (count > MaxEffects)
            {
                throw ProtocolException.MessageTooLarge(
                    "effects count " + count + ", maximum " + MaxEffects);
            }

            long expected = HeaderSize + (long)count * EntrySize;
            if (payload.Length != expected)
            {
                throw ProtocolException.BadRecord(
                    "effects payload is " + payload.Length + " bytes, expected "
                    + expected + " for " + count + " entries");
            }

            var items = new List<Effect>((int)count);
            for (int index = 0; index < count; index++)
            {
                int at = HeaderSize + index * EntrySize;
                EffectKind? kind = KindFromCode(payload[at + 4]);
                if (!kind.HasValue)
                {
                    throw ProtocolException.BadMessage(
                        "effects entry " + index + ": unknown kind " + payload[at + 4]);
                }

                items.Add(new Effect
                {
                    Id = Binary.U32At(payload, at),
                    Kind = kind.Value,
                    X = F64At(payload, at + 8),
                    Y = F64At(payload, at + 16),
                    Z = F64At(payload, at + 24),
                    Rx = F32At(payload, at + 32),
                    Ry = F32At(payload, at + 36),
                    Rz = F32At(payload, at + 40),
                    Rw = F32At(payload, at + 44),
                    Vx = F32At(payload, at + 48),
                    Vy = F32At(payload, at + 52),
                    Vz = F32At(payload, at + 56),
                    Scale = F32At(payload, at + 60),
                    TtlMs = (uint)Binary.U16At(payload, at + 6) * 10,
                    Stuck = (payload[at + 5] & StuckFlag) != 0,
                });
            }

            var effects = new Effects
            {
                Seq = seq,
                WorldId = worldId,
                Items = items,
            };
            effects.Validate();
            return effects;
        }

        /// <summary>The stable binary code of a kind, matching the Rust half.</summary>
        public static byte KindCode(EffectKind kind)
        {
            switch (kind)
            {
                case EffectKind.Nail: return 1;
                case EffectKind.Rocket: return 2;
                case EffectKind.Grenade: return 3;
                case EffectKind.Coin: return 4;
                case EffectKind.Harpoon: return 5;
                case EffectKind.BlackHole: return 6;
                case EffectKind.Gasoline: return 7;
                case EffectKind.Blood: return 8;
                case EffectKind.Explosion: return 9;
                case EffectKind.MuzzleFlash: return 10;
                case EffectKind.Beam: return 11;
                case EffectKind.PoisonCloud: return 12;
                default: throw new ArgumentOutOfRangeException(nameof(kind));
            }
        }

        public static EffectKind? KindFromCode(byte code)
        {
            switch (code)
            {
                case 1: return EffectKind.Nail;
                case 2: return EffectKind.Rocket;
                case 3: return EffectKind.Grenade;
                case 4: return EffectKind.Coin;
                case 5: return EffectKind.Harpoon;
                case 6: return EffectKind.BlackHole;
                case 7: return EffectKind.Gasoline;
                case 8: return EffectKind.Blood;
                case 9: return EffectKind.Explosion;
                case 10: return EffectKind.MuzzleFlash;
                case 11: return EffectKind.Beam;
                case 12: return EffectKind.PoisonCloud;
                default: return null;
            }
        }

        private static void PutF32(byte[] bytes, int offset, float value)
        {
            byte[] raw = BitConverter.GetBytes(value);
            if (!BitConverter.IsLittleEndian)
            {
                Array.Reverse(raw);
            }

            Array.Copy(raw, 0, bytes, offset, 4);
        }

        private static void PutF64(byte[] bytes, int offset, double value)
        {
            byte[] raw = BitConverter.GetBytes(value);
            if (!BitConverter.IsLittleEndian)
            {
                Array.Reverse(raw);
            }

            Array.Copy(raw, 0, bytes, offset, 8);
        }

        private static float F32At(byte[] bytes, int offset)
        {
            var raw = new byte[4];
            Array.Copy(bytes, offset, raw, 0, 4);
            if (!BitConverter.IsLittleEndian)
            {
                Array.Reverse(raw);
            }

            return BitConverter.ToSingle(raw, 0);
        }

        private static double F64At(byte[] bytes, int offset)
        {
            var raw = new byte[8];
            Array.Copy(bytes, offset, raw, 0, 8);
            if (!BitConverter.IsLittleEndian)
            {
                Array.Reverse(raw);
            }

            return BitConverter.ToDouble(raw, 0);
        }
    }
}
