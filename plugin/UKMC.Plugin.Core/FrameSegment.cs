// SPDX-License-Identifier: MIT
// The shared frame segment: a file mapping with a three-slot exchange mailbox.
//
// The mapping is an ordinary file created by the Horizon mod. This side only
// opens and maps it, validates the version 1 segment prefix and publishes whole
// slots with an address-free 32-bit compare-and-swap on the mailbox word.

using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;
using UKMC.Protocol;

namespace UKMC.Plugin
{
    /// <summary>
    /// The producer side of the shared frame mapping, plus the raw reads a
    /// consumer harness needs to check it.
    ///
    /// The file must already exist and be exactly <c>128 + 3 * slot_stride</c>
    /// bytes. The segment is never truncated or resized here: a write past the
    /// end of a mapped file raises SIGBUS, as docs/security.md records.
    /// </summary>
    public sealed class FrameSegment : IDisposable
    {
        private readonly FileStream stream;
        private readonly MemoryMappedFile mapping;
        private readonly MemoryMappedViewAccessor view;
        private readonly FrameLimits limits;
        private readonly ulong segmentSize;
        private bool pointerAcquired;
        private unsafe byte* pointer;
        private bool disposed;

        private FrameSegment(
            FileStream stream,
            MemoryMappedFile mapping,
            MemoryMappedViewAccessor view,
            FrameLimits limits,
            ulong segmentSize)
        {
            this.stream = stream;
            this.mapping = mapping;
            this.view = view;
            this.limits = limits;
            this.segmentSize = segmentSize;
        }

        /// <summary>The mapped size in bytes.</summary>
        public ulong SegmentSize
        {
            get { return this.segmentSize; }
        }

        /// <summary>The negotiated slot image size.</summary>
        public uint SlotStride
        {
            get { return this.limits.SlotStride; }
        }

        /// <summary>
        /// Open and validate the segment the mod created.
        ///
        /// <paramref name="expected"/> carries the session id and the
        /// <c>welcome.frame</c> stride and size, so a mapping for another
        /// session or a replaced file fails before the mailbox is trusted.
        /// </summary>
        public static FrameSegment Open(
            string path,
            SegmentExpectations expected,
            FrameLimits limits)
        {
            if (path == null)
            {
                throw new ArgumentNullException(nameof(path));
            }

            if (expected == null)
            {
                throw new ArgumentNullException(nameof(expected));
            }

            if (limits == null)
            {
                throw new ArgumentNullException(nameof(limits));
            }

            if (expected.SlotStride != limits.SlotStride)
            {
                throw ProtocolException.FrameInvalid(
                    "expected slot stride " + expected.SlotStride
                    + " differs from welcome " + limits.SlotStride);
            }

            var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.ReadWrite);
            MemoryMappedFile mapping = null;
            MemoryMappedViewAccessor view = null;
            try
            {
                if ((ulong)stream.Length != expected.SegmentSize)
                {
                    throw ProtocolException.FrameInvalid(
                        "segment file is " + stream.Length + " bytes, expected "
                        + expected.SegmentSize);
                }

                mapping = MemoryMappedFile.CreateFromFile(
                    stream,
                    null,
                    (long)expected.SegmentSize,
                    MemoryMappedFileAccess.ReadWrite,
                    HandleInheritability.None,
                    true);
                view = mapping.CreateViewAccessor(
                    0,
                    (long)expected.SegmentSize,
                    MemoryMappedFileAccess.ReadWrite);

                var prefix = new byte[FrameConstants.Slot0Offset];
                view.ReadArray(0, prefix, 0, prefix.Length);
                FrameValidation.ValidateSegmentPrefix(prefix, expected);

                var segment = new FrameSegment(
                    stream,
                    mapping,
                    view,
                    new FrameLimits
                    {
                        WidthMax = limits.WidthMax,
                        HeightMax = limits.HeightMax,
                        MaxPlanes = limits.MaxPlanes,
                        SlotStride = limits.SlotStride,
                    },
                    expected.SegmentSize);
                segment.AcquirePointer();
                return segment;
            }
            catch
            {
                if (view != null)
                {
                    view.Dispose();
                }

                if (mapping != null)
                {
                    mapping.Dispose();
                }

                stream.Dispose();
                throw;
            }
        }

