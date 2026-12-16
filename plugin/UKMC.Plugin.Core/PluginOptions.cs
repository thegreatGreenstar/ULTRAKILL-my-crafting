// SPDX-License-Identifier: MIT
// Validated plugin settings, independent of BepInEx so they can be tested.

using System;

namespace UKMC.Plugin
{
    /// <summary>Preferred frame transport, before the mod confirms what it supports.</summary>
    public enum FrameTransportPreference
    {
        /// <summary>Use the shared mapping when it is available, otherwise TCP.</summary>
        Auto,

        /// <summary>Require the shared mapping described by docs/protocol.md.</summary>
        SharedMemory,

        /// <summary>Use the TCP frame fallback.</summary>
        Tcp,
    }

    /// <summary>
    /// Settings the BepInEx host binds to its config file.
    ///
    /// The host reads config entries into this object and calls <see cref="Validate"/>
    /// once, so a bad value is reported at startup instead of failing inside the link.
    /// The control port is not a setting: docs/protocol.md has the plugin read it
    /// from Horizon's rendezvous file.
    /// </summary>
    public sealed class PluginOptions
    {
        /// <summary>The protocol handshake timeout from docs/protocol.md.</summary>
        public const int DefaultHandshakeTimeoutMs = 5000;

        /// <summary>Delay before re-reading a stale rendezvous file.</summary>
        public const int DefaultReconnectDelayMs = 1000;

        /// <summary>Shortest accepted timeout.</summary>
        public const int MinTimeoutMs = 250;

        /// <summary>Longest accepted timeout, the protocol's handshake limit.</summary>
        public const int MaxTimeoutMs = 30000;

        /// <summary>Longest accepted rendezvous directory path.</summary>
        public const int MaxRendezvousDirectoryLength = 4096;

        /// <summary>Preferred frame transport.</summary>
        public FrameTransportPreference Transport { get; set; } = FrameTransportPreference.Auto;

        /// <summary>Where focus state comes from: the mod's messages or a forced on.</summary>
        public FocusSource Focus { get; set; } = FocusSource.Mod;

        /// <summary>Handshake and per-record timeout in milliseconds.</summary>
        public int HandshakeTimeoutMs { get; set; } = DefaultHandshakeTimeoutMs;

        /// <summary>Delay before re-reading a stale rendezvous file, in milliseconds.</summary>
        public int ReconnectDelayMs { get; set; } = DefaultReconnectDelayMs;

        /// <summary>Log a summary of every control record. Payloads are still redacted.</summary>
        public bool LogProtocolRecords { get; set; }

        /// <summary>Directory holding <c>rendezvous.json</c>, or empty for the platform default.</summary>
        public string RendezvousDirectory { get; set; } = string.Empty;

        /// <summary>Parse the config file's transport name.</summary>
        public static FrameTransportPreference ParseTransport(string value)
        {
            switch ((value ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "":
                case "auto":
                    return FrameTransportPreference.Auto;
                case "shm":
                case "shared":
                case "sharedmemory":
                    return FrameTransportPreference.SharedMemory;
                case "tcp":
                    return FrameTransportPreference.Tcp;
                default:
                    throw new ArgumentException(
                        "transport: expected auto, shm or tcp, got \"" + value + "\"");
            }
        }

        /// <summary>The config file's name for a transport.</summary>
        public static string TransportName(FrameTransportPreference value)
        {
            switch (value)
            {
                case FrameTransportPreference.Auto:
                    return "auto";
                case FrameTransportPreference.SharedMemory:
                    return "shm";
                case FrameTransportPreference.Tcp:
                    return "tcp";
                default:
                    throw new ArgumentException("transport: unknown value " + (int)value);
            }
        }

        /// <summary>Reject every value the link cannot use.</summary>
        public void Validate()
        {
            if (this.HandshakeTimeoutMs < MinTimeoutMs || this.HandshakeTimeoutMs > MaxTimeoutMs)
            {
                throw new ArgumentException(
                    "HandshakeTimeoutMs: expected " + MinTimeoutMs + " to " + MaxTimeoutMs
                    + ", got " + this.HandshakeTimeoutMs);
            }

            if (this.ReconnectDelayMs < MinTimeoutMs || this.ReconnectDelayMs > MaxTimeoutMs)
            {
                throw new ArgumentException(
                    "ReconnectDelayMs: expected " + MinTimeoutMs + " to " + MaxTimeoutMs
                    + ", got " + this.ReconnectDelayMs);
            }

            TransportName(this.Transport);
            FocusPolicy.FocusSourceName(this.Focus);

            string directory = this.RendezvousDirectory ?? string.Empty;
            if (directory.Length > MaxRendezvousDirectoryLength)
            {
                throw new ArgumentException(
                    "RendezvousDirectory: " + directory.Length + " characters, maximum "
                    + MaxRendezvousDirectoryLength);
            }

            if (directory.IndexOf('\0') >= 0)
            {
                throw new ArgumentException("RendezvousDirectory: must not contain a NUL character");
            }
        }
    }
}
