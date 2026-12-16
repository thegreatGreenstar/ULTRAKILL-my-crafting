// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UKMC.Link
{
    /// <summary>
    /// Version 1 record framing from docs/protocol.md: a 12-byte header
    /// (magic "UKMC", kind, flags, reserved, little-endian payload length)
    /// followed by the payload. Only JSON records (kind 1) are needed for
    /// the link proof; the caps for the other kinds are still enforced so a
    /// malformed peer fails loudly instead of desynchronising the stream.
    /// </summary>
    internal sealed class RecordStream : IDisposable
    {
        public const byte KindJson = 1;
        public const byte KindSection = 2;
        public const byte KindFrame = 3;

        private const int HeaderSize = 12;
        private const int JsonMax = 16384;
        private const int SectionMin = 20;
        private const int SectionMax = 9240;

        private static readonly byte[] Magic = { 0x55, 0x4B, 0x4D, 0x43 };

        private readonly Stream stream;
        private readonly byte[] header = new byte[HeaderSize];
        private readonly uint frameStride;

        public RecordStream(Stream stream, uint frameStride)
        {
            this.stream = stream;
            this.frameStride = frameStride;
        }

        public JObject ReadJson()
        {
            ReadExactly(header, HeaderSize);
            for (int i = 0; i < Magic.Length; i++)
            {
                if (header[i] != Magic[i])
                {
                    throw new ProtocolException("bad_record", "wrong record magic");
                }
            }

            byte kind = header[4];
            if (header[5] != 0 || header[6] != 0 || header[7] != 0)
            {
                throw new ProtocolException("bad_record", "nonzero flags or reserved");
            }
            uint length = (uint)(header[8] | header[9] << 8 | header[10] << 16 | header[11] << 24);

            switch (kind)
            {
                case KindJson:
                    if (length < 2 || length > JsonMax)
                    {
                        throw new ProtocolException(length > JsonMax ? "message_too_large" : "bad_record", "bad JSON record length " + length);
                    }
                    break;
                case KindSection:
                    if (length < SectionMin || length > SectionMax)
                    {
                        throw new ProtocolException(length > SectionMax ? "message_too_large" : "bad_record", "bad section record length " + length);
                    }
                    break;
                case KindFrame:
                    if (frameStride == 0 || length != frameStride)
                    {
                        throw new ProtocolException("bad_record", "bad frame record length " + length);
                    }
                    break;
                default:
                    throw new ProtocolException("bad_record", "unknown record kind " + kind);
            }

            var payload = new byte[length];
            ReadExactly(payload, payload.Length);
            if (kind != KindJson)
            {
                throw new ProtocolException("protocol_error", "record kind " + kind + " is not expected in this proof");
            }

            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(payload);
                return JObject.Parse(text);
            }
            catch (Exception error) when (error is DecoderFallbackException || error is JsonException)
            {
                throw new ProtocolException("bad_record", "malformed JSON record: " + error.Message);
            }
        }

        public void WriteJson(JObject message)
        {
            byte[] payload = Encoding.UTF8.GetBytes(message.ToString(Formatting.None));
            if (payload.Length < 2 || payload.Length > JsonMax)
            {
                throw new ProtocolException("message_too_large", "JSON record is " + payload.Length + " bytes");
            }

            var record = new byte[HeaderSize + payload.Length];
            Array.Copy(Magic, record, Magic.Length);
            record[4] = KindJson;
            record[8] = (byte)payload.Length;
            record[9] = (byte)(payload.Length >> 8);
            record[10] = (byte)(payload.Length >> 16);
            record[11] = (byte)(payload.Length >> 24);
            Array.Copy(payload, 0, record, HeaderSize, payload.Length);
            stream.Write(record, 0, record.Length);
            stream.Flush();
        }

        private void ReadExactly(byte[] buffer, int count)
        {
            int read = 0;
            while (read < count)
            {
                int got = stream.Read(buffer, read, count - read);
                if (got <= 0)
                {
                    throw new EndOfStreamException("peer closed the link");
                }
                read += got;
            }
        }

        public void Dispose()
        {
            stream.Dispose();
        }
    }

    internal sealed class ProtocolException : Exception
    {
        public readonly string Code;

        public ProtocolException(string code, string message) : base(message)
        {
            Code = code;
        }
    }

    internal static class Messages
    {
        public static JObject Error(string code, string message, ushort? min = null, ushort? max = null)
        {
            var error = new JObject
            {
                ["t"] = "error",
                ["code"] = code,
                ["message"] = message,
            };
            if (min.HasValue && max.HasValue)
            {
                error["min"] = min.Value;
                error["max"] = max.Value;
            }
            return error;
        }
    }
}
