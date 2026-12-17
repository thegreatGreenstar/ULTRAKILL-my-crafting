// SPDX-License-Identifier: MIT
// The version 1 record framing over the control stream.

using System;
using System.IO;
using UKMC.Protocol;

namespace UKMC.Plugin
{
    /// <summary>
    /// Reads and writes version 1 records on the control stream.
    ///
    /// Every record is a 12-byte header and a payload, as docs/protocol.md
    /// defines. The reader checks the header and the per-kind length cap before
    /// it allocates the payload. The writer validates and encodes one typed
    /// message at a time. This class is not thread safe: the link holds one
    /// write gate around every write, and only the link thread reads.
    /// </summary>
    public sealed class ControlRecords
    {
        private readonly Stream stream;
        private readonly byte[] header = new byte[RecordConstants.RecordHeaderSize];

        /// <summary>Wrap a connected stream.</summary>
        public ControlRecords(Stream stream)
        {
            if (stream == null)
            {
                throw new ArgumentNullException(nameof(stream));
            }

            this.stream = stream;
        }

        /// <summary>The underlying stream, for a queued TCP frame record.</summary>
        public Stream Stream
        {
            get { return this.stream; }
        }

        /// <summary>Block until one complete record arrives.</summary>
        public Record Read(RecordContext context)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            ReadExactly(this.header, 0, RecordConstants.RecordHeaderSize);
            RecordHeader decoded = RecordHeader.Decode(this.header);
            decoded.CheckLength(context);
            var payload = new byte[decoded.Length];
            ReadExactly(payload, 0, payload.Length);
            return new Record
            {
                Kind = decoded.Kind,
                Payload = payload,
            };
        }

        /// <summary>Block until one JSON control message arrives.</summary>
        public Message ReadMessage(RecordContext context)
        {
            Record record = this.Read(context);
            if (record.Kind != RecordKind.Json)
            {
                throw ProtocolException.BadRecord(
                    "expected a JSON control record, got " + record.Kind);
            }

            return Message.Decode(record.Payload);
        }

        /// <summary>Write one typed JSON control message.</summary>
        public void Write(Message message)
        {
            if (message == null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            byte[] payload = message.Encode();
            byte[] record = Record.Encode(
                RecordKind.Json, payload, RecordContext.Control());
            this.stream.Write(record, 0, record.Length);
            this.stream.Flush();
        }

        /// <summary>Write one binary block section.</summary>
        public void WriteSection(byte[] payload)
        {
            if (payload == null)
            {
                throw new ArgumentNullException(nameof(payload));
            }

            byte[] record = Record.Encode(
                RecordKind.Section, payload, RecordContext.Control());
            this.stream.Write(record, 0, record.Length);
            this.stream.Flush();
        }

        /// <summary>Write bytes that are already one complete record.</summary>
        public void WriteRaw(byte[] record)
        {
            if (record == null)
            {
                throw new ArgumentNullException(nameof(record));
            }

            this.stream.Write(record, 0, record.Length);
            this.stream.Flush();
        }

        private void ReadExactly(byte[] buffer, int start, int count)
        {
            int read = 0;
            while (read < count)
            {
                int got = this.stream.Read(buffer, start + read, count - read);
                if (got <= 0)
                {
                    throw new EndOfStreamException("peer closed the control link");
                }

                read += got;
            }
        }
    }
}
