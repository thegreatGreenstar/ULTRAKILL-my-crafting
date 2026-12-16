// SPDX-License-Identifier: MIT
// Little-endian binary helpers shared by the section, record and frame code.

using System;
using System.Collections.Generic;

namespace UKMC.Protocol
{
    /// <summary>Little-endian reads and writes over bytes and byte lists.</summary>
    internal static class Binary
    {
        internal static ushort U16At(byte[] bytes, int offset)
        {
            return (ushort)(bytes[offset] | (bytes[offset + 1] << 8));
        }

        internal static uint U32At(byte[] bytes, int offset)
        {
            return (uint)(bytes[offset]
                | (bytes[offset + 1] << 8)
                | (bytes[offset + 2] << 16)
                | (bytes[offset + 3] << 24));
        }

        internal static ulong U64At(byte[] bytes, int offset)
        {
            return U32At(bytes, offset) | ((ulong)U32At(bytes, offset + 4) << 32);
        }

        internal static void PutU16(List<byte> bytes, ushort value)
        {
            bytes.Add((byte)value);
            bytes.Add((byte)(value >> 8));
        }

        internal static void PutU32(List<byte> bytes, uint value)
        {
            bytes.Add((byte)value);
            bytes.Add((byte)(value >> 8));
            bytes.Add((byte)(value >> 16));
            bytes.Add((byte)(value >> 24));
        }

        internal static void PutU64(List<byte> bytes, ulong value)
        {
            PutU32(bytes, (uint)value);
            PutU32(bytes, (uint)(value >> 32));
        }

        internal static void PutU16(byte[] bytes, int offset, ushort value)
        {
            bytes[offset] = (byte)value;
            bytes[offset + 1] = (byte)(value >> 8);
        }

        internal static void PutU32(byte[] bytes, int offset, uint value)
        {
            bytes[offset] = (byte)value;
            bytes[offset + 1] = (byte)(value >> 8);
            bytes[offset + 2] = (byte)(value >> 16);
            bytes[offset + 3] = (byte)(value >> 24);
        }

        internal static void PutU64(byte[] bytes, int offset, ulong value)
        {
            PutU32(bytes, offset, (uint)value);
            PutU32(bytes, offset + 4, (uint)(value >> 32));
        }

        internal static bool Equal(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
            {
                return false;
            }
            for (int index = 0; index < left.Length; index++)
            {
                if (left[index] != right[index])
                {
                    return false;
                }
            }
            return true;
        }

        internal static bool Equal(byte[] left, int leftStart, byte[] right, int rightStart, int length)
        {
            for (int index = 0; index < length; index++)
            {
                if (left[leftStart + index] != right[rightStart + index])
                {
                    return false;
                }
            }
            return true;
        }

        internal static byte[] Slice(byte[] bytes, int start, int length)
        {
            var result = new byte[length];
            Array.Copy(bytes, start, result, 0, length);
            return result;
        }
    }
}
