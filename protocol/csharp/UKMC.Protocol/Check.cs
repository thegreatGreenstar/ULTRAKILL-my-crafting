// SPDX-License-Identifier: MIT
// Validation helpers shared by the message types.
//
// String and array bounds count UTF-8 bytes. Bound violations report
// `message_too_large`; type, range, duplicate and closed-set violations
// report `bad_message`, matching the Rust half.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace UKMC.Protocol
{
    /// <summary>Field checks that mirror the Rust half's validation.</summary>
    public static class Check
    {
        /// <summary>Largest integer that IEEE 754 doubles represent exactly.</summary>
        public const ulong MaxSafeInteger = 9007199254740991;

        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        /// <summary>Check a string's UTF-8 byte length against a closed range.</summary>
        public static void String(string path, string value, int min, int max)
        {
            int length = Utf8.GetByteCount(value);
            if (length > max)
            {
                throw ProtocolException.MessageTooLarge(
                    path + ": " + length + " bytes, maximum " + max);
            }
            if (length < min)
            {
                throw ProtocolException.BadMessage(
                    path + ": " + length + " bytes, minimum " + min);
            }
        }

        /// <summary>Check a 32-character lowercase hexadecimal identifier.</summary>
        public static void Hex32(string path, string value)
        {
            if (!Hex.IsHex32(value))
            {
                throw ProtocolException.BadMessage(
                    path + ": expected 32 lowercase hexadecimal characters");
            }
        }

        /// <summary>Check a decimal uint64 string: no sign, 1 to 20 digits, no leading zero.</summary>
        public static void DecimalU64(string path, string value)
        {
            if (value == null || value.Length == 0 || value.Length > 20)
            {
                throw ProtocolException.BadMessage(
                    path + ": expected 1 to 20 decimal digits");
            }
            foreach (char c in value)
            {
                if (c < '0' || c > '9')
                {
                    throw ProtocolException.BadMessage(path + ": expected decimal digits");
                }
            }
            if (value.Length > 1 && value[0] == '0')
            {
                throw ProtocolException.BadMessage(
                    path + ": leading zero in decimal uint64");
            }
            ulong parsed;
            if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed))
            {
                throw ProtocolException.BadMessage(path + ": does not fit uint64");
            }
        }

        /// <summary>Check the exact IEEE 754 integer range.</summary>
        public static void U53(string path, ulong value)
        {
            if (value > MaxSafeInteger)
            {
                throw ProtocolException.BadMessage(
                    path + ": " + value.ToString(CultureInfo.InvariantCulture)
                    + " exceeds " + MaxSafeInteger.ToString(CultureInfo.InvariantCulture));
            }
        }

        /// <summary>Check a sequence number: starts at 1 and fits u53.</summary>
        public static void Seq(string path, ulong value)
        {
            if (value == 0)
            {
                throw ProtocolException.BadMessage(path + ": sequence starts at 1");
            }
            U53(path, value);
        }

        /// <summary>Check a nonzero identifier.</summary>
        public static void NonZero(string path, uint value)
        {
            if (value == 0)
            {
                throw ProtocolException.BadMessage(path + ": must be nonzero");
            }
        }

        /// <summary>Check a finite float against a closed range.</summary>
        public static void F32(string path, float value, float min, float max)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                throw ProtocolException.BadMessage(path + ": not finite");
            }
            if (value < min || value > max)
            {
                throw ProtocolException.BadMessage(
                    path + ": " + value.ToString(CultureInfo.InvariantCulture)
                    + " outside " + min.ToString(CultureInfo.InvariantCulture)
                    + "..=" + max.ToString(CultureInfo.InvariantCulture));
            }
        }

        /// <summary>Check every element of a float array against a closed range.</summary>
        public static void F32s(string path, float[] values, float min, float max)
        {
            for (int index = 0; index < values.Length; index++)
            {
                F32(path + "[" + index + "]", values[index], min, max);
            }
        }

        /// <summary>Check a finite double against a closed range.</summary>
        public static void F64(string path, double value, double min, double max)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                throw ProtocolException.BadMessage(path + ": not finite");
            }
            if (value < min || value > max)
            {
                throw ProtocolException.BadMessage(
                    path + ": " + value.ToString(CultureInfo.InvariantCulture)
                    + " outside " + min.ToString(CultureInfo.InvariantCulture)
                    + "..=" + max.ToString(CultureInfo.InvariantCulture));
            }
        }

        /// <summary>Check every element of a double array against a closed range.</summary>
        public static void F64s(string path, double[] values, double min, double max)
        {
            for (int index = 0; index < values.Length; index++)
            {
                F64(path + "[" + index + "]", values[index], min, max);
            }
        }

        /// <summary>Reject duplicate entries in an array.</summary>
        public static void Unique<T>(string path, IList<T> values)
        {
            var seen = new HashSet<T>();
            for (int index = 0; index < values.Count; index++)
            {
                if (!seen.Add(values[index]))
                {
                    throw ProtocolException.BadMessage(
                        path + ": duplicate " + values[index]);
                }
            }
        }

        /// <summary>Round a byte count up to a multiple of 4.</summary>
        public static uint Align4(uint value)
        {
            return (value + 3) & ~3u;
        }

        /// <summary>Round a byte count up to a multiple of <paramref name="multiple"/>.</summary>
        public static uint AlignUp(uint value, uint multiple)
        {
            return (value + multiple - 1) / multiple * multiple;
        }
    }
}
