// SPDX-License-Identifier: MIT
// Finding the private runtime directory and reading the Horizon rendezvous file.

using System;
using System.IO;
using System.Linq;
using UKMC.Protocol;

namespace UKMC.Plugin
{
    /// <summary>
    /// Locates the private runtime directory and reads `rendezvous.json`.
    ///
    /// docs/protocol.md puts the directory at <c>/dev/shm/ukmc-&lt;uid&gt;</c> on
    /// Linux, which the plugin under Proton sees as
    /// <c>Z:\dev\shm\ukmc-&lt;uid&gt;</c>. When the user id cannot be used
    /// directly the plugin scans for the one directory named
    /// <c>ukmc-&lt;digits&gt;</c> and refuses to guess when there is none or more
    /// than one. Symlinks are refused on both the directory and the file, and
    /// the token is never logged.
    /// </summary>
    public static class RendezvousFile
    {
        /// <summary>The file the mod publishes inside the runtime directory.</summary>
        public const string FileName = "rendezvous.json";

        /// <summary>The directory prefix shared with the native mod.</summary>
        public const string DirectoryPrefix = "ukmc-";

        /// <summary>
        /// Find the runtime directory.
        ///
        /// <paramref name="configuredDirectory"/> is the `Link.RendezvousDirectory`
        /// setting: when it is not empty it is used as is, otherwise the
        /// platform default is scanned.
        /// </summary>
        public static string FindRuntimeDirectory(string configuredDirectory)
        {
            if (!string.IsNullOrEmpty(configuredDirectory))
            {
                return RequireDirectory(configuredDirectory, "configured rendezvous directory");
            }

            string root = Directory.Exists(@"Z:\dev\shm") ? @"Z:\dev\shm" : "/dev/shm";
            if (!Directory.Exists(root))
            {
                throw new DirectoryNotFoundException(
                    "no shared memory directory at " + root);
            }

            string[] candidates = Directory.GetDirectories(root)
                .Where(path => IsRuntimeDirectoryName(Path.GetFileName(path)))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            if (candidates.Length != 1)
            {
                throw new InvalidOperationException(
                    "expected exactly one " + DirectoryPrefix + "<uid> directory under "
                    + root + ", found " + candidates.Length);
            }

            return RequireDirectory(candidates[0], "runtime directory");
        }

        /// <summary>Read and validate the rendezvous file in a runtime directory.</summary>
        public static Rendezvous Read(string runtimeDirectory)
        {
            if (runtimeDirectory == null)
            {
                throw new ArgumentNullException(nameof(runtimeDirectory));
            }

            string path = Path.Combine(runtimeDirectory, FileName);
            RefuseSymlink(path);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("no rendezvous file at " + path, path);
            }

            return Rendezvous.Decode(File.ReadAllBytes(path));
        }

        /// <summary>Whether a directory name is <c>ukmc-</c> plus decimal digits.</summary>
        public static bool IsRuntimeDirectoryName(string name)
        {
            if (name == null
                || !name.StartsWith(DirectoryPrefix, StringComparison.Ordinal)
                || name.Length == DirectoryPrefix.Length)
            {
                return false;
            }

            for (int index = DirectoryPrefix.Length; index < name.Length; index++)
            {
                if (name[index] < '0' || name[index] > '9')
                {
                    return false;
                }
            }

            return true;
        }

        private static string RequireDirectory(string path, string what)
        {
            if (!Directory.Exists(path))
            {
                throw new DirectoryNotFoundException(what + " does not exist: " + path);
            }

            RefuseSymlink(path);
            return path;
        }

        private static void RefuseSymlink(string path)
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("refusing a symlink at " + path);
            }
        }
    }
}
