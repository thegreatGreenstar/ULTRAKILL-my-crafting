// SPDX-License-Identifier: MIT
// The frame sender: one frame id counter over the shared mapping or TCP fallback.

using System;
using System.Collections.Generic;
using System.IO;
using UKMC.Protocol;

namespace UKMC.Plugin
{
    /// <summary>
    /// Sends captured frames to the Horizon mod.
    ///
    /// One instance owns the frame id counter, so ids strictly increase per
    /// captured frame and may have gaps when the TCP fallback coalesces. The
    /// transport is either the shared mapping (the Linux default) or the TCP
    /// fallback chosen during the handshake.
    /// </summary>
    public sealed class FrameSender : IDisposable
    {
        private readonly FrameSlotWriter writer;
        private readonly FrameSegment segment;
        private readonly TcpFrameQueue tcp;
        private byte[] shmScratch;
        private ulong frameId;
        private bool disposed;

        /// <summary>A sender over the shared mapping.</summary>
        public FrameSender(FrameSegment segment, FrameLimits limits)
        {
            if (segment == null)
            {
                throw new ArgumentNullException(nameof(segment));
            }

            if (limits == null)
            {
                throw new ArgumentNullException(nameof(limits));
            }

            if (segment.SlotStride != limits.SlotStride)
            {
                throw ProtocolException.FrameInvalid(
                    "segment stride " + segment.SlotStride
                    + " differs from welcome " + limits.SlotStride);
            }

            this.writer = new FrameSlotWriter(limits);
            this.segment = segment;
        }

        /// <summary>A sender over the TCP fallback.</summary>
        public FrameSender(TcpFrameQueue tcp, FrameLimits limits)
        {
            if (tcp == null)
            {
                throw new ArgumentNullException(nameof(tcp));
            }

            if (limits == null)
            {
                throw new ArgumentNullException(nameof(limits));
            }

            this.writer = new FrameSlotWriter(limits);
            this.tcp = tcp;
        }

        /// <summary>The last frame id assigned, 0 before the first frame.</summary>
        public ulong LastFrameId
        {
            get { return this.frameId; }
        }

        /// <summary>
        /// Build, validate and send one frame.
        ///
        /// Returns the slot image, which is also what the TCP fallback writes
        /// as its record payload.
        /// </summary>
        public byte[] Submit(IList<FramePlane> planes)
        {
            this.ThrowIfDisposed();
            ulong next = this.frameId + 1;
            byte[] slot;
            if (this.segment != null)
            {
                if (this.shmScratch == null || this.shmScratch.Length != this.segment.SlotStride)
                {
                    this.shmScratch = new byte[this.segment.SlotStride];
                }

                this.writer.BuildSlotInto(next, planes, this.shmScratch);
                this.segment.PublishValidated(this.shmScratch);
                slot = this.shmScratch;
            }
            else
            {
                slot = this.writer.BuildSlot(next, planes);
                this.tcp.Submit(slot);
            }

            this.frameId = next;
            return slot;
        }

        /// <summary>Write the pending TCP frame record, if any.</summary>
        public bool TryWriteTcp(Stream output)
        {
            this.ThrowIfDisposed();
            return this.tcp != null && this.tcp.TryWrite(output);
        }

        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }

            if (this.segment != null)
            {
                this.segment.Dispose();
            }

            this.disposed = true;
        }

        private void ThrowIfDisposed()
        {
            if (this.disposed)
            {
                throw new ObjectDisposedException(nameof(FrameSender));
            }
        }
    }
}
