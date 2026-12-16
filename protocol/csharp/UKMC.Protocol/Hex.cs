// SPDX-License-Identifier: MIT
// Lowercase hexadecimal helpers for session and token identifiers.

using System.Globalization;

namespace UKMC.Protocol
{
    /// <summary>Lowercase hexadecimal helpers for 128-bit identifiers.</summary>
    public static class Hex
    {
        /// <summary>Longest identifier accepted: 32 hex characters for a 128-bit value.</summary>
        public const int HexIdLength = 32;

        /// <summary>True when <paramref name="value"/> is exactly 32 lowercase hexadecimal characters.</summary>
        public static bool IsHex32(string value)
        {
            if (value == null || value.Length != HexIdLength)
            {
                return false;
            }
            foreach (char c in value)
            {
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!hex)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>Parse a 128-bit identifier written as 32 lowercase hex characters.</summary>
        public static byte[] DecodeHex32(string value)
        {
            if (!IsHex32(value))
            {
                throw ProtocolException.BadMessage(
                    "expected 32 lowercase hexadecimal characters, got \"" + value + "\"");
            }
            var bytes = new byte[16];
            for (int index = 0; index < bytes.Length; index++)
            {
                bytes[index] = byte.Parse(
                    value.Substring(index * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            return bytes;
        }

        /// <summary>Format bytes as lowercase hexadecimal.</summary>
        public static string EncodeHex(byte[] bytes)
        {
            var chars = new char[bytes.Length * 2];
            const string digits = "0123456789abcdef";
            for (int index = 0; index < bytes.Length; index++)
            {
                chars[index * 2] = digits[bytes[index] >> 4];
                chars[index * 2 + 1] = digits[bytes[index] & 0x0F];
            }
            return new string(chars);
        }

        /// <summary>Decode a lowercase or uppercase hexadecimal string into bytes.</summary>
        public static byte[] DecodeHex(string text)
        {
            if (text == null || text.Length % 2 != 0)
            {
                throw ProtocolException.BadMessage("hexadecimal text has an odd length");
            }
            var bytes = new byte[text.Length / 2];
            for (int index = 0; index < bytes.Length; index++)
            {
                bytes[index] = byte.Parse(
                    text.Substring(index * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            return bytes;
        }
    }
}
