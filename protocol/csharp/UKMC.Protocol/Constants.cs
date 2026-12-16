// SPDX-License-Identifier: MIT
// Fixed version 1 constants that belong to the link rather than one record.
//
// Values that size a record, a frame or a message live next to that code and
// are mirrored here: JsonParser.MaxJsonDepth, FrameConstants.MailboxWordSize,
// FrameConstants.MinSlotStride and ProtocolConstants.MaxCollisionBoxes.

namespace UKMC.Protocol
{
    /// <summary>The fixed version 1 protocol constants.</summary>
    public static class ProtocolConstants
    {
        /// <summary>Deepest allowed JSON nesting, counting the outermost object as level 1.</summary>
        public const int MaxJsonDepth = 4;

        /// <summary>Shortest interval between input snapshots.</summary>
        public const uint InputSnapshotIntervalMs = 100;

        /// <summary>Maximum state messages per second.</summary>
        public const uint StateRateHz = 60;

        /// <summary>State keepalive while a world is open.</summary>
        public const uint StateKeepaliveMs = 250;

        /// <summary>HUD keepalive while a world is open.</summary>
        public const uint HudKeepaliveMs = 250;

        /// <summary>Player keepalive while a world is open.</summary>
        public const uint PlayerKeepaliveMs = 250;

        /// <summary>How long a switch request waits for its acknowledgement.</summary>
        public const uint SwitchAckTimeoutMs = 1000;

        /// <summary>Delay before the plugin re-reads a stale rendezvous file.</summary>
        public const uint RendezvousRetryMs = 1000;

        /// <summary>Shortest reconnect backoff after a `busy` rejection.</summary>
        public const uint ReconnectBackoffMinMs = 1000;

        /// <summary>Longest reconnect backoff after a `busy` rejection.</summary>
        public const uint ReconnectBackoffMaxMs = 5000;

        /// <summary>Size of the mailbox word in bytes.</summary>
        public const int MailboxWordSize = 4;

        /// <summary>Minimum slot stride: `align_up(128 + 4, 64)`, one 1x1 RGBA plane.</summary>
        public const uint MinSlotStride = 192;

        /// <summary>Largest number of collision boxes in one block definition.</summary>
        public const int MaxCollisionBoxes = 16;
    }
}