        /// <summary>Read the mailbox word with acquire ordering.</summary>
        public Mailbox LoadMailbox()
        {
            this.ThrowIfDisposed();
            unsafe
            {
                int* word = (int*)(this.pointer + FrameConstants.MailboxOffset);
                return Mailbox.Decode((uint)Volatile.Read(ref *word));
            }
        }

        /// <summary>
        /// Compare-and-swap the mailbox word and return what was observed.
        ///
        /// The returned value equals <paramref name="expected"/> when the swap
        /// succeeded. The exchange is a full barrier, so a slot written before
        /// a successful publish is visible to a consumer that acquires it.
        /// </summary>
        public Mailbox CompareExchangeMailbox(Mailbox expected, Mailbox next)
        {
            if (expected == null)
            {
                throw new ArgumentNullException(nameof(expected));
            }

            if (next == null)
            {
                throw new ArgumentNullException(nameof(next));
            }

            this.ThrowIfDisposed();
            int observed;
            unsafe
            {
                int* word = (int*)(this.pointer + FrameConstants.MailboxOffset);
                observed = Interlocked.CompareExchange(
                    ref *word,
                    (int)next.Encode(),
                    (int)expected.Encode());
            }

            return Mailbox.Decode((uint)observed);
        }

        /// <summary>
        /// Write one complete slot image and publish it as the newest frame.
        ///
        /// The image must be exactly <c>slot_stride</c> bytes and pass the
        /// shared slot validator. A slow consumer skips intermediate frames
        /// instead of blocking the producer.
        /// </summary>
        public byte Publish(byte[] slot)
        {
            if (slot == null)
            {
                throw new ArgumentNullException(nameof(slot));
            }

            if (slot.Length != this.SlotStride)
            {
                throw ProtocolException.FrameInvalid(
                    "slot image is " + slot.Length + " bytes, negotiated stride is "
                    + this.SlotStride);
            }

            FrameValidation.ValidateSlot(slot, this.limits);

            Mailbox current = this.LoadMailbox();
            byte chosen = current.FreeSlot();
            this.WriteSlot(chosen, slot);
            while (true)
            {
                Mailbox next = current.Publish(chosen);
                Mailbox observed = this.CompareExchangeMailbox(current, next);
                if (observed.Encode() == current.Encode())
                {
                    return chosen;
                }

                // The consumer took the previous back slot; retry with the new
                // front. The chosen slot stays free because front only moves
                // to the slot that was back.
                current = observed;
            }
        }

        /// <summary>Read one whole slot, for the consumer harness and tests.</summary>
        public byte[] ReadSlot(byte slot)
        {
            if (slot > 2)
            {
                throw ProtocolException.FrameInvalid(
                    "slot " + slot + " is outside 0..=2");
            }

            this.ThrowIfDisposed();
            var image = new byte[this.SlotStride];
            this.view.ReadArray(
                (long)(FrameConstants.Slot0Offset + slot * this.SlotStride),
                image,
                0,
                image.Length);
            return image;
        }

        /// <summary>Flush the mapped writes to the file.</summary>
        public void Flush()
        {
            this.ThrowIfDisposed();
            this.view.Flush();
        }

        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }

            if (this.pointerAcquired)
            {
                this.view.SafeMemoryMappedViewHandle.ReleasePointer();
                this.pointerAcquired = false;
                unsafe
                {
                    this.pointer = null;
                }
            }

            this.view.Dispose();
            this.mapping.Dispose();
            this.stream.Dispose();
            this.disposed = true;
        }

        private void WriteSlot(byte slot, byte[] image)
        {
            if (slot > 2)
            {
                throw ProtocolException.FrameInvalid(
                    "slot " + slot + " is outside 0..=2");
            }

            this.ThrowIfDisposed();
            this.view.WriteArray(
                (long)(FrameConstants.Slot0Offset + slot * this.SlotStride),
                image,
                0,
                image.Length);
        }

        private void AcquirePointer()
        {
            unsafe
            {
                byte* acquired = null;
                this.view.SafeMemoryMappedViewHandle.AcquirePointer(ref acquired);
                this.pointer = acquired + this.view.PointerOffset;
            }

            this.pointerAcquired = true;
        }

        private void ThrowIfDisposed()
        {
            if (this.disposed)
            {
                throw new ObjectDisposedException(nameof(FrameSegment));
            }
        }
    }
}
