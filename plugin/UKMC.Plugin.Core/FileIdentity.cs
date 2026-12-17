// SPDX-License-Identifier: MIT
// The identity of an open frame file, for the ready mapping exchange.

using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UKMC.Plugin
{
    /// <summary>
    /// The identity of a frame file: the values `ready.mapping` carries and the
    /// owner, mode and type checks docs/protocol.md requires before a mapping is
    /// trusted.
    ///
    /// On Linux the values come from <c>fstat</c> on the descriptor that was just
    /// opened with <c>O_NOFOLLOW</c>, so the check describes the file that is
    /// actually mapped, not a path that could change in between. The shipped
    /// plugin runs under Proton as a Windows process and takes the
    /// <c>GetFileInformationByHandle</c> path instead; whether Wine's volume
    /// serial and file index equal the Linux <c>st_dev</c> and <c>st_ino</c> the
    /// mod reports is not proven (issue #19).
    /// </summary>
    public sealed class FileIdentity
    {
        private FileIdentity(
            string dev,
            string ino,
            ulong size,
            bool regularFile,
            bool hasUnixMetadata,
            uint unixMode,
            uint unixOwner)
        {
            this.Dev = dev;
            this.Ino = ino;
            this.Size = size;
            this.RegularFile = regularFile;
            this.HasUnixMetadata = hasUnixMetadata;
            this.UnixMode = unixMode;
            this.UnixOwner = unixOwner;
        }

        /// <summary>Decimal <c>st_dev</c>, or Wine's volume serial under Proton.</summary>
        public string Dev { get; }

        /// <summary>Decimal <c>st_ino</c>, or Wine's file index under Proton.</summary>
        public string Ino { get; }

        /// <summary>File size in bytes.</summary>
        public ulong Size { get; }

        /// <summary>Whether the handle names a regular file.</summary>
        public bool RegularFile { get; }

        /// <summary>Whether <see cref="UnixMode"/> and <see cref="UnixOwner"/> are meaningful.</summary>
        public bool HasUnixMetadata { get; }

        /// <summary>The Linux mode bits, zero without Unix metadata.</summary>
        public uint UnixMode { get; }

        /// <summary>The Linux owner id, zero without Unix metadata.</summary>
        public uint UnixOwner { get; }

        /// <summary>The permission bits of the mapping file in version 1 (octal 600).</summary>
        public const uint ExpectedMode = 0x180;

        private const uint PermissionMask = 0x1FF;

        /// <summary>The effective user id on Linux, zero elsewhere.</summary>
        public static uint CurrentUnixUser
        {
            get
            {
                return IsUnix ? UnixGetEuid() : 0;
            }
        }

        /// <summary>Whether this process can read Linux file metadata.</summary>
        public static bool IsUnix
        {
            get { return Environment.OSVersion.Platform == PlatformID.Unix; }
        }

        /// <summary>
        /// Identify an open Unix descriptor with <c>fstat</c>.
        ///
        /// The Linux <c>struct stat</c> layout is architecture specific, so
        /// only x86-64 is decoded. A different native architecture fails
        /// loudly instead of reading the wrong offsets.
        /// </summary>
        public static FileIdentity FromUnixDescriptor(int descriptor)
        {
            if (!IsUnix)
            {
                throw new PlatformNotSupportedException(
                    "Unix file metadata needs a Unix process");
            }

            if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            {
                throw new PlatformNotSupportedException(
                    "Linux struct stat is only decoded for x86-64, not "
                    + RuntimeInformation.ProcessArchitecture);
            }

            var buffer = new byte[UnixStatSize];
            int result;
            unsafe
            {
                fixed (byte* pointer = buffer)
                {
                    result = UnixFstat(descriptor, (IntPtr)pointer);
                }
            }

            if (result != 0)
            {
                throw new IOException(
                    "fstat failed with errno " + Marshal.GetLastWin32Error());
            }

            return DecodeUnix(buffer);
        }

        /// <summary>Identify a path with Unix <c>stat</c>, for tests and diagnostics.</summary>
        public static FileIdentity FromUnixPath(string path)
        {
            if (path == null)
            {
                throw new ArgumentNullException(nameof(path));
            }

            if (!IsUnix)
            {
                throw new PlatformNotSupportedException(
                    "Unix file metadata needs a Unix process");
            }

            if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            {
                throw new PlatformNotSupportedException(
                    "Linux struct stat is only decoded for x86-64, not "
                    + RuntimeInformation.ProcessArchitecture);
            }

            var buffer = new byte[UnixStatSize];
            int result;
            unsafe
            {
                fixed (byte* pointer = buffer)
                {
                    result = UnixStat(path, (IntPtr)pointer);
                }
            }

            if (result != 0)
            {
                throw new IOException(
                    "stat " + path + " failed with errno " + Marshal.GetLastWin32Error());
            }

            return DecodeUnix(buffer);
        }

        /// <summary>Identify an open Windows handle.</summary>
        public static FileIdentity FromWindowsHandle(SafeFileHandle handle)
        {
            if (handle == null)
            {
                throw new ArgumentNullException(nameof(handle));
            }

            ByHandleFileInformation info;
            if (!GetFileInformationByHandle(handle, out info))
            {
                throw new IOException(
                    "GetFileInformationByHandle failed with error "
                    + Marshal.GetLastWin32Error());
            }

            const uint DirectoryAttribute = 0x10;
            return new FileIdentity(
                info.VolumeSerialNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                (((ulong)info.FileIndexHigh << 32) | info.FileIndexLow)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture),
                ((ulong)info.FileSizeHigh << 32) | info.FileSizeLow,
                (info.FileAttributes & DirectoryAttribute) == 0,
                false,
                0,
                0);
        }

        /// <summary>
        /// Reject a mapping file that is not a regular 0600 file owned by this
        /// user, as docs/protocol.md requires on Linux.
        /// </summary>
        public void RequirePrivateFile()
        {
            if (!this.RegularFile)
            {
                throw UKMC.Protocol.ProtocolException.FrameInvalid(
                    "mapping is not a regular file (mode "
                    + Convert.ToString(this.UnixMode, 8) + ", size " + this.Size + ")");
            }

            if (!this.HasUnixMetadata)
            {
                return;
            }

            uint permissions = this.UnixMode & PermissionMask;
            if (permissions != ExpectedMode)
            {
                throw UKMC.Protocol.ProtocolException.FrameInvalid(
                    "mapping mode is " + Convert.ToString(permissions, 8)
                    + ", expected 600");
            }

            if (this.UnixOwner != CurrentUnixUser)
            {
                throw UKMC.Protocol.ProtocolException.FrameInvalid(
                    "mapping owner " + this.UnixOwner + " is not the current user "
                    + CurrentUnixUser);
            }
        }

        private static FileIdentity DecodeUnix(byte[] buffer)
        {
            // Linux x86-64 struct stat: st_dev at 0, st_ino at 8,
            // st_mode at 24, st_uid at 28, st_size at 48.
            ulong dev = BitConverter.ToUInt64(buffer, 0);
            ulong ino = BitConverter.ToUInt64(buffer, 8);
            uint mode = BitConverter.ToUInt32(buffer, 24);
            uint uid = BitConverter.ToUInt32(buffer, 28);
            long size = BitConverter.ToInt64(buffer, 48);
            // C# has no octal literals: 0170000 and 0100000 are written in hex.
            const uint FileTypeMask = 0xF000;
            const uint RegularFile = 0x8000;
            return new FileIdentity(
                dev.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ino.ToString(System.Globalization.CultureInfo.InvariantCulture),
                size < 0 ? 0 : (ulong)size,
                (mode & FileTypeMask) == RegularFile,
                true,
                mode,
                uid);
        }

        private const int UnixStatSize = 144;

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle handle,
            out ByHandleFileInformation information);

        [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
        private static extern int UnixFstat(int descriptor, IntPtr buffer);

        [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
        private static extern int UnixStat(string path, IntPtr buffer);

        [DllImport("libc", EntryPoint = "geteuid")]
        private static extern uint UnixGetEuid();
    }
}
