// SPDX-License-Identifier: MIT
// The TCP frame fallback: one pending kind 3 record, coalesced to the newest.

using System;
using System.IO;
using UKMC.Protocol;

namespace UKMC.Plugin
{
    /// <summary>
    /// Holds at most one unsent frame record.
    ///
    /// docs/protocol.md: the producer keeps at most one unsent frame, coalesces
    /// to the newest frame, and writes pending control records before the next
    /// frame record. A new frame replaces the pending one instead of growing a
    /// queue, so a slow control connection cannot delay input or state.
    /// </summary>
    public sealed class TcpFrameQueue
    {
        private readonly FrameLimits limits;
        private byte[] pending;

        public TcpFrameQueue(FrameLimits limits)
        {
            if (limits == null)
            {
                throw new ArgumentNullException(nameof(limits));
            }

            this.limits = new FrameLimits
            {
                WidthMax = limits.WidthMax,
                HeightMax = limits.HeightMax,
                MaxPlanes = limits.MaxPlanes,
                SlotStride = limits.SlotStride,
            };
        }

        /// <summary>Frames accepted by <see cref="Submit"/>.</summary>
        public ulong FramesSubmitted { get; private set; }

        /// <summary>Frames replaced before they could be written.</summary>
        public ulong FramesCoalesced { get; private set; }

        public bool HasPending
        {
            get { return this.pending != null; }
        }

        /// <summary>Queue a validated slot image, replacing any unsent one.</summary>
        public void Submit(byte[] slot)
        {
            if (slot == null)
            {
                throw new ArgumentNullException(nameof(slot));
            }

            if (slot.Length != this.limits.SlotStride)
            {
                throw ProtocolException.FrameInvalid(
                    "frame record payload is " + slot.Length + " bytes, negotiated stride is "
                    + this.limits.SlotStride);
            }

            FrameValidation.ValidateSlot(slot, this.limits);
            if (this.pending != null)
            {
                this.FramesCoalesced++;
            }

            this.pending = slot;
            this.FramesSubmitted++;
        }

        /// <summary>
        /// Write the pending frame record to <paramref name="output"/>.
        ///
        /// Returns false when nothing is pending. The record header is built by
        /// the shared record layer, so the magic, kind, flags and reserved
        /// fields keep their one definition.
        /// </summary>
        public bool TryWrite(Stream output)
        {
            if (output == null)
            {
                throw new ArgumentNullException(nameof(output));
            }

            if (this.pending == null)
            {
                return false;
            }

            byte[] record = EncodeRecord(this.pending, this.limits.SlotStride);
            output.Write(record, 0, record.Length);
            this.pending = null;
            return true;
        }

        /// <summary>Encode one kind 3 record around a slot image.</summary>
        public static byte[] EncodeRecord(byte[] slot, uint slotStride)
        {
            if (slot == null)
            {
                throw new ArgumentNullException(nameof(slot));
            }

            if (slot.Length != slotStride)
            {
                throw ProtocolException.FrameInvalid(
                    "frame record payload is " + slot.Length + " bytes, negotiated stride is "
                    + slotStride);
            }

            return Record.Encode(
                RecordKind.Frame,
                slot,
                RecordContext.Session(Transport.Tcp, slotStride));
        }

        /// <summary>Decode a kind 3 record and return its slot image.</summary>
        public static byte[] DecodeRecord(byte[] record, uint slotStride)
        {
            Record decoded = Record.Decode(
                record,
                RecordContext.Session(Transport.Tcp, slotStride));
            if (decoded.Kind != RecordKind.Frame)
            {
                throw ProtocolException.BadRecord(
                    "record kind is " + decoded.Kind.Name() + ", expected frame");
            }

            return decoded.Payload;
        }
    }
}
