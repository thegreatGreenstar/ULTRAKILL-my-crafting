// SPDX-License-Identifier: MIT
// The frame transport chosen by welcome: shared mapping or TCP fallback.

using System;
using System.IO;
using UKMC.Protocol;

namespace UKMC.Plugin
{
    /// <summary>
    /// The frame sender for one link session.
    ///
    /// After `welcome` the plugin opens the transport the mod chose. For `shm`
    /// it maps the frame file and reports the observed identity in
    /// `ready.mapping`. For `tcp` it queues frame records on the control
    /// stream and reports no mapping. The sender keeps the frame id counter
    /// for the whole session.
    /// </summary>
    public sealed class FrameSession : IDisposable
    {
        private readonly FrameSender sender;
        private readonly Mapping mapping;
        private bool disposed;

        private FrameSession(FrameSender sender, Mapping mapping, FrameLimits limits)
        {
            this.sender = sender;
            this.mapping = mapping;
            this.Limits = limits;
        }

        /// <summary>The negotiated frame limits.</summary>
        public FrameLimits Limits { get; }

        /// <summary>The sender the capture path submits frames to.</summary>
        public FrameSender Sender
        {
            get { return this.sender; }
        }

        /// <summary>The observed mapping identity, or null for the TCP transport.</summary>
        public Mapping Mapping
        {
            get { return this.mapping; }
        }

        /// <summary>Open the transport described by `welcome`.</summary>
        public static FrameSession Open(Welcome welcome, string runtimeDirectory)
        {
            if (welcome == null)
            {
                throw new ArgumentNullException(nameof(welcome));
            }

            if (runtimeDirectory == null)
            {
                throw new ArgumentNullException(nameof(runtimeDirectory));
            }

            var limits = new FrameLimits
            {
                WidthMax = welcome.Frame.WidthMax,
                HeightMax = welcome.Frame.HeightMax,
                MaxPlanes = welcome.Frame.MaxPlanes,
                SlotStride = welcome.Frame.SlotStride,
            };

            if (welcome.Transport == Transport.Shm)
            {
                string path = Path.Combine(runtimeDirectory, welcome.Frame.File);
                FrameSegment segment = FrameSegment.Open(
                    path,
                    new SegmentExpectations
                    {
                        Session = welcome.Session,
                        SlotStride = welcome.Frame.SlotStride,
                        SegmentSize = welcome.Frame.Size.Value,
                    },
                    limits);
                var mapping = new Mapping
                {
                    Dev = segment.Identity.Dev,
                    Ino = segment.Identity.Ino,
                    Size = segment.Identity.Size,
                };
                return new FrameSession(new FrameSender(segment, limits), mapping, limits);
            }

            var queue = new TcpFrameQueue(limits);
            return new FrameSession(new FrameSender(queue, limits), null, limits);
        }

        /// <summary>Write the pending TCP frame record, if any. False when none is pending.</summary>
        public bool TryWriteTcp(Stream output)
        {
            this.ThrowIfDisposed();
            return this.sender.TryWriteTcp(output);
        }

        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }

            this.sender.Dispose();
            this.disposed = true;
        }

        private void ThrowIfDisposed()
        {
            if (this.disposed)
            {
                throw new ObjectDisposedException(nameof(FrameSession));
            }
        }
    }
}
