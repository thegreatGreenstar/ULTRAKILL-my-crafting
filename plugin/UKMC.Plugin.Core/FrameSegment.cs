// SPDX-License-Identifier: MIT
// The shared frame segment: a file mapping with a three-slot exchange mailbox.
//
// The mapping is an ordinary file created by the Horizon mod. This side only
// opens and maps it, validates the version 1 segment prefix and publishes whole
// slots with an address-free 32-bit compare-and-swap on the mailbox word.

using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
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
        private readonly FrameLimits limits;
        private readonly ulong segmentSize;
        private readonly FileIdentity identity;
        private readonly FileStream stream;
        private readonly MemoryMappedFile mapping;
        private readonly MemoryMappedViewAccessor view;
        private readonly bool unixMapping;
        private bool pointerAcquired;
        private unsafe byte* pointer;
        private bool disposed;

        private FrameSegment(
            FrameLimits limits,
            ulong segmentSize,
            FileIdentity identity,
            FileStream stream,
            MemoryMappedFile mapping,
            MemoryMappedViewAccessor view,
            bool unixMapping)
        {
            this.limits = limits;
            this.segmentSize = segmentSize;
            this.identity = identity;
            this.stream = stream;
            this.mapping = mapping;
            this.view = view;
            this.unixMapping = unixMapping;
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
        /// The identity of the mapped file, taken from the descriptor or
        /// handle that is actually mapped. `ready.mapping` carries its dev,
        /// ino and size.
        /// </summary>
        public FileIdentity Identity
        {
            get { return this.identity; }
        }

        /// <summary>
        /// Open and validate the segment the mod created.
        ///
        /// <paramref name="expected"/> carries the session id and the
        /// <c>welcome.frame</c> stride and size, so a mapping for another
        /// session or a replaced file fails before the mailbox is trusted.
        ///
        /// On Unix the file is opened with <c>O_NOFOLLOW</c> and mapped
        /// directly, so a planted symlink is refused and no advisory lock is
        /// taken. Pages are excluded from core dumps and locked when the
        /// memory limit allows. On Windows the mapping is opened through a
        /// <see cref="FileStream"/>, which is the path the BepInEx host under
        /// Proton uses.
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

            var copy = new FrameLimits
            {
                WidthMax = limits.WidthMax,
                HeightMax = limits.HeightMax,
                MaxPlanes = limits.MaxPlanes,
                SlotStride = limits.SlotStride,
            };
            if (Environment.OSVersion.Platform == PlatformID.Unix)
            {
                return OpenUnix(path, expected, copy);
            }

            long length = new FileInfo(path).Length;
            if ((ulong)length != expected.SegmentSize)
            {
                throw ProtocolException.FrameInvalid(
                    "segment file is " + length + " bytes, expected "
                    + expected.SegmentSize);
            }

            return OpenWindows(path, expected, copy, length);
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
            return this.PublishValidated(slot);
        }

        /// <summary>
        /// Write one already-validated slot image (built by
        /// <see cref="FrameSlotWriter.BuildSlotInto"/>) and publish it without
        /// re-running the full slot header and stride validation.
        /// </summary>
        internal byte PublishValidated(byte[] slot)
        {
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
            this.ReadBytes(
                FrameConstants.Slot0Offset + slot * this.SlotStride,
                image,
                0,
                image.Length);
            return image;
        }

        /// <summary>Flush the mapped writes to the file.</summary>
        public void Flush()
        {
            this.ThrowIfDisposed();
            if (this.view != null)
            {
                this.view.Flush();
            }
            else
            {
                unsafe
                {
                    UnixMsync((IntPtr)this.pointer, (UIntPtr)this.segmentSize, 4);
                }
            }
        }

        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }

            if (this.unixMapping)
            {
                unsafe
                {
                    if (this.pointer != null)
                    {
                        UnixMunmap((IntPtr)this.pointer, (UIntPtr)this.segmentSize);
                        this.pointer = null;
                    }
                }
            }
            else
            {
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
            }

            this.disposed = true;
        }

        private static FrameSegment OpenUnix(
            string path,
            SegmentExpectations expected,
            FrameLimits limits)
        {
            int descriptor = UnixOpen(path, OpenReadWrite | OpenNoFollow);
            if (descriptor < 0)
            {
                throw new IOException(
                    "open " + path + " failed with errno " + Marshal.GetLastWin32Error());
            }

            try
            {
                FileIdentity identity = FileIdentity.FromUnixDescriptor(descriptor);
                identity.RequirePrivateFile();
                if (identity.Size != expected.SegmentSize)
                {
                    throw ProtocolException.FrameInvalid(
                        "segment file is " + identity.Size + " bytes, expected "
                        + expected.SegmentSize);
                }

                IntPtr address = UnixMmap(
                    IntPtr.Zero,
                    (UIntPtr)identity.Size,
                    ProtRead | ProtWrite,
                    MapShared,
                    descriptor,
                    IntPtr.Zero);
                if (address == new IntPtr(-1))
                {
                    throw new IOException(
                        "mmap " + path + " failed with errno " + Marshal.GetLastWin32Error());
                }

                // Keep the mapping out of core dumps and, when the limit
                // allows, out of swap. Both are best effort: mlock fails on a
                // low RLIMIT_MEMLOCK and the frames still work.
                UnixMadvise(address, (UIntPtr)identity.Size, MadvDontDump);
                UnixMlock(address, (UIntPtr)identity.Size);

                var segment = new FrameSegment(
                    limits, expected.SegmentSize, identity, null, null, null, true);
                unsafe
                {
                    segment.pointer = (byte*)address;
                }

                try
                {
                    segment.ValidatePrefix(expected);
                    return segment;
                }
                catch
                {
                    segment.Dispose();
                    throw;
                }
            }
            finally
            {
                UnixClose(descriptor);
            }
        }

        private static FrameSegment OpenWindows(
            string path,
            SegmentExpectations expected,
            FrameLimits limits,
            long length)
        {
            var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.ReadWrite);
            MemoryMappedFile mapping = null;
            MemoryMappedViewAccessor view = null;
            try
            {
                mapping = MemoryMappedFile.CreateFromFile(
                    stream,
                    null,
                    length,
                    MemoryMappedFileAccess.ReadWrite,
                    HandleInheritability.None,
                    true);
                view = mapping.CreateViewAccessor(
                    0,
                    length,
                    MemoryMappedFileAccess.ReadWrite);

                var prefix = new byte[FrameConstants.Slot0Offset];
                view.ReadArray(0, prefix, 0, prefix.Length);
                FrameValidation.ValidateSegmentPrefix(prefix, expected);

                FileIdentity identity = FileIdentity.FromWindowsHandle(stream.SafeFileHandle);
                identity.RequirePrivateFile();
                if (identity.Size != expected.SegmentSize)
                {
                    throw ProtocolException.FrameInvalid(
                        "segment file is " + identity.Size + " bytes, expected "
                        + expected.SegmentSize);
                }

                var segment = new FrameSegment(
                    limits, expected.SegmentSize, identity, stream, mapping, view, false);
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

        private void ValidatePrefix(SegmentExpectations expected)
        {
            var prefix = new byte[FrameConstants.Slot0Offset];
            this.ReadBytes(0, prefix, 0, prefix.Length);
            FrameValidation.ValidateSegmentPrefix(prefix, expected);
        }

        private void WriteSlot(byte slot, byte[] image)
        {
            if (slot > 2)
            {
                throw ProtocolException.FrameInvalid(
                    "slot " + slot + " is outside 0..=2");
            }

            this.ThrowIfDisposed();
            this.WriteBytes(
                FrameConstants.Slot0Offset + slot * this.SlotStride,
                image,
                0,
                image.Length);
        }

        private void ReadBytes(long offset, byte[] buffer, int start, int count)
        {
            unsafe
            {
                Marshal.Copy((IntPtr)(this.pointer + offset), buffer, start, count);
            }
        }

        private void WriteBytes(long offset, byte[] buffer, int start, int count)
        {
            unsafe
            {
                Marshal.Copy(buffer, start, (IntPtr)(this.pointer + offset), count);
            }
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

        private const int OpenReadWrite = 2;

        // Linux O_NOFOLLOW: a final-component symlink is an error instead of a redirect.
        private const int OpenNoFollow = 0x20000;
        private const int ProtRead = 1;
        private const int ProtWrite = 2;
        private const int MapShared = 1;
        private const int MadvDontDump = 16;

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int UnixOpen(string path, int flags);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        private static extern int UnixClose(int descriptor);

        [DllImport("libc", EntryPoint = "mmap", SetLastError = true)]
        private static extern IntPtr UnixMmap(
            IntPtr address,
            UIntPtr length,
            int protection,
            int flags,
            int descriptor,
            IntPtr offset);

        [DllImport("libc", EntryPoint = "munmap", SetLastError = true)]
        private static extern int UnixMunmap(IntPtr address, UIntPtr length);

        [DllImport("libc", EntryPoint = "madvise", SetLastError = true)]
        private static extern int UnixMadvise(IntPtr address, UIntPtr length, int advice);

        [DllImport("libc", EntryPoint = "mlock", SetLastError = true)]
        private static extern int UnixMlock(IntPtr address, UIntPtr length);

        [DllImport("libc", EntryPoint = "msync", SetLastError = true)]
        private static extern int UnixMsync(IntPtr address, UIntPtr length, int flags);
    }
}
